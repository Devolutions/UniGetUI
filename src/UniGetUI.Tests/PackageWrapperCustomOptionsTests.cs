#if WINDOWS
using Avalonia.Headless;
using Avalonia.Threading;
using UniGetUI.Avalonia.ViewModels.Pages;
using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.SettingsEngine.SecureSettings;
using UniGetUI.PackageEngine;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.Tests;

public sealed class PackageWrapperCustomOptionsTests : IDisposable
{
    private readonly HeadlessUnitTestSession _session =
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(PackageWrapperCustomOptionsTests).Assembly);

    private readonly string _testRoot = Path.Combine(
        Path.GetTempPath(),
        nameof(PackageWrapperCustomOptionsTests),
        Guid.NewGuid().ToString("N")
    );

    private readonly InstalledPackagesLoader _previousInstalled = InstalledPackagesLoader.Instance;
    private readonly UpgradablePackagesLoader _previousUpgradable = UpgradablePackagesLoader.Instance;
    private readonly PackageBundlesLoader _previousBundles = PackageBundlesLoader.Instance;

    public PackageWrapperCustomOptionsTests()
    {
        InstalledPackagesLoader.Instance = new InstalledPackagesLoader([]);
        UpgradablePackagesLoader.Instance = new UpgradablePackagesLoader([]);
        Directory.CreateDirectory(_testRoot);
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        SecureSettings.TEST_SecureSettingsRootOverride = Path.Combine(_testRoot, "SecureSettings");
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        Directory.CreateDirectory(CoreData.UniGetUIInstallationOptionsDirectory);
        Settings.ResetSettings();
    }

    public void Dispose()
    {
        InstalledPackagesLoader.Instance = _previousInstalled;
        UpgradablePackagesLoader.Instance = _previousUpgradable;
        PackageBundlesLoader.Instance = _previousBundles;
        Settings.ResetSettings();
        CoreData.TEST_DataDirectoryOverride = null;
        SecureSettings.TEST_SecureSettingsRootOverride = null;
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    private static PackagesPageViewModel CreatePage(bool showsCustomOptions, PackageBundlesLoader? loader = null) =>
        new(new PackagesPageData
        {
            PageName = "Tests.PackageWrapperCustomOptions",
            PageTitle = "Test",
            IconName = "PackagesBundle",
            Loader = loader ?? new PackageBundlesLoader_I(PEInterface.Managers),
            DisableAutomaticPackageLoadOnStart = true,
            DisableReload = true,
            ShowsCustomOptions = showsCustomOptions,
        });

    private static Package CreatePackage()
    {
        var winget = PEInterface.WinGet!;
        string id = "CustomOptions." + Guid.NewGuid().ToString("N");
        return new Package(id, id, "1.0", winget.DefaultSource, winget);
    }

    private static async Task<bool> WaitUntil(Func<bool> condition, double seconds = 10)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return true;
            await Task.Delay(20);
        }
        Dispatcher.UIThread.RunJobs();
        return condition();
    }

    [Fact]
    public Task ARowShowsOptionsThatWereSavedBeforeItsPageListedIt() => _session.Dispatch<bool>(async () =>
    {
        var package = CreatePackage();
        InstallOptionsFactory.SaveForPackage(new InstallOptions { OverridesNextLevelOpts = true }, package);
        var page = CreatePage(showsCustomOptions: true);
        using var wrapper = new PackageWrapper(package, page);

        page.RefreshCustomOptions([wrapper]);

        Assert.True(await WaitUntil(() => wrapper.HasCustomOptions));
        Assert.NotNull(wrapper.CustomOptionsTooltip);
        Assert.Equal(wrapper.CustomOptionsTooltip, wrapper.CardHelpText);
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task SavingOptionsUpdatesTheRowsOfAPageThatShowsThem() => _session.Dispatch<bool>(async () =>
    {
        var package = CreatePackage();
        var page = CreatePage(showsCustomOptions: true);
        using var wrapper = new PackageWrapper(package, page);
        page.RefreshCustomOptions([wrapper]);
        Dispatcher.UIThread.RunJobs();
        Assert.False(wrapper.HasCustomOptions);

        var announced = new List<string?>();
        wrapper.PropertyChanged += (_, e) => announced.Add(e.PropertyName);
        await InstallOptionsFactory.SaveForPackageAsync(new InstallOptions { OverridesNextLevelOpts = true }, package);
        page.RefreshCustomOptions([wrapper]);
        Assert.True(await WaitUntil(() => wrapper.HasCustomOptions));
        Assert.Contains(nameof(PackageWrapper.CardHelpText), announced);

        await InstallOptionsFactory.SaveForPackageAsync(new InstallOptions { OverridesNextLevelOpts = false }, package);
        page.RefreshCustomOptions([wrapper]);
        Assert.True(await WaitUntil(() => !wrapper.HasCustomOptions));
        Assert.Null(wrapper.CustomOptionsTooltip);
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task AnOptionsSaveRefreshesThePageRowsWithoutBeingAsked() => _session.Dispatch<bool>(async () =>
    {
        var package = CreatePackage();
        var loader = new PackageBundlesLoader_I(PEInterface.Managers);
        var page = CreatePage(showsCustomOptions: true, loader);
        await loader.AddPackagesAsync([package]);
        Assert.True(await WaitUntil(() => page.FilteredPackages.Any(w => w.Package.Id == package.Id)));
        PackageWrapper row = page.FilteredPackages.Single(w => w.Package.Id == package.Id);
        Assert.False(await WaitUntil(() => row.HasCustomOptions, seconds: 1));

        await InstallOptionsFactory.SaveForPackageAsync(new InstallOptions { OverridesNextLevelOpts = true }, package);

        Assert.True(await WaitUntil(() => row.HasCustomOptions));
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task APageThatDoesNotShowCustomOptionsNeverReadsThem() => _session.Dispatch<bool>(async () =>
    {
        var package = CreatePackage();
        InstallOptionsFactory.SaveForPackage(new InstallOptions { OverridesNextLevelOpts = true }, package);
        var page = CreatePage(showsCustomOptions: false);
        using var wrapper = new PackageWrapper(package, page);

        page.RefreshCustomOptions([wrapper]);

        Assert.False(await WaitUntil(() => wrapper.HasCustomOptions, seconds: 1));
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task ADisposedRowIgnoresAReadThatFinishesLate() => _session.Dispatch<bool>(async () =>
    {
        var package = CreatePackage();
        InstallOptionsFactory.SaveForPackage(new InstallOptions { OverridesNextLevelOpts = true }, package);
        var page = CreatePage(showsCustomOptions: true);
        var wrapper = new PackageWrapper(package, page);
        int request = wrapper.BeginCustomOptionsRead();
        bool? value = await Task.Run(wrapper.ReadHasCustomOptions);

        wrapper.Dispose();
        wrapper.ApplyCustomOptions(request, value);

        Assert.True(value);
        Assert.False(wrapper.HasCustomOptions);
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task AnOlderReadCannotOverwriteANewerOne() => _session.Dispatch<bool>(async () =>
    {
        var package = CreatePackage();
        var page = CreatePage(showsCustomOptions: true);
        using var wrapper = new PackageWrapper(package, page);

        int older = wrapper.BeginCustomOptionsRead();
        int newer = wrapper.BeginCustomOptionsRead();
        wrapper.ApplyCustomOptions(newer, true);
        wrapper.ApplyCustomOptions(older, false);

        Assert.True(wrapper.HasCustomOptions);
        await Task.CompletedTask;
        return true;
    }, CancellationToken.None);
}
#endif
