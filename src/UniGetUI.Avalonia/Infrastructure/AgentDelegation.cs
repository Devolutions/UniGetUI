using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.PackageLoader;

namespace UniGetUI.Avalonia.Infrastructure;

/// <summary>
/// Turns delegation of package operations to the Devolutions Agent on or off. WinGet lists the
/// updates it can only apply by reinstalling only while operations are not delegated, so a loaded
/// updates listing is reloaded whenever delegation changes: as a listing only, so that it starts
/// no automatic updates and records no maintenance check, and once the scan in progress is done,
/// since a reload asked for during a scan is dropped.
/// </summary>
internal static class AgentDelegation
{
    public static void Set(bool enabled) => Set(
        enabled,
        () => Settings.Get(Settings.K.UseAgentBroker),
        value => Settings.Set(Settings.K.UseAgentBroker, value),
        ReloadUpdates);

    internal static void Set(bool enabled, Func<bool> get, Action<bool> set, Action reloadUpdates)
    {
        if (get() == enabled)
            return;
        set(enabled);
        reloadUpdates();
    }

    private static void ReloadUpdates()
    {
        // A listing still loading may have read WinGet's updates before the change.
        if (UpgradablePackagesLoader.Instance is { } loader && (loader.IsLoaded || loader.IsLoading))
            _ = ReloadListingAfterCurrentScanAsync(loader.WaitForCurrentLoadAsync, loader.ReloadPackagesListingOnly);
    }

    internal static async Task ReloadListingAfterCurrentScanAsync(Func<Task> waitForCurrentScan, Func<Task> reloadListingOnly)
    {
        try
        {
            await waitForCurrentScan();
            await reloadListingOnly();
        }
        catch (Exception ex)
        {
            Logger.Warn("[AgentDelegation] Could not reload the updates after delegation changed");
            Logger.Warn(ex);
        }
    }
}
