using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.PackageLoader;

namespace UniGetUI.Avalonia.Infrastructure;

/// <summary>
/// Turns delegation of package operations to the Devolutions Agent on or off. WinGet lists the
/// updates it can only apply by reinstalling only while operations are not delegated, so a loaded
/// updates listing is reloaded whenever delegation changes.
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
            _ = loader.ReloadPackages();
    }
}
