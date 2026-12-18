using System.Text.Json.Nodes;
using UniGetUI.Core.Logging;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Structs;

namespace UniGetUI.PackageEngine.Operations.History;

/// <summary>
/// What a revert of an <see cref="OperationHistoryRecord"/> acts on, shared by the desktop and
/// terminal interfaces: whether it can be reverted, the options it ran with, and the scope of the
/// copy it acted on.
/// </summary>
public static class OperationHistoryRevert
{
    public static readonly IReadOnlyList<string> PackageKinds = ["install-package", "update-package", "uninstall-package"];

    /// <summary>
    /// Whether <paramref name="record"/> is a package operation that succeeded and whose revert
    /// knows what to go back to: an update whose previous version is unknown (it acted on a copy
    /// at another scope than the listed one) has none to downgrade to.
    /// </summary>
    public static bool RecordCanBeReverted(OperationHistoryRecord record)
        => PackageKinds.Contains(record.Kind)
           && record.Status == OperationHistoryRecord.StatusSucceeded
           && (record.Kind != "update-package" || record.VersionBefore.Length > 0);

    /// <summary>The options the operation ran with, or the defaults when they cannot be read.</summary>
    public static InstallOptions LoadOptions(OperationHistoryRecord record)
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

    /// <summary>
    /// The scope the recorded copy was installed at, so that a revert removes that copy and a
    /// downgrade reinstalls it there.
    /// </summary>
    public static OverridenInstallationOptions? RecordedScope(OperationHistoryRecord record) =>
        string.IsNullOrEmpty(record.PackageScope) ? null : new(record.PackageScope);

    /// <summary>
    /// The options a reinstall runs with: an install takes the scope its options name before the
    /// package's for some managers (PowerShell), so the recorded one is named in both.
    /// </summary>
    public static InstallOptions InstallOptionsAtRecordedScope(OperationHistoryRecord record, IPackageManager manager)
    {
        var options = OptionsAtRecordedScope(record, manager);
        if (!string.IsNullOrEmpty(record.PackageScope))
            options.InstallationScope = record.PackageScope;
        return options;
    }

    /// <summary>
    /// The options a revert runs with: a scope the saved custom arguments choose (PowerShell 7's
    /// -Scope) would win over the recorded one, so it is dropped and every other argument kept.
    /// </summary>
    public static InstallOptions OptionsAtRecordedScope(OperationHistoryRecord record, IPackageManager manager)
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
}
