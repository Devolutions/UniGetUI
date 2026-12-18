#if WINDOWS
using System.Collections.Concurrent;
using System.Diagnostics;
using Devolutions.Pinget.Core;
using Microsoft.Win32;
using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Classes.Manager.ManagerHelpers;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.WingetManager;
using UniGetUI.PackageEngine.ManagerClasses.Classes;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Structs;
using UniGetUI.PackageEngine.Tests.Infrastructure.Assertions;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;
using UniGetUI.PackageEngine.Tests.Infrastructure.Fakes;
using UniGetUI.PackageEngine.Tests.Infrastructure.Helpers;

namespace UniGetUI.PackageEngine.Tests;

[CollectionDefinition("WinGet manager tests", DisableParallelization = true)]
public sealed class WinGetManagerTestCollection
{
    public const string Name = "WinGet manager tests";
}

[Collection(WinGetManagerTestCollection.Name)]
public sealed class WinGetManagerTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        AppContext.BaseDirectory,
        "WinGetManagerTests",
        Guid.NewGuid().ToString("N")
    );

    public WinGetManagerTests()
    {
        Directory.CreateDirectory(_testRoot);
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        SetNoPackagesHaveBeenLoaded(false);
        Settings.Set(Settings.K.EnableProxy, false);
        Settings.Set(Settings.K.EnableProxyAuth, false);
        Settings.SetValue(Settings.K.ProxyURL, "");
        Settings.SetValue(Settings.K.WinGetCliToolPreference, "");
        Settings.SetValue(Settings.K.WinGetComApiPolicy, "");
        Settings.Set(Settings.K.UseAgentBroker, false);
    }

    public void Dispose()
    {
        SetNoPackagesHaveBeenLoaded(false);
        NativePackageHandler.Clear();
        WinGetHelper.Instance = null!;
        WinGetPkgOperationHelper.ElevatedPerUserPortablesRefused = false;
        CoreData.TEST_DataDirectoryOverride = null;
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    [Fact]
    public void GetProxyArgumentReturnsEmptyStringWhenProxyIsDisabled()
    {
        Settings.Set(Settings.K.EnableProxy, false);
        Settings.SetValue(Settings.K.ProxyURL, "http://proxy.example.test:3128/");

        Assert.Equal("", WinGet.GetProxyArgument());
    }

    [Fact]
    public void GetProxyArgumentReturnsTrimmedProxyArgumentWhenProxyIsEnabled()
    {
        Settings.Set(Settings.K.EnableProxy, true);
        Settings.Set(Settings.K.EnableProxyAuth, false);
        Settings.SetValue(Settings.K.ProxyURL, "http://proxy.example.test:3128/");

        Assert.Equal("--proxy http://proxy.example.test:3128", WinGet.GetProxyArgument());
    }

    [Fact]
    public void GetProxyArgumentReturnsEmptyStringWhenProxyAuthIsEnabled()
    {
        Settings.Set(Settings.K.EnableProxy, true);
        Settings.Set(Settings.K.EnableProxyAuth, true);
        Settings.SetValue(Settings.K.ProxyURL, "http://proxy.example.test:3128/");

        Assert.Equal("", WinGet.GetProxyArgument());
    }

    [Theory]
    [MemberData(nameof(LocalSourceCases))]
    public void GetLocalSourceClassifiesKnownSourceFamilies(
        string id,
        LocalSourceKind expectedSourceKind
    )
    {
        var manager = new WinGet();

        var source = manager.GetLocalSource(id);

        Assert.Same(GetExpectedSource(manager, expectedSourceKind), source);
    }

    public static TheoryData<string, LocalSourceKind> LocalSourceCases =>
        new()
        {
            { "MSIX\\Microsoft.WindowsStore_8wekyb3d8bbwe", LocalSourceKind.MicrosoftStore },
            { "Programs\\{12345678-1234-1234-1234-123456789ABC}", LocalSourceKind.LocalPc },
            { "Apps\\com.example.android.app", LocalSourceKind.Android },
            { "Games\\Steam", LocalSourceKind.Steam },
            { "Games\\Steam App 12345", LocalSourceKind.Steam },
            { "Games\\Uplay", LocalSourceKind.Ubisoft },
            { "Games\\Uplay Install 12345", LocalSourceKind.Ubisoft },
            { "Games\\123456789_is1", LocalSourceKind.Gog },
            { "Programs\\Contoso.App", LocalSourceKind.LocalPc },
        };

    [Fact]
    public void GetInstalledPackagesUpdatesNoPackagesFlagForFailureAndRecovery()
    {
        var manager = new TestableWinGet();
        var expectedPackage = new PackageBuilder()
            .WithManager(manager)
            .WithName("Contoso Tool")
            .WithId("Contoso.Tool")
            .WithVersion("1.2.3")
            .Build();
        var helper = new TestWinGetManagerHelper
        {
            GetInstalledPackagesHandler = () => throw new InvalidOperationException("boom"),
        };
        WinGetHelper.Instance = helper;

        Assert.Throws<InvalidOperationException>(manager.InvokeGetInstalledPackages);
        Assert.True(WinGet.NO_PACKAGES_HAVE_BEEN_LOADED);

        helper.GetInstalledPackagesHandler = () => [expectedPackage];

        var packages = manager.InvokeGetInstalledPackages();

        Assert.False(WinGet.NO_PACKAGES_HAVE_BEEN_LOADED);
        PackageAssert.Matches(Assert.Single(packages), "Contoso Tool", "Contoso.Tool", "1.2.3");
    }

    // Issue #3889: WinGet reports an installed version outside every range its manifests map as
    // "< X" or "> X", and orders it by X first, then "< X" < "X" < "> X".
    [Theory]
    [InlineData("< 3.15.2", "3.15.2", -1)]
    [InlineData("3.15.2", "< 3.15.2", 1)]
    [InlineData("> 3.15.2", "3.15.2", 1)]
    [InlineData("3.15.2", "> 3.15.2", -1)]
    [InlineData("< 3.15.2", "> 3.15.2", -1)]
    [InlineData("< 3.15.2", "< 3.15.2", 0)]
    [InlineData("< 3.15.2", "3.16.0", -1)]
    [InlineData("> 3.15.2", "3.14.0", 1)]
    [InlineData("< 12.11.0.7065", "12.11.0.7065", -1)]
    [InlineData("1.2.3", "1.2.4", -1)]
    public void CompareVersionsOrdersApproximateVersionsAsWinGetDoes(string a, string b, int expected)
    {
        var comparison = new WinGet().CompareVersions(a, b);

        Assert.NotNull(comparison);
        Assert.Equal(expected, Math.Sign(comparison.Value));
    }

    [Fact]
    public async Task UpdateFromAnApproximateInstalledVersionToItsBaseVersionIsListed()
    {
        var manager = new WinGet();
        var installed = new InstalledPackagesLoader([manager]);
        _ = new DiscoverablePackagesLoader([manager]);
        var loader = new TestUpgradablePackagesLoader([manager]);
        await installed.AddForeign(
            new PackageBuilder()
                .WithManager(manager)
                .WithId("Python.Launcher")
                .WithVersion("< 3.15.2")
                .Build()
        );
        var update = new PackageBuilder()
            .WithManager(manager)
            .WithId("Python.Launcher")
            .WithVersion("< 3.15.2")
            .WithNewVersion("3.15.2")
            .Build();

        Assert.True(await loader.EvaluatePackageAsync(update));
    }

    [Fact]
    public void EveryInstalledAndUpdateRowIsKeptAndPublishedForTheMicrosoftStoreManager()
    {
        var manager = new TestableWinGet();
        IManagerSource msstoreCatalogSource = manager.Properties.KnownSources.Single(s => s.Name == "msstore");
        var wingetPackage = new PackageBuilder()
            .WithManager(manager)
            .WithSource(manager.DefaultSource)
            .WithName("Contoso Tool")
            .WithId("Contoso.Tool")
            .WithVersion("1.2.3")
            .Build();
        // Win32 Store app, as `winget list` shows it: its Product ID from the msstore source.
        var discord = new PackageBuilder()
            .WithManager(manager)
            .WithSource(msstoreCatalogSource)
            .WithName("Discord")
            .WithId("XPDC2RH70K22MN")
            .WithVersion("1.0.9271")
            .Build();
        var localPcPackage = new PackageBuilder()
            .WithManager(manager)
            .WithSource(manager.LocalPcSource)
            .WithName("Local App")
            .WithId("ARP\\Machine\\X64\\LocalApp")
            .WithVersion("1.0.0")
            .Build();
        // MSIX Store app, as `winget list` shows it.
        var calculator = new PackageBuilder()
            .WithManager(manager)
            .WithSource(manager.MicrosoftStoreSource)
            .WithName("Windows Calculator")
            .WithId("MSIX\\Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe")
            .WithVersion("11.2607.0.0")
            .Build();
        var edge = new PackageBuilder()
            .WithManager(manager)
            .WithSource(manager.MicrosoftStoreSource)
            .WithName("Microsoft Edge")
            .WithId("MSIX\\Microsoft.MicrosoftEdge.Stable_152.0.4191.66_neutral__8wekyb3d8bbwe")
            .WithVersion("152.0.4191.66")
            .Build();
        var discordUpdate = new PackageBuilder()
            .WithManager(manager)
            .WithSource(msstoreCatalogSource)
            .WithName("Discord")
            .WithId("XPDC2RH70K22MN")
            .WithVersion("1.0.9271")
            .WithNewVersion("1.0.9280")
            .Build();
        var toolUpdate = new PackageBuilder()
            .WithManager(manager)
            .WithSource(manager.DefaultSource)
            .WithName("Contoso Tool")
            .WithId("Contoso.Tool")
            .WithVersion("1.2.3")
            .WithNewVersion("1.3.0")
            .Build();

        WinGetHelper.Instance = new TestWinGetManagerHelper
        {
            GetInstalledPackagesHandler = () => [wingetPackage, discord, localPcPackage, calculator, edge],
            GetAvailableUpdatesHandler = () => [toolUpdate, discordUpdate],
        };

        // WinGet comes first: it keeps every row, Store apps included, so they keep WinGet's uninstall.
        Assert.Equal(
            [wingetPackage.Id, discord.Id, localPcPackage.Id, calculator.Id, edge.Id],
            manager.InvokeGetInstalledPackages().Select(p => p.Id)
        );
        Assert.Equal([toolUpdate.Id, discordUpdate.Id], manager.InvokeGetAvailableUpdates().Select(p => p.Id));

        // The rows are published for the Microsoft Store manager, which leaves out what WinGet lists.
        Assert.Equal(
            [wingetPackage.Id, discord.Id, localPcPackage.Id, calculator.Id, edge.Id],
            manager.PeekInstalledRows(TimeSpan.Zero)!.Select(p => p.Id)
        );
        Assert.Equal([toolUpdate.Id, discordUpdate.Id], manager.PeekUpdateRows(TimeSpan.Zero)!.Select(p => p.Id));

        // A failed listing publishes no rows, so the Microsoft Store manager hides nothing.
        WinGetHelper.Instance = new TestWinGetManagerHelper
        {
            GetInstalledPackagesHandler = () => throw new InvalidOperationException("winget failed"),
        };
        Assert.Throws<InvalidOperationException>(manager.InvokeGetInstalledPackages);
        Assert.Null(manager.PeekInstalledRows(TimeSpan.Zero));
    }

    [Fact]
    public void PublishedRowsWaitForAListingInProgress()
    {
        var manager = new TestableWinGet();
        var row = new PackageBuilder().WithManager(manager).WithId("Contoso.Tool").Build();
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        WinGetHelper.Instance = new TestWinGetManagerHelper
        {
            GetInstalledPackagesHandler = () =>
            {
                started.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                return [row];
            },
        };

        // Nothing listed yet, and no listing started: at startup the first one may still be on its
        // way, so a reader waits for it too. A short wait gives up with no rows.
        Assert.Null(manager.PeekInstalledRows(TimeSpan.FromMilliseconds(50)));
        Task<IReadOnlyList<IPackage>?> early = Task.Run(() => manager.PeekInstalledRows(TimeSpan.FromSeconds(30)));

        Task listing = Task.Run(manager.InvokeGetInstalledPackages);
        Assert.True(started.Wait(TimeSpan.FromSeconds(30)));

        // While it runs, a short wait gives up, and a longer one gets the rows it finds.
        Assert.Null(manager.PeekInstalledRows(TimeSpan.FromMilliseconds(50)));
        Task<IReadOnlyList<IPackage>?> waiting = Task.Run(() => manager.PeekInstalledRows(TimeSpan.FromSeconds(30)));
        release.Set();
        Assert.Equal([row.Id], waiting.GetAwaiter().GetResult()!.Select(p => p.Id));
        Assert.Equal([row.Id], early.GetAwaiter().GetResult()!.Select(p => p.Id));
        listing.GetAwaiter().GetResult();

        // Once a listing has been published, a reader with nothing running gets it at once.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal([row.Id], manager.PeekInstalledRows(TimeSpan.FromSeconds(30))!.Select(p => p.Id));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }

    [Theory]
    [InlineData(Microsoft.Management.Deployment.ElevationRequirement.ElevatesSelf, Microsoft.Management.Deployment.PackageInstallerScope.User)]
    [InlineData(Microsoft.Management.Deployment.ElevationRequirement.ElevatesSelf, Microsoft.Management.Deployment.PackageInstallerScope.System)]
    [InlineData(Microsoft.Management.Deployment.ElevationRequirement.Unknown, Microsoft.Management.Deployment.PackageInstallerScope.System)]
    public void PerUserTargetIsNotPreElevatedWhenTheInstallerCanElevateItself(
        Microsoft.Management.Deployment.ElevationRequirement requirement,
        Microsoft.Management.Deployment.PackageInstallerScope installerScope
    )
    {
        Assert.False(WinGetPkgOperationHelper.PreElevatesInstaller(requirement, installerScope, PackageScope.User));
    }

    [Theory]
    [InlineData(Microsoft.Management.Deployment.ElevationRequirement.ElevatesSelf, Microsoft.Management.Deployment.PackageInstallerScope.User, null)]
    [InlineData(Microsoft.Management.Deployment.ElevationRequirement.ElevatesSelf, Microsoft.Management.Deployment.PackageInstallerScope.Unknown, PackageScope.Machine)]
    [InlineData(Microsoft.Management.Deployment.ElevationRequirement.Unknown, Microsoft.Management.Deployment.PackageInstallerScope.System, null)]
    [InlineData(Microsoft.Management.Deployment.ElevationRequirement.ElevationRequired, Microsoft.Management.Deployment.PackageInstallerScope.User, PackageScope.User)]
    [InlineData(Microsoft.Management.Deployment.ElevationRequirement.ElevationRequired, Microsoft.Management.Deployment.PackageInstallerScope.Unknown, null)]
    public void InstallerIsPreElevatedWhenItRequiresElevationOrTargetsTheMachine(
        Microsoft.Management.Deployment.ElevationRequirement requirement,
        Microsoft.Management.Deployment.PackageInstallerScope installerScope,
        string? targetScope
    )
    {
        Assert.True(WinGetPkgOperationHelper.PreElevatesInstaller(requirement, installerScope, targetScope));
    }

    [Theory]
    [InlineData(Microsoft.Management.Deployment.ElevationRequirement.ElevationProhibited, Microsoft.Management.Deployment.PackageInstallerScope.System, null)]
    [InlineData(Microsoft.Management.Deployment.ElevationRequirement.Unknown, Microsoft.Management.Deployment.PackageInstallerScope.User, null)]
    [InlineData(Microsoft.Management.Deployment.ElevationRequirement.Unknown, Microsoft.Management.Deployment.PackageInstallerScope.Unknown, PackageScope.Machine)]
    public void InstallerIsNotPreElevatedWithoutAnElevationOrMachineScopeRequirement(
        Microsoft.Management.Deployment.ElevationRequirement requirement,
        Microsoft.Management.Deployment.PackageInstallerScope installerScope,
        string? targetScope
    )
    {
        Assert.False(WinGetPkgOperationHelper.PreElevatesInstaller(requirement, installerScope, targetScope));
    }

    [Theory]
    [InlineData(null, OperationType.Update, "User", PackageScope.User)]
    [InlineData(null, OperationType.Uninstall, "user", PackageScope.User)]
    [InlineData(null, OperationType.Update, "System", PackageScope.Machine)]
    [InlineData(null, OperationType.Update, "", null)]
    [InlineData(null, OperationType.Update, null, null)]
    [InlineData(PackageScope.Machine, OperationType.Update, "User", PackageScope.Machine)]
    [InlineData(PackageScope.User, OperationType.Update, "System", PackageScope.User)]
    [InlineData(null, OperationType.Install, "User", null)]
    public void PreElevationTargetsTheChosenScopeElseTheInstalledOne(
        string? effectiveScope,
        OperationType operation,
        string? installedScope,
        string? expected
    )
    {
        Assert.Equal(
            expected,
            WinGetPkgOperationHelper.GetPreElevationTargetScope(effectiveScope, operation, () => installedScope)
        );
    }

    [Fact]
    public void NativeWinGetHelperPrefersSystemComBeforeBundledActivation()
    {
        Assert.Equal(
            ["packaged COM registration", "lower-trust COM registration"],
            NativeWinGetHelper.PreferredActivationModes
        );
    }

    private const string QuickenProductCode = "{62D93E3E-2F8E-42BD-9343-896F4F0031D3}";
    private const string OtherProductCode = "{11111111-1111-1111-1111-111111111111}";

    private static bool UpgradesInstalledProduct(
        string[] installedCodes,
        string? installedScope,
        string[] newestCodes,
        Microsoft.Management.Deployment.PackageInstallerScope newestScope
    ) =>
        NativeWinGetHelper.UpgradesInstalledProduct(
            new NativeWinGetHelper.InstalledProduct(installedCodes, () => installedScope),
            new NativeWinGetHelper.NewestProduct(newestCodes, newestScope)
        );

    [Theory]
    [InlineData("System", Microsoft.Management.Deployment.PackageInstallerScope.System)]
    [InlineData("system", Microsoft.Management.Deployment.PackageInstallerScope.System)]
    [InlineData("User", Microsoft.Management.Deployment.PackageInstallerScope.User)]
    public void ReinstallOnlyUpdateIsNotListedWhenTheNewestVersionInstallsTheInstalledProduct(
        string installedScope,
        Microsoft.Management.Deployment.PackageInstallerScope newestScope
    )
    {
        Assert.True(
            UpgradesInstalledProduct(
                [QuickenProductCode, "Quicken"],
                installedScope,
                [QuickenProductCode.ToLowerInvariant()],
                newestScope
            )
        );
    }

    [Theory]
    [InlineData("System", Microsoft.Management.Deployment.PackageInstallerScope.User)]
    [InlineData("User", Microsoft.Management.Deployment.PackageInstallerScope.System)]
    [InlineData("Machine", Microsoft.Management.Deployment.PackageInstallerScope.System)]
    [InlineData("", Microsoft.Management.Deployment.PackageInstallerScope.System)]
    [InlineData("Unknown", Microsoft.Management.Deployment.PackageInstallerScope.System)]
    [InlineData(null, Microsoft.Management.Deployment.PackageInstallerScope.System)]
    [InlineData("System", Microsoft.Management.Deployment.PackageInstallerScope.Unknown)]
    public void ReinstallOnlyUpdateIsListedWhenTheScopeChangesOrCannotBeCompared(
        string? installedScope,
        Microsoft.Management.Deployment.PackageInstallerScope newestScope
    )
    {
        Assert.False(
            UpgradesInstalledProduct([QuickenProductCode], installedScope, [QuickenProductCode], newestScope)
        );
    }

    private const string StandaloneBatteryHubCode = "{7E0B5C2A-3F4D-4C8E-9B61-2D5A8F1C4E93}_is1";
    private const string DoronBatteryHubCode = "3dbe5c54-f0bc-5ecd-8ed5-c18e28514bdd";

    [Fact]
    public void ReinstallOnlyUpdateIsNotListedWhenNoVersionOfThePackageDeclaresTheInstalledProduct()
    {
        Assert.False(
            NativeWinGetHelper.AnyVersionDeclaresInstalledProduct(
                [StandaloneBatteryHubCode],
                [[DoronBatteryHubCode], [], [DoronBatteryHubCode]]
            )
        );
    }

    [Fact]
    public void ReinstallOnlyUpdateIsListedWhenAnOlderVersionDeclaresTheInstalledProduct()
    {
        Assert.True(
            NativeWinGetHelper.AnyVersionDeclaresInstalledProduct(
                ["audacity_is1"],
                [[OtherProductCode, "{1991CCF7-A663-43C6-B471-FC22CEB19EC8}"], ["Audacity_is1"]]
            )
        );
    }

    [Fact]
    public void ReinstallOnlyUpdateIsListedWhenTheNewestVersionDeclaresTheInstalledProduct()
    {
        Assert.True(
            NativeWinGetHelper.AnyVersionDeclaresInstalledProduct(
                [QuickenProductCode],
                [[QuickenProductCode.ToLowerInvariant()]]
            )
        );
    }

    [Fact]
    public void ReinstallOnlyUpdateIsNotListedWhenTheInstalledProductHasNoCode()
    {
        Assert.False(NativeWinGetHelper.AnyVersionDeclaresInstalledProduct([], [["", " ", OtherProductCode]]));
        Assert.False(
            NativeWinGetHelper.AnyVersionDeclaresInstalledProduct(["", " "], [["", " ", OtherProductCode]])
        );
    }

    [Fact]
    public void ReinstallOnlyUpdateIdentityCheckStopsReadingVersionsOnceOneMatches()
    {
        int read = 0;
        IEnumerable<IReadOnlyList<string>> Versions()
        {
            read++;
            yield return [OtherProductCode];
            read++;
            yield return ["Audacity_is1"];
            read++;
            throw new InvalidOperationException("read past the match");
        }

        Assert.True(NativeWinGetHelper.AnyVersionDeclaresInstalledProduct(["Audacity_is1"], Versions()));
        Assert.Equal(2, read);
    }

    private static NativeWinGetHelper.CatalogVersionProduct CatalogVersion(
        string? catalogId,
        string packageId,
        string version,
        string channel,
        string[] productCodes
    ) => new(catalogId, packageId, version, channel, productCodes);

    private static bool ReplacementDeclaresInstalledProduct(
        string installedCode,
        NativeWinGetHelper.CatalogVersionProduct newest,
        params NativeWinGetHelper.CatalogVersionProduct[] versions
    ) =>
        NativeWinGetHelper.AnyVersionDeclaresInstalledProduct(
            [installedCode],
            NativeWinGetHelper.ProductCodesOfReplacement(
                newest,
                versions.Length,
                i => new NativeWinGetHelper.CatalogVersionKey(
                    versions[i].CatalogId,
                    versions[i].Version,
                    versions[i].Channel
                ),
                i => versions[i]
            )
        );

    private static readonly NativeWinGetHelper.CatalogVersionProduct NewestBatteryHub = CatalogVersion("Microsoft.Winget.Source_8wekyb3d8bbwe",
        "DORON177.BatteryHub",
        "2.0.7",
        "",
        [DoronBatteryHubCode]
    );

    [Fact]
    public void ReinstallOnlyUpdateIgnoresProductCodesFromACorrelatedCatalog()
    {
        Assert.False(
            ReplacementDeclaresInstalledProduct(
                StandaloneBatteryHubCode,
                NewestBatteryHub,
                NewestBatteryHub,
                CatalogVersion("Winget-Repo", "krisgfx9.BatteryHub", "1.1.0", "", [StandaloneBatteryHubCode]),
                CatalogVersion("Winget-Repo", "DORON177.BatteryHub", "1.1.0", "", [StandaloneBatteryHubCode])
            )
        );
    }

    [Fact]
    public void ReinstallOnlyUpdateIgnoresProductCodesFromAnotherPackageOnTheSameCatalog()
    {
        Assert.False(
            ReplacementDeclaresInstalledProduct(
                StandaloneBatteryHubCode,
                NewestBatteryHub,
                CatalogVersion(NewestBatteryHub.CatalogId,
                    "krisgfx9.BatteryHub",
                    "1.1.0",
                    "",
                    [StandaloneBatteryHubCode]
                )
            )
        );
    }

    [Fact]
    public void ReinstallOnlyUpdateAcceptsAnOlderVersionOfTheReplacementOnItsCatalog()
    {
        Assert.True(
            ReplacementDeclaresInstalledProduct(
                StandaloneBatteryHubCode,
                NewestBatteryHub,
                CatalogVersion("Winget-Repo", "krisgfx9.BatteryHub", "1.1.0", "", [OtherProductCode]),
                NewestBatteryHub,
                CatalogVersion(NewestBatteryHub.CatalogId,
                    "doron177.batteryhub",
                    "1.2.0",
                    "",
                    [StandaloneBatteryHubCode]
                )
            )
        );
    }

    [Fact]
    public void ReinstallOnlyUpdateReadsNoVersionOfAnotherCatalog()
    {
        int read = 0;
        NativeWinGetHelper.CatalogVersionKey[] keys =
        [
            new("Winget-Repo", "1.1.0", ""),
            new("msstore", "1.0.0", ""),
        ];

        Assert.False(
            NativeWinGetHelper.AnyVersionDeclaresInstalledProduct(
                [StandaloneBatteryHubCode],
                NativeWinGetHelper.ProductCodesOfReplacement(
                    NewestBatteryHub,
                    keys.Length,
                    i => keys[i],
                    _ =>
                    {
                        read++;
                        return null;
                    }
                )
            )
        );
        Assert.Equal(0, read);
    }

    [Fact]
    public void ReinstallOnlyUpdateIsListedWhenTheProductChanges()
    {
        Assert.False(
            UpgradesInstalledProduct(
                ["Audacity_is1"],
                "System",
                [OtherProductCode],
                Microsoft.Management.Deployment.PackageInstallerScope.System
            )
        );
    }

    [Fact]
    public void ReinstallOnlyUpdateIsListedWhenAnotherInstallerOfTheNewestVersionInstallsADifferentProduct()
    {
        Assert.False(
            UpgradesInstalledProduct(
                [QuickenProductCode],
                "System",
                [QuickenProductCode, OtherProductCode],
                Microsoft.Management.Deployment.PackageInstallerScope.System
            )
        );
    }

    [Fact]
    public void ReinstallOnlyUpdateComparesTheNewestCodesAgainstTheInstalledOnes()
    {
        Assert.True(
            UpgradesInstalledProduct(
                [QuickenProductCode, OtherProductCode],
                "System",
                [QuickenProductCode],
                Microsoft.Management.Deployment.PackageInstallerScope.System
            )
        );
        Assert.False(
            UpgradesInstalledProduct(
                [QuickenProductCode],
                "System",
                [QuickenProductCode, OtherProductCode],
                Microsoft.Management.Deployment.PackageInstallerScope.System
            )
        );
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void ReinstallOnlyUpdateIsListedWhenTheNewestVersionDeclaresNoProductCode(string? newestCode)
    {
        Assert.False(
            UpgradesInstalledProduct(
                ["", " ", QuickenProductCode],
                "System",
                newestCode is null ? [] : [newestCode],
                Microsoft.Management.Deployment.PackageInstallerScope.System
            )
        );
    }

    [Fact]
    public void ReinstallOnlyUpdateReadsTheInstalledScopeOnlyWhenTheProductMatches()
    {
        bool scopeRead = false;
        bool upgrades = NativeWinGetHelper.UpgradesInstalledProduct(
            new NativeWinGetHelper.InstalledProduct(
                ["Audacity_is1"],
                () =>
                {
                    scopeRead = true;
                    return "System";
                }
            ),
            new NativeWinGetHelper.NewestProduct(
                [OtherProductCode],
                Microsoft.Management.Deployment.PackageInstallerScope.System
            )
        );

        Assert.False(upgrades);
        Assert.False(scopeRead);
    }

    [Fact]
    public void NativeWinGetHelperSearchesEmptyQueryThroughCli()
    {
        var manager = new TestableWinGet();
        var expectedPackage = new PackageBuilder()
            .WithManager(manager)
            .WithName("Contoso Tool")
            .WithId("Contoso.Tool")
            .WithVersion("1.2.3")
            .Build();
        List<string> cliQueries = [];
        var cliHelper = new TestWinGetManagerHelper
        {
            FindPackagesHandler = query =>
            {
                cliQueries.Add(query);
                return [expectedPackage];
            },
        };
        var helper = new NativeWinGetHelper(
            manager,
            systemCliHelperFactory: _ => cliHelper,
            skipInitialization: true,
            localPackagesProvider: null
        );

        var packages = helper.FindPackages_UnSafe("");

        Assert.Equal([""], cliQueries);
        PackageAssert.Matches(Assert.Single(packages), "Contoso Tool", "Contoso.Tool", "1.2.3");
    }

    [Fact]
    public void NativeWinGetHelperSearchesQueryByNameIdAndMonikerFilters()
    {
        Assert.Equal(
            [
                Microsoft.Management.Deployment.PackageMatchField.Name,
                Microsoft.Management.Deployment.PackageMatchField.Id,
                Microsoft.Management.Deployment.PackageMatchField.Moniker,
            ],
            NativeWinGetHelper.SearchFields
        );
    }

    [Fact]
    public void SelectUniqueSearchMatchesKeepsTheFirstMatchOfEachPackageInOrder()
    {
        NativeWinGetHelper.NativeSearchMatchId[] matches =
        [
            new("winget", "Mozilla.Firefox"),
            new("winget", "Contoso.Tool"),
            new("winget", "Mozilla.Firefox"),
            new("msstore", "Mozilla.Firefox"),
            new("winget", "Contoso.Tool"),
        ];

        Assert.Equal([0, 1, 3], NativeWinGetHelper.SelectUniqueSearchMatches(matches));
    }

    [Fact]
    public void SelectUniqueSearchMatchesSkipsUnreadableMatches()
    {
        NativeWinGetHelper.NativeSearchMatchId[] matches =
        [
            new("winget", null),
            new("winget", "Contoso.Tool"),
            new("winget", null),
            new("winget", "Contoso.Other"),
        ];

        Assert.Equal([1, 3], NativeWinGetHelper.SelectUniqueSearchMatches(matches));
    }

    [Fact]
    public void SelectUniqueSearchMatchesTreatsIdsWithDifferentCaseAsDifferentPackages()
    {
        NativeWinGetHelper.NativeSearchMatchId[] matches =
        [
            new("winget", "Contoso.Tool"),
            new("winget", "contoso.tool"),
        ];

        Assert.Equal([0, 1], NativeWinGetHelper.SelectUniqueSearchMatches(matches));
    }

    private sealed class FakeSearchMatch(string id, string name, string version)
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public string Version { get; } = version;
        public Func<string>? ReadId { get; init; }
        public Func<NativeWinGetHelper.NativeSearchResult>? ReadResult { get; init; }
    }

    private static NativeWinGetHelper.SearchMatchResolution<FakeSearchMatch> Resolve(
        IReadOnlyList<(string CatalogName, FakeSearchMatch Package)> matches,
        ConcurrentDictionary<FakeSearchMatch, int>? resultReads = null,
        int parallelism = 8,
        CancellationToken cancellationToken = default
    ) =>
        NativeWinGetHelper.ResolveSearchMatches(
            matches,
            match => match.ReadId?.Invoke() ?? match.Id,
            match =>
            {
                resultReads?.AddOrUpdate(match, 1, (_, count) => count + 1);
                return match.ReadResult?.Invoke() ?? new(match.Name, match.Version);
            },
            parallelism,
            cancellationToken
        );

    [Fact]
    public void ResolveSearchMatchesReadsMetadataOncePerPackageInFirstOccurrenceOrder()
    {
        var firefox = new FakeSearchMatch("Mozilla.Firefox", "Mozilla Firefox", "150.0");
        var tool = new FakeSearchMatch("Contoso.Tool", "Contoso Tool", "1.0");
        var firefoxById = new FakeSearchMatch("Mozilla.Firefox", "Mozilla Firefox", "150.0");
        var storeFirefox = new FakeSearchMatch("Mozilla.Firefox", "Mozilla Firefox", "Unknown");
        var toolByMoniker = new FakeSearchMatch("Contoso.Tool", "Contoso Tool", "1.0");
        ConcurrentDictionary<FakeSearchMatch, int> reads = new();

        var resolution = Resolve(
            [
                ("winget", firefox),
                ("winget", tool),
                ("winget", firefoxById),
                ("msstore", storeFirefox),
                ("winget", toolByMoniker),
            ],
            reads
        );

        Assert.Equal([0, 1, 3], resolution.Matches.Select(match => match.FirstIndex));
        Assert.Equal(
            ["Mozilla.Firefox", "Contoso.Tool", "Mozilla.Firefox"],
            resolution.Matches.Select(match => match.Id)
        );
        Assert.Equal(["150.0", "1.0", "Unknown"], resolution.Matches.Select(match => match.Result.Version));
        Assert.Equal(3, reads.Values.Sum());
        Assert.All(reads.Values, count => Assert.Equal(1, count));
        Assert.Equal(1, reads.Keys.Count(match => match == firefox || match == firefoxById));
        Assert.Equal(1, reads.Keys.Count(match => match == tool || match == toolByMoniker));
        Assert.Empty(resolution.Errors);
        Assert.Equal(3, resolution.ResultCount);
    }

    [Fact]
    public void ResolveSearchMatchesKeepsTheResolvingDuplicateAtTheFirstPosition()
    {
        using var laterDuplicateResolved = new ManualResetEventSlim();
        var first = new FakeSearchMatch("Contoso.Tool", "Contoso Tool", "1.0")
        {
            ReadId = () =>
            {
                Assert.True(laterDuplicateResolved.Wait(TimeSpan.FromSeconds(10)));
                return "Contoso.Tool";
            },
        };
        var other = new FakeSearchMatch("Contoso.Other", "Contoso Other", "2.0");
        var laterDuplicate = new FakeSearchMatch("Contoso.Tool", "Contoso Tool", "1.0")
        {
            ReadResult = () =>
            {
                laterDuplicateResolved.Set();
                return new("Contoso Tool", "1.0");
            },
        };
        ConcurrentDictionary<FakeSearchMatch, int> reads = new();

        var resolution = Resolve(
            [("winget", first), ("winget", other), ("winget", laterDuplicate)],
            reads
        );

        Assert.Equal([0, 1], resolution.Matches.Select(match => match.FirstIndex));
        Assert.Same(laterDuplicate, resolution.Matches[0].Package);
        Assert.False(reads.ContainsKey(first));
        Assert.Empty(resolution.Errors);
    }

    [Fact]
    public void ResolveSearchMatchesStopsResolvingWhenCancelled()
    {
        using var cancellation = new CancellationTokenSource();
        int resolvedCount = 0;
        var matches = Enumerable
            .Range(0, 50)
            .Select(index =>
                (
                    "winget",
                    new FakeSearchMatch($"Contoso.Tool{index}", "Contoso Tool", "1.0")
                    {
                        ReadResult = () =>
                        {
                            if (Interlocked.Increment(ref resolvedCount) == 3)
                            {
                                cancellation.Cancel();
                            }

                            return new("Contoso Tool", "1.0");
                        },
                    }
                )
            )
            .ToArray();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            Resolve(matches, parallelism: 1, cancellationToken: cancellation.Token)
        );
        Assert.Equal(3, resolvedCount);
    }

    [Fact]
    public void ResolveSearchMatchesReportsUnreadablePackagesInOrderAndKeepsTheRest()
    {
        var unreadableId = new FakeSearchMatch("Contoso.Broken", "Broken", "1.0")
        {
            ReadId = () => throw new InvalidOperationException("id"),
        };
        var unreadableVersion = new FakeSearchMatch("Contoso.NoVersion", "No Version", "1.0")
        {
            ReadResult = () => throw new InvalidOperationException("version"),
        };
        var readable = new FakeSearchMatch("Contoso.Tool", "Contoso Tool", "1.0");

        var resolution = Resolve(
            [("winget", unreadableId), ("winget", unreadableVersion), ("winget", readable)]
        );

        Assert.Equal(["Contoso.Tool"], resolution.Matches.Select(match => match.Id));
        Assert.Equal(["id", "version"], resolution.Errors.Select(error => error.Message));
        Assert.Equal(3, resolution.ResultCount);
    }

    [Fact]
    public void SelectUniqueSearchMatchesReturnsNothingForNoMatches()
    {
        Assert.Empty(NativeWinGetHelper.SelectUniqueSearchMatches([]));
    }

    [Fact]
    public void NativeWinGetCollectionCopiesWithoutEnumeratingWinRtCollections()
    {
        IReadOnlyList<string> nativeCollection = new EnumeratorThrowingReadOnlyList<string>(
            ["winget", "msstore"]
        );

        var collectionCopy = NativeWinGetCollection.Copy(nativeCollection);

        Assert.Equal(["winget", "msstore"], collectionCopy);
    }

    [Fact]
    public void GetBundledPingetExecutablePathPrefersRootExecutable()
    {
        const string installDir = @"C:\Program Files\UniGetUI";
        string rootPinget = Path.Join(installDir, "pinget.exe");
        string avaloniaPinget = Path.Join(installDir, "Avalonia", "pinget.exe");

        string path = WinGet.GetBundledPingetExecutablePath(
            installDir,
            filePath => filePath == rootPinget || filePath == avaloniaPinget
        );

        Assert.Equal(rootPinget, path);
    }

    [Fact]
    public void GetBundledPingetExecutablePathFindsRootExecutableFromAvaloniaDirectory()
    {
        const string installDir = @"C:\Program Files\UniGetUI";
        string avaloniaDir = Path.Join(installDir, "Avalonia");
        string rootPinget = Path.Join(installDir, "pinget.exe");

        string path = WinGet.GetBundledPingetExecutablePath(
            avaloniaDir,
            filePath => filePath == rootPinget
        );

        Assert.Equal(rootPinget, path);
    }

    [Fact]
    public void GetBundledPingetExecutablePathFallsBackToAvaloniaExecutable()
    {
        const string installDir = @"C:\Program Files\UniGetUI";
        string avaloniaPinget = Path.Join(installDir, "Avalonia", "pinget.exe");

        string path = WinGet.GetBundledPingetExecutablePath(
            installDir,
            filePath => filePath == avaloniaPinget
        );

        Assert.Equal(avaloniaPinget, path);
    }

    [Fact]
    public void GetBundledPingetExecutablePathReturnsRootPathWhenNoExecutableExists()
    {
        const string installDir = @"C:\Program Files\UniGetUI";
        string rootPinget = Path.Join(installDir, "pinget.exe");

        string path = WinGet.GetBundledPingetExecutablePath(installDir, static _ => false);

        Assert.Equal(rootPinget, path);
    }

    [Fact]
    public void FindCandidateExecutableFilesPrefersSystemWinGetBeforeBundledPinget()
    {
        const string systemWinGet = @"C:\WindowsApps\winget.exe";
        const string bundledPinget = @"C:\Program Files\UniGetUI\pinget.exe";

        var candidates = WinGet.FindCandidateExecutableFiles(
            static executableName => executableName == "winget.exe" ? [systemWinGet] : [],
            path => path == bundledPinget,
            bundledPinget
        );

        Assert.Equal([systemWinGet, bundledPinget], candidates);
    }

    [Fact]
    public void FindCandidateExecutableFilesUsesBundledPingetWhenSystemWinGetIsMissing()
    {
        const string bundledPinget = @"C:\Program Files\UniGetUI\pinget.exe";

        var candidates = WinGet.FindCandidateExecutableFiles(
            static _ => [],
            path => path == bundledPinget,
            bundledPinget
        );

        Assert.Equal([bundledPinget], candidates);
    }

    [Fact]
    public void FindCandidateExecutableFilesCanUseSystemWinGetWithoutBundledPingetFallback()
    {
        const string systemWinGet = @"C:\WindowsApps\winget.exe";
        const string bundledPinget = @"C:\Program Files\UniGetUI\pinget.exe";

        var candidates = WinGet.FindCandidateExecutableFiles(
            static executableName => executableName == "winget.exe" ? [systemWinGet] : [],
            path => path == bundledPinget,
            bundledPinget,
            WinGetCliToolPreference.SystemWinGet
        );

        Assert.Equal([systemWinGet], candidates);
    }

    [Fact]
    public void FindCandidateExecutableFilesCanUseBundledPingetWithoutSystemWinGetFallback()
    {
        const string systemWinGet = @"C:\WindowsApps\winget.exe";
        const string bundledPinget = @"C:\Program Files\UniGetUI\pinget.exe";

        var candidates = WinGet.FindCandidateExecutableFiles(
            static executableName => executableName == "winget.exe" ? [systemWinGet] : [],
            path => path == bundledPinget,
            bundledPinget,
            WinGetCliToolPreference.BundledPinget
        );

        Assert.Equal([bundledPinget], candidates);
    }

    [Fact]
    public void FindCandidateExecutableFilesCanUsePathPingetWithoutSystemWinGetFallback()
    {
        const string bundledPinget = @"C:\Program Files\UniGetUI\pinget.exe";
        const string pathPinget = @"C:\Tools\pinget.exe";

        var candidates = WinGet.FindCandidateExecutableFiles(
            static executableName =>
                executableName switch
                {
                    "winget.exe" => throw new InvalidOperationException(
                        "System WinGet should not be queried in Pinget mode."
                    ),
                    "pinget.exe" => [pathPinget],
                    _ => [],
                },
            static _ => false,
            bundledPinget,
            WinGetCliToolPreference.BundledPinget
        );

        Assert.Equal([pathPinget], candidates);
    }

    [Fact]
    public void FindCandidateExecutableFilesReturnsEmptyWhenNoCliToolExists()
    {
        var candidates = WinGet.FindCandidateExecutableFiles(
            static _ => [],
            static _ => false,
            @"C:\Program Files\UniGetUI\pinget.exe"
        );

        Assert.Empty(candidates);
    }

    [Fact]
    public void FindCandidateExecutableFilesPrefersOffPathSystemWinGetOverBundledPinget()
    {
        const string bundledPinget = @"C:\Program Files\UniGetUI\pinget.exe";
        const string packagedWinGet =
            @"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.29.290.0_x64__8wekyb3d8bbwe\winget.exe";

        var candidates = WinGet.FindCandidateExecutableFiles(
            static _ => [],
            path => path == bundledPinget,
            bundledPinget,
            WinGetCliToolPreference.Default,
            static () => [packagedWinGet]
        );

        Assert.Equal([packagedWinGet, bundledPinget], candidates);
    }

    [Fact]
    public void FindCandidateExecutableFilesDeduplicatesOffPathSystemWinGetAlreadyFoundOnPath()
    {
        const string systemWinGet = @"C:\WindowsApps\winget.exe";
        const string bundledPinget = @"C:\Program Files\UniGetUI\pinget.exe";

        var candidates = WinGet.FindCandidateExecutableFiles(
            static executableName => executableName == "winget.exe" ? [systemWinGet] : [],
            path => path == bundledPinget,
            bundledPinget,
            WinGetCliToolPreference.Default,
            static () => [systemWinGet]
        );

        Assert.Equal([systemWinGet, bundledPinget], candidates);
    }

    [Fact]
    public void FindCandidateExecutableFilesIgnoresOffPathSystemWinGetInPingetMode()
    {
        const string bundledPinget = @"C:\Program Files\UniGetUI\pinget.exe";

        var candidates = WinGet.FindCandidateExecutableFiles(
            static _ => [],
            path => path == bundledPinget,
            bundledPinget,
            WinGetCliToolPreference.BundledPinget,
            static () =>
                throw new InvalidOperationException(
                    "System WinGet should not be queried in Pinget mode."
                )
        );

        Assert.Equal([bundledPinget], candidates);
    }

    [Fact]
    public void ManagerStaysNotReadyWhenNoCandidateExecutableCanBeStarted()
    {
        string brokenWinGet = Path.Combine(_testRoot, "winget.exe");
        File.WriteAllBytes(brokenWinGet, []);

        var manager = new ScriptedCandidatesWinGet([brokenWinGet]);
        manager.Initialize();

        Assert.True(manager.Status.Found);
        Assert.False(manager.IsReady());
        Assert.Equal(brokenWinGet, manager.Status.ExecutablePath);
    }

    [Fact]
    public void ManagerStaysNotReadyWhenTheOnlyCandidateExecutableReportsNoVersion()
    {
        string failingExecutable = Path.Combine(Environment.SystemDirectory, "timeout.exe");
        Assert.True(File.Exists(failingExecutable));

        var manager = new ScriptedCandidatesWinGet([failingExecutable]);
        manager.Initialize();

        Assert.True(manager.Status.Found);
        Assert.False(manager.IsReady());
    }

    [Fact]
    public void TryReadExecutableVersionFailsOnAnExecutableThatCannotBeStarted()
    {
        string brokenWinGet = Path.Combine(_testRoot, "winget.exe");
        File.WriteAllBytes(brokenWinGet, []);

        var (succeeded, output, failureReason) = WinGet.TryReadExecutableVersion(brokenWinGet, "");

        Assert.False(succeeded);
        Assert.Empty(output);
        Assert.NotEmpty(failureReason);
    }

    [Fact]
    public void TryReadExecutableVersionFailsOnAMissingExecutable()
    {
        string missingWinGet = Path.Combine(_testRoot, "missing", "winget.exe");

        var (succeeded, output, failureReason) = WinGet.TryReadExecutableVersion(missingWinGet, "");

        Assert.False(succeeded);
        Assert.Empty(output);
        Assert.NotEmpty(failureReason);
    }

    [Fact]
    public void ResolveLaunchableExecutableFileKeepsThePreferredExecutableWhenItCanBeRun()
    {
        const string systemWinGet = @"C:\WindowsApps\winget.exe";

        var (resolved, versionOutput, failureReason) = WinGet.ResolveLaunchableExecutableFile(
            systemWinGet,
            _ => (true, "v1.11.400", ""),
            () => throw new InvalidOperationException(
                "Other candidates should not be looked up when the preferred executable runs."
            )
        );

        Assert.Equal(systemWinGet, resolved);
        Assert.Equal("v1.11.400", versionOutput);
        Assert.Null(failureReason);
    }

    [Fact]
    public void ResolveLaunchableExecutableFileFallsBackToTheFirstCandidateThatCanBeRun()
    {
        const string systemWinGet = @"C:\WindowsApps\winget.exe";
        const string packagedWinGet =
            @"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.29.290.0_x64__8wekyb3d8bbwe\winget.exe";
        const string bundledPinget = @"C:\Program Files\UniGetUI\pinget.exe";
        List<string> attempted = [];

        var (resolved, versionOutput, failureReason) = WinGet.ResolveLaunchableExecutableFile(
            systemWinGet,
            executablePath =>
            {
                attempted.Add(executablePath);
                return executablePath == bundledPinget
                    ? (true, "pinget 0.12.0", "")
                    : (false, "", "no applicable app licenses found");
            },
            () => [systemWinGet, packagedWinGet, bundledPinget]
        );

        Assert.Equal(bundledPinget, resolved);
        Assert.Equal("pinget 0.12.0", versionOutput);
        Assert.Null(failureReason);
        Assert.Equal([systemWinGet, packagedWinGet, bundledPinget], attempted);
    }

    [Fact]
    public void ResolveLaunchableExecutableFileKeepsThePreferredExecutableWhenNoCandidateCanBeRun()
    {
        const string systemWinGet = @"C:\WindowsApps\winget.exe";
        const string bundledPinget = @"C:\Program Files\UniGetUI\pinget.exe";

        var (resolved, versionOutput, failureReason) = WinGet.ResolveLaunchableExecutableFile(
            systemWinGet,
            _ => (false, "", "no applicable app licenses found"),
            () => [systemWinGet, bundledPinget]
        );

        Assert.Equal(systemWinGet, resolved);
        Assert.Null(versionOutput);
        Assert.Equal("no applicable app licenses found", failureReason);
    }

    [Fact]
    public void EnumerateOffPathExecutablesReturnsExecutionAliasAndAppInstallerLocations()
    {
        const string localAppData = @"C:\Users\test\AppData\Local";
        string alias = Path.Join(localAppData, "Microsoft", "WindowsApps", "winget.exe");
        const string packageRoot =
            @"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.29.290.0_x64__8wekyb3d8bbwe";
        string packagedWinGet = Path.Join(packageRoot, "winget.exe");

        var executables = SystemWinGetLocator
            .EnumerateOffPathExecutables(
                path => path == alias || path == packagedWinGet,
                localAppData,
                () => [packageRoot]
            )
            .ToArray();

        Assert.Equal([alias, packagedWinGet], executables);
    }

    [Fact]
    public void EnumerateOffPathExecutablesSkipsDirectoriesWithoutWinGet()
    {
        const string packageRoot =
            @"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.29.290.0_x64__8wekyb3d8bbwe";
        string packagedWinGet = Path.Join(packageRoot, "winget.exe");

        var executables = SystemWinGetLocator
            .EnumerateOffPathExecutables(
                path => path == packagedWinGet,
                @"C:\Users\test\AppData\Local",
                () => [@"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_0.0.0.0_x64__8wekyb3d8bbwe", packageRoot]
            )
            .ToArray();

        Assert.Equal([packagedWinGet], executables);
    }

    [Fact]
    public void EnumerateOffPathExecutablesIgnoresTheExecutionAliasWhenAppInstallerIsNotRegistered()
    {
        const string localAppData = @"C:\Users\test\AppData\Local";
        string alias = Path.Join(localAppData, "Microsoft", "WindowsApps", "winget.exe");

        var executables = SystemWinGetLocator
            .EnumerateOffPathExecutables(path => path == alias, localAppData, static () => [])
            .ToArray();

        Assert.Empty(executables);
    }

    [Theory]
    [InlineData("Microsoft.DesktopAppInstaller_1.29.290.0_x64__8wekyb3d8bbwe", true)]
    [InlineData("Microsoft.DesktopAppInstaller_1.29.290.0_neutral_split.scale-100_8wekyb3d8bbwe", true)]
    [InlineData("Microsoft.DesktopAppInstaller_9.9.9.0_x64__1abcdefghijkl", false)]
    [InlineData("Microsoft.DesktopAppInstallerExtra_1.0.0.0_x64__8wekyb3d8bbwe", false)]
    [InlineData("Contoso.DesktopAppInstaller_1.0.0.0_x64__8wekyb3d8bbwe", false)]
    [InlineData("Microsoft.WindowsTerminal_1.0.0.0_x64__8wekyb3d8bbwe", false)]
    [InlineData("Microsoft.DesktopAppInstaller_8wekyb3d8bbwe", false)]
    [InlineData("Microsoft.DesktopAppInstaller", false)]
    public void IsAppInstallerPackageFullNameRequiresTheMicrosoftPublisherId(
        string packageFullName,
        bool expected
    )
    {
        Assert.Equal(
            expected,
            SystemWinGetLocator.IsAppInstallerPackageFullName(packageFullName)
        );
    }

    [Theory]
    [InlineData("Microsoft.DesktopAppInstaller_1.29.290.0_x64__8wekyb3d8bbwe", "1.29.290.0")]
    [InlineData("Microsoft.DesktopAppInstaller_1.2_neutral__8wekyb3d8bbwe", "1.2")]
    [InlineData("Microsoft.DesktopAppInstaller", "0.0")]
    [InlineData("Microsoft.DesktopAppInstaller_notaversion_x64__8wekyb3d8bbwe", "0.0")]
    public void ParsePackageVersionReadsTheVersionPieceOfThePackageFullName(
        string packageFullName,
        string expected
    )
    {
        Assert.Equal(
            Version.Parse(expected),
            SystemWinGetLocator.ParsePackageVersion(packageFullName)
        );
    }

    [Fact]
    public void PingetCliHelperDeserializesListResponsesWithGeneratedContext()
    {
        // Pinget emits PascalCase keys.
        const string json = """
            {
                "Matches": [
                    {
                        "Name": "Contoso Tool",
                        "Id": "Contoso.Tool",
                        "LocalId": null,
                        "InstalledVersion": "1.2.3",
                        "AvailableVersion": "2.0.0",
                        "SourceName": "winget",
                        "Publisher": null,
                        "Scope": null,
                        "InstallerCategory": null,
                        "InstallLocation": null,
                        "PackageFamilyNames": [],
                        "ProductCodes": [],
                        "UpgradeCodes": []
                    }
                ],
                "Warnings": [],
                "Truncated": false
            }
            """;

        ListResponse response = PingetCliHelper.DeserializeJson<ListResponse>(json);

        ListMatch match = Assert.Single(response.Matches);
        Assert.Equal("Contoso Tool", match.Name);
        Assert.Equal("Contoso.Tool", match.Id);
        Assert.Equal("1.2.3", match.InstalledVersion);
        Assert.Equal("2.0.0", match.AvailableVersion);
        Assert.Equal("winget", match.SourceName);
    }

    [Fact]
    public void PingetCliHelperInfersWingetSourceWhenInstalledSourceNameIsMissing()
    {
        const string json = """
            {
                "Matches": [
                    {
                        "Name": "Contoso Tool",
                        "Id": "ARP\\User\\X64\\Contoso.Tool_Microsoft.Winget.Source_8wekyb3d8bbwe",
                        "LocalId": null,
                        "InstalledVersion": "1.2.3",
                        "AvailableVersion": null,
                        "SourceName": null,
                        "Publisher": "Contoso",
                        "Scope": "User",
                        "InstallerCategory": "exe",
                        "InstallLocation": "C:\\Users\\example\\AppData\\Local\\Microsoft\\WinGet\\Packages\\Contoso.Tool_Microsoft.Winget.Source_8wekyb3d8bbwe",
                        "PackageFamilyNames": [],
                        "ProductCodes": [],
                        "UpgradeCodes": []
                    }
                ],
                "Warnings": [],
                "Truncated": false
            }
            """;

        ListMatch match = Assert.Single(PingetCliHelper.DeserializeJson<ListResponse>(json).Matches);

        Assert.Equal("winget", PingetCliHelper.InferSourceName(match));
    }

    private static ListMatch PingetListMatch(string name, string id, string? localId)
    {
        static string Quote(string? value) => value is null ? "null" : "\"" + value.Replace("\\", "\\\\") + "\"";

        string json = $$"""
            {
                "Matches": [
                    {
                        "Name": {{Quote(name)}},
                        "Id": {{Quote(id)}},
                        "LocalId": {{Quote(localId)}},
                        "InstalledVersion": "1.0.0.0",
                        "AvailableVersion": null,
                        "SourceName": null,
                        "PackageFamilyNames": [],
                        "ProductCodes": [],
                        "UpgradeCodes": []
                    }
                ],
                "Warnings": [],
                "Truncated": false
            }
            """;
        return Assert.Single(PingetCliHelper.DeserializeJson<ListResponse>(json).Matches);
    }

    [Fact]
    public void PingetCliHelperKeepsPlainDisplayNames()
    {
        ListMatch match = PingetListMatch("Contoso Tool", "Contoso.Tool", null);

        Assert.Equal(
            "Contoso Tool",
            PingetCliHelper.ResolveDisplayName(match, _ => throw new InvalidOperationException(), new())
        );
    }

    [Theory]
    [InlineData(
        "ms-resource:AppStoreName",
        "@{Microsoft.WindowsTerminal_1.25.2733.0_x64__8wekyb3d8bbwe?ms-resource://Microsoft.WindowsTerminal/Resources/AppStoreName}"
    )]
    [InlineData(
        "ms-resource:Resources/AppStoreName",
        "@{Microsoft.WindowsTerminal_1.25.2733.0_x64__8wekyb3d8bbwe?ms-resource://Microsoft.WindowsTerminal/Resources/AppStoreName}"
    )]
    [InlineData(
        "ms-resource:/Resources/AppStoreName",
        "@{Microsoft.WindowsTerminal_1.25.2733.0_x64__8wekyb3d8bbwe?ms-resource://Microsoft.WindowsTerminal/Resources/AppStoreName}"
    )]
    [InlineData(
        "ms-resource://Microsoft.WindowsTerminal/Resources/AppStoreName",
        "@{Microsoft.WindowsTerminal_1.25.2733.0_x64__8wekyb3d8bbwe?ms-resource://Microsoft.WindowsTerminal/Resources/AppStoreName}"
    )]
    public void PingetCliHelperResolvesMsResourceDisplayNamesAgainstThePackage(string name, string expectedSource)
    {
        ListMatch match = PingetListMatch(
            name,
            "Microsoft.WindowsTerminal",
            "MSIX\\Microsoft.WindowsTerminal_1.25.2733.0_x64__8wekyb3d8bbwe"
        );

        Assert.Equal(
            "Windows Terminal",
            PingetCliHelper.ResolveDisplayName(
                match,
                source => source == expectedSource ? "Windows Terminal" : null,
                new()
            )
        );
    }

    [Fact]
    public void PingetCliHelperFallsBackToThePackageNameWhenTheResourceDoesNotResolve()
    {
        List<string> requested = [];
        ListMatch match = PingetListMatch(
            "ms-resource:AppStoreName",
            "MSIX\\Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe",
            null
        );

        string name = PingetCliHelper.ResolveDisplayName(
            match,
            source =>
            {
                requested.Add(source);
                return null;
            },
            new()
        );

        Assert.Equal("Microsoft.WindowsCalculator", name);
        Assert.Equal(
            [
                "@{Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe?ms-resource://Microsoft.WindowsCalculator/Resources/AppStoreName}",
                "@{Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe?ms-resource://Microsoft.WindowsCalculator/AppStoreName}",
            ],
            requested
        );
    }

    [Fact]
    public void PingetCliHelperFallsBackToTheIdWhenTheMsResourceNameHasNoMsixPackage()
    {
        ListMatch match = PingetListMatch("ms-resource:AppStoreName", "Contoso.Tool", null);

        Assert.Equal(
            "Contoso.Tool",
            PingetCliHelper.ResolveDisplayName(match, _ => throw new InvalidOperationException(), new())
        );
    }

    [Fact]
    public void PingetCliHelperKeepsTheMsResourceNameOfANonMsixLocalPackage()
    {
        ListMatch match = PingetListMatch("ms-resource:AppStoreName", "ARP\\Machine\\X64\\{8F2A}", null);

        Assert.Equal(
            "ms-resource:AppStoreName",
            PingetCliHelper.ResolveDisplayName(match, _ => throw new InvalidOperationException(), new())
        );
    }

    [Fact]
    public void PingetCliHelperResolvesEachMsResourceDisplayNameOnce()
    {
        int calls = 0;
        ConcurrentDictionary<(string Identity, string Name), string> cache = new();
        ListMatch match = PingetListMatch(
            "ms-resource:AppStoreName",
            "MSIX\\Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe",
            null
        );

        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(
                "Windows Calculator",
                PingetCliHelper.ResolveDisplayName(
                    match,
                    _ =>
                    {
                        calls++;
                        return "Windows Calculator";
                    },
                    cache
                )
            );
        }

        Assert.Equal(1, calls);
    }

    [Fact]
    public void PingetCliHelperResolvesMsResourceNamesInTheInstalledAndUpdateLists()
    {
        var helper = new PingetCliHelper(new WinGet(), @"C:\Program Files\UniGetUI\pinget.exe");
        const string json = """
            {
                "Matches": [
                    {
                        "Name": "ms-resource:AppStoreName",
                        "Id": "Contoso.StoreApp",
                        "LocalId": null,
                        "InstalledVersion": "1.0.0",
                        "AvailableVersion": "2.0.0",
                        "SourceName": "winget",
                        "PackageFamilyNames": [],
                        "ProductCodes": [],
                        "UpgradeCodes": []
                    }
                ],
                "Warnings": [],
                "Truncated": false
            }
            """;
        ListResponse response = PingetCliHelper.DeserializeJson<ListResponse>(json);

        Assert.Equal("Contoso.StoreApp", Assert.Single(helper.BuildInstalledPackages(response)).Name);
        Assert.Equal("Contoso.StoreApp", Assert.Single(helper.BuildUpdatePackages(response)).Name);
    }

    private static ListResponse PingetCorrelatedListResponse(string id, string localId) =>
        PingetCliHelper.DeserializeJson<ListResponse>(
            $$"""
            {
                "Matches": [
                    {
                        "Name": "OpenTTD",
                        "Id": "{{id}}",
                        "LocalId": "{{localId.Replace("\\", "\\\\")}}",
                        "InstalledVersion": "Unknown",
                        "AvailableVersion": "15.3",
                        "SourceName": "winget",
                        "Publisher": "OpenTTD",
                        "Scope": "Machine",
                        "InstallerCategory": "exe",
                        "InstallLocation": "D:\\SteamLibrary\\steamapps\\common\\OpenTTD",
                        "PackageFamilyNames": [],
                        "ProductCodes": [],
                        "UpgradeCodes": []
                    }
                ],
                "Warnings": [],
                "Truncated": false
            }
            """
        );

    [Theory]
    [InlineData(@"ARP\Machine\X86\Steam App 1536610", LocalSourceKind.Steam)]
    [InlineData(@"ARP\Machine\X86\Uplay Install 4311", LocalSourceKind.Ubisoft)]
    [InlineData(@"ARP\Machine\X86\1207658924_is1", LocalSourceKind.Gog)]
    public void PingetCliHelperKeepsLauncherGamesCorrelatedToACatalogPackageOnTheirLauncher(
        string localId,
        LocalSourceKind expectedSourceKind
    )
    {
        var manager = new WinGet();
        var helper = new PingetCliHelper(manager, @"C:\Program Files\UniGetUI\pinget.exe");
        ListResponse response = PingetCorrelatedListResponse("OpenTTD.OpenTTD", localId);

        Package installed = Assert.Single(helper.BuildInstalledPackages(response));
        Assert.Equal(localId, installed.Id);
        Assert.Same(GetExpectedSource(manager, expectedSourceKind), installed.Source);
        Assert.Empty(helper.BuildUpdatePackages(response));
    }

    [Fact]
    public void PingetCliHelperStillOffersUpdatesForTheLauncherClientsThemselves()
    {
        var helper = new PingetCliHelper(new WinGet(), @"C:\Program Files\UniGetUI\pinget.exe");
        ListResponse response = PingetCorrelatedListResponse("Valve.Steam", @"ARP\Machine\X86\Steam");

        Package installed = Assert.Single(helper.BuildInstalledPackages(response));
        Assert.Equal("Valve.Steam", installed.Id);
        Assert.Equal("winget", installed.Source.Name);
        Assert.Equal("Valve.Steam", Assert.Single(helper.BuildUpdatePackages(response)).Id);
    }

    [Fact]
    public void PingetCliHelperKeepsTheInstalledEntryOfACatalogLinkedRow()
    {
        var helper = new PingetCliHelper(new WinGet(), @"C:\Program Files\UniGetUI\pinget.exe");
        ListResponse response = PingetCorrelatedListResponse("OpenTTD.OpenTTD", @"ARP\Machine\X86\OpenTTD");

        Package installed = Assert.Single(helper.BuildInstalledPackages(response));
        Assert.Equal("OpenTTD.OpenTTD", installed.Id);
        Assert.Equal(new ArpInstalledEntry(ArpHive.Machine, ArpView.Registry32, "OpenTTD"), installed.InstalledEntry);
        Assert.Equal(@"D:\SteamLibrary\steamapps\common\OpenTTD", installed.InstallLocation);
    }

    [Fact]
    public void PingetCliHelperNamesTheEntryOfAnUncorrelatedRowFromItsId()
    {
        var helper = new PingetCliHelper(new WinGet(), @"C:\Program Files\UniGetUI\pinget.exe");
        ListResponse response = PingetCliHelper.DeserializeJson<ListResponse>(
            """
            {
                "Matches": [
                    {
                        "Name": "Some Tool",
                        "Id": "ARP\\User\\X64\\SomeTool",
                        "LocalId": null,
                        "InstalledVersion": "1.0",
                        "AvailableVersion": null,
                        "SourceName": null,
                        "PackageFamilyNames": [],
                        "ProductCodes": [],
                        "UpgradeCodes": []
                    }
                ],
                "Warnings": [],
                "Truncated": false
            }
            """);

        Package installed = Assert.Single(helper.BuildInstalledPackages(response));
        Assert.Equal(new ArpInstalledEntry(ArpHive.User, ArpView.Registry64, "SomeTool"), installed.InstalledEntry);
    }

    [Theory]
    [InlineData(@"ARP\Machine\X64\Git_is1", ArpHive.Machine, ArpView.Registry64, "Git_is1")]
    [InlineData(@"ARP\User\X64\{771FD6B0-FA20-440A-A002-3B3BAC16DC50}_is1", ArpHive.User, ArpView.Registry64, "{771FD6B0-FA20-440A-A002-3B3BAC16DC50}_is1")]
    [InlineData(@"ARP\Machine\X86\Mozilla Firefox 133.0 (x86 en-US)", ArpHive.Machine, ArpView.Registry32, "Mozilla Firefox 133.0 (x86 en-US)")]
    [InlineData(@"ARP\Machine\Arm64\7-Zip", ArpHive.Machine, ArpView.Registry64, "7-Zip")]
    public void WinGetLocalIdentifiersNameTheirAppsAndFeaturesEntry(string localId, ArpHive hive, ArpView view, string key)
    {
        Assert.Equal(new ArpInstalledEntry(hive, view, key), WinGetInstalledEntry.FromLocalId(localId));
    }

    [Fact]
    public void WinGetMsixLocalIdentifiersNameTheirPackageFamily()
    {
        const string fullName = "Microsoft.VisualStudioCode_1.0.140.0_neutral__8wekyb3d8bbwe";
        var expected = new MsixInstalledEntry("Microsoft.VisualStudioCode_8wekyb3d8bbwe", fullName);

        Assert.Equal(expected, WinGetInstalledEntry.FromLocalId(@"MSIX\" + fullName));
        Assert.Equal(expected, WinGetInstalledEntry.FromLocalId(@"MSIX\" + fullName, ["Microsoft.VisualStudioCode_8wekyb3d8bbwe"]));
        Assert.Null(WinGetInstalledEntry.FromLocalId(@"MSIX\" + fullName, ["Contoso.Other_8wekyb3d8bbwe"]));
        Assert.Null(WinGetInstalledEntry.FromLocalId("MSIX\\Contoso.App_1.0.0.0_neutral__8we\0kyb3d8bbwe"));
    }

    [Fact]
    public void WinGetAsksForFamilyNamesOnlyForMsixIdentifiers()
    {
        int reads = 0;
        IReadOnlyList<string> Read() { reads++; return ["Microsoft.VisualStudioCode_8wekyb3d8bbwe"]; }

        Assert.Null(NativeWinGetHelper.ReadMsixFamilyNames(@"ARP\Machine\X64\Git_is1", Read));
        Assert.Null(NativeWinGetHelper.ReadMsixFamilyNames(null, Read));
        Assert.Equal(0, reads);
        Assert.Equal(
            ["Microsoft.VisualStudioCode_8wekyb3d8bbwe"],
            NativeWinGetHelper.ReadMsixFamilyNames(@"MSIX\Microsoft.VisualStudioCode_1.0.140.0_neutral__8wekyb3d8bbwe", Read));
        // A failed read loses the cross-check, not the row.
        Assert.Null(NativeWinGetHelper.ReadMsixFamilyNames(
            @"MSIX\Microsoft.VisualStudioCode_1.0.140.0_neutral__8wekyb3d8bbwe",
            () => throw new System.Runtime.InteropServices.COMException("server gone")));
    }

    [Fact]
    public void WinGetInstallLocationsAreReadFromTheEntryRatherThanTheComServer()
    {
        // GetMetadata(InstalledLocation) crashes WinGet's COM server before 1.11 when the value is
        // absent (microsoft/winget-cli#5349); the entry's own key is read instead.
        string root = $@"Software\UniGetUI.Tests\{Guid.NewGuid():N}";
        try
        {
            using (var withLocation = Registry.CurrentUser.CreateSubKey($@"{root}\SomeTool_is1"))
                withLocation.SetValue("InstallLocation", @"C:\Users\Test\AppData\Local\Programs\SomeTool");
            using (Registry.CurrentUser.CreateSubKey($@"{root}\NoLocation_is1")) { }

            Assert.Equal(
                @"C:\Users\Test\AppData\Local\Programs\SomeTool",
                WinGetInstalledEntry.ReadInstallLocation(new ArpInstalledEntry(ArpHive.User, ArpView.Registry64, "SomeTool_is1"), root)
            );
            Assert.Null(WinGetInstalledEntry.ReadInstallLocation(new ArpInstalledEntry(ArpHive.User, ArpView.Registry64, "NoLocation_is1"), root));
            Assert.Null(WinGetInstalledEntry.ReadInstallLocation(new ArpInstalledEntry(ArpHive.User, ArpView.Registry64, "Missing_is1"), root));
            Assert.Null(WinGetInstalledEntry.ReadInstallLocation(
                new MsixInstalledEntry("Microsoft.VisualStudioCode_8wekyb3d8bbwe", "Microsoft.VisualStudioCode_1.0.140.0_neutral__8wekyb3d8bbwe"), root));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Git.Git")]
    [InlineData(@"ARP\Machine\X64\")]
    [InlineData(@"ARP\Machine\X64\Outer\Inner")]
    [InlineData("ARP\\Machine\\X64\\Git\0_is1")]
    [InlineData(@"ARP\Everyone\X64\Git_is1")]
    [InlineData(@"ARP\Machine\Neutral\Git_is1")]
    [InlineData(@"ARP\Machine\Arm\Git_is1")]
    [InlineData(@"MSIX\NotAFullName")]
    public void OtherWinGetIdentifiersNameNoEntry(string? localId)
    {
        Assert.Null(WinGetInstalledEntry.FromLocalId(localId));
    }

    [Theory]
    [InlineData(@"ARP\Machine\X86\Steam App 1536610", LocalSourceKind.Steam)]
    [InlineData(@"ARP\User\X64\Uplay Install 4311", LocalSourceKind.Ubisoft)]
    [InlineData(@"ARP\Machine\X86\1207658924_is1", LocalSourceKind.Gog)]
    public void GetLauncherGameSourceRecognizesLauncherGameEntries(
        string localId,
        LocalSourceKind expectedSourceKind
    )
    {
        var manager = new WinGet();

        Assert.Same(GetExpectedSource(manager, expectedSourceKind), manager.GetLauncherGameSource(localId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"ARP\Machine\X86\Steam")]
    [InlineData(@"ARP\Machine\X86\Uplay")]
    [InlineData(@"ARP\Machine\X64\{12345678-1234-1234-1234-123456789ABC}")]
    [InlineData(@"ARP\Machine\X64\Contoso Tool_is1")]
    public void GetLauncherGameSourceIgnoresOtherEntries(string? localId)
    {
        Assert.Null(new WinGet().GetLauncherGameSource(localId));
    }

    [Fact]
    public void GetCliToolPreferenceUsesEnvironmentBeforeSettings()
    {
        var preference = WinGet.GetCliToolPreference(
            name => name == WinGet.CliToolPreferenceEnvironmentVariable ? "pinget" : null,
            key => key == Settings.K.WinGetCliToolPreference ? "winget" : ""
        );

        Assert.Equal(WinGetCliToolPreference.BundledPinget, preference);
    }

    [Fact]
    public void GetCliToolPreferenceFallsBackToSettings()
    {
        var preference = WinGet.GetCliToolPreference(
            static _ => null,
            key => key == Settings.K.WinGetCliToolPreference ? "pinget" : ""
        );

        Assert.Equal(WinGetCliToolPreference.BundledPinget, preference);
    }

    [Theory]
    [InlineData("default", 0)]
    [InlineData("winget", 1)]
    [InlineData("pinget", 2)]
    public void GetCliToolPreferenceAcceptsSupportedValues(
        string value,
        int expectedPreference
    )
    {
        var preference = WinGet.GetCliToolPreference(
            static _ => null,
            key => key == Settings.K.WinGetCliToolPreference ? value : ""
        );

        Assert.Equal((WinGetCliToolPreference)expectedPreference, preference);
    }

    [Theory]
    [InlineData(@"C:\Program Files\UniGetUI\pinget.exe", 1)]
    [InlineData(@"C:\Tools\pinget.exe", 1)]
    [InlineData(@"C:\WindowsApps\winget.exe", 0)]
    [InlineData(
        @"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.29.290.0_x64__8wekyb3d8bbwe\winget.exe",
        0
    )]
    public void GetCliToolKindRecognizesPingetExecutableName(
        string executablePath,
        int expectedKind
    )
    {
        Assert.Equal((WinGetCliToolKind)expectedKind, WinGet.GetCliToolKind(executablePath));
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("system")]
    [InlineData("bundled-pinget")]
    [InlineData("pinget-only")]
    public void GetCliToolPreferenceIgnoresUnsupportedValues(string value)
    {
        var preference = WinGet.GetCliToolPreference(
            static _ => null,
            key => key == Settings.K.WinGetCliToolPreference ? value : ""
        );

        Assert.Equal(WinGetCliToolPreference.Default, preference);
    }

    [Fact]
    public void GetComApiPolicyUsesEnvironmentBeforeSettings()
    {
        var policy = WinGet.GetComApiPolicy(
            name => name == WinGet.ComApiPolicyEnvironmentVariable ? "disabled" : null,
            key => key == Settings.K.WinGetComApiPolicy ? "enabled" : ""
        );

        Assert.Equal(WinGetComApiPolicy.Disabled, policy);
    }

    [Fact]
    public void GetComApiPolicyAcceptsDefaultValue()
    {
        var policy = WinGet.GetComApiPolicy(
            static _ => null,
            key => key == Settings.K.WinGetComApiPolicy ? "default" : ""
        );

        Assert.Equal(WinGetComApiPolicy.Default, policy);
    }

    [Fact]
    public void ShouldUseWinGetComApiAllowsSystemCliToolWhenPolicyAllowsComApi()
    {
        Assert.True(
            WinGet.ShouldUseWinGetComApi(
                WinGetCliToolKind.SystemWinGet,
                WinGetComApiPolicy.Default
            )
        );
        Assert.True(
            WinGet.ShouldUseWinGetComApi(
                WinGetCliToolKind.SystemWinGet,
                WinGetComApiPolicy.Enabled
            )
        );
    }

    [Fact]
    public void ShouldUseWinGetComApiCanDisableComForSystemCliTool()
    {
        Assert.False(
            WinGet.ShouldUseWinGetComApi(
                WinGetCliToolKind.SystemWinGet,
                WinGetComApiPolicy.Disabled
            )
        );
    }

    [Fact]
    public void ShouldUseWinGetComApiNeverUsesComForBundledPingetCliTool()
    {
        Assert.False(
            WinGet.ShouldUseWinGetComApi(
                WinGetCliToolKind.BundledPinget,
                WinGetComApiPolicy.Default
            )
        );
        Assert.False(
            WinGet.ShouldUseWinGetComApi(
                WinGetCliToolKind.BundledPinget,
                WinGetComApiPolicy.Enabled
            )
        );
    }

    [Fact]
    public void CreateCliHelperForSelectedCliToolUsesExplicitExecutablePath()
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);

        IWinGetManagerHelper helper = manager.CreateCliHelperForSelectedCliTool(
            @"C:\WindowsApps\winget.exe"
        );

        var pathField = typeof(WinGetCliHelper).GetField(
            "_cliExecutablePath",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
        );

        Assert.NotNull(pathField);
        Assert.Equal(@"C:\WindowsApps\winget.exe", pathField.GetValue(helper));
    }

    [Fact]
    public void NativeWinGetHelperUsesSystemCliFallbackForInstalledPackagesWhenCompositeCatalogFails()
    {
        var manager = new TestableWinGet();
        var expectedPackage = new PackageBuilder()
            .WithManager(manager)
            .WithName("Contoso Tool")
            .WithId("Contoso.Tool")
            .WithVersion("1.2.3")
            .Build();
        var systemCliFallbackHelper = new TestWinGetManagerHelper
        {
            GetInstalledPackagesHandler = () => [expectedPackage],
        };
        var helper = new NativeWinGetHelper(
            manager,
            systemCliHelperFactory: _ => systemCliFallbackHelper,
            skipInitialization: true,
            localPackagesProvider: () =>
                throw new InvalidOperationException("WinGet: Failed to connect to composite catalog.")
        );

        var packages = helper.GetInstalledPackages_UnSafe();

        PackageAssert.Matches(Assert.Single(packages), "Contoso Tool", "Contoso.Tool", "1.2.3");
    }

    [Fact]
    public void NativeWinGetHelperUsesSystemCliFallbackForUpdatesWhenCompositeCatalogFails()
    {
        var manager = new TestableWinGet();
        var expectedPackage = new PackageBuilder()
            .WithManager(manager)
            .WithName("Contoso Tool")
            .WithId("Contoso.Tool")
            .WithVersion("1.2.3")
            .WithNewVersion("2.0.0")
            .Build();
        var systemCliFallbackHelper = new TestWinGetManagerHelper
        {
            GetAvailableUpdatesHandler = () => [expectedPackage],
        };
        var helper = new NativeWinGetHelper(
            manager,
            systemCliHelperFactory: _ => systemCliFallbackHelper,
            skipInitialization: true,
            localPackagesProvider: () =>
                throw new InvalidOperationException("WinGet: Failed to connect to composite catalog.")
        );

        var packages = helper.GetAvailableUpdates_UnSafe();

        var package = Assert.Single(packages);
        Assert.Equal("Contoso.Tool", package.Id);
        Assert.Equal("2.0.0", package.NewVersionString);
    }

    [Fact]
    public void NativeWinGetHelperTakesANewCatalogSnapshotAfterTheSourceIndexIsRefreshed()
    {
        WinGet.MarkSourceIndexRefreshed();
        int snapshots = 0;
        var helper = new NativeWinGetHelper(
            new TestableWinGet(),
            systemCliHelperFactory: null,
            skipInitialization: true,
            localPackagesProvider: () =>
            {
                snapshots++;
                return [];
            }
        );

        helper.GetInstalledPackages_UnSafe();
        Assert.Equal(1, snapshots);

        WinGet.MarkSourceIndexRefreshed();
        helper.GetAvailableUpdates_UnSafe();

        Assert.Equal(2, snapshots);
    }

    [Fact]
    public void NativeWinGetHelperReusesTheCatalogSnapshotWhileTheSourceIndexIsUnchanged()
    {
        WinGet.MarkSourceIndexRefreshed();
        int snapshots = 0;
        var helper = new NativeWinGetHelper(
            new TestableWinGet(),
            systemCliHelperFactory: null,
            skipInitialization: true,
            localPackagesProvider: () =>
            {
                snapshots++;
                return [];
            }
        );

        helper.GetInstalledPackages_UnSafe();
        helper.GetAvailableUpdates_UnSafe();
        helper.GetAvailableUpdates_UnSafe();

        Assert.Equal(1, snapshots);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeWinGetListingOnlyCallsDoNotReuseAnEarlierSnapshot(bool updates)
    {
        WinGet.MarkSourceIndexRefreshed();
        int snapshots = 0;
        var helper = new NativeWinGetHelper(
            new TestableWinGet(),
            systemCliHelperFactory: null,
            skipInitialization: true,
            localPackagesProvider: () =>
            {
                snapshots++;
                return [];
            }
        );
        Func<IReadOnlyList<Package>> list = updates
            ? helper.GetAvailableUpdates_UnSafe
            : helper.GetInstalledPackages_UnSafe;

        Assert.Empty(list());
        using var scope = PackageListingScope.EnterListingOnly();
        Assert.Empty(list());
        Assert.Empty(list());

        Assert.Equal(3, snapshots);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeWinGetSkippedPackagesMarkTheListingIncompleteWithoutCliFallback(bool updates)
    {
        WinGet.MarkSourceIndexRefreshed();
        int fallbacks = 0;
        var helper = new NativeWinGetHelper(
            new TestableWinGet(),
            systemCliHelperFactory: _ =>
            {
                fallbacks++;
                throw new InvalidOperationException("A skipped row must not trigger CLI recovery.");
            },
            skipInitialization: true,
            localPackagesProvider: () => [null!, null!]
        );
        Func<IReadOnlyList<Package>> list = updates
            ? helper.GetAvailableUpdates_UnSafe
            : helper.GetInstalledPackages_UnSafe;
        List<Exception> failures = [];

        using var tracking = PackageListingScope.TrackFailures(failures.Add);
        Assert.Empty(list());
        Assert.Equal(2, failures.Count);
        Assert.All(failures, error => Assert.IsType<NullReferenceException>(error));

        failures.Clear();
        using var scope = PackageListingScope.EnterListingOnly();
        var failure = Assert.Throws<NullReferenceException>(() => list());
        Assert.Same(failure, Assert.Single(failures));
        Assert.Equal(0, fallbacks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeWinGetSuccessfulCatalogFallbackReplaysIncompleteStateForEveryListing(bool skipUnavailableCatalog)
    {
        WinGet.MarkSourceIndexRefreshed();
        int snapshots = 0;
        int cliFallbacks = 0;
        List<string> attempts = [];
        var helper = new NativeWinGetHelper(
            new TestableWinGet(),
            systemCliHelperFactory: _ =>
            {
                cliFallbacks++;
                throw new InvalidOperationException("An omitted catalog must not trigger CLI recovery.");
            },
            skipInitialization: true,
            localPackagesProvider: () =>
            {
                snapshots++;
                string[] configuredCatalogs = skipUnavailableCatalog ? ["offline", "winget"] : ["winget"];
                var catalogs = NativeWinGetHelper.SelectReachableCatalogs(
                    configuredCatalogs,
                    static catalog => catalog,
                    static catalog => catalog != "offline"
                );
                bool found = NativeWinGetHelper.FindWithFallbacks(
                    catalogs,
                    static _ => false,
                    static catalog => catalog,
                    selected =>
                    {
                        attempts.Add(selected.Count == 0 ? "(installed)" : string.Join("+", selected));
                        return selected.Count == 0;
                    },
                    static result => result
                );
                Assert.True(found);
                return [];
            }
        );
        int expectedFailures = skipUnavailableCatalog ? 2 : 1;
        List<Exception> firstFailures = [];
        using (PackageListingScope.TrackFailures(firstFailures.Add))
            Assert.Empty(helper.GetInstalledPackages_UnSafe());
        Assert.Equal(expectedFailures, firstFailures.Count);
        Assert.Equal(["winget", "(installed)"], attempts);

        List<Exception> cachedFailures = [];
        using (PackageListingScope.TrackFailures(cachedFailures.Add))
            Assert.Empty(helper.GetAvailableUpdates_UnSafe());
        Assert.Equal(firstFailures, cachedFailures);
        Assert.Equal(1, snapshots);
        Assert.Equal(["winget", "(installed)"], attempts);

        List<Exception> strictFailures = [];
        using var tracking = PackageListingScope.TrackFailures(strictFailures.Add);
        using var scope = PackageListingScope.EnterListingOnly();
        var failure = Assert.ThrowsAny<InvalidOperationException>(helper.GetAvailableUpdates_UnSafe);
        Assert.Same(failure, Assert.Single(strictFailures));
        Assert.Equal(skipUnavailableCatalog, failure is ListingSourceUnavailableException);
        Assert.Equal(2, snapshots);
        Assert.Equal(skipUnavailableCatalog ? 2 : 3, attempts.Count);
        Assert.Equal(0, cliFallbacks);
    }

    [Fact]
    public void NativeWinGetUnavailableCatalogKeepsNormalCliFallbackButFailsListingOnly()
    {
        var manager = new TestableWinGet();
        var expectedPackage = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.2.3")
            .Build();
        int cliListings = 0;
        var fallback = new TestWinGetManagerHelper
        {
            GetInstalledPackagesHandler = () =>
            {
                cliListings++;
                return [expectedPackage];
            },
        };
        var helper = new NativeWinGetHelper(
            manager,
            systemCliHelperFactory: _ => fallback,
            skipInitialization: true,
            localPackagesProvider: () =>
            {
                NativeWinGetHelper.SelectReachableCatalogs(
                    ["offline"],
                    static catalog => catalog,
                    static _ => false
                );
                return [];
            }
        );
        List<Exception> failures = [];
        using var tracking = PackageListingScope.TrackFailures(failures.Add);
        Assert.Same(expectedPackage, Assert.Single(helper.GetInstalledPackages_UnSafe()));
        var skipped = Assert.IsType<ListingSourceUnavailableException>(Assert.Single(failures));
        Assert.Equal("offline", skipped.SourceName);

        failures.Clear();
        using var scope = PackageListingScope.EnterListingOnly();
        var failure = Assert.Throws<ListingSourceUnavailableException>(helper.GetInstalledPackages_UnSafe);
        Assert.Same(failure, Assert.Single(failures));
        Assert.Equal(1, cliListings);
    }

    [Fact]
    public void NativeWinGetHelperTakesAFreshSnapshotOnceTheInstalledPackagesAreInvalidated()
    {
        WinGet.MarkSourceIndexRefreshed();
        var manager = new TestableWinGet();
        int snapshots = 0;
        var helper = new NativeWinGetHelper(
            manager,
            systemCliHelperFactory: null,
            skipInitialization: true,
            localPackagesProvider: () =>
            {
                snapshots++;
                return [];
            }
        );

        helper.GetInstalledPackages_UnSafe();
        manager.InvalidateInstalledPackages();
        helper.GetInstalledPackages_UnSafe();
        helper.GetAvailableUpdates_UnSafe();

        Assert.Equal(2, snapshots);
    }

    [Fact]
    public void RefreshPackageIndexesAdvancesTheSourceIndexGenerationWhenTheCliCallFails()
    {
        var manager = new TestableWinGet();
        long generationBefore = WinGet.SourceIndexGeneration;

        Assert.ThrowsAny<Exception>(manager.RefreshPackageIndexes);

        Assert.NotEqual(generationBefore, WinGet.SourceIndexGeneration);
    }

    [Fact]
    public void NativeWinGetHelperSelectReachableCatalogsSkipsUnavailableSources()
    {
        var reachableCatalogs = NativeWinGetHelper.SelectReachableCatalogs(
            ["winget", "offline", "msstore"],
            static catalog => catalog,
            static catalog => catalog != "offline"
        );

        Assert.Equal(["winget", "msstore"], reachableCatalogs);
    }

    [Fact]
    public void NativeWinGetHelperSelectReachableCatalogsThrowsWhenAllSourcesAreUnavailable()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            NativeWinGetHelper.SelectReachableCatalogs(
                ["offline-a", "offline-b"],
                static catalog => catalog,
                static _ => false
            )
        );

        Assert.Equal("WinGet: Failed to connect to composite catalog.", exception.Message);
    }

    [Theory]
    [InlineData("msstore,winget", "", "msstore+winget|winget|(installed)")]
    [InlineData("winget", "", "winget|(installed)")]
    [InlineData("msstore", "", "msstore|(installed)")]
    [InlineData("msstore,winget", "winget", "msstore+winget|winget")]
    [InlineData("msstore,winget", "msstore+winget", "msstore+winget")]
    [InlineData("msstore,winget", "none", "msstore+winget|winget|(installed)")]
    public void NativeWinGetHelperFallsBackToTheInstalledCatalogAlone(
        string catalogList,
        string succeedsWith,
        string expectedAttempts
    )
    {
        List<string> attempts = [];
        List<string> retries = [];
        List<Exception> failures = [];
        string[] catalogs = catalogList.Split(',');

        using var tracking = PackageListingScope.TrackFailures(failures.Add);
        string result = NativeWinGetHelper.FindWithFallbacks(
            catalogs,
            static catalog => catalog == "msstore",
            static catalog => catalog,
            selected =>
            {
                string attempt = selected.Count == 0 ? "(installed)" : string.Join("+", selected);
                attempts.Add(attempt);
                return attempt;
            },
            attempt => attempt == succeedsWith || (succeedsWith == "" && attempt == "(installed)"),
            (_, next) => retries.Add(next)
        );

        Assert.Equal(expectedAttempts, string.Join("|", attempts));
        Assert.Equal(attempts[^1], result);
        Assert.Equal(attempts.Count - 1, retries.Count);
        Assert.Equal(retries.Count, failures.Count);
        if (failures.Count > 0 && catalogs.Contains("msstore"))
        {
            var omitted = Assert.IsType<ListingSourceUnavailableException>(failures[0]);
            Assert.Equal("msstore", omitted.SourceName);
        }
        Assert.All(failures.Skip(catalogs.Contains("msstore") ? 1 : 0), Assert.IsNotType<ListingSourceUnavailableException>);
    }

    [Theory]
    [InlineData("Microsoft.Rest", true)]
    [InlineData("microsoft.rest", true)]
    [InlineData("Microsoft.PreIndexed.Package", false)]
    [InlineData("Microsoft.Test.Configurable", false)]
    [InlineData(null, false)]
    public void NativeWinGetHelperTreatsOnlyRestCatalogsAsOnlineOnly(string? type, bool onlineOnly)
    {
        Assert.Equal(onlineOnly, NativeWinGetHelper.IsOnlineOnlyCatalogType(type));
    }

    [Fact]
    public void NativeWinGetHelperReportsEveryCatalogItLeavesOutEvenIfItsTypeCannotBeReadAgain()
    {
        List<Exception> failures = [];
        List<string> attempts = [];
        int typeReads = 0;

        using var tracking = PackageListingScope.TrackFailures(failures.Add);
        bool found = NativeWinGetHelper.FindWithFallbacks(
            ["msstore", "winget"],
            catalog => catalog == "msstore" && ++typeReads == 1,
            static catalog => catalog,
            selected =>
            {
                attempts.Add(string.Join("+", selected));
                return !selected.Contains("msstore");
            },
            static result => result
        );

        Assert.True(found);
        Assert.Equal(["msstore+winget", "winget"], attempts);
        var omitted = Assert.IsType<ListingSourceUnavailableException>(Assert.Single(failures));
        Assert.Equal("msstore", omitted.SourceName);
    }

    [Fact]
    public void NativeWinGetHelperDescribesACatalogWhoseNameCannotBeRead()
    {
        Assert.Equal("msstore", NativeWinGetHelper.DescribeCatalog(() => "msstore"));
        Assert.Equal("<unknown catalog>", NativeWinGetHelper.DescribeCatalog(() => null));
        Assert.Equal(
            "<unknown catalog>",
            NativeWinGetHelper.DescribeCatalog(() => throw new System.Runtime.InteropServices.COMException("disconnected", unchecked((int)0x80010108)))
        );
    }

    [Fact]
    public void AttemptFastRepairKeepsNativeHelperWhileLocalPackageEnumerationIsStillRunning()
    {
        var manager = new TestableWinGet();
        var helper = new NativeWinGetHelper(
            manager,
            systemCliHelperFactory: null,
            skipInitialization: true,
            localPackagesProvider: null
        );
        helper.SetLocalPackageQueryInProgressForTesting(true);
        WinGetHelper.Instance = helper;

        manager.AttemptFastRepair();

        Assert.Same(helper, WinGetHelper.Instance);
    }

    [Fact]
    public void PingetPackageDetailsProviderMapsShowResultToPackageDetails()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithName("Contoso Tool")
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .Build();
        var details = new PackageDetails(package);
        PackageQuery? capturedQuery = null;
        var provider = new PingetPackageDetailsProvider(
            query =>
            {
                capturedQuery = query;
                return CreatePingetShowResult();
            },
            installerSizeResolver: _ => 1234
        );

        provider.LoadPackageDetails(details, new TestNativeTaskLogger());

        Assert.NotNull(capturedQuery);
        Assert.Equal("Contoso.Tool", capturedQuery.Id);
        Assert.Equal("winget", capturedQuery.Source);
        Assert.True(capturedQuery.Exact);
        Assert.Equal("https://example.test/installer.exe", details.InstallerUrl?.ToString());
        Assert.Equal("ABC123", details.InstallerHash);
        Assert.Equal("exe", details.InstallerType);
        Assert.Equal("2026-04-27", details.UpdateDate);
        Assert.Equal(1234, details.InstallerSize);
        Assert.Contains(details.Dependencies, dependency =>
            dependency.Name == "Contoso.Dependency" && dependency.Version == "2.0"
        );
        Assert.Contains("utility", details.Tags);
    }

    [Fact]
    public void PingetPackageDetailsProviderSelectsTheInstallerOfTheConfiguredScope()
    {
        var details = new PackageDetails(CreateContosoToolPackage());
        List<PackageQuery> queries = [];
        var provider = new PingetPackageDetailsProvider(
            query =>
            {
                queries.Add(query);
                return CreateScopedPingetShowResult(query.InstallScope);
            },
            installerSizeResolver: _ => 1234,
            installerPreferenceResolver: _ => new(PackageScope.Machine, Architecture.x64)
        );

        provider.LoadPackageDetails(details, new TestNativeTaskLogger());

        PackageQuery query = Assert.Single(queries);
        Assert.Equal(PackageScope.Machine, query.InstallScope);
        Assert.Equal(Architecture.x64, query.InstallerArchitecture);
        Assert.Equal("https://example.test/machine.exe", details.InstallerUrl?.ToString());
    }

    [Fact]
    public void PingetPackageDetailsProviderRetriesWithoutPreferenceWhenItExcludesEveryInstaller()
    {
        var details = new PackageDetails(CreateContosoToolPackage());
        List<PackageQuery> queries = [];
        var provider = new PingetPackageDetailsProvider(
            query =>
            {
                queries.Add(query);
                ShowResult result = CreateScopedPingetShowResult(null, [PackageScope.User]);
                return query.InstallScope is null
                    ? result
                    : result with { SelectedInstaller = null };
            },
            installerSizeResolver: _ => 1234,
            installerPreferenceResolver: _ => new(PackageScope.Machine, Architecture.x64)
        );

        provider.LoadPackageDetails(details, new TestNativeTaskLogger());

        Assert.Equal(2, queries.Count);
        Assert.Null(queries[1].InstallScope);
        Assert.Null(queries[1].InstallerArchitecture);
        Assert.Equal("https://example.test/user.exe", details.InstallerUrl?.ToString());
    }

    [Fact]
    public void PingetPackageDetailsProviderDoesNotRetryWhenThePreferenceExcludedNothing()
    {
        var details = new PackageDetails(CreateContosoToolPackage());
        int lookups = 0;
        var provider = new PingetPackageDetailsProvider(
            _ =>
            {
                lookups++;
                return CreatePingetShowResult() with { SelectedInstaller = null };
            },
            installerSizeResolver: _ => 1234,
            installerPreferenceResolver: _ => new(PackageScope.Machine, Architecture.x64)
        );

        provider.LoadPackageDetails(details, new TestNativeTaskLogger());

        Assert.Equal(1, lookups);
    }

    [Theory]
    [InlineData(PackageScope.Machine, Architecture.x64, "https://example.test/x64-machine.exe")]
    [InlineData(PackageScope.User, Architecture.x64, "https://example.test/x64-user.exe")]
    [InlineData(PackageScope.Machine, Architecture.arm64, "https://example.test/arm64-machine.exe")]
    public void PingetCliPackageDetailsProviderSelectsTheInstallerOfTheConfiguredPreference(
        string scope,
        string architecture,
        string expectedUrl
    )
    {
        var details = new PackageDetails(CreateContosoToolPackage());
        const string manifestJson = """
            {
              "PackageIdentifier": "Contoso.Tool",
              "Installers": [
                { "Architecture": "x64", "Scope": "user", "InstallerUrl": "https://example.test/x64-user.exe" },
                { "Architecture": "arm64", "Scope": "machine", "InstallerUrl": "https://example.test/arm64-machine.exe" },
                { "Architecture": "x64", "Scope": "machine", "InstallerUrl": "https://example.test/x64-machine.exe" }
              ]
            }
            """;

        PingetCliPackageDetailsProvider.ApplyManifestJson(
            details,
            manifestJson,
            new InstallerPreference(scope, architecture),
            installerSizeResolver: _ => 0
        );

        Assert.Equal(expectedUrl, details.InstallerUrl?.ToString());
    }

    [Fact]
    public void PingetCliPackageDetailsProviderTreatsAnInstallerWithoutScopeAsMatching()
    {
        var details = new PackageDetails(CreateContosoToolPackage());
        const string manifestJson = """
            {
              "PackageIdentifier": "Contoso.Tool",
              "Installers": [
                { "Architecture": "x64", "InstallerUrl": "https://example.test/x64-any.exe" },
                { "Architecture": "arm64", "Scope": "machine", "InstallerUrl": "https://example.test/arm64-machine.exe" }
              ]
            }
            """;

        PingetCliPackageDetailsProvider.ApplyManifestJson(
            details,
            manifestJson,
            new InstallerPreference(PackageScope.Machine, Architecture.x64),
            installerSizeResolver: _ => 0
        );

        Assert.Equal("https://example.test/x64-any.exe", details.InstallerUrl?.ToString());
    }

    [Fact]
    public void PingetCliPackageDetailsProviderFallsBackWhenThePreferenceExcludesEveryInstaller()
    {
        var details = new PackageDetails(CreateContosoToolPackage());
        const string manifestJson = """
            {
              "PackageIdentifier": "Contoso.Tool",
              "Installers": [
                { "Architecture": "x64", "Scope": "user", "InstallerUrl": "https://example.test/x64-user.exe" }
              ]
            }
            """;

        PingetCliPackageDetailsProvider.ApplyManifestJson(
            details,
            manifestJson,
            new InstallerPreference(PackageScope.Machine, Architecture.x86),
            installerSizeResolver: _ => 0
        );

        Assert.Equal("https://example.test/x64-user.exe", details.InstallerUrl?.ToString());
    }

    [Fact]
    public void PingetCliPackageDetailsProviderReadsPingetOutputAsUtf8()
    {
        ProcessStartInfo startInfo = PingetCliPackageDetailsProvider.CreatePingetStartInfo(
            "pinget.exe",
            ["show", "--id", "Contoso.Tool", "--output", "json"]
        );

        Assert.Equal(System.Text.Encoding.UTF8, startInfo.StandardOutputEncoding);
        Assert.Equal(System.Text.Encoding.UTF8, startInfo.StandardErrorEncoding);
        Assert.Equal(
            ["show", "--id", "Contoso.Tool", "--output", "json"],
            startInfo.ArgumentList
        );
    }

    [Fact]
    public void PingetCliPackageDetailsProviderDecodesUtf8ProcessOutputWithoutMojibake()
    {
        const string text = "Müller — Straße äö";
        string file = Path.Combine(_testRoot, "utf8-output.txt");
        File.WriteAllBytes(file, new System.Text.UTF8Encoding(false).GetBytes(text));

        ProcessStartInfo startInfo = PingetCliPackageDetailsProvider.CreatePingetStartInfo(
            "cmd.exe",
            ["/d", "/c", "type", file]
        );
        using Process process = Process.Start(startInfo)!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        Assert.Equal(text, output);
    }

    [Fact]
    public void PingetCliPackageDetailsProviderResolvesTheManifestRootScope()
    {
        var details = new PackageDetails(CreateContosoToolPackage());
        const string manifestJson = """
            {
              "PackageIdentifier": "Contoso.Tool",
              "Scope": "user",
              "Installers": [
                { "Architecture": "x64", "InstallerUrl": "https://example.test/x64-inherited-user.exe" },
                { "Architecture": "x64", "Scope": "machine", "InstallerUrl": "https://example.test/x64-machine.exe" }
              ]
            }
            """;

        PingetCliPackageDetailsProvider.ApplyManifestJson(
            details,
            manifestJson,
            new InstallerPreference(PackageScope.Machine, Architecture.x64),
            installerSizeResolver: _ => 0
        );

        Assert.Equal("https://example.test/x64-machine.exe", details.InstallerUrl?.ToString());
    }

    [Fact]
    public void PingetCliPackageDetailsProviderSkipsInstallersThatNeedANewerWindows()
    {
        var details = new PackageDetails(CreateContosoToolPackage());
        const string manifestJson = """
            {
              "PackageIdentifier": "Contoso.Tool",
              "Installers": [
                { "Architecture": "x86", "InstallerUrl": "https://example.test/x86.exe" },
                { "Architecture": "x64", "MinimumOSVersion": "99.0.0.0", "InstallerUrl": "https://example.test/x64-future.exe" }
              ]
            }
            """;

        PingetCliPackageDetailsProvider.ApplyManifestJson(
            details,
            manifestJson,
            installerSizeResolver: _ => 0
        );

        Assert.Equal("https://example.test/x86.exe", details.InstallerUrl?.ToString());
    }

    [Fact]
    public void PingetCliPackageDetailsProviderSkipsInstallersForAnotherPlatform()
    {
        var details = new PackageDetails(CreateContosoToolPackage());
        const string manifestJson = """
            {
              "PackageIdentifier": "Contoso.Tool",
              "Installers": [
                { "Architecture": "x64", "Platform": ["Windows.Universal"], "InstallerUrl": "https://example.test/universal.exe" },
                { "Architecture": "x64", "Platform": ["Windows.Desktop"], "InstallerUrl": "https://example.test/desktop.exe" }
              ]
            }
            """;

        PingetCliPackageDetailsProvider.ApplyManifestJson(
            details,
            manifestJson,
            new InstallerPreference(null, Architecture.x64),
            installerSizeResolver: _ => 0
        );

        Assert.Equal("https://example.test/desktop.exe", details.InstallerUrl?.ToString());
    }

    [Theory]
    [InlineData("10.0.19045.0", "10.0.22000.0", false)]
    [InlineData("10.0.22631.0", "10.0.22000.0", true)]
    [InlineData("10.0.19045.0", null, true)]
    [InlineData("10.0.19045.0", "10.0.19045", true)]
    public void MatchesCurrentOsVersionComparesNumerically(
        string currentOsVersion,
        string? minimumOsVersion,
        bool expected
    )
    {
        Assert.Equal(
            expected,
            PingetPackageDetailsProvider.MatchesCurrentOsVersion(minimumOsVersion, currentOsVersion)
        );
    }

    [Theory]
    [InlineData("Contoso Tool 32-bit", "Contoso.Tool", false, Architecture.x64)]
    [InlineData("Contoso Tool 32-bit", "Contoso.Tool", true, Architecture.x86)]
    [InlineData("Contoso Tool", "Contoso.Tool.x64", true, Architecture.x64)]
    [InlineData("Contoso Tool", "Contoso.Tool", true, Architecture.x64)]
    public void GetEffectiveArchitectureAppliesTheUpdateOverrideOnlyForUpdates(
        string name,
        string id,
        bool forUpdate,
        string expected
    )
    {
        var package = new PackageBuilder()
            .WithManager(new WinGet())
            .WithName(name)
            .WithId(id)
            .WithVersion("1.0.0")
            .Build();
        var options = new InstallOptions { Architecture = Architecture.x64 };

        Assert.Equal(
            expected,
            WinGetPkgOperationHelper.GetEffectiveArchitecture(package, options, forUpdate)
        );
    }

    [Theory]
    [InlineData(OperationType.Update, Architecture.x86)]
    [InlineData(OperationType.Install, Architecture.x64)]
    public void ApplyOperationOverridesForcesThePackageArchitectureOnlyOnUpdate(
        OperationType operation,
        string expected
    )
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithName("Contoso Tool 32-bit")
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .Build();
        var options = new InstallOptions { Architecture = Architecture.x64 };

        manager.OperationHelper.ApplyOperationOverrides(package, options, operation);

        Assert.Equal(expected, options.Architecture);
    }

    private static Package CreateContosoToolPackage() =>
        new PackageBuilder()
            .WithManager(new WinGet())
            .WithName("Contoso Tool")
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .Build();

    [Fact]
    public void TryGetInstallerUrlsCollectsEveryInstallerUrlWithoutDuplicates()
    {
        var package = CreatePingetQueryPackage();
        var urls = PingetPackageDetailsProvider.TryGetInstallerUrls(
            package,
            null,
            _ => CreatePingetShowResult(
                installerUrls:
                [
                    "https://example.test/tool-x64.exe",
                    "https://EXAMPLE.test/TOOL-X64.exe",
                    "",
                    "https://cdn.example.test/tool-arm64.exe",
                ]
            )
        );

        Assert.Equal(
            ["https://example.test/tool-x64.exe", "https://cdn.example.test/tool-arm64.exe"],
            urls
        );
    }

    [Fact]
    public void TryGetInstallerUrlsFallsBackToTheLatestManifestWhenTheVersionIsNotIndexed()
    {
        var package = CreatePingetQueryPackage();
        List<string?> requestedVersions = [];

        var urls = PingetPackageDetailsProvider.TryGetInstallerUrls(
            package,
            "9.9.9",
            query =>
            {
                requestedVersions.Add(query.Version);
                if (query.Version is not null)
                    throw new InvalidOperationException("version not found in index");

                return CreatePingetShowResult(installerUrls: ["https://example.test/latest.exe"]);
            }
        );

        Assert.Equal(["9.9.9", null], requestedVersions);
        Assert.Equal(["https://example.test/latest.exe"], urls);
    }

    [Fact]
    public void TryGetInstallerUrlsReturnsNullWhenTheManifestHasNoInstaller()
    {
        var package = CreatePingetQueryPackage();

        Assert.Null(
            PingetPackageDetailsProvider.TryGetInstallerUrls(
                package,
                null,
                _ => CreatePingetShowResult(installerUrls: [])
            )
        );
    }

    [Fact]
    public void TryGetInstallerHostsForVersionRejectsAManifestOfAnotherVersion()
    {
        var package = CreatePingetQueryPackage();

        Assert.Null(
            PingetPackageDetailsProvider.TryGetInstallerHostsForVersion(
                package,
                "9.9.9",
                _ => CreatePingetShowResult(installerUrls: ["https://example.test/latest.exe"])
            )
        );
    }

    [Fact]
    public void TryGetInstallerHostsForVersionFallsBackToTheTrimmedMsixVersion()
    {
        var package = CreatePingetQueryPackage();

        var hosts = PingetPackageDetailsProvider.TryGetInstallerHostsForVersion(
            package,
            "1.2.3.0",
            _ => CreatePingetShowResult(installerUrls: ["https://example.test/tool.msixbundle"])
        );

        Assert.NotNull(hosts);
        Assert.Equal(["example.test"], hosts.Order());
    }

    [Fact]
    public void TryGetInstallerHostsForVersionDoesNotRetryWhenThereIsNothingToTrim()
    {
        var package = CreatePingetQueryPackage();
        int lookups = 0;

        var hosts = PingetPackageDetailsProvider.TryGetInstallerHostsForVersion(
            package,
            "9.9.9",
            _ =>
            {
                lookups++;
                return CreatePingetShowResult(installerUrls: ["https://example.test/tool.exe"]);
            }
        );

        Assert.Null(hosts);
        Assert.Equal(1, lookups);
    }

    [Fact]
    public void InstalledVersionHostsStayTrustedAfterItsManifestMovesToAnArchiveHost()
    {
        var package = CreatePingetQueryPackage();

        WinGetPkgOperationHelper.RecordTrustedInstallerHosts(
            package,
            new WinGetPkgOperationHelper.PendingInstallerTrust("1.2.3", null, null),
            _ => CreatePingetShowResult(
                installerUrls:
                [
                    "https://download.example.test/tool-1.2.3.msi",
                    "https://mirror.thirdparty.test/tool-1.2.3-arm64.msi",
                ]
            )
        );

        Assert.True(WinGetPkgOperationHelper.InstallerHostsAreTrusted(package, Hosts("download.example.test")));
        Assert.False(WinGetPkgOperationHelper.InstallerHostsAreTrusted(package, Hosts("mirror.thirdparty.test")));
        Assert.False(WinGetPkgOperationHelper.InstallerHostsAreTrusted(package, Hosts("elsewhere.test")));

        var differentlyCased = new PackageBuilder()
            .WithManager(package.Manager)
            .WithId("contoso.tool")
            .WithVersion("1.2.3")
            .Build();
        Assert.True(
            WinGetPkgOperationHelper.InstallerHostsAreTrusted(differentlyCased, Hosts("download.example.test"))
        );
    }

    [Fact]
    public void ConcurrentTrustedInstallerHostRecordsAreAllKept()
    {
        var manager = new WinGet();
        var packages = Enumerable
            .Range(0, 40)
            .Select(i => new PackageBuilder().WithManager(manager).WithId($"Contoso.Parallel{i}").WithVersion("1.2.3").Build())
            .ToList();

        Parallel.ForEach(
            packages,
            package => WinGetPkgOperationHelper.RecordTrustedInstallerHosts(
                package,
                new WinGetPkgOperationHelper.PendingInstallerTrust("1.2.3", null, null),
                _ => CreatePingetShowResult(installerUrls: ["https://download.example.test/tool.msi"])
            )
        );

        Assert.All(
            packages,
            package => Assert.True(
                WinGetPkgOperationHelper.InstallerHostsAreTrusted(package, Hosts("download.example.test"))
            )
        );
    }

    [Fact]
    public void TrustedHostLookupAsksForTheScopeAndArchitectureThatWereInstalled()
    {
        var package = CreatePingetQueryPackage();
        PackageQuery? asked = null;

        WinGetPkgOperationHelper.RecordTrustedInstallerHosts(
            package,
            new WinGetPkgOperationHelper.PendingInstallerTrust("1.2.3", PackageScope.Machine, Architecture.x86),
            query =>
            {
                asked = query;
                return CreatePingetShowResult(installerUrls: ["https://download.example.test/tool-x86.msi"]);
            }
        );

        Assert.NotNull(asked);
        Assert.Equal(PackageScope.Machine, asked.InstallScope);
        Assert.Equal(Architecture.x86, asked.InstallerArchitecture);
    }

    [Theory]
    [InlineData(OperationType.Update, "", "2.0.0")]
    [InlineData(OperationType.Install, "", "2.0.0")]
    [InlineData(OperationType.Install, "1.5.0", "1.5.0")]
    public void ASuccessfulOperationTrustsTheVersionScopeAndArchitectureItRan(
        OperationType operation,
        string requestedVersion,
        string expectedVersion
    )
    {
        var (manager, package) = CreateTrustTestPackage($"Contoso.Trusted{operation}{requestedVersion}");
        var options = new InstallOptions
        {
            Version = requestedVersion,
            InstallationScope = PackageScope.Machine,
            Architecture = Architecture.x86,
        };

        var recorded = RecordTrustedHosts(() =>
        {
            manager.OperationHelper.GetParameters(package, options, operation);
            manager.OperationHelper.GetResult(package, operation, [], 0);
        });

        var trust = Assert.Single(recorded);
        Assert.Equal(expectedVersion, trust.Version);
        Assert.Equal(PackageScope.Machine, trust.Scope);
        Assert.Equal(Architecture.x86, trust.Architecture);
    }

    [Theory]
    [InlineData(0x8A15010Du)]
    [InlineData(0x8A15004Fu)]
    [InlineData(0x8A15010Eu)]
    [InlineData(0x8A15010Bu)]
    [InlineData(0x8A150101u)]
    public void AResultWhereNoInstallerCompletedTrustsNothing(uint returnCode)
    {
        var (manager, package) = CreateTrustTestPackage($"Contoso.NoInstall{returnCode:X}");

        var recorded = RecordTrustedHosts(() =>
        {
            manager.OperationHelper.GetParameters(package, new InstallOptions(), OperationType.Update);
            manager.OperationHelper.GetResult(package, OperationType.Update, [], unchecked((int)returnCode));
            manager.OperationHelper.GetResult(package, OperationType.Update, [], 0);
        });

        Assert.Empty(recorded);
    }

    [Fact]
    public void AnExplicitUpdateVersionIsTheOneTrustedAndRecordedAsUpgraded()
    {
        var (manager, package) = CreateTrustTestPackage("Contoso.ExplicitTarget");
        var options = new InstallOptions { SkipMajorUpdates = true, Version = "1.2.0", VersionIsExplicit = true };

        var recorded = RecordTrustedHosts(() =>
        {
            manager.OperationHelper.GetParameters(package, options, OperationType.Update);
            manager.OperationHelper.GetResult(package, OperationType.Update, [], 0);
        });

        Assert.Equal("1.2.0", Assert.Single(recorded).Version);
        Assert.Equal(
            "1.2.0",
            Settings.GetDictionaryItem<string, string>(Settings.K.WinGetAlreadyUpgradedPackages, package.Id)
        );
    }

    [Fact]
    public void ARebootToFinishTheInstallStillTrustsItsHost()
    {
        var (manager, package) = CreateTrustTestPackage("Contoso.RebootToFinish");

        var recorded = RecordTrustedHosts(() =>
        {
            manager.OperationHelper.GetParameters(package, new InstallOptions(), OperationType.Update);
            manager.OperationHelper.GetResult(package, OperationType.Update, [], unchecked((int)0x8A150109u));
        });

        Assert.Equal("2.0.0", Assert.Single(recorded).Version);
    }

    [Fact]
    public void AnOptionsPreviewDoesNotReplaceTheRunningOperationsTrust()
    {
        var (manager, package) = CreateTrustTestPackage("Contoso.Previewed");
        var running = new InstallOptions
        {
            Version = "1.5.0",
            InstallationScope = PackageScope.Machine,
            Architecture = Architecture.x86,
        };
        var previewed = new InstallOptions
        {
            Version = "1.6.0",
            InstallationScope = PackageScope.User,
            Architecture = Architecture.x64,
        };

        var recorded = RecordTrustedHosts(() =>
        {
            manager.OperationHelper.GetParameters(package, running, OperationType.Install);
            manager.OperationHelper.GetStandaloneParameters(package, previewed, OperationType.Install);
            manager.OperationHelper.GetResult(package, OperationType.Install, [], 0);
        });

        Assert.Equal(
            new WinGetPkgOperationHelper.PendingInstallerTrust("1.5.0", PackageScope.Machine, Architecture.x86),
            Assert.Single(recorded)
        );
    }

    [Fact]
    public void ASuccessWithoutLocallyBuiltParametersTrustsNothing()
    {
        var (manager, package) = CreateTrustTestPackage("Contoso.Brokered");

        var recorded = RecordTrustedHosts(
            () => manager.OperationHelper.GetResult(package, OperationType.Update, [], 0)
        );

        Assert.Empty(recorded);
    }

    [Theory]
    [InlineData(true, true, "", "1.5.0")]
    [InlineData(false, true, "", null)]
    [InlineData(true, false, "", null)]
    [InlineData(true, true, "1.2.0", "1.2.0")]
    public void AnUpdateTargetsAVersionOnlyWhenPinnedWhileMajorUpdatesAreSkipped(
        bool skipsMajorUpdates,
        bool pinnedWithinMajor,
        string requestedVersion,
        string? targetedVersion
    )
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId($"Contoso.Pinned{skipsMajorUpdates}{pinnedWithinMajor}{requestedVersion}")
            .WithVersion("1.0.0")
            .WithNewVersion("1.5.0")
            .Build();
        package.OverridenOptions.PinUpdateToNewVersion = pinnedWithinMajor;
        var options = new InstallOptions { SkipMajorUpdates = skipsMajorUpdates };
        if (requestedVersion.Length > 0)
        {
            options.Version = requestedVersion;
            options.VersionIsExplicit = true;
        }

        var parameters = RecordTrustedHostsParameters(manager, package, OperationType.Update, options);
        var standalone = manager.OperationHelper.GetStandaloneParameters(package, options, OperationType.Update);

        foreach (var built in new[] { parameters, standalone })
        {
            int index = built.ToList().IndexOf("--version");
            if (targetedVersion is null)
                Assert.Equal(-1, index);
            else
                Assert.Equal(CoreTools.EscapeCommandLineArgument(targetedVersion), built[index + 1]);
        }
    }

    [Fact]
    public void AMajorUpdateIsNeverPinned()
    {
        var (manager, package) = CreateTrustTestPackage("Contoso.MajorNotPinned");

        var parameters = RecordTrustedHostsParameters(
            manager,
            package,
            OperationType.Update,
            new InstallOptions { SkipMajorUpdates = true }
        );

        Assert.DoesNotContain("--version", parameters);
    }

    [Fact]
    public void ARequestedUpdateVersionIsRefusedUnderPinget()
    {
        var (manager, package) = CreateTrustTestPackage("Contoso.PinnedPinget");
        SetCliToolKind(manager, WinGetCliToolKind.BundledPinget);

        Assert.Throws<InvalidOperationException>(
            () => manager.OperationHelper.GetParameters(
                package,
                new InstallOptions { SkipMajorUpdates = true, Version = "1.2.0", VersionIsExplicit = true },
                OperationType.Update
            )
        );
    }

    [Fact]
    public void WinGetStopsOfferingARefusedUpdateWithinASkippedMajor()
    {
        var manager = new FixedVersionsWinGet(["2.0.0", "1.1.0", "1.0.0"]);
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var listed = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.RefusedWithinMajor")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        InstallOptionsFactory.SaveForPackage(
            new InstallOptions { OverridesNextLevelOpts = true, SkipMajorUpdates = true },
            listed
        );

        var offered = manager.ResolveSkippedMajorUpdate(listed);
        Assert.NotNull(offered);
        Assert.Equal("1.1.0", offered.NewVersionString);
        Assert.True(offered.OverridenOptions.PinUpdateToNewVersion);

        var veredict = manager.OperationHelper.GetResult(
            offered,
            OperationType.Update,
            [],
            unchecked((int)0x8A150114)
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.False(WinGetPkgOperationHelper.IsStuckUpgradeLoop(listed));
        Assert.Null(manager.ResolveSkippedMajorUpdate(listed));
        Assert.False(listed.OverridenOptions.PinUpdateToNewVersion);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UpdatesWithinTheMajorAreOfferedOnlyThroughSystemWinGet(bool systemWinGet)
    {
        var manager = new WinGet();
        SetCliToolKind(manager, systemWinGet ? WinGetCliToolKind.SystemWinGet : WinGetCliToolKind.BundledPinget);

        Assert.Equal(systemWinGet, manager.CanUpdateToExactVersion);
    }

    private static IReadOnlyList<string> RecordTrustedHostsParameters(
        WinGet manager,
        IPackage package,
        OperationType operation,
        InstallOptions options
    )
    {
        IReadOnlyList<string> parameters = [];
        RecordTrustedHosts(() => parameters = manager.OperationHelper.GetParameters(package, options, operation));
        return parameters;
    }

    [Fact]
    public void AProbedCommandDoesNotReplaceWhatTheRunningAttemptTrusts()
    {
        var (manager, package) = CreateTrustTestPackage("Contoso.TrustedProbe");

        var recorded = RecordTrustedHosts(() =>
        {
            // An update runs while another operation's route decision builds an install command
            // for the same package, only to see whether it needs elevation.
            manager.OperationHelper.GetParameters(package, new InstallOptions(), OperationType.Update);
            using (UniGetUI.PackageEngine.Structs.OperationRoute.BeginProbe())
                manager.OperationHelper.GetParameters(package, new InstallOptions { Version = "1.5.0" }, OperationType.Install);
            manager.OperationHelper.GetResult(package, OperationType.Update, [], 0);
        });

        Assert.Equal("2.0.0", Assert.Single(recorded).Version);
    }

    [Fact]
    public void AnAttemptTheAgentRunsKeepsTheInstallerTrustItsResultRecords()
    {
        // No command is built here for it: the helper is told once the Agent accepted it.
        var (manager, package) = CreateTrustTestPackage("Contoso.TrustedAgent");

        var recorded = RecordTrustedHosts(() =>
        {
            manager.OperationHelper.PrepareAgentAttempt(package, new InstallOptions(), OperationType.Update);
            manager.OperationHelper.GetResult(package, OperationType.Update, [], 0);
        });

        Assert.Equal("2.0.0", Assert.Single(recorded).Version);
    }

    private static (WinGet Manager, IPackage Package) CreateTrustTestPackage(string id)
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId(id)
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        return (manager, package);
    }

    private static List<WinGetPkgOperationHelper.PendingInstallerTrust> RecordTrustedHosts(Action run)
    {
        List<WinGetPkgOperationHelper.PendingInstallerTrust> recorded = [];
        var original = WinGetPkgOperationHelper.QueueTrustedInstallerHostsRecord;
        WinGetPkgOperationHelper.QueueTrustedInstallerHostsRecord = (_, trust) => recorded.Add(trust);
        try
        {
            run();
        }
        finally
        {
            WinGetPkgOperationHelper.QueueTrustedInstallerHostsRecord = original;
        }
        return recorded;
    }

    private static HashSet<string> Hosts(params string[] hosts) =>
        new(hosts, StringComparer.OrdinalIgnoreCase);

    [Theory]
    [InlineData("2.7.11.0", "2.7.11")]
    [InlineData("2.7.11.0.0", "2.7.11")]
    [InlineData("1.0.0.0", "1")]
    [InlineData("0.0.0.0", "0")]
    [InlineData("2.7.11", null)]
    [InlineData("2.7.0.11", null)]
    [InlineData("1.2.3-beta.0", null)]
    [InlineData("4", null)]
    [InlineData("", null)]
    public void TrimTrailingZeroSegmentsOnlyTrimsPlainDottedVersions(
        string version,
        string? expected
    )
    {
        Assert.Equal(expected, PingetPackageDetailsProvider.TrimTrailingZeroSegments(version));
    }

    [Fact]
    public void TryGetInstallerHostsForVersionReturnsTheHostsOfTheRequestedVersion()
    {
        var package = CreatePingetQueryPackage();

        var hosts = PingetPackageDetailsProvider.TryGetInstallerHostsForVersion(
            package,
            "1.2.3",
            _ => CreatePingetShowResult(
                installerUrls:
                [
                    "https://example.test/tool-x64.exe",
                    "https://cdn.example.test/tool-arm64.exe",
                ]
            )
        );

        Assert.NotNull(hosts);
        Assert.Equal(["cdn.example.test", "example.test"], hosts.Order());
    }

    [Fact]
    public void PingetPackageDetailsProviderKeepsExistingDetailsWhenShowFails()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithName("Contoso Tool")
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .Build();
        var details = new PackageDetailsBuilder()
            .WithDescription("Native description")
            .WithPublisher("Native publisher")
            .Build(package);
        var provider = new PingetPackageDetailsProvider(
            _ => throw new InvalidOperationException("source cache missing")
        );

        provider.LoadPackageDetails(details, new TestNativeTaskLogger());

        Assert.Equal("Native description", details.Description);
        Assert.Equal("Native publisher", details.Publisher);
        Assert.Null(details.InstallerUrl);
        Assert.Empty(details.Dependencies);
    }

    [Fact]
    public void PingetPackageDetailsProviderUsesShortDescriptionWhenDescriptionIsMissing()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithName("tessl")
            .WithId("tessl.tessl")
            .WithVersion("0.77.0")
            .Build();
        var details = new PackageDetails(package);
        var provider = new PingetPackageDetailsProvider(
            _ => CreatePingetShowResult(description: null, shortDescription: "The package manager for agent skills and context"),
            installerSizeResolver: _ => 1234
        );

        provider.LoadPackageDetails(details, new TestNativeTaskLogger());

        Assert.Equal("The package manager for agent skills and context", details.Description);
    }

    [Fact]
    public void PingetPackageDetailsProviderOmitsEllipsizedSourceFromQuery()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithName("Contoso Tool")
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithSource(new ManagerSource(manager, "winge…", new Uri("https://example.test")))
            .Build();

        PackageQuery query = PingetPackageDetailsProvider.CreateQuery(package);

        Assert.Null(query.Source);
    }

    [Fact]
    public void PingetPackageDetailsProviderUsesSystemWingetRepositorySources()
    {
        RepositoryOptions options = PingetPackageDetailsProvider.CreateRepositoryOptions();

        Assert.Null(options.AppRoot);
        Assert.False(string.IsNullOrWhiteSpace(options.UserAgent));
    }

    [Fact]
    public void WinGetCliHelperUsesPingetProviderForPackageDetails()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithName("Contoso Tool")
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .Build();
        var details = new PackageDetails(package);
        int providerCallCount = 0;
        var provider = new TestPingetPackageDetailsProvider(packageDetails =>
        {
            providerCallCount++;
            packageDetails.Publisher = "Pinget publisher";
            packageDetails.InstallerHash = "PINGET-HASH";
        });
        var helper = new WinGetCliHelper(manager, @"C:\missing\winget.exe", provider);

        helper.GetPackageDetails_UnSafe(details);

        Assert.Equal(1, providerCallCount);
        Assert.Equal("Pinget publisher", details.Publisher);
        Assert.Equal("PINGET-HASH", details.InstallerHash);
        Assert.Equal(
            "https://github.com/microsoft/winget-pkgs/tree/master/manifests/c/Contoso/Tool",
            details.ManifestUrl?.ToString()
        );
    }

    [Theory]
    [InlineData(0)] // OperationType.Install
    [InlineData(1)] // OperationType.Update
    [InlineData(2)] // OperationType.Uninstall
    public void WinGetOperationHelperEmitsWinGetCompatibleFlagsForSystemCli(int operationType)
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();

        var parameters = manager.OperationHelper.GetParameters(
            package,
            new InstallOptions(),
            (OperationType)operationType
        );

        Assert.Contains("--accept-source-agreements", parameters);
        Assert.Contains("--disable-interactivity", parameters);
    }

    [Fact]
    public void WinGetOperationHelperSkipsUnsupportedFlagsForPingetInstall()
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.BundledPinget);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Spotify.Spotify")
            .Build();

        var parameters = manager.OperationHelper.GetParameters(
            package,
            new InstallOptions(),
            OperationType.Install
        );

        Assert.DoesNotContain("--accept-source-agreements", parameters);
        Assert.DoesNotContain("--disable-interactivity", parameters);
        // pinget install does accept these.
        Assert.Contains("--accept-package-agreements", parameters);
        Assert.Contains("--force", parameters);
        Assert.Contains("--silent", parameters);
    }

    [Fact]
    public void WinGetOperationHelperSkipsUnsupportedFlagsForPingetUpgrade()
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.BundledPinget);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        var options = new InstallOptions
        {
            InteractiveInstallation = true,
            CustomInstallLocation = @"C:\Apps\Contoso",
        };

        var parameters = manager.OperationHelper.GetParameters(
            package,
            options,
            OperationType.Update
        );

        Assert.DoesNotContain("--accept-source-agreements", parameters);
        Assert.DoesNotContain("--disable-interactivity", parameters);
        // pinget upgrade does NOT accept these even though winget upgrade does.
        Assert.DoesNotContain("--accept-package-agreements", parameters);
        Assert.DoesNotContain("--force", parameters);
        Assert.DoesNotContain("--interactive", parameters);
        Assert.DoesNotContain("--location", parameters);
        // pinget upgrade still supports --include-unknown and --silent.
        Assert.Contains("--include-unknown", parameters);
        Assert.Contains("--silent", parameters);
    }

    [Fact]
    public void WinGetUpdateEmitsExplicitLocationEvenWhenForceSettingIsOff()
    {
        // #5164: a location set explicitly for this package is honored on update on its own.
        Settings.Set(Settings.K.WinGetForceLocationOnUpdate, false);
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.ExplicitLocation")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        var options = new InstallOptions
        {
            CustomInstallLocation = @"D:\dev\contoso",
            CustomInstallLocationIsExplicit = true,
        };

        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Update);

        Assert.Contains("--location", parameters);
        Assert.Contains("\"D:\\dev\\contoso\"", parameters);
    }

    [Fact]
    public void WinGetInstallEscapesQuotesInCustomLocationToPreventArgumentInjection()
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.QuotedLocation")
            .WithVersion("1.0.0")
            .Build();
        var options = new InstallOptions
        {
            CustomInstallLocation = "C:\\apps\" --evil-injected-switch",
        };

        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Install).ToList();

        int locationIndex = parameters.IndexOf("--location");
        Assert.True(locationIndex >= 0);
        Assert.Equal(
            CoreTools.EscapeCommandLineArgument("C:\\apps\" --evil-injected-switch"),
            parameters[locationIndex + 1]
        );
        Assert.DoesNotContain("--evil-injected-switch", parameters);
    }

    [Fact]
    public void WinGetUpdateOmitsInheritedLocationWhenForceSettingIsOff()
    {
        // #4210: a location inherited from the manager-wide default must not relocate installs
        // on update unless the user opts in.
        Settings.Set(Settings.K.WinGetForceLocationOnUpdate, false);
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.InheritedLocation")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        var options = new InstallOptions
        {
            CustomInstallLocation = @"D:\Apps\Contoso.InheritedLocation",
            CustomInstallLocationIsExplicit = false,
        };

        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Update);

        Assert.DoesNotContain("--location", parameters);
    }

    [Fact]
    public void WinGetUpdateEmitsInheritedLocationWhenForceSettingIsOn()
    {
        // #4210: the manager-wide default is still applied on update when the user opts in.
        Settings.Set(Settings.K.WinGetForceLocationOnUpdate, true);
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.InheritedForced")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        var options = new InstallOptions
        {
            CustomInstallLocation = @"D:\Apps\Contoso.InheritedForced",
            CustomInstallLocationIsExplicit = false,
        };

        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Update);

        Assert.Contains("--location", parameters);
        Assert.Contains("\"D:\\Apps\\Contoso.InheritedForced\"", parameters);
    }

    [Fact]
    public void WinGetUpdateOmitsExplicitLocationForPingetUpgrade()
    {
        // Pinget upgrade rejects --location, so #5164's explicit-location behavior is scoped to
        // system WinGet: even an explicit location (with the setting on) must not be emitted.
        Settings.Set(Settings.K.WinGetForceLocationOnUpdate, true);
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.BundledPinget);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.PingetExplicit")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        var options = new InstallOptions
        {
            CustomInstallLocation = @"D:\dev\contoso",
            CustomInstallLocationIsExplicit = true,
        };

        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Update);

        Assert.DoesNotContain("--location", parameters);
    }

    [Fact]
    public void WinGetOperationHelperSkipsUnsupportedFlagsForPingetUninstall()
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.BundledPinget);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .Build();

        var parameters = manager.OperationHelper.GetParameters(
            package,
            new InstallOptions(),
            OperationType.Uninstall
        );

        Assert.DoesNotContain("--accept-source-agreements", parameters);
        Assert.DoesNotContain("--disable-interactivity", parameters);
    }

    [Fact]
    public void WinGetOperationHelperOmitsProxyArgumentForPinget()
    {
        Settings.Set(Settings.K.EnableProxy, true);
        Settings.Set(Settings.K.EnableProxyAuth, false);
        Settings.SetValue(Settings.K.ProxyURL, "http://proxy.example.test:3128/");
        try
        {
            var manager = new WinGet();
            SetCliToolKind(manager, WinGetCliToolKind.BundledPinget);
            var package = new PackageBuilder()
                .WithManager(manager)
                .WithId("Contoso.Tool")
                .Build();

            var parameters = manager.OperationHelper.GetParameters(
                package,
                new InstallOptions(),
                OperationType.Install
            );

            Assert.DoesNotContain(parameters, p => p.StartsWith("--proxy", StringComparison.Ordinal));
        }
        finally
        {
            Settings.Set(Settings.K.EnableProxy, false);
            Settings.SetValue(Settings.K.ProxyURL, "");
        }
    }

    [Fact]
    public void WinGetUpdateNotApplicableRetriesOnceWithoutScopeAndArchitecture()
    {
        // Regression test for #4954: a package whose only installer is x86 (e.g. Bulk Crap
        // Uninstaller) reports "update not applicable" when we force --architecture/--scope.
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Klocman.BulkCrapUninstaller")
            .WithVersion("6.1")
            .WithNewVersion("6.2")
            .Build();
        package.OverridenOptions.Scope = PackageScope.Machine;
        var options = new InstallOptions { Architecture = "x64" };

        // The forced constraints are present on the first attempt.
        var firstAttempt = manager.OperationHelper.GetParameters(package, options, OperationType.Update);
        Assert.Contains("--scope", firstAttempt);
        Assert.Contains("--architecture", firstAttempt);

        // An "update not applicable" result triggers a single relaxed retry.
        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            [],
            unchecked((int)0x8A15002B)
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.AutoRetry);
        Assert.True(package.OverridenOptions.WinGet_DropArchAndScope);

        // The relaxed retry drops both constraints, matching the WinGet CLI default.
        var retryAttempt = manager.OperationHelper.GetParameters(package, options, OperationType.Update);
        Assert.DoesNotContain("--scope", retryAttempt);
        Assert.DoesNotContain("--architecture", retryAttempt);
    }

    [Fact]
    public void WinGetUpdateNotApplicableDoesNotRetryASecondTime()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Klocman.BulkCrapUninstaller")
            .WithVersion("6.1")
            .WithNewVersion("6.2")
            .Build();
        package.OverridenOptions.Scope = PackageScope.Machine;
        package.OverridenOptions.WinGet_DropArchAndScope = true; // the relaxed retry already happened

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            [],
            unchecked((int)0x8A15002B)
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
    }

    [Fact]
    public void WinGetUpdateNotApplicableFailsWhenThereIsNothingToRelax()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            [],
            unchecked((int)0x8A15002B)
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.False(package.OverridenOptions.WinGet_DropArchAndScope);
    }

    private const string NodeJsLocalIdentifier =
        @"ARP\Machine\X64\{9292CBD9-B395-42D4-8847-C0E8004C6F25}";

    private static Package BuildNodeJsPackage(WinGet manager, string id) =>
        new PackageBuilder()
            .WithManager(manager)
            .WithId(id)
            .WithVersion("24.12.0")
            .WithNewVersion("26.7.0")
            .Build();

    [Fact]
    public void WinGetUpdateRetriesWithTheLocalIdentifierWhenNoInstalledPackageMatches()
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = BuildNodeJsPackage(manager, "OpenJS.NodeJS");
        NativePackageHandler.AddLocalIdentifier(package, NodeJsLocalIdentifier);

        var firstAttempt = manager.OperationHelper.GetParameters(
            package,
            new InstallOptions(),
            OperationType.Update
        );
        Assert.Contains("\"OpenJS.NodeJS\"", firstAttempt);

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            [],
            unchecked((int)0x8A150014)
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.AutoRetry);
        Assert.True(package.OverridenOptions.WinGet_UseLocalIdentifier);

        var retryAttempt = manager.OperationHelper.GetParameters(
            package,
            new InstallOptions(),
            OperationType.Update
        );
        Assert.Contains($"\"{NodeJsLocalIdentifier}\"", retryAttempt);
        Assert.DoesNotContain("\"OpenJS.NodeJS\"", retryAttempt);
        Assert.Contains("--exact", retryAttempt);
    }

    [Fact]
    public void WinGetLocalIdentifierRetryDropsTheScopeAndArchitectureThatHidTheInstalledEntry()
    {
        const string fanControlLocalIdentifier =
            @"ARP\Machine\X86\{141A88F8-31AC-49EA-B428-2BE8C19DED83}_is1";
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Rem0o.FanControl")
            .WithVersion("251")
            .WithNewVersion("268")
            .Build();
        NativePackageHandler.AddLocalIdentifier(package, fanControlLocalIdentifier);
        static InstallOptions UserScopeX64() =>
            new() { InstallationScope = PackageScope.User, Architecture = Architecture.x64 };

        var firstAttempt = manager.OperationHelper.GetParameters(
            package,
            UserScopeX64(),
            OperationType.Update
        );
        Assert.Contains("--scope", firstAttempt);
        Assert.Contains("--architecture", firstAttempt);

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            [],
            unchecked((int)0x8A150014)
        );
        OperationAssert.HasVeredict(veredict, OperationVeredict.AutoRetry);

        var retryAttempt = manager.OperationHelper.GetParameters(
            package,
            UserScopeX64(),
            OperationType.Update
        );
        Assert.Contains($"\"{fanControlLocalIdentifier}\"", retryAttempt);
        Assert.DoesNotContain("--scope", retryAttempt);
        Assert.DoesNotContain("--architecture", retryAttempt);

        var manualCommand = manager.OperationHelper.GetStandaloneParameters(
            package,
            UserScopeX64(),
            OperationType.Update
        );
        Assert.Contains($"\"{fanControlLocalIdentifier}\"", manualCommand);
        Assert.DoesNotContain("--scope", manualCommand);
        Assert.DoesNotContain("--architecture", manualCommand);
    }

    [Fact]
    public void WinGetUninstallRetriesWithTheLocalIdentifierWhenNoInstalledPackageMatches()
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = BuildNodeJsPackage(manager, "OpenJS.NodeJS.Uninstall");
        NativePackageHandler.AddLocalIdentifier(package, NodeJsLocalIdentifier);

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Uninstall,
            [],
            unchecked((int)0x8A150014)
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.AutoRetry);

        var retryAttempt = manager.OperationHelper.GetParameters(
            package,
            new InstallOptions(),
            OperationType.Uninstall
        );
        Assert.Contains($"\"{NodeJsLocalIdentifier}\"", retryAttempt);
    }

    [Fact]
    public void WinGetUpdateDoesNotRetryWithTheLocalIdentifierASecondTime()
    {
        var manager = new WinGet();
        var package = BuildNodeJsPackage(manager, "OpenJS.NodeJS.Twice");
        NativePackageHandler.AddLocalIdentifier(package, NodeJsLocalIdentifier);
        package.OverridenOptions.WinGet_UseLocalIdentifier = true;

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            [],
            unchecked((int)0x8A150014)
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
    }

    [Fact]
    public void WinGetUpdateReturnsToTheCatalogIdentifierAfterTheLocalIdentifierAlsoFindsNothing()
    {
        const string ventoyLocalIdentifier =
            @"ARP\User\X64\Ventoy.Ventoy_Microsoft.Winget.Source_8wekyb3d8bbwe";
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Ventoy.Ventoy")
            .WithVersion("1.1.17")
            .WithNewVersion("1.1.18")
            .Build();
        NativePackageHandler.AddLocalIdentifier(package, ventoyLocalIdentifier);

        var firstVeredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            [],
            unchecked((int)0x8A150014)
        );
        OperationAssert.HasVeredict(firstVeredict, OperationVeredict.AutoRetry);

        var localIdentifierAttempt = manager.OperationHelper.GetParameters(
            package,
            new InstallOptions(),
            OperationType.Update
        );
        Assert.Contains($"\"{ventoyLocalIdentifier}\"", localIdentifierAttempt);

        var secondVeredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            [],
            unchecked((int)0x8A150014)
        );
        OperationAssert.HasVeredict(secondVeredict, OperationVeredict.Failure);

        var manualRetry = manager.OperationHelper.GetParameters(
            package,
            new InstallOptions(),
            OperationType.Update
        );
        Assert.Contains("\"Ventoy.Ventoy\"", manualRetry);
        Assert.DoesNotContain($"\"{ventoyLocalIdentifier}\"", manualRetry);
    }

    [Fact]
    public void WinGetUpdateDoesNotRetryWhenTheLocalIdentifierIsUnknown()
    {
        var manager = new WinGet();
        var package = BuildNodeJsPackage(manager, "OpenJS.NodeJS.Unknown");

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            [],
            unchecked((int)0x8A150014)
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.False(package.OverridenOptions.WinGet_UseLocalIdentifier);
    }

    [Fact]
    public void WinGetUpdateDoesNotRetryWhenThePackageIsAlreadyIdentifiedLocally()
    {
        var manager = new WinGet();
        var package = BuildNodeJsPackage(manager, NodeJsLocalIdentifier);
        NativePackageHandler.AddLocalIdentifier(package, NodeJsLocalIdentifier);

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            [],
            unchecked((int)0x8A150014)
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.False(package.OverridenOptions.WinGet_UseLocalIdentifier);
    }

    [Fact]
    public void WinGetBrokeredUpdateIsNotRetriedBecauseTheRequestWouldBeIdentical()
    {
        var manager = new WinGet();
        var package = BuildNodeJsPackage(manager, "OpenJS.NodeJS.Brokered");
        NativePackageHandler.AddLocalIdentifier(package, NodeJsLocalIdentifier);

        bool originalSetting = Settings.Get(Settings.K.UseAgentBroker);
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            var veredict = manager.OperationHelper.GetResult(
                package,
                OperationType.Update,
                [],
                unchecked((int)0x8A150014)
            );

            OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
            Assert.False(package.OverridenOptions.WinGet_UseLocalIdentifier);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalSetting);
        }
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    public void WinGetLocalIdentifierRetryFollowsTheRunRouteRatherThanTheSetting(
        bool delegationEnabled,
        bool routeThroughAgent,
        bool expectRetry)
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = BuildNodeJsPackage(manager, $"OpenJS.NodeJS.Route{delegationEnabled}");
        NativePackageHandler.AddLocalIdentifier(package, NodeJsLocalIdentifier);
        Settings.Set(Settings.K.UseAgentBroker, delegationEnabled);

        OperationVeredict veredict = OperationVeredict.Failure;
        InRun(routeThroughAgent, () => veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            [],
            unchecked((int)0x8A150014)
        ));

        Assert.Equal(expectRetry ? OperationVeredict.AutoRetry : OperationVeredict.Failure, veredict);
        Assert.Equal(expectRetry, package.OverridenOptions.WinGet_UseLocalIdentifier);
    }

    [Fact]
    public void WinGetUpdateDoesNotRetryWhenTheLocalIdentifierWouldBeReadAsAnOption()
    {
        var manager = new WinGet();
        var package = BuildNodeJsPackage(manager, "OpenJS.NodeJS.Unsafe");
        NativePackageHandler.AddLocalIdentifier(package, "--source");

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            [],
            unchecked((int)0x8A150014)
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.False(package.OverridenOptions.WinGet_UseLocalIdentifier);
    }

    [Fact]
    public void WinGetUpdateUsesTheLocalIdentifierFromTheLatestListing()
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = BuildNodeJsPackage(manager, "OpenJS.NodeJS.Relisted");
        NativePackageHandler.AddLocalIdentifier(
            package,
            @"ARP\Machine\X64\{00000000-0000-0000-0000-000000000000}"
        );
        NativePackageHandler.AddLocalIdentifier(package, NodeJsLocalIdentifier);
        package.OverridenOptions.WinGet_UseLocalIdentifier = true;

        var parameters = manager.OperationHelper.GetParameters(
            package,
            new InstallOptions(),
            OperationType.Update
        );

        Assert.Contains($"\"{NodeJsLocalIdentifier}\"", parameters);
        Assert.DoesNotContain(
            "\"ARP\\Machine\\X64\\{00000000-0000-0000-0000-000000000000}\"",
            parameters
        );
    }

    [Fact]
    public void WinGetInstallKeepsTheCatalogIdentifierAfterAnUninstallUsedTheLocalOne()
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = BuildNodeJsPackage(manager, "OpenJS.NodeJS.Reinstalled");
        NativePackageHandler.AddLocalIdentifier(package, NodeJsLocalIdentifier);
        package.OverridenOptions.WinGet_UseLocalIdentifier = true;

        var uninstall = manager.OperationHelper.GetParameters(
            package,
            new InstallOptions(),
            OperationType.Uninstall
        );
        var install = manager.OperationHelper.GetParameters(
            package,
            new InstallOptions
            {
                Version = "3.0.0",
                Architecture = Architecture.x64,
                InstallationScope = PackageScope.Machine,
            },
            OperationType.Install
        );

        Assert.Contains($"\"{NodeJsLocalIdentifier}\"", uninstall);
        Assert.Contains("\"OpenJS.NodeJS.Reinstalled\"", install);
        Assert.DoesNotContain($"\"{NodeJsLocalIdentifier}\"", install);
        Assert.Contains("x64", install);
        Assert.Contains("machine", install);
    }

    [Theory]
    [InlineData("", "", null, null, "", "", "", "")]
    [InlineData("--override /S", "", null, null, "", "", "", "")]
    [InlineData("--version 1.2.0", "", null, null, "", "1.2.0", "", "")]
    [InlineData("--version=1.2.0", "", null, null, "", "1.2.0", "", "")]
    [InlineData("-v 1.2.0", "3.0.0", null, null, "--version", "1.2.0", "", "")]
    [InlineData("--scope Machine", "", null, null, "", "", "machine", "")]
    [InlineData("--scope machine", "", "user", null, "--scope", "", "machine", "")]
    [InlineData("--scope everywhere", "", null, null, "--scope", "", "everywhere", "")]
    [InlineData("-a x64", "", null, null, "", "", "", "x64")]
    [InlineData("--architecture x64", "", null, "arm64", "--architecture", "", "", "x64")]
    [InlineData("--architecture neutral", "", null, null, "--architecture", "", "", "neutral")]
    [InlineData("--id Other.App --source msstore", "", null, null, "--id,--source", "", "", "")]
    [InlineData("-s winget -m C:\\app.yaml", "", null, null, "-s,-m", "", "", "")]
    [InlineData("--version \"1.2.0\"", "", null, null, "", "1.2.0", "", "")]
    [InlineData("--scope \"machine\" -a \"x64\"", "", null, null, "", "", "machine", "x64")]
    [InlineData("--override \"/S --version 9 /D=C:\\Apps\"", "", null, null, "", "", "", "")]
    [InlineData("--installer-type msi", "", null, null, "--installer-type", "", "", "")]
    [InlineData("--silent --version", "", null, null, "--version", "", "", "")]
    [InlineData("--version \"\"", "", null, null, "--version", "", "", "")]
    [InlineData("--locale fr-CA", "", null, null, "--locale", "", "", "")]
    public void AReinstallChecksTheTargetTheCustomInstallParametersSelect(
        string customInstall,
        string version,
        string? scope,
        string? architecture,
        string expectedConflicts,
        string expectedVersion,
        string expectedScope,
        string expectedArchitecture
    )
    {
        var options = new InstallOptions
        {
            Version = version,
            CustomParameters_Install = customInstall.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList(),
            CustomParameters_Uninstall = ["--id", "Uninstall.Only"],
        };

        var target = WinGetPkgOperationHelper.ResolveReinstallTarget(options, scope, architecture);

        Assert.Equal(expectedConflicts, string.Join(",", target.Conflicts));
        if (expectedConflicts.Length > 0)
            return;
        Assert.Equal(expectedVersion.Length > 0 ? expectedVersion : version, target.Version);
        Assert.Equal(expectedScope.Length > 0 ? expectedScope : scope, target.Scope);
        Assert.Equal(expectedArchitecture.Length > 0 ? expectedArchitecture : architecture, target.Architecture);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("--version 1.2.0", "--version|1.2.0")]
    [InlineData("--version \"1.2.0\"", "--version|1.2.0")]
    [InlineData("--override \"/S /D=C:\\Program Files\\App\"", "--override|/S /D=C:\\Program Files\\App")]
    [InlineData("--override \"/S \\\"quoted\\\"\"", "--override|/S \"quoted\"")]
    [InlineData("--override \"a \"\"b\"\" c\"", "--override|a \"b\" c")]
    [InlineData("--location C:\\Apps\\ -a x64", "--location|C:\\Apps\\|-a|x64")]
    [InlineData("--location \"C:\\Apps\\\\\" -a x64", "--location|C:\\Apps\\|-a|x64")]
    [InlineData("\"\" --silent", "|--silent")]
    public void CustomInstallArgumentsAreSplitTheWayWindowsPassesThemToWinGet(string commandLine, string expected)
    {
        Assert.Equal(expected, string.Join("|", WinGetPkgOperationHelper.SplitWindowsArguments(commandLine)));
    }

    [Fact]
    public void AWinGetReinstallIsNotRefusedWhenItCannotBeCheckedWithoutTheComApi()
    {
        var manager = new WinGet();
        var package = BuildNodeJsPackage(manager, "OpenJS.NodeJS.Unchecked");

        Assert.Null(
            manager.OperationHelper.GetReinstallRefusal(package, new InstallOptions { Version = "3.0.0" })
        );
    }

    [Fact]
    public void WinGetInstallDoesNotRetryWithTheLocalIdentifier()
    {
        var manager = new WinGet();
        var package = BuildNodeJsPackage(manager, "OpenJS.NodeJS.Install");
        NativePackageHandler.AddLocalIdentifier(package, NodeJsLocalIdentifier);

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Install,
            [],
            unchecked((int)0x8A150014)
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.False(package.OverridenOptions.WinGet_UseLocalIdentifier);
    }

    [Fact]
    public void WinGetUpdateNotApplicableSuppressesPhantomUpdate()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Hugin.Hugin")
            .WithVersion("20.25.0")
            .WithNewVersion("2025.0.1")
            .Build();

        Assert.False(WinGetPkgOperationHelper.IsStuckUpgradeLoop(package));

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            [],
            unchecked((int)0x8A15002B)
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.True(WinGetPkgOperationHelper.IsStuckUpgradeLoop(package));

        var newerUpdate = new PackageBuilder()
            .WithManager(manager)
            .WithId("Hugin.Hugin")
            .WithVersion("20.25.0")
            .WithNewVersion("2026.0.0")
            .Build();
        Assert.False(WinGetPkgOperationHelper.IsStuckUpgradeLoop(newerUpdate));
    }

    [Fact]
    public void WinGetUpdateNotApplicableViaPingetRetriesWithoutScopeAndArchitecture()
    {
        // Bundled pinget signals "not applicable" with a non-zero exit code and a
        // "No applicable installer found" message instead of WinGet's 0x8A15002B.
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.BundledPinget);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("JRSoftware.InnoSetup")
            .WithVersion("6.7.1")
            .WithNewVersion("6.7.3")
            .Build();
        package.OverridenOptions.Scope = PackageScope.Machine;

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            [
                "Selecting applicable installer for this system...",
                "  Error upgrading JRSoftware.InnoSetup: No applicable installer found",
            ],
            1
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.AutoRetry);
        Assert.True(package.OverridenOptions.WinGet_DropArchAndScope);
    }

    [Fact]
    public void WinGetUpdateNotApplicableViaPingetWithZeroExitCodeFails()
    {
        var (manager, package) = BuildPingetUpdatePackage("Contoso.PhantomTool");

        var veredict = RunPingetNoUpgradeResult(manager, package, _ => ListResponseWith([], []));

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.True(WinGetPkgOperationHelper.IsStuckUpgradeLoop(package));
    }

    [Fact]
    public void WinGetPingetNoUpgradeKeepsTheUpdateWhenASecondLookupStillOffersIt()
    {
        var (manager, package) = BuildPingetUpdatePackage("Contoso.OfferedTool");
        var queries = new List<ListQuery>();
        ListResponse StillOffered(ListQuery query)
        {
            queries.Add(query);
            return ListResponseWith(
                [
                    new ListMatch
                    {
                        Name = "Contoso Tool",
                        Id = "Contoso.OfferedTool",
                        LocalId = "Contoso.OfferedTool",
                        InstalledVersion = "1.0.0",
                        AvailableVersion = "2.0.0",
                    },
                ],
                []
            );
        }

        for (int attempt = 0; attempt < 5; attempt++)
        {
            var veredict = RunPingetNoUpgradeResult(manager, package, StillOffered);
            OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        }

        Assert.False(WinGetPkgOperationHelper.IsStuckUpgradeLoop(package));
        Assert.False(WinGetPkgOperationHelper.ConsumeAlreadyUpgradedSuppression(package));
        ListQuery query = queries[0];
        Assert.Equal("Contoso.OfferedTool", query.Id);
        Assert.True(query.Exact);
        Assert.True(query.UpgradeOnly);
        Assert.True(query.IncludeUnknown);
        Assert.True(query.IncludePinned);
    }

    [Fact]
    public void WinGetPingetNoUpgradeKeepsTheUpdateWhenTheSourceCannotBeRead()
    {
        var (manager, package) = BuildPingetUpdatePackage("Contoso.UnreadableTool");

        for (int attempt = 0; attempt < 5; attempt++)
        {
            RunPingetNoUpgradeResult(
                manager,
                package,
                _ => ListResponseWith(
                    [],
                    [
                        "Failed when searching source 'winget'; results will not be included: candidate source.msix failed: error sending request for url (https://cdn.winget.microsoft.com/cache/source.msix)",
                    ]
                )
            );
        }

        Assert.False(WinGetPkgOperationHelper.IsStuckUpgradeLoop(package));
        Assert.False(WinGetPkgOperationHelper.ConsumeAlreadyUpgradedSuppression(package));
    }

    [Fact]
    public void WinGetPingetNoUpgradeKeepsTheUpdateWhenTheSecondLookupThrows()
    {
        var (manager, package) = BuildPingetUpdatePackage("Contoso.LockedTool");

        var veredict = RunPingetNoUpgradeResult(
            manager,
            package,
            _ => throw new IOException("Failed locking file index.db (os error 33)")
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.False(WinGetPkgOperationHelper.IsStuckUpgradeLoop(package));
    }

    private static (WinGet Manager, IPackage Package) BuildPingetUpdatePackage(string id)
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.BundledPinget);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId(id)
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        return (manager, package);
    }

    private static OperationVeredict RunPingetNoUpgradeResult(
        WinGet manager,
        IPackage package,
        Func<ListQuery, ListResponse> listUpgrades
    )
    {
        var original = WinGetPkgOperationHelper.ListUpgrades;
        WinGetPkgOperationHelper.ListUpgrades = listUpgrades;
        try
        {
            return manager.OperationHelper.GetResult(
                package,
                OperationType.Update,
                ["No applicable upgrade found."],
                0
            );
        }
        finally
        {
            WinGetPkgOperationHelper.ListUpgrades = original;
        }
    }

    private static ListResponse ListResponseWith(List<ListMatch> matches, List<string> warnings) =>
        new() { Matches = matches, Warnings = warnings };

    [Fact]
    public void WinGetGenericPingetFailureDoesNotRetry()
    {
        // A non-zero pinget exit without the "No applicable installer found" message
        // is a real failure and must not be mistaken for the not-applicable case.
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.BundledPinget);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("JRSoftware.InnoSetup")
            .WithVersion("6.7.1")
            .WithNewVersion("6.7.3")
            .Build();
        package.OverridenOptions.Scope = PackageScope.Machine;

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            ["error: download failed"],
            1
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.False(package.OverridenOptions.WinGet_DropArchAndScope);
    }

    [Fact]
    public void ConsumeAlreadyUpgradedSuppression_HidesOnceThenRevealsOnNextScan()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.OneShot")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();

        // Simulate a completed upgrade to 2.0.0 (as MarkUpgradeAsDone records it).
        Settings.SetDictionaryItem<string, string>(
            Settings.K.WinGetAlreadyUpgradedPackages,
            package.Id,
            "2.0.0"
        );

        // First scan hides the still-listed update once, then consumes the mark...
        Assert.True(WinGetPkgOperationHelper.ConsumeAlreadyUpgradedSuppression(package));
        Assert.False(WinGetPkgOperationHelper.UpdateAlreadyInstalled(package));

        // ...so a genuinely-outdated package (no-op upgrade) reappears next scan (issue #5042).
        Assert.False(WinGetPkgOperationHelper.ConsumeAlreadyUpgradedSuppression(package));
    }

    [Fact]
    public void ConsumeAlreadyUpgradedSuppression_DoesNotHideDifferentAvailableVersion()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.NewerUpdate")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();

        // A mark from a previous upgrade to a different version must never hide a new update.
        Settings.SetDictionaryItem<string, string>(
            Settings.K.WinGetAlreadyUpgradedPackages,
            package.Id,
            "2.0.0"
        );

        Assert.False(WinGetPkgOperationHelper.ConsumeAlreadyUpgradedSuppression(package));
        Assert.Equal(
            "2.0.0",
            Settings.GetDictionaryItem<string, string>(
                Settings.K.WinGetAlreadyUpgradedPackages,
                package.Id
            )
        );
    }

    [Fact]
    public void ConsumeAlreadyUpgradedSuppression_NoMarkNeverHides()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.NoMark")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();

        Assert.False(WinGetPkgOperationHelper.ConsumeAlreadyUpgradedSuppression(package));
    }

    [Fact]
    public void ConsumeAlreadyUpgradedSuppression_BreaksLoopAfterRepeatedPhantomUpgrades()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Stuck")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();

        // Below the threshold a phantom no-op still reappears (#5042).
        OperationAssert.HasVeredict(
            manager.OperationHelper.GetResult(package, OperationType.Update, [], 0),
            OperationVeredict.Success
        );
        Assert.False(WinGetPkgOperationHelper.IsStuckUpgradeLoop(package));
        Assert.True(WinGetPkgOperationHelper.ConsumeAlreadyUpgradedSuppression(package));
        Assert.False(WinGetPkgOperationHelper.ConsumeAlreadyUpgradedSuppression(package));

        // At the threshold it stays suppressed across scans (#5158).
        manager.OperationHelper.GetResult(package, OperationType.Update, [], 0);
        manager.OperationHelper.GetResult(package, OperationType.Update, [], 0);

        Assert.True(WinGetPkgOperationHelper.IsStuckUpgradeLoop(package));
        Assert.True(WinGetPkgOperationHelper.ConsumeAlreadyUpgradedSuppression(package));
        Assert.True(WinGetPkgOperationHelper.ConsumeAlreadyUpgradedSuppression(package));
    }

    [Fact]
    public void IsStuckUpgradeLoop_DoesNotSuppressANewerVersion()
    {
        var manager = new WinGet();
        var stuckPackage = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Stuck2")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();

        for (int i = 0; i < StuckUpgradeThresholdForTest; i++)
            manager.OperationHelper.GetResult(stuckPackage, OperationType.Update, [], 0);
        Assert.True(WinGetPkgOperationHelper.IsStuckUpgradeLoop(stuckPackage));

        // A genuinely newer version must not be hidden.
        var newerUpdate = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Stuck2")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();

        Assert.False(WinGetPkgOperationHelper.IsStuckUpgradeLoop(newerUpdate));
        Assert.False(WinGetPkgOperationHelper.ConsumeAlreadyUpgradedSuppression(newerUpdate));
    }

    [Theory]
    [InlineData(0x8A150109u)]
    [InlineData(0x8A15010Bu)]
    public void RestartRequiredUpgradesNeverTripTheLoopBreaker(uint returnCode)
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.RebootPending")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();

        // A reboot-pending success (#5042) must never count as a phantom no-op, however often it happens.
        for (int i = 0; i < StuckUpgradeThresholdForTest + 2; i++)
        {
            OperationAssert.HasVeredict(
                manager.OperationHelper.GetResult(
                    package,
                    OperationType.Update,
                    [],
                    unchecked((int)returnCode)
                ),
                OperationVeredict.RestartRequired
            );
        }

        Assert.False(WinGetPkgOperationHelper.IsStuckUpgradeLoop(package));
    }

    [Fact]
    public void StuckUpgradeThreshold_IsConfigurable()
    {
        Settings.SetValue(Settings.K.WinGetStuckUpgradeThreshold, "2");
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.ConfigurableThreshold")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();

        manager.OperationHelper.GetResult(package, OperationType.Update, [], 0);
        Assert.False(WinGetPkgOperationHelper.IsStuckUpgradeLoop(package));

        manager.OperationHelper.GetResult(package, OperationType.Update, [], 0);
        Assert.True(WinGetPkgOperationHelper.IsStuckUpgradeLoop(package));
    }

    private const int StuckUpgradeThresholdForTest = 3;

    [Theory]
    [InlineData("1.2.3", "1.2.3")] // A real version is passed through untouched.
    [InlineData("Unknown", "Unknown")] // Never upgraded => stays Unknown, still shown as an update.
    [InlineData("", "Unknown")]
    public void ResolveReportedInstalledVersion_FallsBackForUnknownVersions(string reported, string expected)
    {
        Assert.Equal(
            expected,
            WinGetPkgOperationHelper.ResolveReportedInstalledVersion("Contoso.NoMark", reported)
        );
    }

    [Fact]
    public void ResolveReportedInstalledVersion_RestoresLastUpgradedVersion()
    {
        Settings.SetDictionaryItem<string, string>(
            Settings.K.WinGetAlreadyUpgradedPackages,
            "ShiftUp.NIKKE",
            "1.2.3"
        );

        // WinGet reports the installed version as "Unknown"; we restore what we last upgraded it to.
        Assert.Equal(
            "1.2.3",
            WinGetPkgOperationHelper.ResolveReportedInstalledVersion("ShiftUp.NIKKE", "Unknown")
        );
    }

    [Fact]
    public void BuildUpdatePackages_AlreadyUpgradedUnknownPackageIsMarkedUpToDate()
    {
        var manager = new WinGet();
        var helper = new PingetCliHelper(manager, @"C:\Program Files\UniGetUI\pinget.exe");

        // We already upgraded this package to 2.0.0, but WinGet still can't read its version.
        Settings.SetDictionaryItem<string, string>(
            Settings.K.WinGetAlreadyUpgradedPackages,
            "ShiftUp.NIKKE",
            "2.0.0"
        );

        var result = PingetCliHelper.DeserializeJson<ListResponse>(
            UnknownVersionUpdateJson("ShiftUp.NIKKE", "2.0.0")
        );
        var package = Assert.Single(helper.BuildUpdatePackages(result));

        // Restored to the upgraded version so installed == available; the loader drops it (#5158).
        Assert.Equal("2.0.0", package.VersionString);
        Assert.Equal("2.0.0", package.NewVersionString);

        // The mark is not consumed, so it keeps hiding the package on later scans.
        Assert.Equal(
            "2.0.0",
            Settings.GetDictionaryItem<string, string>(
                Settings.K.WinGetAlreadyUpgradedPackages,
                "ShiftUp.NIKKE"
            )
        );
    }

    [Fact]
    public void BuildUpdatePackages_NeverUpgradedUnknownPackageIsStillOffered()
    {
        var manager = new WinGet();
        var helper = new PingetCliHelper(manager, @"C:\Program Files\UniGetUI\pinget.exe");

        var result = PingetCliHelper.DeserializeJson<ListResponse>(
            UnknownVersionUpdateJson("Smilegate.Stove", "2.0.0")
        );
        var package = Assert.Single(helper.BuildUpdatePackages(result));

        // No recorded upgrade => the update is genuinely available and must still be shown.
        Assert.Equal("Unknown", package.VersionString);
        Assert.Equal("2.0.0", package.NewVersionString);
        Assert.True(package.InstalledVersionIsUnverified);
    }

    [Fact]
    public void BuildUpdatePackages_FlagsARestoredVersionAsUnverified()
    {
        var manager = new WinGet();
        var helper = new PingetCliHelper(manager, @"C:\Program Files\UniGetUI\pinget.exe");

        Settings.SetDictionaryItem<string, string>(
            Settings.K.WinGetAlreadyUpgradedPackages,
            "Contoso.Restored",
            "1.0.0"
        );

        var package = Assert.Single(
            helper.BuildUpdatePackages(
                PingetCliHelper.DeserializeJson<ListResponse>(
                    UnknownVersionUpdateJson("Contoso.Restored", "2.0.0")
                )
            )
        );

        Assert.Equal("1.0.0", package.VersionString);
        Assert.True(package.InstalledVersionIsUnverified);
    }

    [Fact]
    public void BuildUpdatePackages_DoesNotFlagAVersionWinGetCouldRead()
    {
        var manager = new WinGet();
        var helper = new PingetCliHelper(manager, @"C:\Program Files\UniGetUI\pinget.exe");

        var package = Assert.Single(
            helper.BuildUpdatePackages(
                PingetCliHelper.DeserializeJson<ListResponse>(
                    UpdateJson("Contoso.Readable", "1.0.0", "2.0.0")
                )
            )
        );

        Assert.Equal("1.0.0", package.VersionString);
        Assert.False(package.InstalledVersionIsUnverified);
    }

    [Fact]
    public void BuildUpdatePackages_DropsAKnownVersionUpdateThatKeepsFailingToStick()
    {
        // End-to-end: a known-version package looping through the real Pinget path is eventually dropped (#5158).
        var manager = new WinGet();
        var helper = new PingetCliHelper(manager, @"C:\Program Files\UniGetUI\pinget.exe");

        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.PhantomLoop")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();

        for (int i = 0; i < StuckUpgradeThresholdForTest; i++)
            manager.OperationHelper.GetResult(package, OperationType.Update, [], 0);

        // WinGet still lists it as 1.0.0 -> 2.0.0, but we now suppress it.
        Assert.Empty(
            helper.BuildUpdatePackages(
                PingetCliHelper.DeserializeJson<ListResponse>(
                    UpdateJson("Contoso.PhantomLoop", "1.0.0", "2.0.0")
                )
            )
        );

        // A package that has not looped is still offered normally.
        Assert.Single(
            helper.BuildUpdatePackages(
                PingetCliHelper.DeserializeJson<ListResponse>(
                    UpdateJson("Contoso.NotLooping", "1.0.0", "2.0.0")
                )
            )
        );
    }

    private static string UnknownVersionUpdateJson(string id, string availableVersion) =>
        UpdateJson(id, "Unknown", availableVersion);

    private static string UpdateJson(string id, string installedVersion, string availableVersion) =>
        $$"""
        {
            "Matches": [
                {
                    "Name": "{{id}}",
                    "Id": "{{id}}",
                    "LocalId": null,
                    "InstalledVersion": "{{installedVersion}}",
                    "AvailableVersion": "{{availableVersion}}",
                    "SourceName": null,
                    "Publisher": null,
                    "Scope": null,
                    "InstallerCategory": null,
                    "InstallLocation": null,
                    "PackageFamilyNames": [],
                    "ProductCodes": [],
                    "UpgradeCodes": []
                }
            ],
            "Warnings": [],
            "Truncated": false
        }
        """;

    [Fact]
    public async Task WinGetUpdateNotApplicableExplainsTheFailureToTheUser()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Klocman.BulkCrapUninstaller")
            .WithVersion("6.1")
            .WithNewVersion("6.2")
            .Build();
        package.OverridenOptions.WinGet_DropArchAndScope = true;
        using var operation = new VeredictProbingUpdateOperation(package, new InstallOptions());
        string defaultMessage = operation.Metadata.FailureMessage;

        var veredict = await operation.ProbeProcessVeredict(unchecked((int)0x8A15002B), []);

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.NotEqual(defaultMessage, operation.Metadata.FailureMessage);
        Assert.Contains("may already be up to date", operation.Metadata.FailureMessage);
        Assert.False(operation.Metadata.FailureMessage.EndsWith('.'));
    }

    [Fact]
    public async Task WinGetUpdateNotApplicableExplainsTheFailureOnlyOnTheFinalAttempt()
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Klocman.BulkCrapUninstaller")
            .WithVersion("6.1")
            .WithNewVersion("6.2")
            .Build();
        package.OverridenOptions.Scope = PackageScope.Machine;
        using var operation = new VeredictProbingUpdateOperation(package, new InstallOptions());
        string defaultMessage = operation.Metadata.FailureMessage;

        var firstAttempt = await operation.ProbeProcessVeredict(unchecked((int)0x8A15002B), []);

        OperationAssert.HasVeredict(firstAttempt, OperationVeredict.AutoRetry);
        Assert.Equal(defaultMessage, operation.Metadata.FailureMessage);

        var finalAttempt = await operation.ProbeProcessVeredict(unchecked((int)0x8A15002B), []);

        OperationAssert.HasVeredict(finalAttempt, OperationVeredict.Failure);
        Assert.Contains("may already be up to date", operation.Metadata.FailureMessage);
    }

    [Fact]
    public async Task WinGetUpdateFailureUnrelatedToApplicabilityKeepsTheDefaultMessage()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Klocman.BulkCrapUninstaller")
            .WithVersion("6.1")
            .WithNewVersion("6.2")
            .Build();
        using var operation = new VeredictProbingUpdateOperation(package, new InstallOptions());
        string defaultMessage = operation.Metadata.FailureMessage;

        var veredict = await operation.ProbeProcessVeredict(1, []);

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.Equal(defaultMessage, operation.Metadata.FailureMessage);
        Assert.DoesNotContain("may already be up to date", operation.Metadata.FailureMessage);
    }

    [Fact]
    public async Task WinGetPingetNoUpgradeExplainsAnUnreadableSourceToTheUser()
    {
        var (_, package) = BuildPingetUpdatePackage("Contoso.BusySourceTool");
        using var operation = new VeredictProbingUpdateOperation(package, new InstallOptions());
        var original = WinGetPkgOperationHelper.ListUpgrades;
        WinGetPkgOperationHelper.ListUpgrades = _ => ListResponseWith([], ["Failed when searching source 'winget'"]);
        try
        {
            var veredict = await operation.ProbeProcessVeredict(0, ["No applicable upgrade found."]);

            OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
            Assert.Contains("busy or unreachable", operation.Metadata.FailureMessage);
            Assert.DoesNotContain("may already be up to date", operation.Metadata.FailureMessage);
            Assert.False(operation.Metadata.FailureMessage.EndsWith('.'));
        }
        finally
        {
            WinGetPkgOperationHelper.ListUpgrades = original;
        }
    }

    [Fact]
    public async Task WinGetPingetNoUpgradeConfirmedBySecondLookupKeepsTheUpToDateMessage()
    {
        var (_, package) = BuildPingetUpdatePackage("Contoso.ConfirmedTool");
        using var operation = new VeredictProbingUpdateOperation(package, new InstallOptions());
        var original = WinGetPkgOperationHelper.ListUpgrades;
        WinGetPkgOperationHelper.ListUpgrades = _ => ListResponseWith([], []);
        try
        {
            var veredict = await operation.ProbeProcessVeredict(0, ["No applicable upgrade found."]);

            OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
            Assert.Contains("may already be up to date", operation.Metadata.FailureMessage);
        }
        finally
        {
            WinGetPkgOperationHelper.ListUpgrades = original;
        }
    }

    [Fact]
    public async Task WinGetInstallerHashMismatchExplainsTheAdminBlock()
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("XiaoweiCloud.CalendarTask")
            .WithVersion("3.30.298.9128")
            .WithNewVersion("3.30.299.9142")
            .Build();
        using var operation = new VeredictProbingUpdateOperation(package, new InstallOptions())
        {
            ElevationOverride = true,
        };
        string defaultMessage = operation.Metadata.FailureMessage;

        var veredict = await operation.ProbeProcessVeredict(unchecked((int)0x8A150011), []);

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.NotEqual(defaultMessage, operation.Metadata.FailureMessage);
        Assert.Contains("does not match the hash", operation.Metadata.FailureMessage);
        Assert.False(operation.Metadata.FailureMessage.EndsWith('.'));
        Assert.Contains(
            operation.GetOutput(),
            line => line.Item1.Contains("cannot skip this check while running as administrator")
        );
    }

    [Fact]
    public async Task WinGetInstallerHashMismatchPointsAtTheOverrideSettingWhenSkippingWasRequested()
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("XiaoweiCloud.CalendarTask")
            .WithVersion("3.30.298.9128")
            .WithNewVersion("3.30.299.9142")
            .Build();
        using var operation = new VeredictProbingUpdateOperation(
            package,
            new InstallOptions { SkipHashCheck = true }
        )
        {
            ElevationOverride = false,
        };

        var veredict = await operation.ProbeProcessVeredict(unchecked((int)0x8A150011), []);

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.Contains(
            operation.GetOutput(),
            line => line.Item1.Contains("InstallerHashOverride")
        );
    }

    [Fact]
    public async Task WinGetInstallerHashMismatchExplainsTheFailureWithoutElevation()
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("XiaoweiCloud.CalendarTask")
            .WithVersion("3.30.298.9128")
            .WithNewVersion("3.30.299.9142")
            .Build();
        using var operation = new VeredictProbingUpdateOperation(package, new InstallOptions())
        {
            ElevationOverride = false,
        };
        string defaultMessage = operation.Metadata.FailureMessage;

        var veredict = await operation.ProbeProcessVeredict(unchecked((int)0x8A150011), []);

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.NotEqual(defaultMessage, operation.Metadata.FailureMessage);
        Assert.Contains("does not match the hash", operation.Metadata.FailureMessage);
        Assert.DoesNotContain(
            operation.GetOutput(),
            line => line.Item1.Contains("running as administrator")
        );
    }

    [Fact]
    public async Task WinGetFailureUnrelatedToTheInstallerHashKeepsTheDefaultMessage()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("XiaoweiCloud.CalendarTask")
            .WithVersion("3.30.298.9128")
            .WithNewVersion("3.30.299.9142")
            .Build();
        using var operation = new VeredictProbingUpdateOperation(package, new InstallOptions())
        {
            ElevationOverride = true,
        };
        string defaultMessage = operation.Metadata.FailureMessage;

        var veredict = await operation.ProbeProcessVeredict(unchecked((int)0x8A150012), []);

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.Equal(defaultMessage, operation.Metadata.FailureMessage);
    }

    [Fact]
    public void WinGetDetectsAnApplicationInUseFromWinGetHresults()
    {
        Assert.True(
            WinGetPkgOperationHelper.ReportedApplicationCurrentlyRunning(
                unchecked((int)0x8A150101)
            )
        );
        Assert.True(
            WinGetPkgOperationHelper.ReportedApplicationCurrentlyRunning(
                unchecked((int)0x8A150103)
            )
        );
        Assert.True(
            WinGetPkgOperationHelper.ReportedApplicationCurrentlyRunning(
                unchecked((int)0x8A150111)
            )
        );
        Assert.False(
            WinGetPkgOperationHelper.ReportedApplicationCurrentlyRunning(
                unchecked((int)0x8A150102)
            )
        );
    }

    [Fact]
    public async Task WinGetUpdateWaitsAndRetriesWhileWindowsInstallerIsBusyThenExplainsTheFailure()
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("EpicGames.EpicGamesLauncher.Busy")
            .WithVersion("1.3.51.0")
            .WithNewVersion("1.3.210.0")
            .Build();
        using var operation = new VeredictProbingUpdateOperation(package, new InstallOptions())
        {
            ElevationOverride = true,
        };
        string defaultMessage = operation.Metadata.FailureMessage;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            var retry = await operation.ProbeProcessVeredict(unchecked((int)0x8A150102), []);
            OperationAssert.HasVeredict(retry, OperationVeredict.AutoRetry);
            Assert.True(operation.WaitsForWindowsInstallerBeforeNextAttempt);
        }

        var final = await operation.ProbeProcessVeredict(unchecked((int)0x8A150102), []);

        OperationAssert.HasVeredict(final, OperationVeredict.Failure);
        Assert.False(operation.WaitsForWindowsInstallerBeforeNextAttempt);
        Assert.True(operation.FailedBecauseWindowsInstallerBusy);
        Assert.NotEqual(defaultMessage, operation.Metadata.FailureMessage);
        Assert.Contains("Another installation was still in progress", operation.Metadata.FailureMessage);
    }

    [Fact]
    public void WinGetHelperKeepsAskingToRetryWhileWindowsInstallerIsBusy()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.BusyHelper")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();

        for (int attempt = 0; attempt <= PackageOperation.MaxWindowsInstallerBusyRetries; attempt++)
            OperationAssert.HasVeredict(
                manager.OperationHelper.GetResult(package, OperationType.Update, [], unchecked((int)0x8A150102)),
                OperationVeredict.AutoRetry
            );
    }

    [Fact]
    public async Task WinGetBusyRetryBudgetResetsAfterADifferentResult()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.BusyReset")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        using var operation = new VeredictProbingUpdateOperation(package, new InstallOptions())
        {
            ElevationOverride = true,
        };

        for (int attempt = 0; attempt < PackageOperation.MaxWindowsInstallerBusyRetries; attempt++)
            OperationAssert.HasVeredict(
                await operation.ProbeProcessVeredict(unchecked((int)0x8A150102), []),
                OperationVeredict.AutoRetry
            );
        await operation.ProbeProcessVeredict(unchecked((int)0x8A150012), []);

        OperationAssert.HasVeredict(
            await operation.ProbeProcessVeredict(unchecked((int)0x8A150102), []),
            OperationVeredict.AutoRetry
        );
    }

    [Fact]
    public async Task WinGetBusyRetryBudgetResetsWhenARunEndsWithoutAnotherResult()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.BusyCanceled")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        using var operation = new VeredictProbingUpdateOperation(package, new InstallOptions())
        {
            ElevationOverride = true,
        };

        for (int attempt = 0; attempt < PackageOperation.MaxWindowsInstallerBusyRetries; attempt++)
            OperationAssert.HasVeredict(
                await operation.ProbeProcessVeredict(unchecked((int)0x8A150102), []),
                OperationVeredict.AutoRetry
            );
        Assert.True(operation.WaitsForWindowsInstallerBeforeNextAttempt);

        operation.CompleteRun();

        Assert.False(operation.WaitsForWindowsInstallerBeforeNextAttempt);
        OperationAssert.HasVeredict(
            await operation.ProbeProcessVeredict(unchecked((int)0x8A150102), []),
            OperationVeredict.AutoRetry
        );
        Assert.True(operation.WaitsForWindowsInstallerBeforeNextAttempt);
    }

    [Theory]
    [InlineData("Uninstall failed with exit code: 1618")]
    [InlineData("Échec du programme de désinstallation avec le code de sortie : 1618")]
    public void WinGetUninstallBlockedByAnotherInstallationRetriesWithoutElevating(string exitCodeLine)
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("EpicGames.EpicOnlineServices.Busy")
            .WithVersion("4.2.1")
            .Build();

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Uninstall,
            ["Starting package uninstall...", exitCodeLine],
            unchecked((int)0x8A150030)
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.AutoRetry);
        Assert.NotEqual(true, package.OverridenOptions.RunAsAdministrator);
    }

    [Fact]
    public void WinGetUninstallFailureForAnotherReasonStillRetriesElevated()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.UninstallNeedsAdmin")
            .WithVersion("1.0.0")
            .Build();

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Uninstall,
            ["Uninstall failed with exit code: 1603", "Version 2.0.1618"],
            unchecked((int)0x8A150030)
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.AutoRetry);
        Assert.True(package.OverridenOptions.RunAsAdministrator);
    }

    [Fact]
    public async Task WindowsInstallerWaitReturnsOnceTheLockStaysFree()
    {
        var probes = new Queue<bool?>([true, true, false, true, false, false]);
        var delays = new List<TimeSpan>();

        await RunWithWindowsInstallerLockStubs(
            probes.Dequeue,
            delays,
            () => WindowsInstallerLock.WaitBeforeRetryAsync(CancellationToken.None)
        );

        Assert.Empty(probes);
        Assert.Equal(WindowsInstallerLock.SettleDelay, delays[0]);
        Assert.Equal(6, delays.Count);
        Assert.All(delays.Skip(1), d => Assert.Equal(WindowsInstallerLock.PollInterval, d));
    }

    [Fact]
    public async Task WindowsInstallerWaitGivesUpAfterTheMaximumWait()
    {
        var delays = new List<TimeSpan>();

        await RunWithWindowsInstallerLockStubs(
            () => true,
            delays,
            () => WindowsInstallerLock.WaitBeforeRetryAsync(CancellationToken.None)
        );

        TimeSpan polled = delays.Skip(1).Aggregate(TimeSpan.Zero, (sum, d) => sum + d);
        Assert.Equal(WindowsInstallerLock.MaxWait, polled);
    }

    [Fact]
    public async Task WindowsInstallerWaitFallsBackToAFixedDelayWhenTheLockCannotBeChecked()
    {
        var delays = new List<TimeSpan>();

        await RunWithWindowsInstallerLockStubs(
            () => null,
            delays,
            () => WindowsInstallerLock.WaitBeforeRetryAsync(CancellationToken.None)
        );

        Assert.Equal([WindowsInstallerLock.SettleDelay, WindowsInstallerLock.UnknownStateDelay], delays);
    }

    [Fact]
    public async Task WindowsInstallerWaitStopsWhenCanceled()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Func<bool?> originalProbe = WindowsInstallerLock.ProbeBusy;
        try
        {
            WindowsInstallerLock.ProbeBusy = () => true;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => WindowsInstallerLock.WaitBeforeRetryAsync(cancellation.Token)
            );
        }
        finally
        {
            WindowsInstallerLock.ProbeBusy = originalProbe;
        }
    }

    private static async Task RunWithWindowsInstallerLockStubs(
        Func<bool?> probe,
        List<TimeSpan> delays,
        Func<Task> body
    )
    {
        Func<bool?> originalProbe = WindowsInstallerLock.ProbeBusy;
        Func<TimeSpan, CancellationToken, Task> originalDelay = WindowsInstallerLock.Delay;
        try
        {
            WindowsInstallerLock.ProbeBusy = probe;
            WindowsInstallerLock.Delay = (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            };
            await body();
        }
        finally
        {
            WindowsInstallerLock.ProbeBusy = originalProbe;
            WindowsInstallerLock.Delay = originalDelay;
        }
    }

    private static readonly WinGetPkgOperationHelper.PortableArpEntry FfmpegPortableEntry = new(
        @"C:\Users\test\AppData\Local\Microsoft\WinGet\Packages\Gyan.FFmpeg",
        MachineScope: false
    );

    private const string FfmpegLinksDirectory = @"C:\Users\test\AppData\Local\Microsoft\WinGet\Links";

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    public void WinGetElevatesPortablesOnlyWhenTheirLinksCannotBeRecreatedByTheSameAccount(
        bool canElevateAsCurrentAccount,
        bool hasLinks,
        bool canCreateSymlinks,
        bool expected
    )
    {
        Assert.Equal(
            expected,
            WinGetPkgOperationHelper.PortableUpdateNeedsElevation(
                FfmpegPortableEntry,
                _ => hasLinks ? FfmpegLinksDirectory : null,
                directory =>
                {
                    Assert.Equal(FfmpegLinksDirectory, directory);
                    return canCreateSymlinks;
                },
                () => canElevateAsCurrentAccount
            )
        );
    }

    [Fact]
    public void WinGetDoesNotProbeAnythingForPackagesThatAreNotPortable()
    {
        Assert.False(
            WinGetPkgOperationHelper.PortableUpdateNeedsElevation(
                null,
                _ => throw new InvalidOperationException("The links folder must not be scanned"),
                _ => throw new InvalidOperationException("The symlink probe must not run"),
                () => throw new InvalidOperationException("The token must not be read")
            )
        );
    }

    [Theory]
    [InlineData(OperationType.Update, true)]
    [InlineData(OperationType.Install, true)]
    [InlineData(OperationType.Uninstall, null)]
    public void WinGetElevationRequirementsKeepPortableLinksEvenWithoutTheComApi(
        OperationType operation,
        bool? expected
    )
    {
        var manager = new WinGet();
        var package = CreatePortablePackage(manager);

        WithPortableLinkSeams(
            canElevate: true,
            canCreateSymlinks: false,
            () => manager.OperationHelper.ApplyElevationRequirements(package, new InstallOptions(), operation)
        );

        Assert.Equal(expected, package.OverridenOptions.RunAsAdministrator);
    }

    [Theory]
    [InlineData(OperationType.Update, false, true)]
    [InlineData(OperationType.Update, true, null)]
    [InlineData(OperationType.Install, false, true)]
    [InlineData(OperationType.Install, true, null)]
    public void WinGetCommandPreviewsDoNotDecidePortableLinkElevation(
        OperationType operation,
        bool standalone,
        bool? expected
    )
    {
        var manager = new WinGet();
        var package = CreatePortablePackage(manager);
        var options = new InstallOptions();

        WithPortableLinkSeams(
            canElevate: true,
            canCreateSymlinks: false,
            () =>
            {
                if (standalone)
                    manager.OperationHelper.GetStandaloneParameters(package, options, operation);
                else
                    manager.OperationHelper.GetParameters(package, options, operation);
            }
        );

        Assert.Equal(expected, package.OverridenOptions.RunAsAdministrator);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WinGetPortableLinkElevationNeverOverridesAnEarlierDecision(bool earlierDecision)
    {
        var package = CreatePortablePackage(new WinGet());
        package.OverridenOptions.RunAsAdministrator = earlierDecision;

        WithPortableLinkSeams(
            canElevate: true,
            canCreateSymlinks: false,
            () => WinGetPkgOperationHelper.ApplyPortableLinkElevation(
                package,
                OperationType.Update,
                FfmpegPortableEntry
            )
        );

        Assert.Equal(earlierDecision, package.OverridenOptions.RunAsAdministrator);
    }

    [Fact]
    public void WinGetPortableLinkElevationIsNotAppliedToBrokeredOperations()
    {
        var package = CreatePortablePackage(new WinGet());
        Settings.Set(Settings.K.UseAgentBroker, true);

        WithPortableLinkSeams(
            canElevate: true,
            canCreateSymlinks: false,
            () => WinGetPkgOperationHelper.ApplyPortableLinkElevation(
                package,
                OperationType.Update,
                FfmpegPortableEntry
            )
        );

        Assert.Null(package.OverridenOptions.RunAsAdministrator);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    public void WinGetPortableLinkElevationFollowsTheRunRouteRatherThanTheSetting(
        bool delegationEnabled,
        bool routeThroughAgent,
        bool expectElevation)
    {
        var package = CreatePortablePackage(new WinGet());
        Settings.Set(Settings.K.UseAgentBroker, delegationEnabled);

        InRun(routeThroughAgent, () => WithPortableLinkSeams(
            canElevate: true,
            canCreateSymlinks: false,
            () => WinGetPkgOperationHelper.ApplyPortableLinkElevation(
                package,
                OperationType.Update,
                FfmpegPortableEntry
            )
        ));

        Assert.Equal(expectElevation ? true : null, package.OverridenOptions.RunAsAdministrator);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, null)]
    public void WinGetPortableLinksNeedElevationHereWithDelegationOnEvenWhenTheAccountCannotApproveIt(
        bool delegationEnabled,
        bool? expected)
    {
        // Run here instead of through the Agent, an update that cannot recreate the aliases
        // unelevated needs elevation, so that a standard account keeps the Agent's verdict;
        // without delegation, it runs unelevated as before.
        var package = CreatePortablePackage(new WinGet());
        Settings.Set(Settings.K.UseAgentBroker, delegationEnabled);

        InRun(throughAgent: false, () => WithPortableLinkSeams(
            canElevate: false,
            canCreateSymlinks: false,
            () => WinGetPkgOperationHelper.ApplyPortableLinkElevation(
                package,
                OperationType.Update,
                FfmpegPortableEntry
            )
        ));

        Assert.Equal(expected, package.OverridenOptions.RunAsAdministrator);
    }

    /// <summary>
    /// Runs <paramref name="body"/> as part of an operation run whose route is decided, in a
    /// flow of its own so that the route does not outlive it.
    /// </summary>
    private static void InRun(bool throughAgent, Action body) =>
        Task.Run(() =>
        {
            OperationRoute.Begin().Value = throughAgent;
            body();
        }).GetAwaiter().GetResult();

    [Fact]
    public void WinGetPortableLinkElevationSurvivesAFailingLinksScan()
    {
        var package = CreatePortablePackage(new WinGet());
        var originalFind = WinGetPkgOperationHelper.FindPortableLinksDirectory;
        WinGetPkgOperationHelper.FindPortableLinksDirectory = _ => throw new IOException("Access denied");
        try
        {
            WithPortableLinkSeams(
                canElevate: true,
                canCreateSymlinks: false,
                () => WinGetPkgOperationHelper.ApplyPortableLinkElevation(
                    package,
                    OperationType.Update,
                    FfmpegPortableEntry
                ),
                replaceLinksScan: false
            );
        }
        finally
        {
            WinGetPkgOperationHelper.FindPortableLinksDirectory = originalFind;
        }

        Assert.Null(package.OverridenOptions.RunAsAdministrator);
    }

    [Fact]
    public void WinGetFindsTheLinksFolderOnlyWhenALinkPointsIntoTheInstallLocation()
    {
        string installLocation = Path.Combine(_testRoot, "Packages", "Gyan.FFmpeg");
        string otherLocation = Path.Combine(_testRoot, "Packages", "Gyan.FFmpegPlus");
        string linksDirectory = Path.Combine(_testRoot, "Links");
        Directory.CreateDirectory(Path.Combine(installLocation, "bin"));
        Directory.CreateDirectory(otherLocation);
        Directory.CreateDirectory(linksDirectory);
        File.WriteAllText(Path.Combine(installLocation, "bin", "ffmpeg.exe"), "");
        File.WriteAllText(Path.Combine(otherLocation, "ffmpeg.exe"), "");
        File.WriteAllText(Path.Combine(linksDirectory, "notalink.exe"), "");
        var entry = new WinGetPkgOperationHelper.PortableArpEntry(installLocation, MachineScope: false);

        Assert.Null(WinGetPkgOperationHelper.FindLinksDirectoryPointingInto(entry, [linksDirectory]));
        Assert.Null(
            WinGetPkgOperationHelper.FindLinksDirectoryPointingInto(
                entry,
                [Path.Combine(_testRoot, "Missing")]
            )
        );

        if (!WinGetPkgOperationHelper.ProbeSymlinkCreation(linksDirectory))
            return;

        File.CreateSymbolicLink(
            Path.Combine(linksDirectory, "ffmpegplus.exe"),
            Path.Combine(otherLocation, "ffmpeg.exe")
        );
        Assert.Null(WinGetPkgOperationHelper.FindLinksDirectoryPointingInto(entry, [linksDirectory]));

        File.CreateSymbolicLink(
            Path.Combine(linksDirectory, "ffmpeg.exe"),
            Path.Combine(installLocation, "bin", "ffmpeg.exe")
        );
        Assert.Equal(
            linksDirectory,
            WinGetPkgOperationHelper.FindLinksDirectoryPointingInto(entry, [linksDirectory])
        );
    }

    [Fact]
    public void WinGetSymlinkProbeLeavesNothingBehind()
    {
        string linksDirectory = Path.Combine(_testRoot, "ProbeRoot", "Links");
        Directory.CreateDirectory(linksDirectory);

        WinGetPkgOperationHelper.ProbeSymlinkCreation(linksDirectory);

        Assert.Equal([linksDirectory], Directory.GetDirectories(Path.Combine(_testRoot, "ProbeRoot")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(linksDirectory));
    }

    [Fact]
    public void WinGetRetriesAPerUserPortableUnelevatedOnceWhenItRefusesTheLinkElevation()
    {
        var manager = new WinGet();
        var package = CreatePortablePackage(manager);
        var veredicts = new List<OperationVeredict>();

        WithPortableLinkSeams(
            canElevate: true,
            canCreateSymlinks: false,
            () => WithProcessElevated(
                false,
                () =>
                {
                    manager.OperationHelper.ApplyElevationRequirements(package, new InstallOptions(), OperationType.Update);
                    Assert.True(package.OverridenOptions.RunAsAdministrator);

                    veredicts.Add(
                        manager.OperationHelper.GetResult(package, OperationType.Update, [], unchecked((int)0x8A15007Du))
                    );
                    Assert.False(package.OverridenOptions.RunAsAdministrator);

                    manager.OperationHelper.ApplyElevationRequirements(package, new InstallOptions(), OperationType.Update);
                    veredicts.Add(
                        manager.OperationHelper.GetResult(package, OperationType.Update, [], unchecked((int)0x8A15007Du))
                    );
                }
            )
        );

        Assert.Equal([OperationVeredict.AutoRetry, OperationVeredict.Failure], veredicts);
        Assert.False(package.OverridenOptions.RunAsAdministrator);
        Assert.True(WinGetPkgOperationHelper.ElevatedPerUserPortablesRefused);
    }

    [Theory]
    [InlineData(0x8A150014u)]
    [InlineData(0x8A150102u)]
    public void WinGetStillRetriesAPerUserPortableUnelevatedAfterAnEarlierElevatedRetry(uint firstReturnCode)
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);
        var package = CreatePortablePackage(manager);
        NativePackageHandler.AddLocalIdentifier(package, @"ARP\User\X64\Gyan.FFmpeg");
        var veredicts = new List<OperationVeredict>();

        WithPortableLinkSeams(
            canElevate: true,
            canCreateSymlinks: false,
            () => WithProcessElevated(
                false,
                () =>
                {
                    manager.OperationHelper.ApplyElevationRequirements(package, new InstallOptions(), OperationType.Update);
                    veredicts.Add(
                        manager.OperationHelper.GetResult(package, OperationType.Update, [], unchecked((int)firstReturnCode))
                    );
                    Assert.True(package.OverridenOptions.RunAsAdministrator);

                    manager.OperationHelper.ApplyElevationRequirements(package, new InstallOptions(), OperationType.Update);
                    veredicts.Add(
                        manager.OperationHelper.GetResult(package, OperationType.Update, [], unchecked((int)0x8A15007Du))
                    );
                }
            )
        );

        Assert.Equal([OperationVeredict.AutoRetry, OperationVeredict.AutoRetry], veredicts);
        Assert.False(package.OverridenOptions.RunAsAdministrator);
    }

    [Fact]
    public void WinGetDoesNotRetryAnElevationItDidNotForceForPortableLinks()
    {
        var manager = new WinGet();
        var package = CreatePortablePackage(manager);
        package.OverridenOptions.RunAsAdministrator = true;

        var veredict = OperationVeredict.Success;
        WithProcessElevated(
            false,
            () => veredict = manager.OperationHelper.GetResult(
                package,
                OperationType.Update,
                [],
                unchecked((int)0x8A15007Du)
            )
        );

        Assert.Equal(OperationVeredict.Failure, veredict);
        Assert.True(package.OverridenOptions.RunAsAdministrator);
        Assert.False(WinGetPkgOperationHelper.ElevatedPerUserPortablesRefused);
    }

    [Fact]
    public void WinGetDoesNotRetryAMachineScopePortableUnelevated()
    {
        var manager = new WinGet();
        var package = CreatePortablePackage(manager);
        var machineEntry = FfmpegPortableEntry with { MachineScope = true };

        var veredict = OperationVeredict.Success;
        WithPortableLinkSeams(
            canElevate: true,
            canCreateSymlinks: false,
            () => WithProcessElevated(
                false,
                () =>
                {
                    WinGetPkgOperationHelper.ApplyPortableLinkElevation(package, OperationType.Update, machineEntry);
                    veredict = manager.OperationHelper.GetResult(
                        package,
                        OperationType.Update,
                        [],
                        unchecked((int)0x8A15007Du)
                    );
                }
            )
        );

        Assert.Equal(OperationVeredict.Failure, veredict);
        Assert.True(package.OverridenOptions.RunAsAdministrator);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, true)]
    public void WinGetStopsElevatingPerUserPortablesForLinksOnceItRefusedTo(bool machineScope, bool? expected)
    {
        var package = CreatePortablePackage(new WinGet());
        WinGetPkgOperationHelper.ElevatedPerUserPortablesRefused = true;

        WithPortableLinkSeams(
            canElevate: true,
            canCreateSymlinks: false,
            () => WinGetPkgOperationHelper.ApplyPortableLinkElevation(
                package,
                OperationType.Update,
                FfmpegPortableEntry with { MachineScope = machineScope }
            )
        );

        Assert.Equal(expected, package.OverridenOptions.RunAsAdministrator);
    }

    [Fact]
    public void WinGetFinishesAPerUserPortableUpdateUnelevatedAfterTheElevatedAttemptIsRefused()
    {
        if (CoreTools.IsAdministrator())
            return;

        var (status, output, elevator, cmd) = RunPortableUpdateAgainstARefusingElevator(new InstallOptions());

        var launched = output.Where(line => line.StartsWith(" - FileName:", StringComparison.Ordinal)).ToList();
        Assert.Equal(OperationStatus.Succeeded, status);
        Assert.Equal(2, launched.Count);
        Assert.Contains(elevator, launched[0]);
        Assert.Contains(cmd, launched[1]);
        Assert.DoesNotContain(elevator, launched[1]);
        Assert.Contains(output, line => line.Contains("Retrying operation automatically"));
        Assert.True(WinGetPkgOperationHelper.ElevatedPerUserPortablesRefused);
    }

    [Fact]
    public void WinGetDoesNotRetryAPerUserPortableUnelevatedWhenTheOperationItselfAsksForAdministratorRights()
    {
        if (CoreTools.IsAdministrator())
            return;

        var (status, output, elevator, _) = RunPortableUpdateAgainstARefusingElevator(
            new InstallOptions { RunAsAdministrator = true }
        );

        var launched = output.Where(line => line.StartsWith(" - FileName:", StringComparison.Ordinal)).ToList();
        Assert.Equal(OperationStatus.Failed, status);
        Assert.Single(launched);
        Assert.Contains(elevator, launched[0]);
        Assert.DoesNotContain(output, line => line.Contains("Retrying operation automatically"));
        Assert.True(WinGetPkgOperationHelper.ElevatedPerUserPortablesRefused);
    }

    [Fact]
    public void WinGetJudgesThePortableRetryOnTheOperationsOwnOptionsRatherThanTheSavedOnes()
    {
        var manager = new WinGet();
        var package = CreatePortablePackage(manager);
        var veredicts = new List<OperationVeredict>();

        WithPortableLinkSeams(
            canElevate: true,
            canCreateSymlinks: false,
            () => WithProcessElevated(
                false,
                () =>
                {
                    manager.OperationHelper.ApplyElevationRequirements(package, new InstallOptions(), OperationType.Update);
                    veredicts.Add(
                        manager.OperationHelper.GetResult(
                            package,
                            OperationType.Update,
                            [],
                            unchecked((int)0x8A15007Du),
                            new InstallOptions { RunAsAdministrator = true }
                        )
                    );
                }
            )
        );

        Assert.Equal([OperationVeredict.Failure], veredicts);
        Assert.True(package.OverridenOptions.RunAsAdministrator);
        Assert.True(WinGetPkgOperationHelper.ElevatedPerUserPortablesRefused);
    }

    private (OperationStatus Status, List<string> Output, string Elevator, string Cmd) RunPortableUpdateAgainstARefusingElevator(
        InstallOptions options
    )
    {
        string cmd = Path.Join(Environment.SystemDirectory, "cmd.exe");
        var manager = new WinGet
        {
            Status = new ManagerStatus
            {
                Found = true,
                ExecutablePath = cmd,
                ExecutableCallArgs = "",
                OperationCallArgs = ["/c", "exit", "0"],
            },
        };
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithName("RipGrep MSVC")
            .WithId("BurntSushi.ripgrep.MSVC")
            .WithVersion("15.2.0")
            .WithNewVersion("16.0.0")
            .Build();
        string refusingElevator = FailingCommandScript.Create(
            _testRoot,
            unchecked((int)0x8A15007Du),
            "The requested operation is not permitted from an administrator context on packages installed within the user scope."
        );
        _ = new DiscoverablePackagesLoader([]);
        _ = new UpgradablePackagesLoader([]);
        _ = new InstalledPackagesLoader([]);

        string previousElevator = CoreData.ElevatorPath;
        string previousElevatorArgs = CoreData.ElevatorArgs;
        CoreData.ElevatorPath = refusingElevator;
        CoreData.ElevatorArgs = "";
        UpdatePackageOperation? operation = null;
        try
        {
            WithPortableLinkSeams(
                canElevate: true,
                canCreateSymlinks: false,
                () => WithProcessElevated(
                    false,
                    () =>
                    {
                        operation = new UpdatePackageOperation(package, options, IgnoreParallelInstalls: true);
                        Assert.True(Task.Run(() => operation.MainThread()).Wait(TimeSpan.FromSeconds(60)));
                    }
                )
            );
        }
        finally
        {
            CoreData.ElevatorPath = previousElevator;
            CoreData.ElevatorArgs = previousElevatorArgs;
            operation?.Dispose();
        }

        return (operation!.Status, operation.GetOutput().Select(line => line.Item1).ToList(), refusingElevator, cmd);
    }

    private static void WithProcessElevated(bool elevated, Action run)
    {
        Func<bool> previous = WinGetPkgOperationHelper.ProcessIsElevated;
        WinGetPkgOperationHelper.ProcessIsElevated = () => elevated;
        try
        {
            run();
        }
        finally
        {
            WinGetPkgOperationHelper.ProcessIsElevated = previous;
        }
    }

    private static Package CreatePortablePackage(WinGet manager) =>
        new PackageBuilder()
            .WithManager(manager)
            .WithName("FFmpeg")
            .WithId("Gyan.FFmpeg")
            .WithVersion("8.0")
            .Build();

    private static void WithPortableLinkSeams(
        bool canElevate,
        bool canCreateSymlinks,
        Action run,
        bool replaceLinksScan = true
    )
    {
        var originalRead = WinGetPkgOperationHelper.ReadPortableArpEntry;
        var originalFind = WinGetPkgOperationHelper.FindPortableLinksDirectory;
        var originalProbe = WinGetPkgOperationHelper.CanCreateSymlinksIn;
        var originalElevate = WinGetPkgOperationHelper.CanElevateAsCurrentAccount;
        WinGetPkgOperationHelper.ReadPortableArpEntry = _ => FfmpegPortableEntry;
        if (replaceLinksScan)
            WinGetPkgOperationHelper.FindPortableLinksDirectory = _ => FfmpegLinksDirectory;
        WinGetPkgOperationHelper.CanCreateSymlinksIn = _ => canCreateSymlinks;
        WinGetPkgOperationHelper.CanElevateAsCurrentAccount = () => canElevate;
        try
        {
            run();
        }
        finally
        {
            WinGetPkgOperationHelper.ReadPortableArpEntry = originalRead;
            WinGetPkgOperationHelper.FindPortableLinksDirectory = originalFind;
            WinGetPkgOperationHelper.CanCreateSymlinksIn = originalProbe;
            WinGetPkgOperationHelper.CanElevateAsCurrentAccount = originalElevate;
        }
    }

    [Fact]
    public void WinGetDoesNotTreatRawInstallerExitCode26AsAnApplicationInUse()
    {
        Assert.False(WinGetPkgOperationHelper.ReportedApplicationCurrentlyRunning(26));
    }

    [Fact]
    public void WinGetGuessesASingleCloseProcessNameWhenTheDisplayNameMatchesTheIdTail()
    {
        var package = new PackageBuilder()
            .WithManager(new WinGet())
            .WithId("Spotify.Spotify")
            .WithName("Spotify")
            .Build();

        Assert.Equal(["Spotify"], PackageOperation.GuessCloseProcessNames(package));
    }

    [Fact]
    public void WinGetGuessesCloseProcessNamesFromDisplayNameAndIdTail()
    {
        var package = new PackageBuilder()
            .WithManager(new WinGet())
            .WithId("Git.Git")
            .WithName("Git")
            .Build();

        Assert.Equal(["Git"], PackageOperation.GuessCloseProcessNames(package));

        var spaced = new PackageBuilder()
            .WithManager(new WinGet())
            .WithId("SomeVendor.ToolName")
            .WithName("Some Vendor Tool")
            .Build();

        Assert.Equal(["ToolName"], PackageOperation.GuessCloseProcessNames(spaced));
    }

    [Fact]
    public void WinGetDoesNotGuessTheCurrentProcessAsACloseTarget()
    {
        using Process currentProcess = Process.GetCurrentProcess();
        string current = currentProcess.ProcessName;
        var package = new PackageBuilder()
            .WithManager(new WinGet())
            .WithId($"Vendor.{current}")
            .WithName(current)
            .Build();

        Assert.Empty(PackageOperation.GuessCloseProcessNames(package));
        Assert.Empty(PackageOperation.GetRunningCloseProcessNames(package));
    }

    [Fact]
    public async Task WinGetApplicationCurrentlyRunningExplainsTheFailureToTheUser()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Spotify.Spotify")
            .WithName("Spotify")
            .WithVersion("1.2.74.357")
            .WithNewVersion("1.2.75.458")
            .Build();
        using var operation = new VeredictProbingUpdateOperation(package, new InstallOptions());
        string defaultMessage = operation.Metadata.FailureMessage;

        var veredict = await operation.ProbeProcessVeredict(
            unchecked((int)0x8A150101),
            [
                "Found Spotify [Spotify.Spotify] Version 1.2.75.458",
                "This application is currently running.",
            ]
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.NotEqual(defaultMessage, operation.Metadata.FailureMessage);
        Assert.Contains("currently running", operation.Metadata.FailureMessage);
        Assert.False(operation.Metadata.FailureMessage.EndsWith('.'));
        Assert.True(operation.FailedBecauseApplicationRunning);
    }

    [Fact]
    public async Task WinGetFailureWithBareExitCode26KeepsTheDefaultMessage()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Spotify.Spotify")
            .WithName("Spotify")
            .WithVersion("1.2.74.357")
            .WithNewVersion("1.2.75.458")
            .Build();
        using var operation = new VeredictProbingUpdateOperation(package, new InstallOptions());
        string defaultMessage = operation.Metadata.FailureMessage;

        var veredict = await operation.ProbeProcessVeredict(26, []);

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.Equal(defaultMessage, operation.Metadata.FailureMessage);
        Assert.False(operation.FailedBecauseApplicationRunning);
        Assert.False(PackageOperation.CanRetryClosingRunningApp(operation));
        Assert.False(PackageOperation.CanIgnoreUpdatesAfterFailure(operation));
    }

    [Fact]
    public void WinGetRecognisesOnlyTheUpgradeNotSupportedCode()
    {
        Assert.True(WinGetPkgOperationHelper.ReportedUpdateNotSupported(unchecked((int)0x8A150114)));
        Assert.False(WinGetPkgOperationHelper.ReportedUpdateNotSupported(unchecked((int)0x8A150014)));
        Assert.False(WinGetPkgOperationHelper.ReportedUpdateNotSupported(0));
    }

    [Fact]
    public async Task WinGetUpdateNotSupportedExplainsTheFailureAndOffersToIgnoreUpdates()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.SelfUpdatingTool")
            .WithName("MSYS2")
            .WithVersion("20260611")
            .WithNewVersion("20260927")
            .Build();
        using var operation = new VeredictProbingUpdateOperation(package, new InstallOptions());
        string defaultMessage = operation.Metadata.FailureMessage;

        var veredict = await operation.ProbeProcessVeredict(
            unchecked((int)0x8A150114),
            [
                "Found MSYS2 [Contoso.SelfUpdatingTool] Version 20260927",
                "The package cannot be upgraded using winget. Please use the method provided by the publisher for upgrading this package.",
            ]
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.NotEqual(defaultMessage, operation.Metadata.FailureMessage);
        Assert.Contains("MSYS2", operation.Metadata.FailureMessage);
        Assert.False(operation.Metadata.FailureMessage.EndsWith('.'));
        Assert.True(operation.FailedBecauseUpdateNotSupported);
        Assert.True(PackageOperation.CanIgnoreUpdatesAfterFailure(operation));
        Assert.False(PackageOperation.IsWorthRetryingInBulk(operation));
        Assert.False(operation.FailedBecauseApplicationRunning);
        Assert.True(WinGetPkgOperationHelper.IsStuckUpgradeLoop(package));

        veredict = await operation.ProbeProcessVeredict(26, []);

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.Equal(defaultMessage, operation.Metadata.FailureMessage);
        Assert.False(PackageOperation.CanIgnoreUpdatesAfterFailure(operation));
        Assert.True(PackageOperation.IsWorthRetryingInBulk(operation));
    }

    [Fact]
    public void WinGetHidesARefusedUpdateOnlyUntilANewerVersionIsOffered()
    {
        var manager = new WinGet();
        var refused = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.RefusedUpdate")
            .WithVersion("20260611")
            .WithNewVersion("20260927")
            .Build();
        var newer = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.RefusedUpdate")
            .WithVersion("20260611")
            .WithNewVersion("20261025")
            .Build();
        Assert.False(WinGetPkgOperationHelper.IsStuckUpgradeLoop(refused));

        var veredict = manager.OperationHelper.GetResult(
            refused,
            OperationType.Update,
            [],
            unchecked((int)0x8A150114)
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.True(WinGetPkgOperationHelper.IsStuckUpgradeLoop(refused));
        Assert.False(WinGetPkgOperationHelper.IsStuckUpgradeLoop(newer));
    }

    [Fact]
    public void WinGetDoesNotHideAnythingWhenAnInstallIsRefused()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.RefusedInstall")
            .WithVersion("20260611")
            .WithNewVersion("20260927")
            .Build();

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Install,
            [],
            unchecked((int)0x8A150114)
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.False(WinGetPkgOperationHelper.IsStuckUpgradeLoop(package));
        Assert.Null(
            manager.OperationHelper.GetFailureExplanation(package, OperationType.Install, [], unchecked((int)0x8A150114))
        );
        Assert.True(manager.OperationHelper.UpdateWasRefusedByPublisher([], unchecked((int)0x8A150114)));
        Assert.False(manager.OperationHelper.UpdateWasRefusedByPublisher([], unchecked((int)0x8A150014)));
    }

    [Theory]
    [InlineData(OperationType.Update, "could not be updated")]
    [InlineData(OperationType.Uninstall, "could not be uninstalled")]
    public void WinGetExplainsAMissingUninstaller(OperationType operation, string expected)
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("GanttProject.GanttProject")
            .WithName("GanttProject")
            .WithVersion("3.3.3323")
            .WithNewVersion("3.3.3330")
            .Build();
        string[] output =
        [
            "Successfully verified installer hash",
            "Starting package uninstall...",
            "An unexpected error occurred while executing the command: ",
            "0x800401f5 : Application not found",
        ];

        var explanation = manager.OperationHelper.GetFailureExplanation(
            package,
            operation,
            output,
            unchecked((int)0x800401F5)
        );

        Assert.NotNull(explanation);
        Assert.Contains("GanttProject", explanation);
        Assert.Contains(expected, explanation);
        Assert.Contains("uninstaller could not be found", explanation);
    }

    [Fact]
    public void WinGetDoesNotExplainAMissingUninstallerForAnInstall()
    {
        var manager = new WinGet();
        var package = new PackageBuilder().WithManager(manager).WithId("GanttProject.GanttProject").Build();

        Assert.Null(
            manager.OperationHelper.GetFailureExplanation(package, OperationType.Install, [], unchecked((int)0x800401F5))
        );
    }

    [Fact]
    public void WinGetExplainsAnElevatedChangeToAPerUserPackage()
    {
        var manager = new WinGet();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("bootandy.dust")
            .WithName("dust")
            .WithVersion("1.2.7")
            .WithNewVersion("1.2.8")
            .Build();
        int refused = unchecked((int)0x8A15007D);
        Func<bool> previous = WinGetPkgOperationHelper.ProcessIsElevated;
        try
        {
            WinGetPkgOperationHelper.ProcessIsElevated = () => false;

            OperationAssert.HasVeredict(
                manager.OperationHelper.GetResult(package, OperationType.Update, [], refused),
                OperationVeredict.Failure
            );
            string? fromOption = manager.OperationHelper.GetFailureExplanation(
                package,
                OperationType.Update,
                [],
                refused,
                new InstallOptions { RunAsAdministrator = true }
            );
            Assert.NotNull(fromOption);
            Assert.Contains("dust", fromOption);
            Assert.Contains("\"Run as admin\"", fromOption);

            string? forced = manager.OperationHelper.GetFailureExplanation(
                package,
                OperationType.Update,
                [],
                refused,
                new InstallOptions()
            );
            Assert.NotNull(forced);
            Assert.DoesNotContain("\"Run as admin\"", forced);

            WinGetPkgOperationHelper.ProcessIsElevated = () => true;
            string? elevatedApp = manager.OperationHelper.GetFailureExplanation(
                package,
                OperationType.Update,
                [],
                refused,
                new InstallOptions { RunAsAdministrator = true }
            );
            Assert.NotNull(elevatedApp);
            Assert.Contains("regular user", elevatedApp);

            Assert.Null(
                manager.OperationHelper.GetFailureExplanation(
                    package,
                    OperationType.Update,
                    [],
                    unchecked((int)0x8A150056),
                    new InstallOptions { RunAsAdministrator = true }
                )
            );
        }
        finally
        {
            WinGetPkgOperationHelper.ProcessIsElevated = previous;
        }
    }

    [Fact]
    public void WinGetDoesNotOfferTheIntegritySkipRetryWhenTheOperationRunsElevated()
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);

        Assert.False(
            PackageOperation.CanRetrySkippingIntegrityChecks(
                manager,
                new InstallOptions(),
                OperationType.Update,
                willRunElevated: true
            )
        );
        Assert.True(
            PackageOperation.CanRetrySkippingIntegrityChecks(
                manager,
                new InstallOptions(),
                OperationType.Update,
                willRunElevated: false
            )
        );
    }

    [Fact]
    public void WinGetOffersTheIntegritySkipRetryWhenElevatedOnPinget()
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.BundledPinget);

        Assert.True(
            PackageOperation.CanRetrySkippingIntegrityChecks(
                manager,
                new InstallOptions(),
                OperationType.Update,
                willRunElevated: true
            )
        );
    }

    [Fact]
    public void WinGetDoesNotOfferTheIntegritySkipRetryOnUninstall()
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.SystemWinGet);

        Assert.False(
            PackageOperation.CanRetrySkippingIntegrityChecks(
                manager,
                new InstallOptions(),
                OperationType.Uninstall,
                willRunElevated: false
            )
        );
        Assert.DoesNotContain(
            "--ignore-security-hash",
            manager.OperationHelper.GetParameters(
                new PackageBuilder().WithManager(manager).WithId("Contoso.Tool").Build(),
                new InstallOptions { SkipHashCheck = true },
                OperationType.Uninstall
            )
        );
    }

    [Fact]
    public void OtherManagersKeepTheIntegritySkipRetryOnUninstall()
    {
        var manager = new Infrastructure.Fakes.TestPackageManager();

        Assert.True(
            PackageOperation.CanRetrySkippingIntegrityChecks(
                manager,
                new InstallOptions(),
                OperationType.Uninstall,
                willRunElevated: true
            )
        );
    }

    [Fact]
    public void WinGetNeverOffersTheIntegritySkipRetryWhenAlreadySkipping()
    {
        var manager = new WinGet();
        SetCliToolKind(manager, WinGetCliToolKind.BundledPinget);

        Assert.False(
            PackageOperation.CanRetrySkippingIntegrityChecks(
                manager,
                new InstallOptions { SkipHashCheck = true },
                OperationType.Update,
                willRunElevated: false
            )
        );
    }

    private sealed class VeredictProbingUpdateOperation : UpdatePackageOperation
    {
        public VeredictProbingUpdateOperation(IPackage package, InstallOptions options)
            : base(package, options) { }

        public bool? ElevationOverride { get; set; }

        public override bool WillRunElevated => ElevationOverride ?? base.WillRunElevated;

        public Task<OperationVeredict> ProbeProcessVeredict(int returnCode, List<string> output)
            => GetProcessVeredict(returnCode, output);

        public void CompleteRun() => OnRunCompleted();
    }

    private static void SetCliToolKind(WinGet manager, WinGetCliToolKind kind)
    {
        typeof(WinGet)
            .GetProperty(nameof(WinGet.SelectedCliToolKind), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetSetMethod(nonPublic: true)!
            .Invoke(manager, [kind]);
    }

    private sealed class FixedVersionsWinGet(IReadOnlyList<string> versions) : WinGet
    {
        protected override IReadOnlyList<string> ListVersionsForUpdateSelection(
            IPackage update,
            bool includePreReleases
        ) => versions;
    }

    private sealed class TestableWinGet : WinGet
    {
        public IReadOnlyList<Package> InvokeGetInstalledPackages() => base.GetInstalledPackages_UnSafe();

        public IReadOnlyList<Package> InvokeGetAvailableUpdates() => base.GetAvailableUpdates_UnSafe();
    }

    private static IManagerSource GetExpectedSource(WinGet manager, LocalSourceKind expectedSourceKind) =>
        expectedSourceKind switch
        {
            LocalSourceKind.MicrosoftStore => manager.MicrosoftStoreSource,
            LocalSourceKind.LocalPc => manager.LocalPcSource,
            LocalSourceKind.Android => manager.AndroidSubsystemSource,
            LocalSourceKind.Steam => manager.SteamSource,
            LocalSourceKind.Ubisoft => manager.UbisoftConnectSource,
            LocalSourceKind.Gog => manager.GOGSource,
            _ => throw new ArgumentOutOfRangeException(nameof(expectedSourceKind)),
        };

    private static void SetNoPackagesHaveBeenLoaded(bool value)
    {
        typeof(WinGet)
            .GetProperty(nameof(WinGet.NO_PACKAGES_HAVE_BEEN_LOADED))!
            .GetSetMethod(nonPublic: true)!
            .Invoke(null, [value]);
    }

    private static IPackage CreatePingetQueryPackage()
    {
        return new PackageBuilder()
            .WithManager(new WinGet())
            .WithName("Contoso Tool")
            .WithId("Contoso.Tool")
            .WithVersion("1.2.3")
            .Build();
    }

    private static ShowResult CreatePingetShowResult(
        string? description = "Contoso description",
        string? shortDescription = null,
        IReadOnlyList<string>? installerUrls = null
    )
    {
        var package = new SearchMatch
        {
            SourceName = "winget",
            SourceKind = SourceKind.PreIndexed,
            Id = "Contoso.Tool",
            Name = "Contoso Tool",
            Version = "1.2.3",
        };
        var installer = new Installer
        {
            Architecture = "x64",
            InstallerType = "exe",
            Url = "https://example.test/installer.exe",
            Sha256 = "ABC123",
            ReleaseDate = "2026-04-27",
            PackageDependencies = ["Contoso.Dependency [2.0]"],
        };
        List<Installer> installers = installerUrls is null
            ? [installer]
            : [.. installerUrls.Select(url => installer with { Url = url })];

        return new ShowResult
        {
            Package = package,
            Manifest = new Manifest
            {
                Id = "Contoso.Tool",
                Name = "Contoso Tool",
                Version = "1.2.3",
                Author = "Contoso",
                Description = description,
                ShortDescription = shortDescription,
                License = "MIT",
                PackageUrl = "https://example.test/tool",
                Publisher = "Contoso Ltd.",
                ReleaseNotes = "Release notes",
                Tags = ["utility"],
                PackageDependencies = ["Contoso.Runtime"],
                Installers = installers,
            },
            SelectedInstaller = installers.FirstOrDefault(),
            StructuredDocument = new Dictionary<string, object?>(),
        };
    }

    private static ShowResult CreateScopedPingetShowResult(
        string? requestedScope,
        IReadOnlyList<string>? scopes = null
    )
    {
        ShowResult result = CreatePingetShowResult();
        Installer template = result.Manifest.Installers[0];
        List<Installer> installers =
        [
            .. (scopes ?? [PackageScope.User, PackageScope.Machine]).Select(scope =>
                template with { Scope = scope, Url = $"https://example.test/{scope}.exe" }
            ),
        ];

        return result with
        {
            Manifest = result.Manifest with { Installers = installers },
            SelectedInstaller = installers.FirstOrDefault(installer =>
                requestedScope is null || installer.Scope == requestedScope
            ),
        };
    }

    public enum LocalSourceKind
    {
        MicrosoftStore,
        LocalPc,
        Android,
        Steam,
        Ubisoft,
        Gog,
    }

    private sealed class TestWinGetManagerHelper : IWinGetManagerHelper
    {
        public Func<IReadOnlyList<Package>> GetAvailableUpdatesHandler { get; set; } = static () => [];
        public Func<IReadOnlyList<Package>> GetInstalledPackagesHandler { get; set; } = static () => [];
        public Func<string, IReadOnlyList<Package>> FindPackagesHandler { get; set; } = static _ => [];
        public Func<IReadOnlyList<IManagerSource>> GetSourcesHandler { get; set; } = static () => [];
        public Func<IPackage, IReadOnlyList<string>> GetInstallableVersionsHandler { get; set; } =
            static _ => [];
        public Action<IPackageDetails> GetPackageDetailsHandler { get; set; } = static _ => { };

        public IReadOnlyList<Package> GetAvailableUpdates_UnSafe() => GetAvailableUpdatesHandler();

        public IReadOnlyList<Package> GetInstalledPackages_UnSafe() => GetInstalledPackagesHandler();

        public IReadOnlyList<Package> FindPackages_UnSafe(string query) => FindPackagesHandler(query);

        public IReadOnlyList<IManagerSource> GetSources_UnSafe() => GetSourcesHandler();

        public IReadOnlyList<string> GetInstallableVersions_Unsafe(IPackage package) =>
            GetInstallableVersionsHandler(package);

        public void GetPackageDetails_UnSafe(IPackageDetails details) => GetPackageDetailsHandler(details);
    }

    private sealed class TestPingetPackageDetailsProvider(Action<IPackageDetails> handler)
        : IPingetPackageDetailsProvider
    {
        public bool LoadPackageDetails(IPackageDetails details, INativeTaskLogger logger)
        {
            handler(details);
            return true;
        }
    }

    private sealed class EnumeratorThrowingReadOnlyList<T>(IReadOnlyList<T> items) : IReadOnlyList<T>
    {
        public int Count => items.Count;

        public T this[int index] => items[index];

        IEnumerator<T> IEnumerable<T>.GetEnumerator() =>
            throw new InvalidCastException("Enumeration is not available for this WinRT projection.");

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() =>
            throw new InvalidCastException("Enumeration is not available for this WinRT projection.");
    }

    private sealed class TestNativeTaskLogger : INativeTaskLogger
    {
        public List<string> Lines { get; } = [];
        public int? ReturnCode { get; private set; }

        public IReadOnlyList<string> AsColoredString(bool verbose = false) => Lines;

        public void Close(int returnCode) => ReturnCode = returnCode;

        public void Error(Exception? e) => Lines.Add(e?.Message ?? "");

        public void Error(IReadOnlyList<string> lines) => Lines.AddRange(lines);

        public void Error(string? line) => Lines.Add(line ?? "");

        public void Log(IReadOnlyList<string> lines) => Lines.AddRange(lines);

        public void Log(string? line) => Lines.Add(line ?? "");
    }
}
#endif
