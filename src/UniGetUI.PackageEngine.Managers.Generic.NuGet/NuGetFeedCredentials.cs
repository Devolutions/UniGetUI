using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using UniGetUI.Core.Logging;
using UniGetUI.PackageEngine.Managers.Generic.NuGet.Internal;

namespace UniGetUI.PackageEngine.Managers.Generic.NuGet
{
    public static class NuGetFeedCredentials
    {
        private const string ServiceIndexSuffix = "/index.json";

        internal static readonly TimeSpan DefaultPluginCredentialTtl = TimeSpan.FromMinutes(15);
        internal static readonly TimeSpan DefaultFailureCooldown = TimeSpan.FromMinutes(2);

        private sealed record PluginCacheEntry(
            AuthenticationHeaderValue? Header,
            DateTime ExpiresAtUtc,
            string? DiagnosticMessage
        );

        private static IReadOnlyDictionary<string, AuthenticationHeaderValue> _byFeed =
            new Dictionary<string, AuthenticationHeaderValue>();

        private static readonly ConcurrentDictionary<string, PluginCacheEntry> _pluginCache = new();
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _feedLocks = new();

        internal static Func<DateTime> UtcNow { get; set; } = static () => DateTime.UtcNow;
        internal static TimeSpan PluginCredentialTtl { get; set; } = DefaultPluginCredentialTtl;
        internal static TimeSpan FailureCooldown { get; set; } = DefaultFailureCooldown;
        internal static Func<Uri, bool, NuGetPluginAcquisitionResult> PluginCredentialAcquirer
        {
            get;
            set;
        } = DefaultAcquirePluginCredentials;

        public static void Replace(
            IEnumerable<(Uri Source, AuthenticationHeaderValue Header)> credentials
        )
        {
            Dictionary<string, AuthenticationHeaderValue> byFeed = [];
            foreach (var (source, header) in credentials)
                byFeed.TryAdd(FeedKey(source), header);

            IReadOnlyDictionary<string, AuthenticationHeaderValue> previous = Interlocked.Exchange(
                ref _byFeed,
                byFeed
            );

            // Evict cached plugin state only for feeds whose static credentials actually changed,
            // so periodic NuGet.Config reloads don't discard valid tokens while config edits take
            // effect immediately.
            foreach (var (key, previousHeader) in previous)
            {
                if (
                    !byFeed.TryGetValue(key, out AuthenticationHeaderValue? currentHeader)
                    || !HeaderEquals(previousHeader, currentHeader)
                )
                    _pluginCache.TryRemove(key, out _);
            }

            foreach (string key in byFeed.Keys)
            {
                if (!previous.ContainsKey(key))
                    _pluginCache.TryRemove(key, out _);
            }
        }

        public static void ApplyTo(HttpRequestMessage request, Uri? feed)
        {
            if (
                CanAuthenticate(request.RequestUri, feed)
                && TryGetCachedHeader(feed!, out _) is { } header
            )
                request.Headers.Authorization = header;
        }

        public static HttpResponseMessage Send(
            HttpClient client,
            Func<HttpRequestMessage> createRequest,
            Uri? feed
        ) => Send(client, createRequest, feed, out _);

        public static HttpResponseMessage Send(
            HttpClient client,
            Func<HttpRequestMessage> createRequest,
            Uri? feed,
            out bool sentCredentials
        )
        {
            using HttpRequestMessage firstRequest = createRequest();
            bool canAuthenticate = CanAuthenticate(firstRequest.RequestUri, feed);
            AuthenticationHeaderValue? firstHeader = null;
            bool usedPluginCredential = false;

            if (canAuthenticate && firstRequest.Headers.Authorization is null)
            {
                firstHeader = TryGetCachedHeader(feed!, out usedPluginCredential);
                if (firstHeader is not null)
                    firstRequest.Headers.Authorization = firstHeader;
            }
            else if (firstRequest.Headers.Authorization is not null)
            {
                firstHeader = firstRequest.Headers.Authorization;
            }

            sentCredentials = firstRequest.Headers.Authorization is not null;
            HttpResponseMessage firstResponse = client.Send(firstRequest);

            if (
                firstResponse.StatusCode != HttpStatusCode.Unauthorized
                || !canAuthenticate
                || feed is null
            )
                return firstResponse;

            HttpResponseMessage currentResponse = firstResponse;
            AuthenticationHeaderValue? failedHeader = firstHeader;

            if (!usedPluginCredential)
            {
                AuthenticationHeaderValue? acquiredHeader = AcquirePluginCredential(
                    feed,
                    failedHeader,
                    isRetry: false
                );
                if (acquiredHeader is null)
                    return currentResponse;

                if (!HeaderEquals(acquiredHeader, failedHeader))
                {
                    currentResponse.Dispose();

                    using HttpRequestMessage retryRequest = createRequest();
                    if (CanAuthenticate(retryRequest.RequestUri, feed))
                        retryRequest.Headers.Authorization = acquiredHeader;

                    sentCredentials = retryRequest.Headers.Authorization is not null;
                    currentResponse = client.Send(retryRequest);

                    if (currentResponse.StatusCode != HttpStatusCode.Unauthorized)
                        return currentResponse;

                    // The plugin may have returned an expired token from its own disk cache (such
                    // as CredentialProvider.Microsoft's SessionTokenCache); perform one isRetry
                    // refresh so the plugin can invalidate its cache and acquire a fresh token.
                    failedHeader = acquiredHeader;
                }
            }

            AuthenticationHeaderValue? refreshedHeader = AcquirePluginCredential(
                feed,
                failedHeader,
                isRetry: true
            );
            if (refreshedHeader is null)
                return currentResponse;

            if (HeaderEquals(refreshedHeader, failedHeader))
            {
                RecordRejectedPluginCredential(feed, refreshedHeader);
                return currentResponse;
            }

            currentResponse.Dispose();

            using HttpRequestMessage finalRequest = createRequest();
            if (CanAuthenticate(finalRequest.RequestUri, feed))
                finalRequest.Headers.Authorization = refreshedHeader;

            sentCredentials = finalRequest.Headers.Authorization is not null;
            HttpResponseMessage finalResponse = client.Send(finalRequest);

            if (finalResponse.StatusCode == HttpStatusCode.Unauthorized)
                RecordRejectedPluginCredential(feed, refreshedHeader);

            return finalResponse;
        }

        internal static void ClearPluginCache() => _pluginCache.Clear();

        internal static void ResetPluginStateForTests()
        {
            _pluginCache.Clear();
            NuGetCredentialPluginClient.ClearClaimCache();
            UtcNow = static () => DateTime.UtcNow;
            PluginCredentialTtl = DefaultPluginCredentialTtl;
            FailureCooldown = DefaultFailureCooldown;
            PluginCredentialAcquirer = DefaultAcquirePluginCredentials;
        }

        private static AuthenticationHeaderValue? TryGetCachedHeader(
            Uri feed,
            out bool isPluginCredential
        )
        {
            string key = FeedKey(feed);
            if (
                _pluginCache.TryGetValue(key, out PluginCacheEntry? entry)
                && entry.Header is not null
                && UtcNow() < entry.ExpiresAtUtc
            )
            {
                isPluginCredential = true;
                return entry.Header;
            }

            if (Volatile.Read(ref _byFeed).TryGetValue(key, out AuthenticationHeaderValue? header))
            {
                isPluginCredential = false;
                return header;
            }

            isPluginCredential = false;
            return null;
        }

        private static AuthenticationHeaderValue? AcquirePluginCredential(
            Uri feed,
            AuthenticationHeaderValue? failedHeader,
            bool isRetry
        )
        {
            string key = FeedKey(feed);
            DateTime now = UtcNow();

            if (
                _pluginCache.TryGetValue(key, out PluginCacheEntry? existing)
                && existing.Header is null
                && now < existing.ExpiresAtUtc
            )
                return null;

            SemaphoreSlim gate = _feedLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
            gate.Wait();
            try
            {
                now = UtcNow();
                if (_pluginCache.TryGetValue(key, out PluginCacheEntry? current) && now < current.ExpiresAtUtc)
                {
                    if (current.Header is null)
                        return null;

                    // Another concurrent request already refreshed the credential while we waited.
                    if (!HeaderEquals(current.Header, failedHeader))
                        return current.Header;
                }

                NuGetPluginAcquisitionResult result;
                try
                {
                    result = PluginCredentialAcquirer(feed, isRetry);
                }
                catch (Exception ex)
                {
                    Logger.Warn(
                        $"NuGet credential provider lookup for feed {feed} threw an exception: {ex.Message}"
                    );
                    result = new NuGetPluginAcquisitionResult(
                        Header: null,
                        DiagnosticMessage: ex.Message,
                        AnyPluginTried: true
                    );
                }

                DateTime completedAt = UtcNow();
                if (result.Header is not null)
                {
                    if (isRetry && HeaderEquals(result.Header, failedHeader))
                    {
                        RecordRejectedPluginCredentialLocked(feed, key, result.Header, completedAt);
                        return null;
                    }

                    _pluginCache[key] = new PluginCacheEntry(
                        result.Header,
                        completedAt + PluginCredentialTtl,
                        result.DiagnosticMessage
                    );
                    return result.Header;
                }

                _pluginCache[key] = new PluginCacheEntry(
                    Header: null,
                    ExpiresAtUtc: completedAt + FailureCooldown,
                    DiagnosticMessage: result.DiagnosticMessage
                );
                LogAcquisitionFailure(feed, result);
                return null;
            }
            finally
            {
                gate.Release();
            }
        }

        private static void RecordRejectedPluginCredential(
            Uri feed,
            AuthenticationHeaderValue rejectedHeader
        )
        {
            string key = FeedKey(feed);
            SemaphoreSlim gate = _feedLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
            gate.Wait();
            try
            {
                RecordRejectedPluginCredentialLocked(feed, key, rejectedHeader, UtcNow());
            }
            finally
            {
                gate.Release();
            }
        }

        private static void RecordRejectedPluginCredentialLocked(
            Uri feed,
            string key,
            AuthenticationHeaderValue rejectedHeader,
            DateTime now
        )
        {
            if (
                _pluginCache.TryGetValue(key, out PluginCacheEntry? current)
                && current.Header is not null
                && !HeaderEquals(current.Header, rejectedHeader)
            )
                return;

            bool alreadyInCooldown =
                _pluginCache.TryGetValue(key, out PluginCacheEntry? existing)
                && existing.Header is null
                && now < existing.ExpiresAtUtc;

            _pluginCache[key] = new PluginCacheEntry(
                Header: null,
                ExpiresAtUtc: now + FailureCooldown,
                DiagnosticMessage: "Credentials returned by the NuGet credential provider were rejected with HTTP 401."
            );

            if (!alreadyInCooldown)
            {
                Logger.Warn(
                    $"Authentication failed (401 Unauthorized) for NuGet feed {feed} even with credentials from a NuGet credential provider. "
                        + "Refresh your sign-in interactively (for example via 'dotnet restore --interactive') or check feed permissions."
                );
            }
        }

        private static void LogAcquisitionFailure(Uri feed, NuGetPluginAcquisitionResult result)
        {
            if (!result.AnyPluginTried)
            {
                Logger.Warn(
                    $"Authentication required (401 Unauthorized) for NuGet feed {feed}; no NuGet credential provider plugins were discovered. "
                        + "Install a credential provider (such as CredentialProvider.Microsoft) or configure credentials in NuGet.Config."
                );
                return;
            }

            if (!string.IsNullOrWhiteSpace(result.DiagnosticMessage))
            {
                Logger.Warn(
                    $"Authentication required (401 Unauthorized) for NuGet feed {feed}; non-interactive credential provider lookup failed: {result.DiagnosticMessage} "
                        + "Sign in interactively (for example via 'dotnet restore --interactive') or configure credentials in NuGet.Config."
                );
                return;
            }

            Logger.Warn(
                $"Authentication required (401 Unauthorized) for NuGet feed {feed}; no discovered NuGet credential provider supplied non-interactive credentials. "
                    + "Sign in interactively (for example via 'dotnet restore --interactive') or configure credentials in NuGet.Config."
            );
        }

        private static NuGetPluginAcquisitionResult DefaultAcquirePluginCredentials(
            Uri feed,
            bool isRetry
        ) => NuGetCredentialPluginClient.AcquireCredentials(feed, isRetry);

        private static bool CanAuthenticate(Uri? requestUri, Uri? feed) =>
            feed is { IsAbsoluteUri: true }
            && requestUri is { IsAbsoluteUri: true }
            && feed.Scheme is "http" or "https"
            && requestUri.Scheme is "http" or "https"
            && Origin(requestUri) == Origin(feed);

        private static bool HeaderEquals(
            AuthenticationHeaderValue? left,
            AuthenticationHeaderValue? right
        ) =>
            ReferenceEquals(left, right)
            || (
                left is not null
                && right is not null
                && string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase)
                && string.Equals(left.Parameter, right.Parameter, StringComparison.Ordinal)
            );

        private static string FeedKey(Uri feed)
        {
            string path = feed.AbsolutePath.TrimEnd('/');
            if (path.EndsWith(ServiceIndexSuffix, StringComparison.OrdinalIgnoreCase))
                path = path[..^ServiceIndexSuffix.Length];

            return Origin(feed) + path;
        }

        private static string Origin(Uri uri) =>
            uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
    }
}
