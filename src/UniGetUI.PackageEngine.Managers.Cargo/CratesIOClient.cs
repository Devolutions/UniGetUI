using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;

namespace UniGetUI.PackageEngine.Managers.CargoManager;

internal sealed record CargoManifest
{
    public CargoManifestCategory[]? categories { get; init; }
    public required CargoManifestCrate crate { get; init; }
}

internal sealed record CargoManifestCategory
{
    public required string category { get; init; }
    public required string description { get; init; }
    public required string id { get; init; }
}

internal sealed record CargoManifestCrate
{
    public string[]? categories { get; init; }
    public string? description { get; init; }
    public string? documentation { get; init; }
    public double? downloads { get; init; }
    public string? homepage { get; init; }
    public string[]? keywords { get; init; }
    public required string max_stable_version { get; init; }
    public required string max_version { get; init; }
    public required string name { get; init; }
    public required string newest_version { get; init; }
    public string? repository { get; init; }
    public string? updated_at { get; init; }
}

internal sealed record CargoManifestVersion
{
    public string[]? bin_names { get; init; }
    public required string checksum { get; init; }
    public long? crate_size { get; init; }
    public string? created_at { get; init; }
    public required string dl_path { get; init; }
    public string? license { get; init; }
    public required string num { get; init; }
    public CargoManifestPublisher? published_by { get; init; }
    public string? updated_at { get; init; }
    public bool yanked { get; init; }
}

/// <summary>One release as the sparse index lists it.</summary>
internal sealed record CargoIndexVersion
{
    public required string vers { get; init; }
    public bool yanked { get; init; }
    public string? pubtime { get; init; }
}

internal sealed record CargoManifestVersionWrapper
{
    public required CargoManifestVersion version { get; init; }
}

internal sealed class CargoManifestPublisher
{
    public string? avatar { get; init; }
    public required string name { get; init; }
    public string? url { get; init; }
}

internal sealed class CratesIOClient
{
    public const string ApiUrl = "https://crates.io/api/v1";
    public const string IndexUrl = "https://index.crates.io";
    internal static string? TEST_ApiUrlOverride { private get; set; }
    internal static string? TEST_IndexUrlOverride { private get; set; }
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<string, (DateTime Time, string Json)> Cache = new();
    private static readonly ConcurrentDictionary<string, CachedIndex> IndexCache = new();

    private sealed record CachedIndex(DateTime Time, string? ETag, IReadOnlyList<CargoIndexVersion> Versions);

    internal static void InvalidateCache()
    {
        Cache.Clear();
        // Index entries only become stale: their ETag still saves downloading an unchanged file again.
        foreach (var (key, entry) in IndexCache)
            IndexCache.TryUpdate(key, entry with { Time = DateTime.MinValue }, entry);
    }

    internal static string GetIndexPath(string packageId)
    {
        ArgumentException.ThrowIfNullOrEmpty(packageId);
        string name = packageId.ToLowerInvariant();
        string path = name.Length switch
        {
            1 => $"1/{name}",
            2 => $"2/{name}",
            3 => $"3/{name[..1]}/{name}",
            _ => $"{name[..2]}/{name[2..4]}/{name}",
        };
        return string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
    }

    internal static IReadOnlyList<CargoIndexVersion> GetIndexVersions(string packageId)
        => GetIndexVersionsAsync(packageId, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>
    /// Every published version, yanked ones included, in the order of the sparse index that Cargo
    /// itself reads. Unlike the web API, the index has no request rate limit.
    /// </summary>
    internal static async Task<IReadOnlyList<CargoIndexVersion>> GetIndexVersionsAsync(string packageId,
        CancellationToken cancellationToken)
    {
        Uri url = new($"{TEST_IndexUrlOverride ?? IndexUrl}/{GetIndexPath(packageId)}");
        string key = url.AbsoluteUri;
        if (IndexCache.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.Time < CacheLifetime)
            return cached.Versions;
        using HttpClient client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (cached?.ETag is { } etag)
            request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        using HttpResponseMessage response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (cached is not null && response.StatusCode is HttpStatusCode.NotModified)
        {
            IndexCache[key] = cached with { Time = DateTime.UtcNow };
            return cached.Versions;
        }
        response.EnsureSuccessStatusCode();
        using MemoryStream body = await ReadBodyAsync(response, CargoHttp.IndexLimit, cancellationToken);
        var versions = ParseIndex(body.GetBuffer().AsSpan(0, (int)body.Length));
        if (versions.Count == 0)
            throw new NullResponseException($"The crates.io index lists no versions for Cargo package {packageId}");
        if (IndexCache.Count >= 512)
            IndexCache.Clear();
        IndexCache[key] = new(DateTime.UtcNow, response.Headers.ETag?.ToString(), versions);
        return versions;
    }

    private static List<CargoIndexVersion> ParseIndex(ReadOnlySpan<byte> index)
    {
        List<CargoIndexVersion> versions = [];
        int unreadable = 0;
        foreach (Range range in index.Split((byte)'\n'))
        {
            ReadOnlySpan<byte> line = index[range].Trim(" \t\r"u8);
            if (line.IsEmpty)
                continue;
            try
            {
                if (CargoJson.Deserialize<CargoIndexVersion>(line) is { vers: not null } version)
                    versions.Add(version);
            }
            catch (JsonException)
            {
                // Like Cargo, skip an entry this version cannot read and keep the others.
                unreadable++;
            }
        }
        if (unreadable > 0)
            Logger.Warn($"Skipped {unreadable} unreadable crates.io index entries.");
        return versions;
    }

    internal static CargoIndexVersion? SelectUpdate(IEnumerable<CargoIndexVersion> versions, string installed)
    {
        if (!SemanticVersion.TryParse(installed, out var current))
            throw new InvalidDataException($"Invalid installed Cargo version: {installed}");
        return versions
            .Where(version => !version.yanked
                && SemanticVersion.TryParse(version.vers, out var parsed)
                && !parsed.IsPreRelease && parsed.CompareTo(current) > 0)
            .OrderByDescending(version =>
            {
                SemanticVersion.TryParse(version.vers, out var parsed);
                return parsed;
            })
            .FirstOrDefault();
    }

    public static Tuple<Uri, CargoManifest> GetManifest(string packageId)
    {
        var manifestUrl = new Uri($"{GetApiUrl()}/crates/{packageId}");
        // Without 'include' the API stops returning keywords and categories on 2027-02-01.
        var manifest = Fetch<CargoManifest>(new Uri($"{manifestUrl}?include=keywords,categories"));
        if (manifest.crate is null)
        {
            throw new NullResponseException($"Null response for package {packageId}");
        }
        return Tuple.Create(manifestUrl, manifest);
    }

    public static CargoManifestVersion GetManifestVersion(string packageId, string version)
        => GetManifestVersionAsync(packageId, version, CancellationToken.None).GetAwaiter().GetResult();

    internal static async Task<CargoManifestVersion> GetManifestVersionAsync(string packageId, string version,
        CancellationToken cancellationToken)
    {
        var manifestUrl = new Uri(
            $"{GetApiUrl()}/crates/{Uri.EscapeDataString(packageId)}/{Uri.EscapeDataString(version)}");
        var manifest = await FetchAsync<CargoManifestVersionWrapper>(manifestUrl, cancellationToken);
        if (manifest.version is null)
        {
            throw new NullResponseException($"Null response for package {packageId}");
        }
        return manifest.version;
    }

    private static string GetApiUrl() => TEST_ApiUrlOverride ?? ApiUrl;

    internal static T Fetch<T>(Uri url)
        => FetchAsync<T>(url, CancellationToken.None).GetAwaiter().GetResult();

    private static async Task<T> FetchAsync<T>(Uri url, CancellationToken cancellationToken)
    {
        string key = url.AbsoluteUri;
        if (Cache.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.Time < CacheLifetime)
            return CargoJson.Deserialize<T>(cached.Json)
                ?? throw new NullResponseException($"Null cached response for {url}");
        await CargoHttp.PaceApiAsync(cancellationToken);
        using HttpClient client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using HttpResponseMessage response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        using MemoryStream body = await ReadBodyAsync(response, CargoHttp.ManifestLimit, cancellationToken);
        string manifestStr = Encoding.UTF8.GetString(body.ToArray());

        var manifest =
            CargoJson.Deserialize<T>(manifestStr)
            ?? throw new NullResponseException($"Null response for request to {url}");
        if (Cache.Count >= 512)
            Cache.Clear();
        Cache[key] = (DateTime.UtcNow, manifestStr);
        return manifest;
    }

    private static HttpClient CreateClient()
    {
        HttpClient client = new(CoreTools.GenericHttpClientParameters);
        client.DefaultRequestHeaders.UserAgent.ParseAdd(CoreData.UserAgentString);
        return client;
    }

    private static async Task<MemoryStream> ReadBodyAsync(HttpResponseMessage response, int limit,
        CancellationToken cancellationToken)
    {
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        MemoryStream output = new();
        byte[] buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) != 0)
        {
            if (output.Length + read > limit)
                throw new InvalidDataException(
                    $"Cargo response exceeds the allowed size: {response.RequestMessage?.RequestUri}");
            output.Write(buffer, 0, read);
        }
        return output;
    }
}

public class NullResponseException(string message) : Exception(message);
