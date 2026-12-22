using System.Text.Json;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;

namespace UniGetUI.PackageEngine.Operations.History;

/// <summary>
/// Thread-safe, file-backed store of finished operations. Single source of truth for the
/// history UI and the IPC/agent layer. Persisted as JSON in the user configuration directory.
/// </summary>
public static class OperationHistoryStore
{
    private const int MaxEntries = 1000;
    private static readonly object _lock = new();
    private static List<OperationHistoryRecord>? _cache;

    /// <summary>Raised (off the lock) whenever the history changes, so the UI can refresh.</summary>
    public static event EventHandler? Changed;

    /// <summary>Test-only override for the backing file path; production leaves this null.</summary>
    public static string? TestFilePathOverride { get; set; }

    private static string FilePath
        => TestFilePathOverride ?? Path.Join(CoreData.UniGetUIUserConfigurationDirectory, "OperationHistory.json");

    private static List<OperationHistoryRecord> LoadUnlocked()
    {
        if (_cache is not null) return _cache;
        try
        {
            if (File.Exists(FilePath))
            {
                var typeInfo = OperationHistoryJsonContext.Default.ListOperationHistoryRecord;
                using (var stream = File.OpenRead(FilePath))
                    _cache = JsonSerializer.Deserialize(stream, typeInfo) ?? [];
                // A null entry in the file describes no operation; kept, it would reach every
                // reader and the ordering of every record added after it.
                _cache.RemoveAll(record => record is null);
                ClampLoadedRecordsUnlocked(_cache);
                SortNewestFirstUnlocked(_cache);
            }
            else
            {
                _cache = [];
                // First run on the new store: pull in the old plain-text history, if any.
                if (TestFilePathOverride is null)
                    ImportLegacyTextHistoryUnlocked(_cache);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("Failed to read the operation history store; starting empty");
            Logger.Warn(ex);
            _cache = [];
        }
        return _cache;
    }

    /// <summary>
    /// Puts loaded records in the order <see cref="Add"/> keeps (newest first, ties in stored
    /// order). Older versions prepended records as workers saved them, so a store written by one
    /// may be out of order, and trimming would then drop a newer record before an older one.
    /// </summary>
    private static void SortNewestFirstUnlocked(List<OperationHistoryRecord> records)
    {
        // A record that cannot be read (null) sorts as the oldest, like one with no time.
        OperationHistoryRecord[] sorted =
        [
            .. records.OrderByDescending(TimeOf),
        ];
        records.Clear();
        records.AddRange(sorted);
    }

    private static void ClampLoadedRecordsUnlocked(List<OperationHistoryRecord> records)
    {
        int clamped = 0;
        foreach (var record in records)
        {
            try
            {
                if (record is not null && record.ClampStoredOutput())
                    clamped++;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Failed to trim the output of operation history record {record?.Id}");
                Logger.Warn(ex);
            }
        }

        if (clamped > 0)
        {
            Logger.Info($"Trimmed oversized output from {clamped} operation history records");
            SaveUnlocked();
        }
    }

    private static bool SaveUnlocked()
    {
        try
        {
            var typeInfo = OperationHistoryJsonContext.Default.ListOperationHistoryRecord;
            string json = JsonSerializer.Serialize(_cache ?? [], typeInfo);
            File.WriteAllText(FilePath, json);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn("Failed to persist the operation history store");
            Logger.Warn(ex);
            return false;
        }
    }

    public static IReadOnlyList<OperationHistoryRecord> GetAll()
    {
        lock (_lock) return LoadUnlocked().ToArray();
    }

    public static OperationHistoryRecord? Get(string id)
    {
        lock (_lock) return LoadUnlocked().FirstOrDefault(r => r.Id == id);
    }

    /// <summary>
    /// Adds a record in timestamp order (newest first), capping the store at
    /// <see cref="MaxEntries"/> by dropping the oldest. Runs are saved as they end, on workers, so
    /// one may be saved after a record taken later.
    /// </summary>
    public static void Add(OperationHistoryRecord record)
    {
        lock (_lock)
        {
            var list = LoadUnlocked();
            DateTime time = TimeOf(record);
            int index = list.FindIndex(existing => TimeOf(existing) <= time);
            list.Insert(index < 0 ? list.Count : index, record);
            if (list.Count > MaxEntries)
                list.RemoveRange(MaxEntries, list.Count - MaxEntries);
            SaveUnlocked();
        }
        Changed?.Invoke(null, EventArgs.Empty);
    }

    // A record whose time cannot be read sorts as the oldest.
    private static DateTime TimeOf(OperationHistoryRecord? record) =>
        record is not null && DateTime.TryParse(record.TimestampUtc, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out DateTime time)
            ? time.ToUniversalTime()
            : DateTime.MinValue;

    public static void Remove(string id)
    {
        bool removed;
        lock (_lock)
        {
            removed = LoadUnlocked().RemoveAll(r => r.Id == id) > 0;
            if (removed) SaveUnlocked();
        }
        if (removed) Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void Clear()
    {
        lock (_lock)
        {
            LoadUnlocked().Clear();
            SaveUnlocked();
        }
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Drops the in-memory cache so the next read re-loads from disk. Test/diagnostic use.</summary>
    public static void InvalidateCache()
    {
        lock (_lock) _cache = null;
    }

    // One-time migration: earlier versions stored history as a single newline-joined text blob in the
    // "OperationHistory" settings file. It has no per-operation metadata, so it can only be surfaced in
    // the raw Log tab as one legacy entry. Once imported, the old file is removed so this never repeats.
    private static void ImportLegacyTextHistoryUnlocked(List<OperationHistoryRecord> cache)
    {
        try
        {
            string legacyPath = Path.Join(CoreData.UniGetUIUserConfigurationDirectory, "OperationHistory");
            if (!File.Exists(legacyPath)) return;

            string content = File.ReadAllText(legacyPath);
            if (string.IsNullOrWhiteSpace(content))
            {
                // Nothing to migrate; drop the empty legacy file so the check doesn't repeat.
                File.Delete(legacyPath);
                return;
            }

            var record = new OperationHistoryRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                Kind = OperationHistoryRecord.KindLegacyLog,
                Status = "",
                TimestampUtc = DateTime.UtcNow.ToString("O"),
                Output = content
                    .Split('\n')
                    .Select(line => new OperationHistoryOutputLine
                    {
                        Text = line.Replace("\r", ""),
                        Type = "Information",
                    })
                    .ToList(),
            };
            record.ClampStoredOutput();
            cache.Add(record);

            // Only delete the user's only history copy after a verifiably successful save. If the save
            // fails (full disk, permissions), keep the legacy file and retry the import next launch.
            if (SaveUnlocked())
            {
                Logger.Info($"Imported {record.Output.Count} lines of legacy operation history");
                File.Delete(legacyPath);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("Failed to import legacy operation history");
            Logger.Warn(ex);
        }
    }
}
