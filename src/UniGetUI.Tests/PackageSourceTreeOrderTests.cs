#if WINDOWS
using UniGetUI.Avalonia.ViewModels.Pages;
using UniGetUI.PackageEngine;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;

namespace UniGetUI.Tests;

public class PackageSourceTreeOrderTests : IDisposable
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

    [Fact]
    public void SourcesAreSortedWhateverOrderPackagesArriveIn()
    {
        var winget = PEInterface.WinGet!;
        IPackageManager Manager(string name) => PEInterface.Managers.Single(m => m.Name == name);
        var pip = Manager("Pip");
        var npm = Manager("Npm");
        var scoop = Manager("Scoop");
        var msstore = new ManagerSource(winget, "msstore", new Uri("https://example.test/msstore"));

        var vm = new PackagesPageViewModel(new PackagesPageData
        {
            PageName = "Tests.PackageSourceTreeOrder",
            PageTitle = "Test",
            IconName = "PackagesBundle",
            Loader = new PackageBundlesLoader_I(PEInterface.Managers),
            DisableAutomaticPackageLoadOnStart = true,
            DisableReload = true,
        });

        IManagerSource[] arrival =
        [
            pip.DefaultSource,
            winget.MicrosoftStoreSource,
            winget.DefaultSource,
            scoop.DefaultSource,
            winget.LocalPcSource,
            msstore,
            npm.DefaultSource,
            new UnavailableSource(winget, "contoso"),
            winget.SteamSource,
        ];
        foreach (var source in arrival)
            vm.AddPackageToSourcesList(new Package("p", "p", "1.0", source, source.Manager));

        Assert.Equal(
            [npm.DisplayName, pip.DisplayName, scoop.DisplayName, winget.DisplayName, "Local"],
            vm.SourceNodes.Select(n => n.PackageName)
        );
        Assert.Equal(["contoso", "msstore", "winget"], vm.SourceNodes[3].Children.Select(n => n.PackageName));
        Assert.Equal(
            [winget.LocalPcSource.Name, winget.MicrosoftStoreSource.Name, winget.SteamSource.Name],
            vm.SourceNodes[4].Children.Select(n => n.PackageName)
        );
    }
}
#endif
