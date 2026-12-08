using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Operations.History;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageOperations;

namespace UniGetUI.PackageEngine.Operations.Reboot;

public static class RetryAfterRestartStore
{
    internal const int MaxEntries = 100;
    private static readonly object _lock = new();
    private static (string Path, DateTime WriteTime, List<RetryAfterRestartEntry> Entries)? _cache;

    private static JsonTypeInfo<List<RetryAfterRestartEntry>> EntriesJsonTypeInfo
        => RetryAfterRestartJsonContext.Default.ListRetryAfterRestartEntry;

    public static event EventHandler? Changed;

    public static string? TestFilePathOverride { get; set; }

    private static string FilePath
        => TestFilePathOverride ?? Path.Join(CoreData.UniGetUIUserConfigurationDirectory, "RetryAfterRestart.json");

    public static bool CanQueue(PackageOperation operation)
        => operation.Status is OperationStatus.Failed
           && operation.Role is OperationType.Install or OperationType.Update or OperationType.Uninstall
           && !IsQueued(operation.Package);

    public static bool Queue(PackageOperation operation)
    {
        var record = OperationHistoryRecord.FromOperation(operation, OperationHistoryRecord.StatusFailed);
        var options = operation.OptionsToRetryLater();
        record.OptionsJson = options.AsJsonString();
        record.Output = [];
        record.FailureSummary = "";
        var entry = new RetryAfterRestartEntry
        {
            Record = record,
            PackageScope = operation.Package.OverridenOptions.Scope,
            VersionIsExplicit = UpdateVersionPin.HasExplicitVersion(options),
            CustomInstallLocationIsExplicit = options.CustomInstallLocationIsExplicit,
            QueuedAtUtc = DateTime.UtcNow.ToString("O"),
            BootId = BootSession.GetId(),
            UptimeTicks = BootSession.GetUptimeTicks(),
        };

        bool saved;
        lock (_lock)
        {
            var entries = Load();
            entries.RemoveAll(existing => Matches(existing, record.ManagerName, record.SourceName, record.PackageId, entry.PackageScope));
            entries.Add(entry);
            if (entries.Count > MaxEntries)
                entries.RemoveRange(0, entries.Count - MaxEntries);
            saved = Save(entries);
        }

        if (!saved)
            return false;

        Logger.Info($"The {operation.Role} of {record.PackageId} will be retried after the next restart");
        Changed?.Invoke(null, EventArgs.Empty);
        return true;
    }

    public static bool IsQueued(IPackage package)
    {
        lock (_lock)
            return Load().Any(entry => Matches(entry, package));
    }

    public static IReadOnlyList<RetryAfterRestartEntry> GetQueued()
    {
        lock (_lock)
            return Load();
    }

    public static int Count
    {
        get
        {
            lock (_lock)
                return Load().Count;
        }
    }

    public static bool Cancel(IPackage package)
        => RemoveWhere(entry => Matches(entry, package), nothingToRemove: true);

    public static IReadOnlyList<RetryAfterRestartEntry> GetDue()
    {
        lock (_lock)
        {
            string currentBootId = BootSession.GetId();
            long currentUptime = BootSession.GetUptimeTicks();
            return Load()
                .Where(entry => BootSession.RecordedBeforeCurrentBoot(
                    entry.BootId, entry.UptimeTicks, currentBootId, currentUptime))
                .ToArray();
        }
    }

    public static bool Remove(RetryAfterRestartEntry due)
        => RemoveWhere(entry => entry.Record.Id == due.Record.Id, nothingToRemove: false);

    private static bool RemoveWhere(Predicate<RetryAfterRestartEntry> match, bool nothingToRemove)
    {
        lock (_lock)
        {
            var entries = Load();
            if (entries.RemoveAll(match) == 0)
                return nothingToRemove;
            if (!Save(entries))
                return false;
        }

        Changed?.Invoke(null, EventArgs.Empty);
        return true;
    }

    private static bool Matches(RetryAfterRestartEntry entry, IPackage package)
        => Matches(entry, package.Manager.Id, package.Source.Name, package.Id, package.OverridenOptions.Scope);

    private static bool Matches(
        RetryAfterRestartEntry entry,
        string managerName,
        string sourceName,
        string packageId,
        string? scope)
        => entry.Record.PackageId.Equals(packageId, StringComparison.OrdinalIgnoreCase)
           && entry.Record.ManagerName.Equals(managerName, StringComparison.OrdinalIgnoreCase)
           && (entry.Record.SourceName ?? "").Equals(sourceName, StringComparison.OrdinalIgnoreCase)
           && (string.IsNullOrEmpty(entry.PackageScope)
               || string.IsNullOrEmpty(scope)
               || entry.PackageScope.Equals(scope, StringComparison.OrdinalIgnoreCase));

    private static List<RetryAfterRestartEntry> Load()
    {
        string path = FilePath;
        DateTime writeTime;
        try
        {
            writeTime = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        }
        catch
        {
            writeTime = DateTime.MinValue;
        }

        if (_cache is { } cache && cache.Path == path && cache.WriteTime == writeTime)
            return [.. cache.Entries];

        var entries = Read(path, writeTime);
        _cache = (path, writeTime, entries);
        return [.. entries];
    }

    private static List<RetryAfterRestartEntry> Read(string path, DateTime writeTime)
    {
        if (writeTime == DateTime.MinValue)
            return [];

        try
        {
            string json = File.ReadAllText(path);
            var entries = JsonSerializer.Deserialize(json, EntriesJsonTypeInfo) ?? [];
            entries.RemoveAll(entry =>
                entry?.Record is null
                || string.IsNullOrEmpty(entry.Record.PackageId)
                || string.IsNullOrEmpty(entry.Record.ManagerName));
            foreach (var entry in entries)
                entry.BootId ??= "";
            return entries;
        }
        catch (Exception ex)
        {
            Logger.Warn("Failed to read the list of operations to retry after a restart; starting empty");
            Logger.Warn(ex);
            return [];
        }
    }

    private static bool Save(List<RetryAfterRestartEntry> entries)
    {
        try
        {
            string json = JsonSerializer.Serialize(entries, EntriesJsonTypeInfo);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string temporaryPath = FilePath + ".tmp";
            File.WriteAllText(temporaryPath, json);
            File.Move(temporaryPath, FilePath, overwrite: true);
            _cache = (FilePath, File.GetLastWriteTimeUtc(FilePath), [.. entries]);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn("Failed to save the list of operations to retry after a restart");
            Logger.Warn(ex);
            return false;
        }
    }
}
