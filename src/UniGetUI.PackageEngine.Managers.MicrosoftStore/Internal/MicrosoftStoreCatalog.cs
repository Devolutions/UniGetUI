using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;

namespace UniGetUI.PackageEngine.Managers.MicrosoftStoreManager.Internal;

internal sealed record StoreCatalogRecord(
    string ProductId,
    string? Title,
    string? Publisher,
    string? Developer,
    string? Description,
    string? ReleaseNotes,
    Uri? HomepageUrl,
    string? UpdateDate,
    long InstallerSize,
    Uri? IconUri,
    IReadOnlyList<Uri> Screenshots,
    string? Pfn
);

/// <summary>
/// Fetches icons, screenshots, and supplemental metadata from Microsoft's public Store catalog
/// endpoint (<c>storeedgefd.dsx.mp.microsoft.com/v9.0/products/{id}</c>), which serves both
/// MSIX (<c>9...</c>) and Win32 (<c>XP...</c>) Store products, and maps package family names to
/// Product IDs through <c>displaycatalog.mp.microsoft.com/v7.0/products/lookup</c>. Uses
/// <see cref="JsonNode"/> with no reflection so it stays NativeAOT and full-trim safe.
/// </summary>
/// <remarks>
/// A product the catalog does not know (HTTP 404, or a lookup with no products) is remembered for
/// <see cref="NotFoundLifetime"/>; a timeout, a connection error, a 5xx answer or an unreadable
/// body is remembered only for <see cref="TransientFailureLifetime"/>, keeping any record already
/// fetched; for a family lookup, which every installed-apps listing makes for each MSIX app it has
/// no Product ID for, such a failure is remembered for <see cref="FamilyLookupFailureLifetime"/>.
/// A lookup canceled by its caller is not remembered. Downloads are limited to
/// <see cref="MaxConcurrentDownloads"/> at a time, because Discover asks for one product per row,
/// and each cache keeps at most <see cref="MaxEntries"/>.
/// </remarks>
internal sealed partial class MicrosoftStoreCatalog
{
    private const int MaxScreenshots = 10;
    internal const int MaxEntries = 512;
    internal const int MaxConcurrentDownloads = 4;
    internal static readonly TimeSpan RecordLifetime = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan NotFoundLifetime = TimeSpan.FromHours(6);
    internal static readonly TimeSpan TransientFailureLifetime = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan FamilyLookupFailureLifetime = TimeSpan.FromMinutes(30);

    // A package family name a Store app can have: Name_PublisherId, where the publisher id is a
    // 13-character base32 hash. Win32 products report other values here (Discord reports
    // "com.squirrel.Discord.Discord"), which must not be mistaken for an MSIX identity.
    [GeneratedRegex(@"^[A-Za-z0-9.\-]{3,50}_[a-z0-9]{13}$")]
    private static partial Regex PackageFamilyNameRegex();

    private static readonly Lazy<HttpClient> SharedHttpClient = new(() =>
        new HttpClient(CoreTools.GenericHttpClientParameters)
        {
            Timeout = TimeSpan.FromSeconds(12),
        }
    );

    private readonly ExpiringCache<StoreCatalogRecord> _products;
    private readonly ExpiringCache<string> _productIdsByFamilyName;
    private readonly SemaphoreSlim _downloadGate = new(MaxConcurrentDownloads, MaxConcurrentDownloads);

    public MicrosoftStoreCatalog()
    {
        _products = new ExpiringCache<StoreCatalogRecord>(() => UtcNow());
        _productIdsByFamilyName = new ExpiringCache<string>(() => UtcNow());
    }

    /// <summary>
    /// Downloads a catalog URL. Returns null when the server says the product does not exist (404);
    /// throws on any other failure, and <see cref="OperationCanceledException"/> when the token
    /// fires. Replaceable for tests.
    /// </summary>
    internal Func<Uri, CancellationToken, string?> Download { get; set; } = DownloadString;

    /// <summary>Clock for cache expiration. Replaceable for tests.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    internal int CachedProductCount => _products.Count;

    internal static bool IsPackageFamilyName(string? value) =>
        value is { Length: > 0 } && PackageFamilyNameRegex().IsMatch(value.Trim());

    internal StoreCatalogRecord? Peek(string productId) =>
        string.IsNullOrWhiteSpace(productId) ? null : _products.Peek(productId.Trim());

    internal void ClearCache()
    {
        _products.Clear();
        _productIdsByFamilyName.Clear();
    }

    internal StoreCatalogRecord? Get(string productId)
    {
        if (string.IsNullOrWhiteSpace(productId))
            return null;

        string id = productId.Trim();
        return _products.GetOrFetch(id, () => FetchProduct(id));
    }

    /// <summary>
    /// Returns the Store Product ID that serves an MSIX package family, or null when the catalog
    /// has none, cannot be reached, or <paramref name="cancellationToken"/> fires first.
    /// </summary>
    internal string? LookupProductId(string packageFamilyName, CancellationToken cancellationToken = default)
    {
        if (!IsPackageFamilyName(packageFamilyName))
            return null;

        string pfn = packageFamilyName.Trim();
        return _productIdsByFamilyName.GetOrFetch(pfn, () => FetchProductIdForFamily(pfn, cancellationToken));
    }

    private FetchResult<StoreCatalogRecord> FetchProduct(string productId)
    {
        string? json;
        try
        {
            json = DownloadGated(BuildProductUrl(productId), CancellationToken.None);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Microsoft Store catalog lookup failed for {productId}: {ex.Message}");
            return FetchResult<StoreCatalogRecord>.Transient();
        }

        if (json is null)
            return FetchResult<StoreCatalogRecord>.NotFound();

        JsonNode? root = TryParse(json, productId);
        if (root is null)
            return FetchResult<StoreCatalogRecord>.Transient();

        StoreCatalogRecord? parsed = ParseProductResponse(root, productId);
        return parsed is null
            ? FetchResult<StoreCatalogRecord>.NotFound()
            : FetchResult<StoreCatalogRecord>.Found(parsed);
    }

    private FetchResult<string> FetchProductIdForFamily(string pfn, CancellationToken cancellationToken)
    {
        string? json;
        try
        {
            json = DownloadGated(BuildFamilyLookupUrl(pfn), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return FetchResult<string>.Canceled();
        }
        catch (Exception ex)
        {
            Logger.Warn($"Microsoft Store catalog lookup failed for {pfn}: {ex.Message}");
            return FetchResult<string>.Transient(FamilyLookupFailureLifetime);
        }

        if (json is null)
            return FetchResult<string>.NotFound();

        JsonNode? root = TryParse(json, pfn);
        if (root is null)
            return FetchResult<string>.Transient(FamilyLookupFailureLifetime);

        string? productId = ParseFamilyLookupResponse(root);
        return productId is null ? FetchResult<string>.NotFound() : FetchResult<string>.Found(productId);
    }

    private string? DownloadGated(Uri url, CancellationToken cancellationToken)
    {
        _downloadGate.Wait(cancellationToken);
        try
        {
            return Download(url, cancellationToken);
        }
        finally
        {
            _downloadGate.Release();
        }
    }

    internal static Uri BuildProductUrl(string productId)
    {
        (string market, string locale) = CurrentMarketAndLocale();
        return new Uri(
            $"https://storeedgefd.dsx.mp.microsoft.com/v9.0/products/{Uri.EscapeDataString(productId)}?market={Uri.EscapeDataString(market)}&locale={Uri.EscapeDataString(locale)}&deviceFamily=Windows.Desktop"
        );
    }

    internal static Uri BuildFamilyLookupUrl(string packageFamilyName)
    {
        (string market, string locale) = CurrentMarketAndLocale();
        return new Uri(
            $"https://displaycatalog.mp.microsoft.com/v7.0/products/lookup?alternateId=PackageFamilyName&value={Uri.EscapeDataString(packageFamilyName)}&market={Uri.EscapeDataString(market)}&languages={Uri.EscapeDataString(locale)}&fieldsTemplate=browse"
        );
    }

    internal static (string Market, string Locale) CurrentMarketAndLocale()
    {
        string locale = CultureInfo.CurrentUICulture.Name;
        if (string.IsNullOrWhiteSpace(locale))
            locale = CultureInfo.CurrentCulture.Name;

        string market = "US";
        try
        {
            string region = RegionInfo.CurrentRegion.TwoLetterISORegionName;
            if (region.Length == 2 && region.All(char.IsAsciiLetter))
                market = region.ToUpperInvariant();
        }
        catch
        {
            int dash = locale.LastIndexOf('-');
            if (
                dash >= 0
                && locale.Length - dash - 1 == 2
                && locale[(dash + 1)..].All(char.IsAsciiLetter)
            )
            {
                market = locale[(dash + 1)..].ToUpperInvariant();
            }
        }

        if (string.IsNullOrWhiteSpace(locale))
            locale = "en-US";

        return (market, locale);
    }

    private static JsonNode? TryParse(string json, string subject)
    {
        try
        {
            return JsonNode.Parse(json);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Microsoft Store catalog returned invalid JSON for {subject}: {ex.Message}");
            return null;
        }
    }

    internal static StoreCatalogRecord? ParseProductResponse(string json, string fallbackProductId) =>
        TryParse(json, fallbackProductId) is { } root ? ParseProductResponse(root, fallbackProductId) : null;

    private static StoreCatalogRecord? ParseProductResponse(JsonNode root, string fallbackProductId)
    {
        if (root["Payload"] is not JsonObject payload)
            return null;

        string productId = ReadString(payload, "ProductId") ?? fallbackProductId;
        string? title = ReadString(payload, "Title");
        string? publisher = ReadString(payload, "PublisherName");
        string? developer = ReadString(payload, "DeveloperName");
        string? description = ReadString(payload, "Description") ?? ReadString(payload, "ShortDescription");
        string? releaseNotes = ReadNotes(payload);

        Uri? homepageUrl = null;
        if (ReadString(payload, "AppWebsiteUrl") is { } rawHomepage && TryParseHttpUri(rawHomepage, out Uri? parsedHomepage))
            homepageUrl = parsedHomepage;

        string? updateDate = null;
        if (
            ReadString(payload, "LastUpdateDateUtc") is { } rawDate
            && DateTimeOffset.TryParse(
                rawDate,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset updated
            )
        )
        {
            updateDate = updated.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        long size = ReadLong(payload, "ApproximateSizeInBytes");
        if (size <= 0)
            size = ReadLong(payload, "MaxInstallSizeInBytes");
        if (size < 0)
            size = 0;

        string? pfn = null;
        if (payload["PackageFamilyNames"] is JsonArray pfns)
        {
            foreach (JsonNode? node in pfns)
            {
                if (
                    node is JsonValue pfnVal
                    && pfnVal.TryGetValue<string>(out string? candidate)
                    && IsPackageFamilyName(candidate)
                )
                {
                    pfn = candidate.Trim();
                    break;
                }
            }
        }

        (Uri? iconUri, List<Uri> screenshots) = ParseImages(payload);

        if (
            title is null
            && publisher is null
            && developer is null
            && description is null
            && releaseNotes is null
            && homepageUrl is null
            && updateDate is null
            && size <= 0
            && iconUri is null
            && screenshots.Count == 0
            && pfn is null
        )
        {
            return null;
        }

        return new StoreCatalogRecord(
            ProductId: productId,
            Title: title,
            Publisher: publisher,
            Developer: developer,
            Description: description,
            ReleaseNotes: releaseNotes,
            HomepageUrl: homepageUrl,
            UpdateDate: updateDate,
            InstallerSize: size,
            IconUri: iconUri,
            Screenshots: screenshots,
            Pfn: pfn
        );
    }

    internal static string? ParseFamilyLookupResponse(string json) =>
        TryParse(json, "package family lookup") is { } root ? ParseFamilyLookupResponse(root) : null;

    private static string? ParseFamilyLookupResponse(JsonNode root)
    {
        if (root["Products"] is not JsonArray products)
            return null;

        foreach (JsonNode? product in products)
        {
            if (
                product is JsonObject obj
                && ReadString(obj, "ProductId") is { } productId
                && StoreProductIds.IsProductId(productId)
            )
            {
                return productId.ToUpperInvariant();
            }
        }

        return null;
    }

    /// <summary>
    /// Release notes are in <c>Notes</c>, an array of strings (entries may be null); older payloads
    /// may carry a single string.
    /// </summary>
    private static string? ReadNotes(JsonObject payload)
    {
        switch (payload["Notes"])
        {
            case JsonValue single when single.TryGetValue<string>(out string? text):
                return string.IsNullOrWhiteSpace(text) ? null : NormalizeNewLines(text.Trim());
            case JsonArray array:
                var builder = new StringBuilder();
                foreach (JsonNode? node in array)
                {
                    if (node is JsonValue value && value.TryGetValue<string>(out string? entry) && !string.IsNullOrWhiteSpace(entry))
                    {
                        if (builder.Length > 0)
                            builder.Append("\n\n");
                        builder.Append(NormalizeNewLines(entry.Trim()));
                    }
                }

                return builder.Length > 0 ? builder.ToString() : null;
            default:
                return null;
        }
    }

    private static string NormalizeNewLines(string text) => text.Replace("\r\n", "\n");

    private static (Uri? IconUri, List<Uri> Screenshots) ParseImages(JsonObject payload)
    {
        List<(string Type, int Width, int Height, Uri Uri)> iconCandidates = [];
        List<Uri> screenshots = [];
        HashSet<string> seenScreenshots = new(StringComparer.OrdinalIgnoreCase);

        if (payload["Images"] is JsonArray images)
        {
            foreach (JsonNode? item in images)
            {
                if (item is not JsonObject img)
                    continue;

                string? type = ReadString(img, "ImageType") ?? ReadString(img, "ImagePurpose");
                string? rawUrl = ReadString(img, "Url") ?? ReadString(img, "Uri");
                if (type is null || rawUrl is null || !TryParseHttpUri(rawUrl, out Uri? uri))
                    continue;

                long rawWidth = ReadLong(img, "Width");
                long rawHeight = ReadLong(img, "Height");
                int width = rawWidth is > 0 and <= int.MaxValue ? (int)rawWidth : 0;
                int height = rawHeight is > 0 and <= int.MaxValue ? (int)rawHeight : 0;

                if (type.Equals("screenshot", StringComparison.OrdinalIgnoreCase))
                {
                    if (screenshots.Count < MaxScreenshots && seenScreenshots.Add(uri.AbsoluteUri))
                        screenshots.Add(uri);
                }
                else if (
                    type.Equals("logo", StringComparison.OrdinalIgnoreCase)
                    || type.Equals("tile", StringComparison.OrdinalIgnoreCase)
                    || type.Equals("icon", StringComparison.OrdinalIgnoreCase)
                    || type.Equals("BoxArt", StringComparison.OrdinalIgnoreCase)
                    || type.Equals("Poster", StringComparison.OrdinalIgnoreCase)
                )
                {
                    iconCandidates.Add((type, width, height, uri));
                }
            }
        }

        return (SelectBestIcon(iconCandidates), screenshots);
    }

    private static Uri? SelectBestIcon(List<(string Type, int Width, int Height, Uri Uri)> candidates)
    {
        if (candidates.Count == 0)
            return null;

        // Prefer a square logo of 100px or more over app-package tiles, even a much larger tile:
        // tiles keep the glyph at about a third of the canvas (Windows Calculator's 300px tile) or
        // are transparent white glyphs meant to sit on a tile background, while a logo fills its
        // canvas. The largest such logo wins. Smaller logos are too blurry once scaled up.
        return candidates
            .OrderByDescending(c =>
                c.Type.Equals("logo", StringComparison.OrdinalIgnoreCase)
                && c.Width >= 100
                && c.Width == c.Height
                    ? c.Width
                    : 0
            )
            .ThenByDescending(c => c.Width > 0 && c.Width == c.Height)
            .ThenByDescending(c =>
                c.Type.Equals("logo", StringComparison.OrdinalIgnoreCase)
                || c.Type.Equals("tile", StringComparison.OrdinalIgnoreCase)
                || c.Type.Equals("icon", StringComparison.OrdinalIgnoreCase)
            )
            .ThenByDescending(c => c.Width is >= 100 and <= 512)
            .ThenBy(c => c.Width > 0 ? Math.Abs(c.Width - 300) : int.MaxValue)
            .First()
            .Uri;
    }

    private static string? DownloadString(Uri url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/json");
        using HttpResponseMessage response = SharedHttpClient.Value.Send(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            return null;

        // Anything else that is not a success (429, 5xx, a proxy error page) is a transient failure.
        response.EnsureSuccessStatusCode();

        using Stream stream = response.Content.ReadAsStream(cancellationToken);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string? ReadString(JsonObject obj, string property)
    {
        if (obj[property] is JsonValue val && val.TryGetValue<string>(out string? str))
        {
            string trimmed = str.Trim();
            return trimmed.Length > 0 ? trimmed : null;
        }
        return null;
    }

    private static long ReadLong(JsonObject obj, string property)
    {
        if (obj[property] is JsonValue val)
        {
            if (val.TryGetValue<long>(out long l))
                return l;
            if (val.TryGetValue<int>(out int i))
                return i;
            if (val.TryGetValue<double>(out double d))
                return (long)d;
        }
        return 0;
    }

    private static bool TryParseHttpUri(string raw, out Uri uri)
    {
        string normalized = raw.StartsWith("//", StringComparison.Ordinal) ? "https:" + raw : raw;
        if (
            Uri.TryCreate(normalized, UriKind.Absolute, out Uri? parsed)
            && (parsed.Scheme == Uri.UriSchemeHttps || parsed.Scheme == Uri.UriSchemeHttp)
        )
        {
            uri = parsed;
            return true;
        }

        uri = null!;
        return false;
    }

    private readonly record struct FetchResult<T>(T? Value, TimeSpan Lifetime, bool KeepPrevious)
        where T : class
    {
        public static FetchResult<T> Found(T value) => new(value, RecordLifetime, false);

        public static FetchResult<T> NotFound() => new(null, NotFoundLifetime, false);

        public static FetchResult<T> Transient(TimeSpan? lifetime = null) =>
            new(null, lifetime ?? TransientFailureLifetime, true);

        /// <summary>Not remembered: the next request asks again.</summary>
        public static FetchResult<T> Canceled() => new(null, TimeSpan.Zero, true);
    }

    /// <summary>
    /// A bounded, thread-safe cache whose entries expire, with concurrent requests for one key
    /// sharing a single fetch.
    /// </summary>
    private sealed class ExpiringCache<T>(Func<DateTime> utcNow)
        where T : class
    {
        private readonly ConcurrentDictionary<string, (T? Value, DateTime ExpiresAt)> _entries =
            new(StringComparer.OrdinalIgnoreCase);

        // Lazy<object?> rather than Lazy<T?>: Lazy<T> asks the trimmer to keep T's parameterless
        // constructor, which a generic T cannot promise (IL2091 under NativeAOT).
        private readonly ConcurrentDictionary<string, Lazy<object?>> _inflight = new(StringComparer.OrdinalIgnoreCase);

        private readonly Lock _evictionLock = new();

        public int Count => _entries.Count;

        public T? Peek(string key) => _entries.TryGetValue(key, out var entry) ? entry.Value : null;

        public void Clear()
        {
            _entries.Clear();
            _inflight.Clear();
        }

        public T? GetOrFetch(string key, Func<FetchResult<T>> fetch)
        {
            if (_entries.TryGetValue(key, out var cached) && utcNow() < cached.ExpiresAt)
                return cached.Value;

            Lazy<object?> request = _inflight.GetOrAdd(
                key,
                k => new Lazy<object?>(() => Store(k, fetch()))
            );

            try
            {
                return (T?)request.Value;
            }
            finally
            {
                _inflight.TryRemove(new KeyValuePair<string, Lazy<object?>>(key, request));
            }
        }

        private T? Store(string key, FetchResult<T> result)
        {
            T? value = result.Value;
            if (result.KeepPrevious && _entries.TryGetValue(key, out var previous))
                value = previous.Value;

            _entries[key] = (value, utcNow() + result.Lifetime);
            if (_entries.Count > MaxEntries)
                Evict();
            return value;
        }

        private void Evict()
        {
            lock (_evictionLock)
            {
                if (_entries.Count <= MaxEntries)
                    return;

                DateTime now = utcNow();
                foreach (var pair in _entries)
                {
                    if (pair.Value.ExpiresAt <= now)
                        _entries.TryRemove(pair);
                }

                int excess = _entries.Count - MaxEntries * 3 / 4;
                if (excess <= 0)
                    return;

                // A snapshot: sorting the dictionary itself copies it through ICollection.CopyTo,
                // which throws when a concurrent fetch stores an entry during the copy.
                foreach (var pair in _entries.ToArray().OrderBy(p => p.Value.ExpiresAt).Take(excess))
                    _entries.TryRemove(pair);
            }
        }
    }
}
