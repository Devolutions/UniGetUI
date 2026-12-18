using System.Text.Json.Nodes;
using UniGetUI.Avalonia.ViewModels.Pages;
using UniGetUI.Avalonia.Views;
using UniGetUI.Avalonia.Views.DialogPages;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.Interface.Telemetry;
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
        => _packageKinds.Contains(record.Kind) && ResolveRebuildableManager(record) is not null;

    public static bool CanRevert(OperationHistoryRecord record)
        => RecordCanBeReverted(record) && ResolveRebuildableManager(record) is not null;

    /// <summary>
    /// Whether <paramref name="record"/> is a package operation that succeeded and whose revert
    /// knows what to go back to: an update whose previous version is unknown (it acted on a copy
    /// at another scope than the listed one) has none to downgrade to.
    /// </summary>
    internal static bool RecordCanBeReverted(OperationHistoryRecord record)
        => OperationHistoryRevert.RecordCanBeReverted(record);

    public static bool CanShowDetails(OperationHistoryRecord record)
        => _packageKinds.Contains(record.Kind)
           && ResolveRebuildableManager(record) is { } manager
           && manager.FindVirtualSource(record.SourceName, record.PackageId) is not { IsVirtualManager: true };

    public static async Task ShowDetailsAsync(OperationHistoryRecord record)
    {
        if (MainWindow.Instance is not { } mainWindow)
            return;

        if (BuildDetailsPackage(record) is not { } package)
            return;

        var referral = DetailsReferral(record);
        var dialog = new PackageDetailsWindow(package, OperationType.None, referral);
        await dialog.ShowDialog(mainWindow);

        if (dialog.ShouldProceedWithOperation)
            await PackagesPageViewModel.LaunchInstall([package], referral: referral);
    }

    internal static Package? BuildDetailsPackage(OperationHistoryRecord record)
    {
        if (!_packageKinds.Contains(record.Kind))
            return null;

        var (manager, source) = BuildContext(record);
        if (manager is null || source is null || source.IsVirtualManager)
            return null;

        return new CurrentReleasePackage(
            DisplayName(record), record.PackageId, InstalledVersion(record), source, manager, RecordedScope(record));
    }

    internal static TEL_InstallReferral DetailsReferral(OperationHistoryRecord record)
        => record.Kind is "update-package" or "uninstall-package"
            ? TEL_InstallReferral.ALREADY_INSTALLED
            : TEL_InstallReferral.DIRECT_SEARCH;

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

        var operation = BuildSameKindOperation(record, manager, source, LoadOptions(record));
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

        var manager = ResolveRebuildableManager(record);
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

    internal static PackageOperation? BuildSameKindOperation(
        OperationHistoryRecord record,
        IPackageManager manager,
        IManagerSource source,
        InstallOptions options)
        => record.Kind switch
        {
            "install-package" => new InstallPackageOperation(
                NewPackage(record, InstalledVersion(record), source, manager), options),
            "uninstall-package" => new UninstallPackageOperation(
                NewPackage(record, InstalledVersion(record), source, manager), options),
            "update-package" => new UpdatePackageOperation(
                UpdateVersionPin.KeepRecordedTarget(
                    new Package(DisplayName(record), record.PackageId, record.VersionBefore, record.VersionAfter,
                        source, manager, RecordedScope(record))
                    {
                        RequiresReinstallToUpdate = record.RequiresReinstallToUpdate is true,
                    },
                    options),
                options),
            _ => null,
        };

    public static async Task RevertAsync(OperationHistoryRecord record)
    {
        var (manager, source) = BuildContext(record);
        if (manager is null || source is null)
            return;

        string name = DisplayName(record);

        bool confirmed = record.Kind switch
        {
            "install-package" => await ConfirmationDialog.ShowAsync(
                CoreTools.Translate("This will uninstall {0}. Continue?", name)),
            "update-package" => await ConfirmationDialog.ShowAsync(
                CoreTools.Translate("This will downgrade {0} to version {1}. Continue?", name, record.VersionBefore)),
            _ => true,
        };
        if (!confirmed)
            return;

        var operations = BuildRevertOperations(record, manager, source);
        foreach (var operation in operations)
            AvaloniaOperationRegistry.Add(operation);
        // For a downgrade the uninstall runs as the install's prerequisite; launching it directly too would run it twice.
        if (operations.Count > 0)
            _ = operations[^1].MainThread();
    }

    internal static IReadOnlyList<PackageOperation> BuildRevertOperations(
        OperationHistoryRecord record,
        IPackageManager manager,
        IManagerSource source)
    {
        switch (record.Kind)
        {
            case "install-package":
                // Undo an install by uninstalling the version that got installed.
                return
                [
                    new UninstallPackageOperation(
                        NewPackage(record, InstalledVersion(record), source, manager),
                        OptionsAtRecordedScope(record, manager)),
                ];

            case "uninstall-package":
                {
                    // Undo an uninstall by reinstalling the version that was removed (not destructive),
                    // at the scope it was removed from.
                    var options = InstallOptionsAtRecordedScope(record, manager);
                    if (record.VersionBefore.Length > 0) options.Version = record.VersionBefore;
                    return [new InstallPackageOperation(NewPackage(record, record.VersionBefore, source, manager), options)];
                }

            case "update-package":
                {
                    // Undo an update by downgrading. A plain install of the old version would leave the
                    // newer one in place (managers that allow side-by-side versions end up with two copies),
                    // so first uninstall the currently-installed version, then install the previous one.
                    var uninstallOp = new UninstallPackageOperation(
                        NewPackage(record, InstalledVersion(record), source, manager),
                        OptionsAtRecordedScope(record, manager));

                    var installOptions = InstallOptionsAtRecordedScope(record, manager);
                    if (record.VersionBefore.Length > 0) installOptions.Version = record.VersionBefore;
                    // At the scope the uninstall removed it from, which the saved options may not name.
                    var installOp = new InstallPackageOperation(
                        NewPackage(record, record.VersionBefore, source, manager), installOptions, req: uninstallOp);
                    return [uninstallOp, installOp];
                }

            default:
                return [];
        }
    }

    private static Package NewPackage(
        OperationHistoryRecord record, string version, IManagerSource source, IPackageManager manager)
        => new(DisplayName(record), record.PackageId, version, source, manager, RecordedScope(record));

    private sealed class CurrentReleasePackage(
        string name,
        string id,
        string version,
        IManagerSource source,
        IPackageManager manager,
        OverridenInstallationOptions? options)
        : Package(name, id, version, source, manager, options)
    {
        public override bool HasConcreteVersion => false;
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
                ?? (manager.Capabilities.SupportsCustomSources
                    ? manager.SourcesHelper.Factory.GetSourceOrDefault(record.SourceName)
                    : IsDefaultSource(manager, record) ? manager.DefaultSource : null);
            if (source is null)
                Logger.Warn($"Cannot act on history entry: {manager.Id} cannot rebuild the source \"{record.SourceName}\"");
            return (manager, source);
        }
        catch (Exception ex)
        {
            Logger.Warn("Failed to reconstruct the package context for a history action");
            Logger.Warn(ex);
            return (null, null);
        }
    }

    private static IPackageManager? ResolveRebuildableManager(OperationHistoryRecord record)
        => ResolveManager(record) is { } manager
           && (manager.Capabilities.SupportsCustomSources
               || IsDefaultSource(manager, record)
               || manager.FindVirtualSource(record.SourceName, record.PackageId) is not null)
            ? manager
            : null;

    private static bool IsDefaultSource(IPackageManager manager, OperationHistoryRecord record)
        => record.SourceName.Length == 0
           || string.Equals(record.SourceName, manager.DefaultSource.Name, StringComparison.Ordinal);

    private static IPackageManager? ResolveManager(OperationHistoryRecord record)
        => PEInterface.Managers.FirstOrDefault(
            m => m.Id.Equals(record.ManagerName, StringComparison.OrdinalIgnoreCase));

    private static InstallOptions LoadOptions(OperationHistoryRecord record)
        => OperationHistoryRevert.LoadOptions(record);

    private static string DisplayName(OperationHistoryRecord record)
        => string.IsNullOrEmpty(record.PackageName) ? record.PackageId : record.PackageName;

    /// <summary>
    /// The scope the recorded copy was installed at, so that a revert removes that copy and a
    /// downgrade reinstalls it there.
    /// </summary>
    internal static OverridenInstallationOptions? RecordedScope(OperationHistoryRecord record) =>
        OperationHistoryRevert.RecordedScope(record);

    internal static InstallOptions InstallOptionsAtRecordedScope(OperationHistoryRecord record, IPackageManager manager)
        => OperationHistoryRevert.InstallOptionsAtRecordedScope(record, manager);

    internal static InstallOptions OptionsAtRecordedScope(OperationHistoryRecord record, IPackageManager manager)
        => OperationHistoryRevert.OptionsAtRecordedScope(record, manager);

    // The version a revert removes is the recorded one, never another copy found installed now: a
    // copy is not known to be the one the operation installed (an update made outside UniGetUI
    // records nothing), so a revert that does not find the recorded version fails to match
    // rather than removing it. (Install/uninstall store it in VersionAfter/Before.)
    private static string InstalledVersion(OperationHistoryRecord record)
        => record.VersionAfter.Length > 0 ? record.VersionAfter : record.VersionBefore;
}
