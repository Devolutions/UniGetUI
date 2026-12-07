using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.ManagerClasses.Classes;

namespace UniGetUI.PackageEngine.Managers.Generic.PyPI
{
    /// <summary>
    /// In-memory and on-disk cache of all PyPI package names, plus the local ranking used to
    /// turn a search query into a bounded list of matches. Shared by every manager backed by
    /// PyPI so each of them ranks and caps results the same way.
    /// </summary>
    internal static class PyPIIndexClient
    {
        internal const string DefaultIndexUrl = "https://pypi.org/simple/";
        public const int MaxSearchResults = 20;

        private const int CacheMaxAgeHours = 24;
        private const string LegacyCacheFileName = "pip_simple_index.cache";
        private const string SimpleIndexJsonMediaType = "application/vnd.pypi.simple.v1+json";

        private readonly record struct IndexResult(string[] Names, string IndexUrl);

        private sealed class IndexState
        {
            public string[]? Names;
            public DateTime Timestamp = DateTime.MinValue;
            public Task<IndexResult>? Inflight;
            public Task? Refresh;
        }

        // The index is close to a million names (tens of MB once loaded), so it is only kept
        // while searches are being made: it is dropped after MemoryCacheIdleLifetime without
        // one, and read back from the file cache by the next search.
        private static readonly Dictionary<string, IndexState> _indexes = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, DateTime> _unusableIndexes = new(StringComparer.Ordinal);
        private static readonly object _cacheLock = new();
        private static long _cacheUseStamp;

        internal static TimeSpan MemoryCacheIdleLifetime { get; set; } = TimeSpan.FromMinutes(2);

        internal static TimeSpan UnsupportedIndexRetryDelay { get; set; } = TimeSpan.FromMinutes(10);

        private static readonly TimeSpan IndexResponseTimeout = TimeSpan.FromSeconds(100);

        private static readonly TimeSpan IndexDownloadTimeout = TimeSpan.FromMinutes(30);

        internal static Task TEST_PendingRefresh
        {
            get
            {
                lock (_cacheLock)
                {
                    return Task.WhenAll(_indexes.Values.Select(state => state.Refresh).OfType<Task>());
                }
            }
        }

        internal static string? TEST_CacheFilePathOverride { get; set; }

        internal static Func<string[]>? TEST_IndexDownloadOverride { get; set; }

        internal static HttpMessageHandler? TEST_HttpHandlerOverride { get; set; }

        internal static void TEST_ResetState()
        {
            lock (_cacheLock)
            {
                _indexes.Clear();
                _unusableIndexes.Clear();
            }
        }

        internal static string GetCacheFilePath() =>
            TEST_CacheFilePathOverride
            ?? Path.Join(CoreData.UniGetUICacheDirectory_Data, "pypi_simple_index.cache");

        internal static string GetCacheFilePath(string indexUrl)
        {
            string defaultFile = GetCacheFilePath();
            if (indexUrl == DefaultIndexUrl)
                return defaultFile;

            string digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(indexUrl)))[..16];
            return Path.Join(Path.GetDirectoryName(defaultFile), $"pypi_simple_index.{digest}.cache");
        }

        internal static string NormalizeIndexUrl(string? indexUrl)
        {
            string candidate = indexUrl?.Trim().Trim('"', '\'') ?? "";
            if (
                candidate.Length == 0
                || !Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            )
                return DefaultIndexUrl;

            string normalized = uri.GetLeftPart(UriPartial.Path);
            if (!normalized.EndsWith('/'))
                normalized += "/";

            return string.Equals(WithoutCredentials(normalized), DefaultIndexUrl, StringComparison.OrdinalIgnoreCase)
                ? DefaultIndexUrl
                : normalized;
        }

        internal static string WithoutCredentials(string indexUrl) =>
            new Uri(indexUrl).GetComponents(
                UriComponents.SchemeAndServer | UriComponents.Path,
                UriFormat.UriEscaped
            );

        private static bool IsIndexFileFresh(string cacheFile) =>
            File.Exists(cacheFile)
            && (DateTime.Now - File.GetLastWriteTime(cacheFile)).TotalHours < CacheMaxAgeHours;

        /// <summary>
        /// Returns every project name on the simple index, from the in-memory cache, the file
        /// cache or a fresh ~38 MB download, in that order of preference. A cache older than
        /// 24 h is still returned, and refreshed in the background.
        /// </summary>
        /// <exception cref="HttpRequestException">The fresh download failed.</exception>
        /// <exception cref="InvalidDataException">The fresh download was malformed.</exception>
        internal static string[] GetProjectNames(INativeTaskLogger? logger = null, string? indexUrl = null) =>
            GetProjectNames(logger, indexUrl, out _);

        internal static string[] GetProjectNames(
            INativeTaskLogger? logger,
            string? indexUrl,
            out string servedIndexUrl
        )
        {
            // A use starts here: a release scheduled by an earlier search must not drop the
            // index this search is about to read.
            lock (_cacheLock) { _cacheUseStamp++; }
            try
            {
                IndexResult result = GetProjectNamesCore(NormalizeIndexUrl(indexUrl), logger);
                servedIndexUrl = result.IndexUrl;
                return result.Names;
            }
            finally
            {
                ScheduleIndexRelease();
            }
        }

        // Drops the in-memory index once no search has used it for MemoryCacheIdleLifetime.
        // The use stamp is only changed and compared under _cacheLock, so a release that has
        // been overtaken by a newer use can never clear the index.
        internal static void ScheduleIndexRelease()
        {
            long stamp;
            lock (_cacheLock) { stamp = ++_cacheUseStamp; }
            TimeSpan lifetime = MemoryCacheIdleLifetime;
            _ = Task.Run(async () =>
            {
                await Task.Delay(lifetime).ConfigureAwait(false);
                lock (_cacheLock)
                {
                    if (stamp == _cacheUseStamp)
                    {
                        foreach (IndexState state in _indexes.Values)
                            state.Names = null;
                    }
                }
            });
        }

        private static IndexResult GetProjectNamesCore(string indexUrl, INativeTaskLogger? logger)
        {
            Task<IndexResult> load;
            lock (_cacheLock)
            {
                if (
                    indexUrl != DefaultIndexUrl
                    && _unusableIndexes.TryGetValue(indexUrl, out DateTime retryAt)
                    && DateTime.Now < retryAt
                )
                    indexUrl = DefaultIndexUrl;

                if (!_indexes.TryGetValue(indexUrl, out IndexState? state))
                    _indexes[indexUrl] = state = new IndexState();

                if (state.Names is not null)
                {
                    if ((DateTime.Now - state.Timestamp).TotalHours >= CacheMaxAgeHours)
                        StartBackgroundRefresh(indexUrl, state);
                    return new IndexResult(state.Names, indexUrl);
                }

                if (state.Inflight is null)
                {
                    string url = indexUrl;
                    state.Inflight = Task.Run(() => LoadProjectNames(url, state, logger));
                }
                else
                {
                    logger?.Log("Waiting for the PyPI index another manager is loading");
                }
                load = state.Inflight;
            }

            return load.GetAwaiter().GetResult();
        }

        /// <summary>
        /// Reads the index from the file cache or downloads it, and leaves the in-flight slot
        /// empty whether it succeeded or not, so a failed load is retried by the next search.
        /// </summary>
        private static IndexResult LoadProjectNames(string indexUrl, IndexState state, INativeTaskLogger? logger)
        {
            try
            {
                if (indexUrl == DefaultIndexUrl)
                    return new IndexResult(LoadIndex(indexUrl, state, logger), indexUrl);

                try
                {
                    return new IndexResult(LoadIndex(indexUrl, state, logger), indexUrl);
                }
                catch (Exception e)
                    when (e is SimpleIndexNotJsonException or JsonException or InvalidDataException)
                {
                    lock (_cacheLock)
                    {
                        _unusableIndexes[indexUrl] = DateTime.Now + UnsupportedIndexRetryDelay;
                    }

                    string message =
                        $"The package index {WithoutCredentials(indexUrl)} does not serve the JSON simple index (PEP 691), searching {DefaultIndexUrl} instead";
                    if (logger is not null)
                        logger.Log(message);
                    else
                        Logger.Warn($"PyPI: {message}");
                }
            }
            finally
            {
                lock (_cacheLock) { state.Inflight = null; }
            }

            return GetProjectNamesCore(DefaultIndexUrl, logger);
        }

        private static string[] LoadIndex(string indexUrl, IndexState state, INativeTaskLogger? logger)
        {
            string displayUrl = WithoutCredentials(indexUrl);
            logger?.Log($"Loading the package index {displayUrl}");

            string cacheFile = GetCacheFilePath(indexUrl);
            if (indexUrl == DefaultIndexUrl)
                MigrateLegacyCache(cacheFile, logger);

            if (File.Exists(cacheFile))
            {
                DateTime written = File.GetLastWriteTime(cacheFile);
                logger?.Log($"Loading PyPI index from file cache ({written:g})");
                string[] cached = File.ReadAllLines(cacheFile);
                if (cached.Length > 0 || indexUrl != DefaultIndexUrl)
                {
                    lock (_cacheLock)
                    {
                        if (state.Names is null || state.Timestamp < written)
                        {
                            state.Names = cached;
                            state.Timestamp = written;
                        }
                        cached = state.Names;
                    }

                    if (!IsIndexFileFresh(cacheFile))
                    {
                        logger?.Log(
                            $"The index cache of {displayUrl} is {(DateTime.Now - written).TotalDays:0.#} days old, refreshing it in the background"
                        );
                        StartBackgroundRefresh(indexUrl, state);
                    }
                    return cached;
                }
                LogError(logger, "PyPI index file cache was empty, re-downloading...");
            }

            return DownloadAndStore(indexUrl, state, cacheFile, logger, replaceReleasedIndex: true);
        }

        private static string[] DownloadAndStore(
            string indexUrl,
            IndexState state,
            string cacheFile,
            INativeTaskLogger? logger,
            bool replaceReleasedIndex
        )
        {
            string displayUrl = WithoutCredentials(indexUrl);
            string[] names = TEST_IndexDownloadOverride is { } download
                ? download()
                : DownloadProjectNames(indexUrl, logger);

            if (logger is not null)
                logger.Log($"Downloaded {names.Length} package names from {displayUrl}");
            else
                Logger.Info($"PyPI: downloaded {names.Length} package names from {displayUrl}");

            lock (_cacheLock)
            {
                if (replaceReleasedIndex || state.Names is not null)
                {
                    state.Names = names;
                    state.Timestamp = DateTime.Now;
                }
            }

            WriteCacheFile(cacheFile, names, logger);

            return names;
        }

        private static void StartBackgroundRefresh(string indexUrl, IndexState state)
        {
            lock (_cacheLock)
            {
                if (state.Refresh is not null)
                    return;

                state.Refresh = Task.Run(() =>
                {
                    try
                    {
                        DownloadAndStore(indexUrl, state, GetCacheFilePath(indexUrl), null, replaceReleasedIndex: false);
                    }
                    catch (Exception e)
                    {
                        Logger.Warn(
                            $"PyPI: could not refresh the index of {WithoutCredentials(indexUrl)}, the cached one is kept: {e.Message}"
                        );
                    }
                    finally
                    {
                        lock (_cacheLock) { state.Refresh = null; }
                    }
                });
            }
        }

        private static string[] DownloadProjectNames(string indexUrl, INativeTaskLogger? logger)
        {
            string displayUrl = WithoutCredentials(indexUrl);
            logger?.Log($"Downloading the simple index of {displayUrl} (one-time download, ~38 MB from pypi.org, cached for 24 h)...");

            using HttpClient client = TEST_HttpHandlerOverride is { } handler
                ? new(handler, disposeHandler: false)
                : new(CoreTools.GenericHttpClientParameters);
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.UserAgent.ParseAdd(CoreData.UserAgentString);
            client.DefaultRequestHeaders.Add("Accept", SimpleIndexJsonMediaType);

            Uri index = new(indexUrl);
            using var request = new HttpRequestMessage(HttpMethod.Get, displayUrl);
            if (index.UserInfo.Length > 0)
            {
                string[] parts = index.UserInfo.Split(':', 2);
                string credentials = Uri.UnescapeDataString(parts[0]) + ":"
                    + (parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "");
                request.Headers.Authorization = new AuthenticationHeaderValue(
                    "Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials))
                );
            }

            Stopwatch elapsed = Stopwatch.StartNew();
            HttpResponseMessage sent;
            using (CancellationTokenSource responseTimeout = new(IndexResponseTimeout))
            {
                try
                {
                    sent = client.Send(request, HttpCompletionOption.ResponseHeadersRead, responseTimeout.Token);
                }
                catch (OperationCanceledException) when (responseTimeout.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"{displayUrl} did not answer within {IndexResponseTimeout.TotalSeconds:0} seconds"
                    );
                }
            }
            using HttpResponseMessage response = sent;
            if (response.StatusCode is HttpStatusCode.NotAcceptable)
                throw new SimpleIndexNotJsonException($"{displayUrl} answered 406 Not Acceptable");
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"{displayUrl} returned {(int)response.StatusCode} {response.ReasonPhrase}");

            string? mediaType = response.Content.Headers.ContentType?.MediaType;
            if (
                mediaType is not null
                && (
                    mediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase)
                    || mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase)
                    || mediaType.Equals("application/vnd.pypi.simple.v1+html", StringComparison.OrdinalIgnoreCase)
                )
            )
                throw new SimpleIndexNotJsonException($"{displayUrl} answered with {mediaType}");

            TimeSpan remaining = IndexDownloadTimeout - elapsed.Elapsed;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException($"Downloading {displayUrl} timed out");

            using CancellationTokenSource readTimeout = new(remaining);
            byte[] json;
            try
            {
                // Parsed straight from the response bytes: as a string plus a JSON document tree the
                // ~38 MB index transiently cost several hundred MB.
                json = response.Content.ReadAsByteArrayAsync(readTimeout.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (readTimeout.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"Downloading {displayUrl} did not finish within {IndexDownloadTimeout.TotalMinutes:0} minutes"
                );
            }
            return ParseSimpleIndexProjectNames(json, allowEmpty: indexUrl != DefaultIndexUrl);
        }

        private sealed class SimpleIndexNotJsonException(string message) : Exception(message);

        /// <summary>
        /// Pip used to keep the index under its own name. Moves a fresh one to the shared name
        /// instead of downloading ~38 MB again, and removes a stale one.
        /// </summary>
        private static void MigrateLegacyCache(string cacheFile, INativeTaskLogger? logger)
        {
            string? directory = Path.GetDirectoryName(cacheFile);
            if (directory is null)
                return;

            string legacyFile = Path.Join(directory, LegacyCacheFileName);
            if (!File.Exists(legacyFile))
                return;

            try
            {
                if (IsIndexFileFresh(legacyFile) && !IsIndexFileFresh(cacheFile))
                {
                    Directory.CreateDirectory(directory);
                    File.Move(legacyFile, cacheFile, overwrite: true);
                    logger?.Log("Moved the PyPI index cache to its shared name");
                }
                else
                {
                    File.Delete(legacyFile);
                }
            }
            catch (Exception e)
            {
                LogError(logger, $"Could not migrate the old PyPI index cache {legacyFile}: {e.Message}");
            }
        }

        /// <summary>
        /// Writes the cache through a temporary file, so a search reading it never sees a
        /// half-written index, and a second process writing at the same time cannot corrupt it.
        /// </summary>
        private static void WriteCacheFile(string cacheFile, string[] names, INativeTaskLogger? logger)
        {
            string directory = Path.GetDirectoryName(cacheFile)!;
            string temporary = Path.Join(
                directory,
                $"{Path.GetFileName(cacheFile)}.{Guid.NewGuid():N}.tmp"
            );
            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllLines(temporary, names);
                File.Move(temporary, cacheFile, overwrite: true);
            }
            catch (Exception e)
            {
                LogError(logger, $"Could not write PyPI index file cache to {cacheFile}: {e.Message}");
                try
                {
                    File.Delete(temporary);
                }
                catch
                {
                    // Nothing else to do: the index is in memory either way.
                }
            }
        }

        /// <summary>
        /// Downloads the index in the background so the first search does not have to wait for
        /// the ~38 MB download inside the search timeout window. Only the file needs to be
        /// ready; a fresh one is not loaded until a search.
        /// </summary>
        internal static Task PreWarmIndexAsync(Func<string?>? resolveIndexUrl = null)
        {
            return Task.Run(() =>
            {
                try
                {
                    string indexUrl = NormalizeIndexUrl(resolveIndexUrl?.Invoke());
                    if (!IsIndexFileFresh(GetCacheFilePath(indexUrl)))
                        _ = GetProjectNames(null, indexUrl);
                    Logger.Info("PyPI: the simple index is cached and ready");
                }
                catch (Exception e)
                {
                    Logger.Warn($"PyPI: background index pre-warm failed: {e.Message}");
                }
            });
        }

        private static void LogError(INativeTaskLogger? logger, string message)
        {
            if (logger is not null)
                logger.Error(message);
            else
                Logger.Error(message);
        }

        /// <summary>
        /// Splits project-name entries out of a PEP 691 simple index JSON document. An index
        /// that parses but yields zero names is malformed, unless <paramref name="allowEmpty"/>
        /// is set and its project list is an empty array.
        /// </summary>
        internal static string[] ParseSimpleIndexProjectNames(string json, bool allowEmpty = false) =>
            ParseSimpleIndexProjectNames(Encoding.UTF8.GetBytes(json), allowEmpty);

        // Reads {"projects": [{"name": "..."}, ...]} token by token, keeping only the names.
        internal static string[] ParseSimpleIndexProjectNames(ReadOnlySpan<byte> utf8Json, bool allowEmpty = false)
        {
            List<string> found = [];
            var reader = new Utf8JsonReader(utf8Json);
            bool inProjects = false;
            bool sawProjects = false;
            int entries = 0;
            while (reader.Read())
            {
                if (!inProjects)
                {
                    if (reader.TokenType is JsonTokenType.PropertyName && reader.CurrentDepth == 1)
                    {
                        bool isProjects = reader.ValueTextEquals("projects");
                        reader.Read();
                        if (isProjects && reader.TokenType is JsonTokenType.StartArray)
                        {
                            inProjects = true;
                            sawProjects = true;
                        }
                        else
                        {
                            reader.Skip();
                        }
                    }
                    continue;
                }

                if (reader.TokenType is JsonTokenType.EndArray && reader.CurrentDepth == 1)
                    break;

                if (reader.CurrentDepth == 2 && reader.TokenType is not JsonTokenType.EndObject and not JsonTokenType.EndArray)
                    entries++;

                if (reader.TokenType is JsonTokenType.PropertyName && reader.CurrentDepth == 3)
                {
                    bool isName = reader.ValueTextEquals("name");
                    reader.Read();
                    if (isName && reader.TokenType is JsonTokenType.String)
                    {
                        string? name = reader.GetString();
                        if (!string.IsNullOrEmpty(name))
                            found.Add(name);
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
            }

            string[] names = found.ToArray();

            if (names.Length == 0 && !(allowEmpty && sawProjects && entries == 0))
                throw new InvalidDataException("PyPI simple index returned 0 packages — response may be malformed");

            return names;
        }

        /// <summary>
        /// Ranks index names against a query: prefix matches first, then by length, capped at
        /// <see cref="MaxSearchResults"/> entries.
        /// </summary>
        internal static string[] SelectSearchMatches(string query, IEnumerable<string> allNames)
        {
            string queryLower = query.ToLowerInvariant();
            return allNames
                .Where(n => n.Contains(queryLower, StringComparison.OrdinalIgnoreCase))
                .OrderBy(n => n.StartsWith(queryLower, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(n => n.Length)
                .Take(MaxSearchResults)
                .ToArray();
        }
    }
}
