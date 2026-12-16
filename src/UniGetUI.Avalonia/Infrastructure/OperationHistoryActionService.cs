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
        => RecordCanBeReverted(record) && ResolveManager(record) is not null;

    /// <summary>
    /// Whether <paramref name="record"/> is a package operation that succeeded and whose revert
    /// knows what to go back to: an update whose previous version is unknown (it acted on a copy
    /// at another scope than the listed one) has none to downgrade to.
    /// </summary>
    internal static bool RecordCanBeReverted(OperationHistoryRecord record)
        => _packageKinds.Contains(record.Kind)
           && record.Status == OperationHistoryRecord.StatusSucceeded
           && (record.Kind != "update-package" || record.VersionBefore.Length > 0);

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
                        new Package(name, record.PackageId, InstalledVersion(record), source, manager, RecordedScope(record)),
                        OptionsAtRecordedScope(record, manager)));
                    break;
                }

            case "uninstall-package":
                {
                    // Undo an uninstall by reinstalling the version that was removed (not destructive),
                    // at the scope it was removed from.
                    var options = InstallOptionsAtRecordedScope(record, manager);
                    if (record.VersionBefore.Length > 0) options.Version = record.VersionBefore;
                    Launch(new InstallPackageOperation(
                        new Package(name, record.PackageId, record.VersionBefore, source, manager, RecordedScope(record)), options));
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
                        new Package(name, record.PackageId, InstalledVersion(record), source, manager, RecordedScope(record)),
                        OptionsAtRecordedScope(record, manager));

                    var installOptions = InstallOptionsAtRecordedScope(record, manager);
                    if (record.VersionBefore.Length > 0) installOptions.Version = record.VersionBefore;
                    // At the scope the uninstall removed it from, which the saved options may not name.
                    var installOp = new InstallPackageOperation(
                        new Package(name, record.PackageId, record.VersionBefore, source, manager, RecordedScope(record)),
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
    /// The scope the recorded copy was installed at, so that a revert removes that copy and a
    /// downgrade reinstalls it there.
    /// </summary>
    internal static OverridenInstallationOptions? RecordedScope(OperationHistoryRecord record) =>
        string.IsNullOrEmpty(record.PackageScope) ? null : new(record.PackageScope);

    // An install takes the scope its options name before the package's for some managers
    // (PowerShell): a reinstall names the recorded one in both.
    internal static InstallOptions InstallOptionsAtRecordedScope(OperationHistoryRecord record, IPackageManager manager)
    {
        var options = OptionsAtRecordedScope(record, manager);
        if (!string.IsNullOrEmpty(record.PackageScope))
            options.InstallationScope = record.PackageScope;
        return options;
    }

    // A scope the saved custom arguments choose (PowerShell 7's -Scope) would win over the
    // recorded one: a revert drops it, and keeps every other argument.
    internal static InstallOptions OptionsAtRecordedScope(OperationHistoryRecord record, IPackageManager manager)
    {
        var options = LoadOptions(record);
        if (string.IsNullOrEmpty(record.PackageScope))
            return options;
        var helper = manager.OperationHelper;
        options.CustomParameters_Install = [.. helper.WithoutScopeArguments(options.CustomParameters_Install)];
        options.CustomParameters_Update = [.. helper.WithoutScopeArguments(options.CustomParameters_Update)];
        options.CustomParameters_Uninstall = [.. helper.WithoutScopeArguments(options.CustomParameters_Uninstall)];
        return options;
    }

    // The version a revert removes is the recorded one, never another copy found installed now: a
    // copy is not known to be the one the operation installed (an update made outside UniGetUI
    // records nothing), so a revert that does not find the recorded version fails to match
    // rather than removing it. (Install/uninstall store it in VersionAfter/Before.)
    private static string InstalledVersion(OperationHistoryRecord record)
        => record.VersionAfter.Length > 0 ? record.VersionAfter : record.VersionBefore;
}
