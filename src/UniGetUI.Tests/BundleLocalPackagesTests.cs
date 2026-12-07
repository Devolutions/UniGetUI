#if WINDOWS
using System.Text.Json.Nodes;
using UniGetUI.Avalonia.Views.Pages;
using UniGetUI.PackageEngine;
using UniGetUI.PackageEngine.Classes.Serializable;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;

namespace UniGetUI.Tests;

public class BundleLocalPackagesTests : IDisposable
{
    private readonly PackageBundlesLoader _previousBundles = PackageBundlesLoader.Instance;
    private readonly InstalledPackagesLoader _previousInstalled = InstalledPackagesLoader.Instance;
    private readonly UpgradablePackagesLoader _previousUpgradable = UpgradablePackagesLoader.Instance;

    public void Dispose()
    {
        PackageBundlesLoader.Instance = _previousBundles;
        InstalledPackagesLoader.Instance = _previousInstalled;
        UpgradablePackagesLoader.Instance = _previousUpgradable;
    }

    private static Package[] InstalledLocalPackages()
    {
        var winget = PEInterface.WinGet!;
        return
        [
            new Package("Some Store App", @"MSIX\Contoso.StoreApp_1.2.3.0_x64__8wekyb3d8bbwe", "1.2.3.0", winget.MicrosoftStoreSource, winget),
            new Package("Some Game", @"ARP\Machine\X64\Steam App 12345", "1.0", winget.SteamSource, winget),
            new Package("Some Tool", @"ARP\Machine\X64\{01234567-89AB-CDEF-0123-456789ABCDEF}", "2.0", winget.LocalPcSource, winget),
        ];
    }

    [Fact]
    public async Task AddingLocalPackagesToABundleKeepsTheirSourceAndId()
    {
        var installed = InstalledLocalPackages();
        var loader = new PackageBundlesLoader_I(PEInterface.Managers);

        await loader.AddPackagesAsync(installed);

        foreach (var original in installed)
        {
            var row = Assert.Single(loader.Packages, p => p.Name == original.Name);
            Assert.Equal(original.Source.AsString_DisplayName, row.Source.AsString_DisplayName);
            Assert.Equal(original.Source.IconId, row.Source.IconId);
            Assert.Equal(original.Id, row.Id);
            Assert.Same(original.Manager, row.Manager);
        }
    }

    [Fact]
    public async Task SavedBundleReopensLocalPackagesWithTheirSource()
    {
        var installed = InstalledLocalPackages();
        var loader = new PackageBundlesLoader_I(PEInterface.Managers);
        await loader.AddPackagesAsync(installed);

        string json = await PackageBundlesPage.CreateBundle(loader.Packages);
        var reopened = new SerializableBundle(JsonNode.Parse(json)!)
            .incompatible_packages.Select(PackageBundlesPage.DeserializeIncompatiblePackage)
            .ToList();

        Assert.Equal(installed.Length, reopened.Count);
        foreach (var original in installed)
        {
            var row = Assert.Single(reopened, p => p.Name == original.Name);
            Assert.Same(original.Source, row.Source);
            Assert.Equal(original.Id, row.Id);
        }
    }

    [Fact]
    public async Task InstallScriptRunsWinGetBeforePipAndListsLocalPackagesAsManual()
    {
        var winget = PEInterface.WinGet!;
        var pip = PEInterface.Managers.Single(m => m.Name == "Pip");
        if (InstalledPackagesLoader.Instance is null)
            _ = new InstalledPackagesLoader([]);
        if (UpgradablePackagesLoader.Instance is null)
            _ = new UpgradablePackagesLoader([]);
        var loader = new PackageBundlesLoader_I(PEInterface.Managers);
        IPackage[] selection =
        [
            new Package("requests", "requests", "2.32.3", pip.DefaultSource, pip),
            new Package("Python 3.13", "Python.Python.3.13", "3.13.1", winget.DefaultSource, winget),
            .. InstalledLocalPackages(),
        ];
        await loader.AddPackagesAsync(selection);

        var plan = BundleInstallScript.Plan(loader.Packages, forceKill: false);

        int python = plan.Commands.ToList().FindIndex(c => c.StartsWith("winget.exe install") && c.Contains("Python.Python.3.13"));
        int requests = plan.Commands.ToList().FindIndex(c => c.StartsWith("pip ") && c.Contains("requests"));
        Assert.True(python >= 0 && requests > python, string.Join("\n", plan.Commands));
        Assert.Equal(3, plan.Unsupported.Count);
        Assert.Contains(plan.Unsupported, u => u.Contains("Some Store App") && u.EndsWith("from Microsoft Store"));
        Assert.Contains(plan.Unsupported, u => u.Contains("Some Game") && u.EndsWith("from Steam"));
    }
}
#endif
