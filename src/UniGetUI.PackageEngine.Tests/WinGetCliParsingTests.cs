#if WINDOWS
using UniGetUI.Core.Data;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.WingetManager;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Tests.Infrastructure.Assertions;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;
using UniGetUI.PackageEngine.Tests.Infrastructure.Helpers;

namespace UniGetUI.PackageEngine.Tests;

[Collection(WinGetManagerTestCollection.Name)]
public sealed class WinGetCliParsingTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        AppContext.BaseDirectory,
        "WinGetCliParsingTests",
        Guid.NewGuid().ToString("N")
    );

    public WinGetCliParsingTests()
    {
        Directory.CreateDirectory(_testRoot);
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
    }

    public void Dispose()
    {
        CoreData.TEST_DataDirectoryOverride = null;
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    private static string[] Lines(string output) =>
        output.Replace("\r\n", "\n").Split('\n', StringSplitOptions.None);

    [Fact]
    public void ParsePinsReadsTheIdOfEveryPin()
    {
        IReadOnlyList<string> pins = WinGetPins.Parse(
            Lines(
                """
                Name                                 Id              Version Source Pin type
                ----------------------------------------------------------------------------
                Tessl CLI 0.113.0                    tessl.tessl     0.113.0 winget Pinning
                Rustup: the Rust toolchain installer Rustlang.Rustup 1.29.1  winget Blocking
                """
            )
        );

        Assert.Equal(["tessl.tessl", "Rustlang.Rustup"], pins);
    }

    [Fact]
    public void ParsePinsReturnsNothingWhenNoPinIsConfigured()
    {
        Assert.Empty(WinGetPins.Parse(Lines("There are no pins configured.")));
    }

    [Theory]
    [InlineData("Audacity.Audacity", true)]
    [InlineData("audacity.audacity", true)]
    [InlineData("Audacity.AudacityBeta", false)]
    [InlineData("MoonlightGameStreamingProject.Moonlight", true)]
    [InlineData("Moonlight.Other", false)]
    public void IsPinnedMatchesIdsCaseInsensitivelyAndTruncatedIdsByPrefix(string packageId, bool expected)
    {
        Assert.Equal(
            expected,
            WinGetPins.IsPinned(["Audacity.Audacity", "MoonlightGameStreamingPro…"], [packageId])
        );
    }

    [Fact]
    public void AnInstalledPinMatchesThroughTheInstalledProductCode()
    {
        IReadOnlyList<string> pins = WinGetPins.Parse(
            Lines(
                """
                Name           Id           Version Source      Pin type
                --------------------------------------------------------
                Audacity 3.7.9 Audacity_is1 3.7.9   (installed) Blocking
                """
            )
        );

        Assert.True(
            WinGetPins.IsPinned(pins, ["Audacity.Audacity", "ARP\\Machine\\X64\\Audacity_is1", "Audacity_is1"])
        );
        Assert.False(WinGetPins.IsPinned(pins, ["Audacity.Audacity"]));
    }

    [Theory]
    [InlineData(false, OperationType.Install, "machine")]
    [InlineData(true, OperationType.Install, null)]
    [InlineData(true, OperationType.Uninstall, "machine")]
    public void AnUpdateThatNeedsAReinstallIsInstalledWithoutTheSavedScopeButUninstalledWithIt(
        bool requiresReinstall,
        OperationType operation,
        string? expectedScope
    )
    {
        var builder = new PackageBuilder()
            .WithManager(new WinGet())
            .WithId("MoonlightGameStreamingProject.Moonlight")
            .WithVersion("6.1.0.0")
            .WithNewVersion("6.2.0.0");
        if (requiresReinstall)
            builder.RequiringReinstallToUpdate();

        Assert.Equal(
            expectedScope,
            WinGetPkgOperationHelper.GetEffectiveScope(
                builder.Build(),
                new InstallOptions { InstallationScope = PackageScope.Machine },
                operation
            )
        );
    }

    [Fact]
    public void ReportedDifferentInstallTechnologyRecognisesTheWinGetMessage()
    {
        Assert.True(
            WinGetPkgOperationHelper.ReportedDifferentInstallTechnology(
                Lines(
                    """
                    Found Audacity [Audacity.Audacity] Version 4.0.2.263060742
                    A newer version was found, but the install technology is different from the current version installed. Please uninstall the package and install the newer version.
                    """
                )
            )
        );
        Assert.False(
            WinGetPkgOperationHelper.ReportedDifferentInstallTechnology(
                Lines("No applicable upgrade found.")
            )
        );
    }

    [Fact]
    public void ReportedDifferentInstallTechnologyRecognisesALocalizedWinGetMessage()
    {
        Assert.True(
            WinGetPkgOperationHelper.ReportedDifferentInstallTechnology(
                Lines(
                    "Die Installationstechnologie der angegebenen neueren Version unterscheidet sich von der aktuell installierten Version. Deinstallieren Sie das Paket, und installieren Sie die neuere Version."
                )
            )
        );
    }

    [Theory]
    [InlineData("3.7.9", "4.0.2.263060742", true)]
    [InlineData("4.0.2", "4.0.2", false)]
    [InlineData("5.0", "4.0.2", false)]
    [InlineData("Unknown", "4.0.2", false)]
    [InlineData("", "4.0.2", false)]
    [InlineData("3.7.9", "", false)]
    public void IsNewerVersionOnlyAcceptsAKnownOlderInstalledVersion(
        string installed,
        string newest,
        bool expected
    )
    {
        Assert.Equal(expected, NativeWinGetHelper.IsNewerVersion(new WinGet(), installed, newest));
    }

    [Theory]
    [InlineData("Audacity.Audacity", "Audacity.Audacity", true)]
    [InlineData("SlackTechnologies.Slack", "slacktechnologies.slack", true)]
    [InlineData("XP9KHM4BK9FZ7Q", "Microsoft.VisualStudioCode", false)]
    [InlineData("XPDBVSS44R0L9H", "Notion.Notion", false)]
    [InlineData("XP9KHM4BK9FZ7Q", null, false)]
    [InlineData("", "", false)]
    public void AnUpdateThatNeedsAReinstallIsOnlyListedWhenItsNewestVersionIsOfTheListedPackage(
        string listedId,
        string? newestId,
        bool expected
    )
    {
        Assert.Equal(expected, NativeWinGetHelper.IsSamePackage(listedId, newestId));
    }

    [Theory]
    [InlineData("Ubisoft.Connect", "winget", "Ubisoft.Connect", "winget", true)]
    [InlineData("Ubisoft.Connect", "winget", "ubisoft.connect", "WinGet", true)]
    [InlineData("XPDP2QW12DFSFK", "winget", "Ubisoft.Connect", "winget", false)]
    [InlineData("Ubisoft.Connect", "winget", "Ubisoft.Connect", "msstore", false)]
    [InlineData("Ubisoft.Connect", "winget", null, "winget", false)]
    [InlineData("Ubisoft.Connect", "winget", "Ubisoft.Connect", null, false)]
    public void AReinstallTargetMustBeTheListedPackageOnItsOwnSource(
        string listedId,
        string sourceName,
        string? targetId,
        string? targetCatalog,
        bool expected
    )
    {
        Assert.Equal(expected, NativePackageHandler.IsExactTarget(listedId, sourceName, targetId, targetCatalog));
    }

    [Theory]
    [InlineData("machine", Microsoft.Management.Deployment.PackageInstallScope.System)]
    [InlineData("user", Microsoft.Management.Deployment.PackageInstallScope.User)]
    [InlineData("", Microsoft.Management.Deployment.PackageInstallScope.Any)]
    [InlineData(null, Microsoft.Management.Deployment.PackageInstallScope.Any)]
    public void ReinstallChecksMapTheScopeTheInstallCommandUses(
        string? scope,
        Microsoft.Management.Deployment.PackageInstallScope expected
    )
    {
        Assert.Equal(expected, NativePackageHandler.ToInstallScope(scope));
    }

    [Theory]
    [InlineData("x86", Windows.System.ProcessorArchitecture.X86)]
    [InlineData("x64", Windows.System.ProcessorArchitecture.X64)]
    [InlineData("arm64", Windows.System.ProcessorArchitecture.Arm64)]
    [InlineData(null, null)]
    [InlineData("neutral", null)]
    public void ReinstallChecksMapTheArchitectureTheInstallCommandUses(
        string? architecture,
        Windows.System.ProcessorArchitecture? expected
    )
    {
        Assert.Equal(expected, NativePackageHandler.ToProcessorArchitecture(architecture));
    }

    private const string ViberPublisher = "2010-2026 Viber Media S.a.r.l";

    [Theory]
    [InlineData("Viber", ViberPublisher, "29.4.0.0", "29.3.0.0", true)]
    [InlineData("viber", ViberPublisher, "29.3.0.0", "29.3.0.0", true)]
    [InlineData("Viber", ViberPublisher, "29.2.0.0", "29.3.0.0", false)]
    [InlineData("Viber", "Someone Else", "29.4.0.0", "29.3.0.0", false)]
    [InlineData("Viber Desktop", ViberPublisher, "29.4.0.0", "29.3.0.0", false)]
    [InlineData("Viber", ViberPublisher, "Unknown", "29.3.0.0", false)]
    [InlineData("Viber", ViberPublisher, "29.4.0.0", "Unknown", false)]
    public void FindInstallAtOrAboveMatchesAnotherCopyOfTheSameApp(
        string otherName,
        string otherPublisher,
        string otherVersion,
        string newVersion,
        bool expected
    )
    {
        var stale = new NativeWinGetHelper.InstalledEntry("Viber", ViberPublisher, "29.1.0.0");
        var other = new NativeWinGetHelper.InstalledEntry(otherName, otherPublisher, otherVersion);

        var match = NativeWinGetHelper.FindInstallAtOrAbove(new WinGet(), stale, newVersion, [stale, other]);

        Assert.Equal(expected ? other : null, match);
    }

    [Theory]
    [InlineData("", ViberPublisher)]
    [InlineData("Viber", "")]
    public void FindInstallAtOrAboveNeedsANameAndPublisherToMatchOn(string name, string publisher)
    {
        var stale = new NativeWinGetHelper.InstalledEntry(name, publisher, "29.1.0.0");
        var other = new NativeWinGetHelper.InstalledEntry(name, publisher, "29.4.0.0");

        Assert.Null(NativeWinGetHelper.FindInstallAtOrAbove(new WinGet(), stale, "29.3.0.0", [stale, other]));
    }

    // Issue #6093: the outdated install is one of the entries, so a wrong order hid its own update.
    [Fact]
    public void FindInstallAtOrAboveIgnoresTheOutdatedInstallItself()
    {
        var bionic = new NativeWinGetHelper.InstalledEntry("Bionic 1.2.7+12", "Element Labs", "1.2.7+12");

        Assert.Null(NativeWinGetHelper.FindInstallAtOrAbove(new WinGet(), bionic, "1.2.9+2", [bionic]));
    }

    [Fact]
    public void ParseInstalledPackagesReadsJapaneseLocalizedTable()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseInstalledPackages(
            manager,
            Lines(
                """
                名前                   ID                                                                      バージョン     利用可能 ソース
                -----------------------------------------------------------------------------------------------------------------------------
                7-Zip 24.09 (x64)      7zip.7zip                                                               24.09          25.00    winget
                サクラエディタ         SakuraEditor.SakuraEditor                                               2.4.2                   winget
                Copilot                ARP\Machine\X86\Microsoft Copilot                                       152.0.4191.66
                Xbox Identity Provider MSIX\Microsoft.XboxIdentityProvider_12.130.16001.0_arm64__8wekyb3d8bbwe 12.130.16001.0
                利用可能なアップグレードが 1 件あります。
                """
            )
        );

        Assert.Equal(4, packages.Count);
        PackageAssert.Matches(packages[0], "7-Zip 24.09 (x64)", "7zip.7zip", "24.09");
        PackageAssert.Matches(
            packages[1],
            "サクラエディタ",
            "SakuraEditor.SakuraEditor",
            "2.4.2"
        );
        PackageAssert.Matches(
            packages[2],
            "Copilot",
            @"ARP\Machine\X86\Microsoft Copilot",
            "152.0.4191.66"
        );
        PackageAssert.Matches(
            packages[3],
            "Xbox Identity Provider",
            @"MSIX\Microsoft.XboxIdentityProvider_12.130.16001.0_arm64__8wekyb3d8bbwe",
            "12.130.16001.0"
        );

        Assert.Equal("winget", packages[0].Source.Name);
        Assert.Same(manager.LocalPcSource, packages[2].Source);
        Assert.Same(manager.MicrosoftStoreSource, packages[3].Source);
    }

    [Fact]
    public void ParseAvailableUpdatesKeepsARefusedUpdateHiddenWhenTheInstalledVersionIsUnknown()
    {
        var manager = new WinGet();
        var refused = new PackageBuilder()
            .WithManager(manager)
            .WithId("Fabrikam.Refused")
            .WithVersion("Unknown")
            .WithNewVersion("2.0.0")
            .Build();
        string[] listing = Lines(
            """
            Name    Id               Version Available Source
            --------------------------------------------------
            Refused Fabrikam.Refused Unknown 2.0.0     winget
            Other   Fabrikam.Other   Unknown 2.0.0     winget
            """
        );

        Assert.Equal(2, WinGetCliHelper.ParseAvailableUpdates(manager, listing).Count);

        manager.OperationHelper.GetResult(refused, OperationType.Update, [], unchecked((int)0x8A150114));

        IReadOnlyList<Package> relisted = WinGetCliHelper.ParseAvailableUpdates(manager, listing);
        Assert.Single(relisted);
        Assert.Equal("Fabrikam.Other", relisted[0].Id);
        Assert.Single(WinGetCliHelper.ParseAvailableUpdates(manager, listing));
    }

    [Fact]
    public void ParseInstalledPackagesFlagsRowsWhoseVersionWinGetCouldNotRead()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseInstalledPackages(
            manager,
            Lines(
                """
                Name     Id                Version Available Source
                ----------------------------------------------------
                NoVer    Fabrikam.NoVer    Unknown           winget
                Readable Fabrikam.Readable 1.0.0             winget
                """
            )
        );

        Assert.Equal(2, packages.Count);
        Assert.True(packages[0].InstalledVersionIsUnverified);
        Assert.False(packages[1].InstalledVersionIsUnverified);
    }

    [Fact]
    public void ParseInstalledPackagesReadsEnglishTable()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseInstalledPackages(
            manager,
            Lines(
                """
                Name                   Id                                                                      Version        Available Source
                ------------------------------------------------------------------------------------------------------------------------------
                7-Zip 24.09 (x64)      7zip.7zip                                                               24.09          25.00     winget
                Copilot                ARP\Machine\X86\Microsoft Copilot                                       152.0.4191.66
                Xbox Identity Provider MSIX\Microsoft.XboxIdentityProvider_12.130.16001.0_arm64__8wekyb3d8bbwe 12.130.16001.0
                """
            )
        );

        Assert.Equal(3, packages.Count);
        PackageAssert.Matches(packages[0], "7-Zip 24.09 (x64)", "7zip.7zip", "24.09");
        PackageAssert.Matches(
            packages[1],
            "Copilot",
            @"ARP\Machine\X86\Microsoft Copilot",
            "152.0.4191.66"
        );
        Assert.Same(manager.MicrosoftStoreSource, packages[2].Source);
    }

    [Fact]
    public void ParseInstalledPackagesReadsUntranslatedResourceKeyHeaders()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseInstalledPackages(
            manager,
            Lines(
                """
                SearchName        SearchId  SearchVersion AvailableHeader SearchSource
                ----------------------------------------------------------------------
                7-Zip 24.09 (x64) 7zip.7zip 24.09         25.00           winget
                """
            )
        );

        PackageAssert.Matches(
            Assert.Single(packages),
            "7-Zip 24.09 (x64)",
            "7zip.7zip",
            "24.09"
        );
    }

    [Fact]
    public void ParseAvailableUpdatesReadsJapaneseLocalizedTable()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseAvailableUpdates(
            manager,
            Lines(
                """
                名前              ID                        バージョン 利用可能 ソース
                ----------------------------------------------------------------------
                7-Zip 24.09 (x64) 7zip.7zip                 24.09      25.00    winget
                サクラエディタ    SakuraEditor.SakuraEditor 2.4.2      2.4.3    winget
                2 個のアップグレードが利用可能です。
                """
            )
        );

        Assert.Equal(2, packages.Count);
        PackageAssert.Matches(packages[0], "7-Zip 24.09 (x64)", "7zip.7zip", "24.09", "25.00");
        PackageAssert.Matches(
            packages[1],
            "サクラエディタ",
            "SakuraEditor.SakuraEditor",
            "2.4.2",
            "2.4.3"
        );
    }

    [Fact]
    public void ParseAvailableUpdatesReadsHeadersWhoseColumnNameContainsASpace()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseAvailableUpdates(
            manager,
            Lines(
                """
                이름              장치 ID             버전  사용 가능 원본
                ------------------------------------------------------------
                7-Zip 24.09 (x64) 7zip.7zip           24.09 25.00     winget
                메모장            Notepad++.Notepad++ 8.9.7 8.9.8     winget
                사용 가능한 업그레이드 2개
                """
            )
        );

        Assert.Equal(2, packages.Count);
        PackageAssert.Matches(packages[0], "7-Zip 24.09 (x64)", "7zip.7zip", "24.09", "25.00");
        PackageAssert.Matches(packages[1], "메모장", "Notepad++.Notepad++", "8.9.7", "8.9.8");
        Assert.Equal("winget", packages[1].Source.Name);
    }

    [Fact]
    public void ParseAvailableUpdatesKeepsSingleSpacedColumns()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseAvailableUpdates(
            manager,
            Lines(
                """
                Name   Id               Version     Available Source
                ----------------------------------------------------
                Claude Anthropic.Claude 1.24012.0.0 1.44121.2 winget
                1 upgrades available.
                """
            )
        );

        PackageAssert.Matches(
            Assert.Single(packages),
            "Claude",
            "Anthropic.Claude",
            "1.24012.0.0",
            "1.44121.2"
        );
    }

    [Fact]
    public void ParseFoundPackagesReadsJapaneseLocalizedTableWithMatchColumn()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseFoundPackages(
            manager,
            Lines(
                """
                名前                         ID                         バージョン   一致             ソース
                --------------------------------------------------------------------------------------------
                Microsoft Visual Studio Code Microsoft.VisualStudioCode 1.136.1      モニカー: vscode winget
                Codium                       Alex313031.Codium          1.93.1.24277 タグ: vscode     winget
                """
            )
        );

        Assert.Equal(2, packages.Count);
        PackageAssert.Matches(
            packages[0],
            "Microsoft Visual Studio Code",
            "Microsoft.VisualStudioCode",
            "1.136.1"
        );
        PackageAssert.Matches(packages[1], "Codium", "Alex313031.Codium", "1.93.1.24277");
        Assert.Equal("winget", packages[0].Source.Name);
    }

    [Fact]
    public void ParseFoundPackagesReadsRowsWithAnEmptyMatchColumn()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseFoundPackages(
            manager,
            Lines(
                """
                Name             Id                   Version              Match        Source
                -------------------------------------------------------------------------------
                VLC              XPDM1ZW6815MQM       Unknown                           msstore
                VLC UWP          9NBLGGH4VVNH         Unknown                           msstore
                VLC media player VideoLAN.VLC         3.0.21               Moniker: vlc winget
                """
            )
        );

        Assert.Equal(3, packages.Count);
        PackageAssert.Matches(packages[0], "VLC", "XPDM1ZW6815MQM", "Unknown");
        Assert.Equal("msstore", packages[0].Source.Name);
        PackageAssert.Matches(packages[2], "VLC media player", "VideoLAN.VLC", "3.0.21");
        Assert.Equal("winget", packages[2].Source.Name);
    }

    [Fact]
    public void ParseFoundPackagesAssignsTheQueriedSourceWhenTheSourceColumnIsOmitted()
    {
        var manager = new WinGet();
        var fonts = new ManagerSource(manager, "winget-font", new Uri("https://cdn.winget.microsoft.com/fonts"));

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseFoundPackages(
            manager,
            Lines(
                """
                Name                               Id                      Version
                ------------------------------------------------------------------
                Microsoft Fluent Calibri and Sitka Microsoft.FluentFonts   1.0.0.0
                CaskaydiaCove                      ryanoasis.CaskaydiaCove 3.4.0
                """
            ),
            fonts
        );

        Assert.Equal(2, packages.Count);
        PackageAssert.Matches(packages[1], "CaskaydiaCove", "ryanoasis.CaskaydiaCove", "3.4.0");
        Assert.All(packages, package => Assert.Same(fonts, package.Source));
    }

    [Fact]
    public void ParseExportedSourceNamesKeepsNamesThatContainSpaces()
    {
        IEnumerable<string> names = WinGetCliHelper.ParseExportedSourceNames(
            [
                """{"Arg":"https://storeedgefd.dsx.mp.microsoft.com/v9.0","Data":"","Explicit":false,"Identifier":"StoreEdgeFD","Name":"msstore","TrustLevel":["Trusted"],"Type":"Microsoft.Rest"}""",
                """{"Arg":"https://cdn.winget.microsoft.com/cache","Data":"Microsoft.Winget.Source_8wekyb3d8bbwe","Explicit":false,"Identifier":"Microsoft.Winget.Source_8wekyb3d8bbwe","Name":"winget","TrustLevel":["Trusted","StoreOrigin"],"Type":"Microsoft.PreIndexed.Package"}""",
                """{"Arg":"https://packages.contoso.test/api","Data":"","Explicit":true,"Identifier":"Private Feed","Name":"Private Feed","TrustLevel":["None"],"Type":"Microsoft.Rest"}""",
                "",
                "Failed when opening source(s); try the 'source reset' command if the problem persists.",
            ]
        );

        Assert.Equal(["msstore", "winget", "Private Feed"], names);
    }

    [Fact]
    public void BrowseSearchUsesExportedSourcesWhenTheExportSucceeds()
    {
        var manager = new WinGet();
        IManagerSource exported = manager.SourcesHelper.Factory.GetSourceOrDefault("Winget-Repo");
        bool askedForKnownSources = false;

        IReadOnlyList<IManagerSource> sources = WinGetCliHelper.ChooseBrowseSources(
            0,
            [exported],
            () =>
            {
                askedForKnownSources = true;
                return [];
            }
        );

        Assert.Equal([exported], sources);
        Assert.False(askedForKnownSources);
    }

    [Theory]
    [InlineData(unchecked((int)0xC000001D), 1)]
    [InlineData(unchecked((int)0x8A15000F), 0)]
    [InlineData(0, 0)]
    public void BrowseSearchFallsBackToKnownSourcesWhenTheExportFails(int exitCode, int exportedCount)
    {
        var manager = new WinGet();
        IManagerSource known = manager.SourcesHelper.Factory.GetSourceOrDefault("Winget-Repo");
        IManagerSource partial = manager.SourcesHelper.Factory.GetSourceOrDefault("winget");

        IReadOnlyList<IManagerSource> sources = WinGetCliHelper.ChooseBrowseSources(
            exitCode,
            [.. Enumerable.Repeat(partial, exportedCount)],
            () => [known]
        );

        Assert.Equal([known], sources);
    }

    [Fact]
    public void ParseInstalledPackagesReadsCapturedJapaneseWinGetOutput()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseInstalledPackages(
            manager,
            Lines(
                """
                名前                                  ID                                    バージョン
                ---------------------------------------------------------------------------------------------
                インテル® グラフィックス・コマンド・… AppUp.IntelGraphicsExperience_8j3eq9… 1.100.3370.0
                Ubuntu                                CanonicalGroupLimited.UbuntuonWindow… 2004.2021.222.0
                CrystalDiskMark                       CrystalDewWorld.CrystalDiskMark       8.0.4
                Docker Desktop                        Docker.DockerDesktop                  3.5.2
                ELAN Touchpad 12.11.3.2_X64_Beta      Elantech                              12.11.3.2
                Microsoft Edge                        Microsoft.Edge                        92.0.902.55
                Microsoft Edge Update                 Microsoft Edge Update                 1.3.145.49
                """
            )
        );

        Assert.Equal(7, packages.Count);
        PackageAssert.Matches(
            packages[0],
            "インテル® グラフィックス・コマンド・…",
            "AppUp.IntelGraphicsExperience_8j3eq9…",
            "1.100.3370.0"
        );
        PackageAssert.Matches(
            packages[1],
            "Ubuntu",
            "CanonicalGroupLimited.UbuntuonWindow…",
            "2004.2021.222.0"
        );
        PackageAssert.Matches(
            packages[4],
            "ELAN Touchpad 12.11.3.2_X64_Beta",
            "Elantech",
            "12.11.3.2"
        );
        PackageAssert.Matches(
            packages[6],
            "Microsoft Edge Update",
            "Microsoft Edge Update",
            "1.3.145.49"
        );
        Assert.Same(manager.LocalPcSource, packages[6].Source);
    }

    [Fact]
    public void ParseAvailableUpdatesReadsCapturedJapaneseWinGetOutput()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseAvailableUpdates(
            manager,
            Lines(
                """
                名前            ID                              バージョン 利用可能 ソース
                --------------------------------------------------------------------------
                CrystalDiskInfo CrystalDewWorld.CrystalDiskInfo 8.6.1      8.12.4   winget
                CrystalDiskMark CrystalDewWorld.CrystalDiskMark 8.0.2      8.0.4    winget
                """
            )
        );

        Assert.Equal(2, packages.Count);
        PackageAssert.Matches(
            packages[0],
            "CrystalDiskInfo",
            "CrystalDewWorld.CrystalDiskInfo",
            "8.6.1",
            "8.12.4"
        );
        PackageAssert.Matches(
            packages[1],
            "CrystalDiskMark",
            "CrystalDewWorld.CrystalDiskMark",
            "8.0.2",
            "8.0.4"
        );
        Assert.Equal("winget", packages[0].Source.Name);
    }

    [Fact]
    public void ParseAvailableUpdatesReadsCjkPackageNamesUnderEnglishHeaders()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseAvailableUpdates(
            manager,
            Lines(
                """
                Name                    Id                   Version     Available   Source
                ---------------------------------------------------------------------------
                Google 日本語入力       Google.JapaneseIME   2.31.5840.0 2.32.5990.0 winget
                Zoom Workplace (64-bit) Zoom.Zoom            6.6.19369   6.6.19875   winget
                Dropbox                 Dropbox.Dropbox      235.4.5905  236.3.5770  winget
                OBS Studio              OBSProject.OBSStudio 32.0.1      32.0.2      winget
                4 upgrades available.
                """
            )
        );

        Assert.Equal(4, packages.Count);
        PackageAssert.Matches(
            packages[0],
            "Google 日本語入力",
            "Google.JapaneseIME",
            "2.31.5840.0",
            "2.32.5990.0"
        );
        PackageAssert.Matches(
            packages[3],
            "OBS Studio",
            "OBSProject.OBSStudio",
            "32.0.1",
            "32.0.2"
        );
    }

    [Fact]
    public void ParseInstalledPackagesReadsTableWithoutAnAvailableColumn()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseInstalledPackages(
            manager,
            Lines(
                """
                Name              Id                Version Source
                --------------------------------------------------
                7-Zip 24.09 (x64) 7zip.7zip         24.09   winget
                Contoso Tool      Programs\Contoso  1.0.0
                """
            )
        );

        Assert.Equal(2, packages.Count);
        PackageAssert.Matches(packages[0], "7-Zip 24.09 (x64)", "7zip.7zip", "24.09");
        Assert.Equal("winget", packages[0].Source.Name);
        PackageAssert.Matches(packages[1], "Contoso Tool", @"Programs\Contoso", "1.0.0");
        Assert.Same(manager.LocalPcSource, packages[1].Source);
    }

    [Fact]
    public void ParseInstalledPackagesTreatsAPaddedBlankSourceCellAsLocal()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseInstalledPackages(
            manager,
            Lines(
                "Name              Id                Version Source\n"
                    + "--------------------------------------------------\n"
                    + "Contoso Tool      Programs\\Contoso  1.0.0         \n"
            )
        );

        Assert.Same(manager.LocalPcSource, Assert.Single(packages).Source);
    }

    [Fact]
    public void ParseAvailableUpdatesReadsASecondTableWithoutASourceColumn()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseAvailableUpdates(
            manager,
            Lines(
                """
                Name              Id        Version Available Source
                ----------------------------------------------------
                7-Zip 24.09 (x64) 7zip.7zip 24.09   25.00     winget
                1 upgrades available.

                The following packages have an upgrade available, but require explicit targeting for upgrade:
                Name            Id               Version Available
                ------------------------------------------------------
                Fabrikam Widget Fabrikam.Widget  4.1.0   4.2.0
                """
            )
        );

        Assert.Equal(2, packages.Count);
        PackageAssert.Matches(packages[0], "7-Zip 24.09 (x64)", "7zip.7zip", "24.09", "25.00");
        Assert.Equal("winget", packages[0].Source.Name);
        PackageAssert.Matches(packages[1], "Fabrikam Widget", "Fabrikam.Widget", "4.1.0", "4.2.0");
        Assert.Same(manager.DefaultSource, packages[1].Source);
    }

    [Fact]
    public void ParseAvailableUpdatesIgnoresLocalizedTrailingMessages()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseAvailableUpdates(
            manager,
            Lines(
                """
                名前            ID                              バージョン 利用可能 ソース
                --------------------------------------------------------------------------
                CrystalDiskInfo CrystalDewWorld.CrystalDiskInfo 8.6.1      8.12.4   winget
                1 個のパッケージにはアップグレードを妨げるピンが設定されています。'winget pin' コマンドを使用してピンを表示および編集してください。'--include-pinned' 引数を使用すると、さらに多くの結果が表示される場合があります。
                """
            )
        );

        PackageAssert.Matches(
            Assert.Single(packages),
            "CrystalDiskInfo",
            "CrystalDewWorld.CrystalDiskInfo",
            "8.6.1",
            "8.12.4"
        );
    }

    [Fact]
    public void ParseInstalledPackagesRecoversFromUnderestimatedCharacterWidths()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseInstalledPackages(
            manager,
            Lines(
                """
                Name    Id           Version
                ----------------------------
                🎮 Game Contoso.Game 1.0.0
                """
            )
        );

        PackageAssert.Matches(Assert.Single(packages), "🎮 Game", "Contoso.Game", "1.0.0");
    }

    [Fact]
    public void ParseInstalledPackagesMeasuresGraphemeClustersAsOneCell()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseInstalledPackages(
            manager,
            Lines(
                """
                Name      Id             Version
                --------------------------------
                👨‍👩‍👧‍👦 Family Contoso.Family 1.0.0
                """
            )
        );

        PackageAssert.Matches(
            Assert.Single(packages),
            "👨‍👩‍👧‍👦 Family",
            "Contoso.Family",
            "1.0.0"
        );
    }

    [Fact]
    public void ParseAvailableUpdatesHandlesAMultiwordHeaderWithoutASourceColumn()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseAvailableUpdates(
            manager,
            Lines(
                """
                이름              장치 ID   버전  사용 가능
                ---------------------------------------------
                7-Zip 24.09 (x64) 7zip.7zip 24.09 2026.2.16.0
                """
            )
        );

        PackageAssert.Matches(
            Assert.Single(packages),
            "7-Zip 24.09 (x64)",
            "7zip.7zip",
            "24.09",
            "2026.2.16.0"
        );
        Assert.Same(manager.DefaultSource, packages[0].Source);
    }

    [Fact]
    public void ParseInstalledPackagesHandlesAMultiwordHeaderWithoutASourceColumn()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseInstalledPackages(
            manager,
            Lines(
                """
                이름              장치 ID   버전  사용 가능
                ---------------------------------------------
                7-Zip 24.09 (x64) 7zip.7zip 24.09 2026.2.16.0
                """
            )
        );

        PackageAssert.Matches(Assert.Single(packages), "7-Zip 24.09 (x64)", "7zip.7zip", "24.09");
        Assert.Same(manager.LocalPcSource, packages[0].Source);
    }

    [Fact]
    public void ParseInstalledPackagesReadsRealKoreanHeaders()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseInstalledPackages(
            manager,
            Lines(
                """
                이름              장치 ID             버전  사용 가능 원본
                ------------------------------------------------------------
                7-Zip 24.09 (x64) 7zip.7zip           24.09 25.00     winget
                메모장            Notepad++.Notepad++ 8.9.7 8.9.8     winget
                """
            )
        );

        Assert.Equal(2, packages.Count);
        PackageAssert.Matches(packages[0], "7-Zip 24.09 (x64)", "7zip.7zip", "24.09");
        PackageAssert.Matches(packages[1], "메모장", "Notepad++.Notepad++", "8.9.7");
        Assert.Equal("winget", packages[1].Source.Name);
    }

    [Fact]
    public void ParseInstalledPackagesReadsAnAvailableColumnWithoutASourceColumn()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseInstalledPackages(
            manager,
            Lines(
                """
                Name              Id               Version Available
                ----------------------------------------------------
                7-Zip 24.09 (x64) 7zip.7zip        24.09   25.00
                Contoso Tool      Programs\Contoso 1.0.0
                """
            )
        );

        Assert.Equal(2, packages.Count);
        PackageAssert.Matches(packages[0], "7-Zip 24.09 (x64)", "7zip.7zip", "24.09");
        PackageAssert.Matches(packages[1], "Contoso Tool", @"Programs\Contoso", "1.0.0");
        Assert.Same(manager.LocalPcSource, packages[0].Source);
        Assert.Same(manager.LocalPcSource, packages[1].Source);
    }

    [Fact]
    public void ParseInstalledPackagesTreatsAmbiguousWidthCharactersAsNarrow()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseInstalledPackages(
            manager,
            Lines(
                """
                Name       Id             Version
                ---------------------------------
                ㉈㉈㉈ Widget Contoso.Widget 1.0.0
                """
            )
        );

        PackageAssert.Matches(
            Assert.Single(packages),
            "㉈㉈㉈ Widget",
            "Contoso.Widget",
            "1.0.0"
        );
    }

    [Fact]
    public void ParseInstalledPackagesTreatsRepeatedWideEmojiAsTwoColumnsEach()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseInstalledPackages(
            manager,
            Lines(
                """
                Name        Id           Version
                --------------------------------
                🎮🎮🎮 Game Contoso.Game 2.0.0
                """
            )
        );

        PackageAssert.Matches(Assert.Single(packages), "🎮🎮🎮 Game", "Contoso.Game", "2.0.0");
    }

    [Fact]
    public void ParseAvailableUpdatesMergesKoreanIdHeaderForASingleRowTable()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseAvailableUpdates(
            manager,
            Lines(
                """
                이름              장치 ID   버전  사용 가능 원본
                --------------------------------------------------
                7-Zip 24.09 (x64) 7zip.7zip 24.09 25.00     winget
                사용 가능한 업그레이드 1개
                """
            )
        );

        PackageAssert.Matches(
            Assert.Single(packages),
            "7-Zip 24.09 (x64)",
            "7zip.7zip",
            "24.09",
            "25.00"
        );
    }

    [Fact]
    public void ParseInstalledPackagesIgnoresProseAlignedToTheIdColumn()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseInstalledPackages(
            manager,
            Lines(
                """
                Name              Id        Version Source
                ------------------------------------------
                7-Zip 24.09 (x64) 7zip.7zip 24.09   winget
                A pinned package: use the 'winget pin' command to view and edit pins
                """
            )
        );

        PackageAssert.Matches(Assert.Single(packages), "7-Zip 24.09 (x64)", "7zip.7zip", "24.09");
    }

    [Fact]
    public void ParseInstalledPackagesMergesKoreanIdHeaderWhenEveryIdIsShort()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseInstalledPackages(
            manager,
            Lines(
                """
                이름       장치 ID 버전
                ------------------------
                Vim Editor Vim     9.1.0
                cURL       cURL    8.5.0
                """
            )
        );

        Assert.Equal(2, packages.Count);
        PackageAssert.Matches(packages[0], "Vim Editor", "Vim", "9.1.0");
        PackageAssert.Matches(packages[1], "cURL", "cURL", "8.5.0");
        Assert.Same(manager.LocalPcSource, packages[0].Source);
    }

    [Fact]
    public void ParseInstalledPackagesMergesKoreanIdHeaderWhenAnIdAlignsWithTheContinuation()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseInstalledPackages(
            manager,
            Lines(
                """
                이름               장치 ID                    버전
                -----------------------------------------------------
                Dell SupportAssist Dell App                   3.14.1
                Visual Studio Code Microsoft.VisualStudioCode 1.136.1
                Git                Git.Git                    2.51.0
                """
            )
        );

        Assert.Equal(3, packages.Count);
        PackageAssert.Matches(packages[0], "Dell SupportAssist", "Dell App", "3.14.1");
        PackageAssert.Matches(
            packages[1],
            "Visual Studio Code",
            "Microsoft.VisualStudioCode",
            "1.136.1"
        );
        PackageAssert.Matches(packages[2], "Git", "Git.Git", "2.51.0");
    }

    [Fact]
    public void ParseInstalledPackagesIgnoresOutputWithoutATable()
    {
        var manager = new WinGet();

        IReadOnlyList<Package> packages = WinGetCliHelper.ParseInstalledPackages(
            manager,
            Lines(
                """
                インストールされたパッケージが見つかりませんでした。
                """
            )
        );

        Assert.Empty(packages);
    }

    [Theory]
    [InlineData("-------------------------", true)]
    [InlineData("   ------   ", true)]
    [InlineData("--", false)]
    [InlineData("7-Zip 24.09 (x64) 7zip.7zip 24.09", false)]
    [InlineData("", false)]
    public void IsSeparatorLineOnlyAcceptsDashRuns(string line, bool expected)
    {
        Assert.Equal(expected, WinGetTableLayout.IsSeparatorLine(line));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(unchecked((int)0x8A150014), false)]
    [InlineData(unchecked((int)0x8A15000F), true)]
    [InlineData(1, true)]
    public void OnlyANoMatchExitIsASuccessfulListing(int exitCode, bool failed)
    {
        Assert.Equal(failed, WinGetCliHelper.IsListingFailure(exitCode));
    }

    [Fact]
    public void AFailingWinGetCliListingIsAFailedListingRatherThanAnEmptyOne()
    {
        var helper = new WinGetCliHelper(
            new WinGet(),
            FailingCommandScript.Create(
                _testRoot, unchecked((int)0x8A15000F), "data required by the source is missing",
                "Name Id      Version Available Source",
                "-------------------------------------",
                "Git  Git.Git 2.45.0  2.46.0    winget")
        );

        Assert.Equal("Git.Git", Assert.Single(helper.GetInstalledPackages_UnSafe()).Id);
        Assert.Equal("Git.Git", Assert.Single(helper.GetAvailableUpdates_UnSafe()).Id);
        using var scope = UniGetUI.PackageEngine.Interfaces.PackageListingScope.EnterListingOnly();
        Assert.Throws<InvalidOperationException>(helper.GetInstalledPackages_UnSafe);
        Assert.Throws<InvalidOperationException>(helper.GetAvailableUpdates_UnSafe);
    }

    [Theory]
    [InlineData("Failed when searching source: winget", false)]
    [InlineData("Failed when opening source(s); try the 'source reset' command if the problem persists.", false)]
    [InlineData("Failed in attempting to update the source: winget", true)]
    [InlineData("Failed when searching source 'winget'; results will not be included: connection failed", true)]
    public void AZeroExitSourceFailureKeepsPartialRowsButFailsListingOnly(string diagnostic, bool stderr)
    {
        string[] output =
        [
            "Name Id      Version Available Source",
            "-------------------------------------",
            "Git  Git.Git 2.45.0  2.46.0    winget",
        ];
        var helper = new WinGetCliHelper(
            new WinGet(),
            FailingCommandScript.Create(
                _testRoot, 0, stderr ? diagnostic : "", stderr ? output : [diagnostic, .. output])
        );
        List<Exception> failures = [];

        using var tracking = UniGetUI.PackageEngine.Interfaces.PackageListingScope.TrackFailures(failures.Add);
        Assert.Equal("Git.Git", Assert.Single(helper.GetInstalledPackages_UnSafe()).Id);
        var update = Assert.Single(helper.GetAvailableUpdates_UnSafe());
        Assert.Equal("Git.Git", update.Id);
        Assert.Equal("2.46.0", update.NewVersionString);
        Assert.Equal(2, failures.Count);

        using var scope = UniGetUI.PackageEngine.Interfaces.PackageListingScope.EnterListingOnly();
        Assert.Throws<InvalidOperationException>(helper.GetInstalledPackages_UnSafe);
        Assert.Throws<InvalidOperationException>(helper.GetAvailableUpdates_UnSafe);
    }

    [Theory]
    [InlineData(0, "No applicable upgrade found.")]
    [InlineData(0, "No installed package found matching input criteria.")]
    [InlineData(unchecked((int)0x8A150014), "No installed package found matching input criteria.")]
    public void AnEmptySuccessfulCliListingIsNotASourceFailure(int exitCode, string output)
    {
        var helper = new WinGetCliHelper(
            new WinGet(),
            FailingCommandScript.Create(_testRoot, exitCode, "", output)
        );
        List<Exception> failures = [];

        using var tracking = UniGetUI.PackageEngine.Interfaces.PackageListingScope.TrackFailures(failures.Add);
        using var scope = UniGetUI.PackageEngine.Interfaces.PackageListingScope.EnterListingOnly();
        Assert.Empty(helper.GetInstalledPackages_UnSafe());
        Assert.Empty(helper.GetAvailableUpdates_UnSafe());
        Assert.Empty(failures);
    }

    [Fact]
    public void ARecordThatFailsToParseKeepsOtherRowsNormallyButFailsListingOnly()
    {
        var manager = new WinGet();
        string[] output =
        [
            "Name Id      Version",
            "-------------------------",
            "Git  Git.Git 2.45.0",
            "Bad          1.0",
            "Tool Tool.Id 2.0",
        ];
        List<Exception> failures = [];

        using (UniGetUI.PackageEngine.Interfaces.PackageListingScope.TrackFailures(failures.Add))
            Assert.Equal(["Git.Git", "Tool.Id"], WinGetCliHelper.ParseInstalledPackages(manager, output).Select(package => package.Id));
        Assert.IsType<IndexOutOfRangeException>(Assert.Single(failures));

        using var scope = UniGetUI.PackageEngine.Interfaces.PackageListingScope.EnterListingOnly();
        Assert.Throws<IndexOutOfRangeException>(() => WinGetCliHelper.ParseInstalledPackages(manager, output));
    }
}
#endif
