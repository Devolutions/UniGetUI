using System.Text.Json.Nodes;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.Operations.History;
using UniGetUI.PackageEngine.PackageLoader;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Structs;
using UniGetUI.PackageOperations;

namespace UniGetUI.Avalonia.Infrastructure;

/// <summary>
/// Reconstructs the package/options behind a persisted <see cref="OperationHistoryRecord"/> and
/// launches either the same operation again (re-run) or its smart inverse (revert).
/// </summary>
internal static class OperationHistoryActionService
{
    private static readonly string[] _packageKinds = ["install-package", "update-package", "uninstall-package"];

    public static bool CanReRun(OperationHistoryRecord record)
        => _packageKinds.Contains(record.Kind) && ResolveManager(record) is not null;

    public static bool CanRevert(OperationHistoryRecord record)
        => _packageKinds.Contains(record.Kind)
           && record.Status == OperationHistoryRecord.StatusSucceeded
           && ResolveManager(record) is not null;

    public static async Task ReRunAsync(OperationHistoryRecord record)
    {
        var (manager, source) = BuildContext(record);
        if (manager is null || source is null)
            return;

        // Re-running an uninstall removes a currently-installed package, so confirm first;
        // the other kinds are non-destructive repeats.
        if (record.Kind == "uninstall-package" && !await ConfirmationDialog.ShowAsync(
                CoreTools.Translate("This will uninstall {0}. Continue?", DisplayName(record))))
            return;

        Launch(BuildSameKindOperation(record, manager, source, LoadOptions(record)));
    }

    public static bool RunQueuedRetry(OperationHistoryRecord record)
    {
        if (!_packageKinds.Contains(record.Kind))
            return false;

        var (manager, source) = BuildContext(record);
        if (manager is null || source is null || !manager.IsReady())
            return false;

        var operation = BuildSameKindOperation(record, manager, source, LoadOptions(record), record.PackageScope);
        if (operation is null)
            return false;

        Launch(operation);
        return true;
    }

    /// <summary>Retry modes offered for a failed package operation, mirroring the live-operations retry menu.</summary>
    public static (bool AsAdmin, bool Interactive, bool SkipHash) GetRetryModes(OperationHistoryRecord record)
    {
        if (record.Status != OperationHistoryRecord.StatusFailed || !_packageKinds.Contains(record.Kind))
            return (false, false, false);

        var manager = ResolveManager(record);
        if (manager is null) return (false, false, false);

        var options = LoadOptions(record);
        bool asAdmin = manager.Capabilities.CanRunAsAdmin && !options.RunAsAdministrator;
        bool interactive = manager.Capabilities.CanRunInteractively && !options.InteractiveInstallation;
        bool skipHash = PackageOperation.CanRetrySkippingIntegrityChecks(
                            manager, options, (OperationType)record.Role,
                            record.RanElevated ?? (CoreTools.IsAdministrator() || options.RunAsAdministrator))
                        && record.Role != (int)OperationType.Uninstall;
        return (asAdmin, interactive, skipHash);
    }

    public static Task RetryAsync(OperationHistoryRecord record, string mode)
    {
        var (manager, source) = BuildContext(record);
        if (manager is null || source is null)
            return Task.CompletedTask;

        var options = LoadOptions(record);
        switch (mode)
        {
            case "admin": options.RunAsAdministrator = true; break;
            case "interactive": options.InteractiveInstallation = true; break;
            case "skip-hash": options.SkipHashCheck = true; break;
        }

        Launch(BuildSameKindOperation(record, manager, source, options));
        return Task.CompletedTask;
    }

    private static AbstractOperation? BuildSameKindOperation(
        OperationHistoryRecord record,
        IPackageManager manager,
        IManagerSource source,
        InstallOptions options,
        string? packageScope = null)
    {
        string name = DisplayName(record);
        OverridenInstallationOptions? scope = string.IsNullOrEmpty(packageScope) ? null : new(packageScope);
        return record.Kind switch
        {
            "install-package" => new InstallPackageOperation(
                new Package(name, record.PackageId, InstalledVersion(record), source, manager, scope), options),
            "uninstall-package" => new UninstallPackageOperation(
                new Package(name, record.PackageId, InstalledVersion(record), source, manager, scope), options),
            "update-package" => new UpdatePackageOperation(
                UpdateVersionPin.KeepRecordedTarget(
                    new Package(name, record.PackageId, record.VersionBefore, record.VersionAfter, source, manager, scope)
                    {
                        RequiresReinstallToUpdate = record.RequiresReinstallToUpdate is true,
                    },
                    options),
                options),
            _ => null,
        };
    }

    public static async Task RevertAsync(OperationHistoryRecord record)
    {
        var (manager, source) = BuildContext(record);
        if (manager is null || source is null)
            return;

        string name = DisplayName(record);

        switch (record.Kind)
        {
            case "install-package":
                {
                    // Undo an install by uninstalling the version that got installed.
                    if (!await ConfirmationDialog.ShowAsync(
                            CoreTools.Translate("This will uninstall {0}. Continue?", name)))
                        return;

                    Launch(new UninstallPackageOperation(
                        new Package(name, record.PackageId, InstalledVersionNow(record, manager), source, manager, RecordedScope(record)),
                        LoadOptions(record)));
                    break;
                }

            case "uninstall-package":
                {
                    // Undo an uninstall by reinstalling the version that was removed (not destructive).
                    var options = LoadOptions(record);
                    if (record.VersionBefore.Length > 0) options.Version = record.VersionBefore;
                    Launch(new InstallPackageOperation(
                        new Package(name, record.PackageId, record.VersionBefore, source, manager), options));
                    break;
                }

            case "update-package":
                {
                    // Undo an update by downgrading. A plain install of the old version would leave the
                    // newer one in place (managers that allow side-by-side versions end up with two copies),
                    // so first uninstall the currently-installed version, then install the previous one.
                    if (!await ConfirmationDialog.ShowAsync(
                            CoreTools.Translate("This will downgrade {0} to version {1}. Continue?", name, record.VersionBefore)))
                        return;

                    var uninstallOp = new UninstallPackageOperation(
                        new Package(name, record.PackageId, InstalledVersionNow(record, manager), source, manager, RecordedScope(record)),
                        LoadOptions(record));

                    var installOptions = LoadOptions(record);
                    if (record.VersionBefore.Length > 0) installOptions.Version = record.VersionBefore;
                    var installOp = new InstallPackageOperation(
                        new Package(name, record.PackageId, record.VersionBefore, source, manager),
                        installOptions, req: uninstallOp);

                    AvaloniaOperationRegistry.Add(uninstallOp);
                    AvaloniaOperationRegistry.Add(installOp);
                    // uninstallOp runs as installOp's prerequisite; launching it directly too would run it twice.
                    _ = installOp.MainThread();
                    break;
                }

            default:
                return;
        }
    }

    private static void Launch(AbstractOperation? op)
    {
        if (op is null) return;
        AvaloniaOperationRegistry.Add(op);
        _ = op.MainThread();
    }

    private static (IPackageManager? manager, IManagerSource? source) BuildContext(OperationHistoryRecord record)
    {
        try
        {
            var manager = ResolveManager(record);
            if (manager is null)
            {
                Logger.Warn($"Cannot act on history entry: unknown manager \"{record.ManagerName}\"");
                return (null, null);
            }

            var source = manager.FindVirtualSource(record.SourceName, record.PackageId)
                ?? manager.SourcesHelper.Factory.GetSourceOrDefault(record.SourceName);
            return (manager, source);
        }
        catch (Exception ex)
        {
            Logger.Warn("Failed to reconstruct the package context for a history action");
            Logger.Warn(ex);
            return (null, null);
        }
    }

    private static IPackageManager? ResolveManager(OperationHistoryRecord record)
        => PEInterface.Managers.FirstOrDefault(
            m => m.Id.Equals(record.ManagerName, StringComparison.OrdinalIgnoreCase));

    private static InstallOptions LoadOptions(OperationHistoryRecord record)
    {
        if (!string.IsNullOrWhiteSpace(record.OptionsJson))
        {
            try
            {
                var options = new InstallOptions();
                if (JsonNode.Parse(record.OptionsJson) is { } node)
                {
                    options.LoadFromJson(node);
                    return options;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("Failed to load persisted install options; using defaults");
                Logger.Warn(ex);
            }
        }
        return new InstallOptions();
    }

    private static string DisplayName(OperationHistoryRecord record)
        => string.IsNullOrEmpty(record.PackageName) ? record.PackageId : record.PackageName;

    /// <summary>
    /// The version a revert uninstalls, read from what is installed now: an install or update
    /// that pinned no version may have installed a newer release than the one recorded, and a
    /// manager that names the version it removes (PowerShell) would otherwise miss it.
    /// </summary>
    private static string InstalledVersionNow(OperationHistoryRecord record, IPackageManager manager)
    {
        string recorded = InstalledVersion(record);
        if (InstalledPackagesLoader.Instance is not { IsLoaded: true } loader
            || !MayLookForTheInstalledVersion(record, LoadOptions(record), OperationHistoryStore.GetAll()))
            return recorded;
        return ResolveInstalledVersion(recorded, InstalledVersionsOfRecordedCopy(record, manager, loader.Packages));
    }

    /// <summary>
    /// Whether the version installed now may stand in for the recorded one: only for an
    /// operation that pinned no version, which may have installed a newer release than the one
    /// recorded, and only while no later operation on that package is recorded, which may have
    /// installed the copy there now.
    /// </summary>
    internal static bool MayLookForTheInstalledVersion(
        OperationHistoryRecord record, InstallOptions options, IReadOnlyList<OperationHistoryRecord> history) =>
        options.Version.Length == 0
        && !history.Any(other => other.Id != record.Id
            && other.ManagerName.Equals(record.ManagerName, StringComparison.OrdinalIgnoreCase)
            && other.PackageId.Equals(record.PackageId, StringComparison.OrdinalIgnoreCase)
            && string.CompareOrdinal(other.TimestampUtc, record.TimestampUtc) > 0);

    /// <summary>
    /// The versions installed now of the copy the record is about: from its manager, source and
    /// scope only, so that a copy from another source or for another scope is never taken for it.
    /// </summary>
    internal static IReadOnlyList<string> InstalledVersionsOfRecordedCopy(
        OperationHistoryRecord record, IPackageManager manager, IEnumerable<IPackage> installed) =>
        [
            .. installed
                .Where(package => package.Manager == manager
                    && package.Id.Equals(record.PackageId, StringComparison.OrdinalIgnoreCase)
                    && (record.SourceName.Length == 0
                        || package.Source.Name.Equals(record.SourceName, StringComparison.OrdinalIgnoreCase))
                    && (string.IsNullOrEmpty(record.PackageScope)
                        || string.Equals(package.OverridenOptions.Scope, record.PackageScope, StringComparison.OrdinalIgnoreCase)))
                .Select(package => package.VersionString),
        ];

    /// <summary>The scope the recorded copy was installed at, so that a revert removes that copy.</summary>
    private static OverridenInstallationOptions? RecordedScope(OperationHistoryRecord record) =>
        string.IsNullOrEmpty(record.PackageScope) ? null : new(record.PackageScope);

    /// <summary>
    /// The recorded version while it is installed, else the only copy installed, else the
    /// recorded one: with several copies and none of them recorded, the uninstall fails to
    /// match rather than removing a copy that is not known to be the one installed.
    /// </summary>
    internal static string ResolveInstalledVersion(string recorded, IReadOnlyList<string> installed) =>
        installed.Contains(recorded, StringComparer.OrdinalIgnoreCase) || installed.Count != 1
            ? recorded
            : installed[0];

    // The version currently installed at record time (install/uninstall store it in VersionAfter/Before).
    private static string InstalledVersion(OperationHistoryRecord record)
        => record.VersionAfter.Length > 0 ? record.VersionAfter : record.VersionBefore;
}
