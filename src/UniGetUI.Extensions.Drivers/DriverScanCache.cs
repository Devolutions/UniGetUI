using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using UniGetUI.Core.Logging;

namespace UniGetUI.Extensions.Drivers;

public sealed record DriverScanSnapshot(IReadOnlyList<DriverUpdate> Updates, DateTimeOffset CheckedAt, bool IsOutdated = false);

public sealed class DriverScanCache(string path, string appVersion)
{
    internal const int MaxEntries = 3;

    private static readonly string ScanScriptHash =
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DriverScripts.Scan())))[..12];

    private static JsonTypeInfo<CachePayload> CacheJsonTypeInfo => DriversJsonContext.Default.CachePayload;

    public string Path { get; } = path;

    internal string Key { get; } = $"{appVersion}+{ScanScriptHash}";

    public DriverScanSnapshot? Load()
    {
        CachePayload? payload = Read();
        if (payload is null) return null;

        List<CacheEntry> entries = payload.Entries ?? [];
        if (entries.FirstOrDefault(entry => entry.Key == Key) is { } own)
            return new DriverScanSnapshot(own.Updates ?? [], own.CheckedAt);

        CacheEntry? newest = entries.MaxBy(entry => entry.CheckedAt);
        if (newest is null && payload is { Updates: { } legacyUpdates, CheckedAt: { } legacyCheckedAt })
            newest = new CacheEntry { CheckedAt = legacyCheckedAt, Updates = legacyUpdates };
        if (newest is null) return null;

        Logger.Info($"The cached driver scan was made by UniGetUI {newest.Key ?? "before scans recorded their version"}, not {Key}; it will be checked again");
        return new DriverScanSnapshot(newest.Updates ?? [], newest.CheckedAt, IsOutdated: true);
    }

    public void Save(DriverScanSnapshot snapshot)
    {
        try
        {
            if (System.IO.Path.GetDirectoryName(Path) is { Length: > 0 } directory)
                Directory.CreateDirectory(directory);
            List<CacheEntry> others = [.. (Read()?.Entries ?? [])
                .Where(entry => entry.Key is not null && entry.Key != Key)
                .OrderByDescending(entry => entry.CheckedAt)
                .Take(MaxEntries - 1)];
            CachePayload payload = new()
            {
                Entries = [new CacheEntry { Key = Key, CheckedAt = snapshot.CheckedAt, Updates = [.. snapshot.Updates] }, .. others],
            };
            File.WriteAllText(Path, JsonSerializer.Serialize(payload, CacheJsonTypeInfo));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Could not save the driver scan: {ex.Message}");
        }
    }

    private CachePayload? Read()
    {
        try
        {
            if (!File.Exists(Path)) return null;
            return JsonSerializer.Deserialize(File.ReadAllText(Path), CacheJsonTypeInfo);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Logger.Warn($"Could not read the cached driver scan: {ex.Message}");
            return null;
        }
    }
}
