#if WINDOWS
using System.Collections.Concurrent;
using UniGetUI.Core.Data;
using UniGetUI.Core.IconEngine;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.SettingsEngine.SecureSettings;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Packages.Classes;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Managers.MicrosoftStoreManager;
using UniGetUI.PackageEngine.Managers.MicrosoftStoreManager.Internal;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;

namespace UniGetUI.PackageEngine.Tests;

public sealed class MicrosoftStoreManagerTests
{
    private const string VersionOutputFixture = """

         ██████╗  ████████╗   ██████╗   ██████╗   ███████╗         ██████╗  ██╗       
        ██╗  
        ██╔════╝  ╚══██╔══╝  ██╔═══██╗  ██╔══██╗  ██╔════╝        ██╔════╝  ██║       
        ██║  
        ╚═════╝      ╚═╝      ╚═════╝   ╚═╝  ╚═╝  ╚══════╝         ╚═════╝  ╚══════╝  
        ╚═╝  

        v22610.1401.18.0 - Preview

        Usage: store <command> [options]
        """;

    private const string SearchOutputFixture = """
        Searching for "Visual Studio Code"…

        ── Search Results for "Visual Studio Code" ─────────────────────────────────────

        ┌─────────────────┬────────────────┬─────────────────┬─────────────────┬────────┐
        │ Name            │ Product ID     │ Publisher       │ Categories      │ Price  │
        ├─────────────────┼────────────────┼─────────────────┼─────────────────┼────────┤
        │ Visual Studio   │ XP8LFCZM790F6B │ Microsoft       │ Developer tools │ Free   │
        │ Code - Insiders │                │ Corporation     │                 │        │
        │ Visual Studio   │ XP9KHM4BK9FZ7Q │ Microsoft       │ Developer tools │ Free   │
        │ Code            │                │ Corporation     │                 │        │
        │ Windows         │ 9N0DX20HK701   │ Microsoft       │ Developer tools │ Free   │
        │ Terminal        │                │ Corporation     │                 │        │
        │ Visual Studio / │ 9MVLFK6TR4D4   │ UsefulApp       │ Developer tools │ Free   │
        │ Code for        │                │                 │                 │        │
        │ Command Palette │                │                 │                 │        │
        │ Files App       │ 9NGHP3DX8HDX   │ Files Community │ Productivity    │ 7,19 € │
        │ He3             │ XPFFF89KR9C9VW │ Shenzhen Hesan  │ Developer tools │ Free   │
        │                 │                │ Technology Co., │                 │        │
        │                 │                │ Ltd.            │                 │        │
        └─────────────────┴────────────────┴─────────────────┴─────────────────┴────────┘
        """;

    private const string InstalledOutputFixture = """
        Loading installed applications…

        ── Installed apps (5 found) ────────────────────────────────────────────────────

        ┌──────────────────────┬──────────────────────┬───────────────────┬────────────┐
        │ Name                 │ Publisher            │ Version           │ Date       │
        ├──────────────────────┼──────────────────────┼───────────────────┼────────────┤
        │ AV1 Video Extension  │ Microsoft            │ 2.0.35.0          │ 2026-11-28 │
        │                      │ Corporation          │                   │            │
        │ HEVC Video           │ Microsoft            │ 2.5.55.0          │ 2026-12-03 │
        │ Extensions from      │ Corporation          │                   │            │
        │ Device Manufacturer  │                      │                   │            │
        │ Spotify - Music and  │ Spotify AB           │ 1.312.2781.0      │ 2026-12-03 │
        │ Podcasts             │                      │                   │            │
        │ Windows Terminal     │ Microsoft            │ 1.25.3131.0       │ 2026-11-28 │
        │                      │ Corporation          │                   │            │
        │ Пакет                │ Microsoft            │ 26100.173.281.0   │ 2026-11-28 │
        │ локализованного      │ Corporation          │                   │            │
        │ интерфейса на        │                      │                   │            │
        │ русском              │                      │                   │            │
        └──────────────────────┴──────────────────────┴───────────────────┴────────────┘
        """;

    private const string ShowMsixFixture = """
        Getting product 9NCBCSZSJRSB…

        Basic Information
        ────────────────────
          Name            : Spotify - Music and Podcasts
          Publisher       : Spotify AB
          Categories      : Music
          Price           : Free (with free trial)
          Age Rating      : Parental Guidance Recommended

        User Rating
        ─────────────
          Average Rating   : 3,4 out of 5
          Total Reviews    : 9

        Description
        ───────────────
          Love music and podcasts? Play your favorite songs, podcasts and albums on
          Windows with Spotify.

          Spotify Free features:

          • Play songs, albums, playlists and podcasts

          • Listen to your favorite artists

        Categories
        ─────────────
          • Music

        Technical Information
        ─────────────────────────
          Product ID      : 9NCBCSZSJRSB
          Publisher ID    : 10113470
          PFN             : SpotifyAB.SpotifyMusic_zpdnekdrzrea0
        """;

    private const string ShowWin32Fixture = """
        Getting product XP9KHM4BK9FZ7Q…

        Basic Information
        ────────────────────
          Name            : Visual Studio Code
          Publisher       : Microsoft Corporation
          Developer       : Microsoft
          Categories      : Developer tools
          Price           : Free
          Age Rating      : Pegi 3

        Description
        ───────────────
          Visual Studio Code is a free, lightweight, and extensible code editor for
          building web, desktop, and mobile applications.

        Additional Notes
        ───────────────────
          Supports over 30,000 extensions and themes.

        Categories
        ─────────────
          • Developer tools

        Technical Information
        ─────────────────────────
          Product ID      : XP9KHM4BK9FZ7Q
          Publisher ID    : 10100100
        """;

    private static List<string> Lines(string text) => [.. text.Replace("\r\n", "\n").Split('\n')];

    /// <summary>Verbatim store.exe output from Fixtures/MicrosoftStore, without its '#' header lines.</summary>
    private static List<string> StoreFixture(string name) =>
        [
            .. File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MicrosoftStore", name + ".txt"))
                .SkipWhile(line => line.StartsWith('#')),
        ];

    [Fact]
    public void ParseVersionExtractsStoreCliVersionFromBanner()
    {
        Assert.Equal("22610.1401.18.0 - Preview", MicrosoftStoreOutput.ParseVersion(VersionOutputFixture));
        Assert.Equal("22610.1401.18.0", MicrosoftStoreOutput.ParseVersion("v22610.1401.18.0\n"));
        Assert.Equal("Unknown", MicrosoftStoreOutput.ParseVersion(""));
    }

    [Fact]
    public void ParseSearchReassemblesWrappedMultiLineCells()
    {
        var items = MicrosoftStoreOutput.ParseSearch(Lines(SearchOutputFixture));

        Assert.Equal(6, items.Count);
        Assert.Equal(
            new StoreSearchItem(
                "Visual Studio Code - Insiders",
                "XP8LFCZM790F6B",
                "Microsoft Corporation",
                "Developer tools",
                "Free"
            ),
            items[0]
        );
        Assert.Equal("Visual Studio Code", items[1].Name);
        Assert.Equal("XP9KHM4BK9FZ7Q", items[1].ProductId);
        Assert.Equal("Windows Terminal", items[2].Name);
        Assert.Equal("9N0DX20HK701", items[2].ProductId);
        Assert.Equal("Visual Studio / Code for Command Palette", items[3].Name);
        Assert.Equal("7,19 €", items[4].Price);
        Assert.Equal("Shenzhen Hesan Technology Co., Ltd.", items[5].Publisher);
    }

    [Fact]
    public void ParseInstalledReassemblesWrappedAndUnicodeRows()
    {
        var items = MicrosoftStoreOutput.ParseInstalled(Lines(InstalledOutputFixture));

        Assert.Equal(5, items.Count);
        Assert.Equal(
            new StoreInstalledItem(
                "AV1 Video Extension",
                "AV1 Video Extension",
                "Microsoft Corporation",
                "2.0.35.0",
                "2026-11-28"
            ),
            items[0]
        );
        Assert.Equal("HEVC Video Extensions from Device Manufacturer", items[1].Name);
        Assert.Equal("Microsoft Corporation", items[1].Publisher);
        Assert.Equal("2.5.55.0", items[1].Version);
        Assert.Equal("Spotify - Music and Podcasts", items[2].Name);
        Assert.Equal("Spotify AB", items[2].Publisher);
        Assert.Equal("Windows Terminal", items[3].Name);
        Assert.Equal("Пакет локализованного интерфейса на русском", items[4].Name);
        Assert.Equal("26100.173.281.0", items[4].Version);
    }

    [Fact]
    public void ParseInstalledReturnsEmptyOnNoApplicationsFound()
    {
        var items = MicrosoftStoreOutput.ParseInstalled(
            ["Loading installed applications…", "", "No applications found."]
        );
        Assert.Empty(items);
    }

    [Fact]
    public void ParseUpdatesHandlesNoUpdatesAndBothTableSchemas()
    {
        Assert.Empty(
            MicrosoftStoreOutput.ParseUpdates(["Checking for updates…", "", "No updates found."])
        );

        string fiveColumnFixture = """
            Checking for updates…

            ┌──────────────────┬───────────────────────────────────────────┬─────────────────┬─────────────────┬─────────────┐
            │ Name             │ Update ID                                 │ Publisher       │ Current Version │ New Version │
            ├──────────────────┼───────────────────────────────────────────┼─────────────────┼─────────────────┼─────────────┤
            │ Windows          │ Microsoft.WindowsTerminal_8wekyb3d8bbwe   │ Microsoft       │ 1.25.3131.0     │ 1.26.100.0  │
            │ Terminal         │                                           │ Corporation     │                 │             │
            │ Discord          │ XPDC2RH70K22MN                            │ Discord, Inc.   │ 1.0.9271        │ 1.0.9280    │
            └──────────────────┴───────────────────────────────────────────┴─────────────────┴─────────────────┴─────────────┘
            """;

        var richUpdates = MicrosoftStoreOutput.ParseUpdates(Lines(fiveColumnFixture));
        Assert.Equal(2, richUpdates.Count);
        Assert.Equal(
            new StoreUpdateItem(
                "Windows Terminal",
                "Microsoft.WindowsTerminal_8wekyb3d8bbwe",
                "Microsoft Corporation",
                "1.25.3131.0",
                "1.26.100.0",
                ""
            ),
            richUpdates[0]
        );
        Assert.Equal("XPDC2RH70K22MN", richUpdates[1].UpdateId);

        string fourColumnFixture = """
            Checking for updates…

            ┌──────────────────┬───────────────────────┬─────────────┬────────────┐
            │ Name             │ Publisher             │ Version     │ Date       │
            ├──────────────────┼───────────────────────┼─────────────┼────────────┤
            │ Windows Terminal │ Microsoft Corporation │ 1.26.100.0  │ 2026-12-06 │
            └──────────────────┴───────────────────────┴─────────────┴────────────┘
            """;

        var compactUpdates = MicrosoftStoreOutput.ParseUpdates(Lines(fourColumnFixture));
        var single = Assert.Single(compactUpdates);
        Assert.Equal("Windows Terminal", single.Name);
        Assert.Null(single.UpdateId);
        Assert.Equal("1.26.100.0", single.CurrentVersion);
        Assert.Null(single.NewVersion);
    }

    [Fact]
    public void ParseShowExtractsMsixAndWin32DetailsAndRejectsErrors()
    {
        StoreProductDetails? msix = MicrosoftStoreOutput.ParseShow(Lines(ShowMsixFixture));
        Assert.NotNull(msix);
        Assert.Equal("Spotify - Music and Podcasts", msix.Name);
        Assert.Equal("Spotify AB", msix.Publisher);
        Assert.Null(msix.Developer);
        Assert.Equal("Free (with free trial)", msix.Price);
        Assert.Equal("9NCBCSZSJRSB", msix.ProductId);
        Assert.Equal("SpotifyAB.SpotifyMusic_zpdnekdrzrea0", msix.Pfn);
        Assert.Equal(["Music"], msix.Categories);
        Assert.Contains("Play your favorite songs, podcasts and albums on Windows with Spotify.", msix.Description);
        Assert.Contains("• Play songs, albums, playlists and podcasts", msix.Description);

        StoreProductDetails? win32 = MicrosoftStoreOutput.ParseShow(Lines(ShowWin32Fixture));
        Assert.NotNull(win32);
        Assert.Equal("Visual Studio Code", win32.Name);
        Assert.Equal("Microsoft Corporation", win32.Publisher);
        Assert.Equal("Microsoft", win32.Developer);
        Assert.Equal("XP9KHM4BK9FZ7Q", win32.ProductId);
        Assert.Null(win32.Pfn);
        Assert.Equal("Supports over 30,000 extensions and themes.", win32.AdditionalNotes);

        Assert.Null(
            MicrosoftStoreOutput.ParseShow(
                ["Looking up product…", "", "No matches found for 'none'", "", "No product found."]
            )
        );
        Assert.Null(
            MicrosoftStoreOutput.ParseShow(
                ["Looking up product…", "", "Cannot show selection prompt since the current terminal isn't interactive."]
            )
        );
    }

    [Theory]
    [InlineData("Pending: 0%", true)]
    [InlineData("Ready to Download: 0%", true)]
    [InlineData("\x1B[38;5;8mReady to Download: 0%\x1B[0m", true)]
    [InlineData("Acquiring License: 0%", true)]
    [InlineData("Starting: 0%", true)]
    [InlineData("Paused: 42%", true)]
    [InlineData("Downloading: 5%", false)]
    [InlineData("Installing: 95%", false)]
    [InlineData("Checking updates for VP9 Video Extensions…", false)]
    [InlineData("Ready to Download", false)]
    public void WaitingStagesAreTheOnlyLinesTheStallWatchdogWaitsOn(string line, bool waiting)
    {
        Assert.Equal(waiting, MicrosoftStoreOutput.IsWaitingStageLine(line));
    }

    [Fact]
    public void InstallsAndUpdatesStopWhenStoreExeStopsMakingProgress()
    {
        var manager = new MicrosoftStore();
        var pkg = new PackageBuilder()
            .WithManager(manager)
            .WithId("9N4D0MSMP0PT")
            .WithName("VP9 Video Extensions")
            .Build();

        foreach (OperationType operation in new[] { OperationType.Install, OperationType.Update })
        {
            OperationStallPolicy? policy = manager.OperationHelper.GetStallPolicy(pkg, operation);
            Assert.NotNull(policy);
            Assert.Equal(TimeSpan.FromMinutes(2), policy.Timeout);
            Assert.True(policy.IsWaitingLine("Ready to Download: 0%"));
            Assert.Contains("VP9 Video Extensions", policy.Explanation);
            Assert.Contains("2 minutes", policy.Explanation);
        }

        Assert.Null(manager.OperationHelper.GetStallPolicy(pkg, OperationType.Uninstall));
    }

    [Fact]
    public void EvaluateOperationOutputDetectsZeroExitCodeFailures()
    {
        Assert.Equal(
            OperationVeredict.Failure,
            MicrosoftStoreOutput.EvaluateOperationOutput(
                OperationType.Update,
                ["Checking updates…", "", "Error: Could not find installed product metadata."],
                returnCode: 0
            )
        );
        Assert.Equal(
            OperationVeredict.Failure,
            MicrosoftStoreOutput.EvaluateOperationOutput(
                OperationType.Install,
                ["No matches found for 'missing'", "", "No product found."],
                returnCode: 0
            )
        );
        Assert.Equal(
            OperationVeredict.Failure,
            MicrosoftStoreOutput.EvaluateOperationOutput(
                OperationType.Install,
                ["Cannot show selection prompt since the current terminal isn't interactive."],
                returnCode: 0
            )
        );
        Assert.Equal(
            OperationVeredict.Failure,
            MicrosoftStoreOutput.EvaluateOperationOutput(
                OperationType.Install,
                ["Installing…"],
                returnCode: 1
            )
        );
        Assert.Equal(
            OperationVeredict.Success,
            MicrosoftStoreOutput.EvaluateOperationOutput(
                OperationType.Update,
                ["Checking updates for Windows Calculator…", "", "✅ 'Windows Calculator' is already up to date"],
                returnCode: 0
            )
        );
        Assert.Equal(
            OperationVeredict.Success,
            MicrosoftStoreOutput.EvaluateOperationOutput(
                OperationType.Install,
                ["Installation of Windows Calculator:", "Starting: 0%"],
                returnCode: 0
            )
        );
    }

    [Fact]
    public void InstallationErrorWithExitCodeZeroIsAFailure()
    {
        string[] output =
        [
            "Checking updates…",
            "Checking updates for Windows Notepad…",
            "Installation error: The package could not be installed because resources it",
            "modifies are currently in use. (0x80073D02)",
        ];

        Assert.Equal(
            "Installation error: The package could not be installed because resources it modifies are currently in use. (0x80073D02)",
            new StoreCommandResult(output, "", 0, TimedOut: false).FailureMessage
        );
        Assert.Equal(
            OperationVeredict.Failure,
            MicrosoftStoreOutput.EvaluateOperationOutput(OperationType.Update, output, returnCode: 0)
        );

        RunWithIsolatedSettings(() =>
        {
            var manager = new MicrosoftStore();
            var pkg = new PackageBuilder()
                .WithManager(manager)
                .WithId("Microsoft.WindowsNotepad_8wekyb3d8bbwe")
                .WithName("Windows Notepad")
                .Build();
            Assert.Equal(OperationVeredict.Failure, manager.OperationHelper.GetResult(pkg, OperationType.Update, output, 0));
        });
    }

    [Fact]
    public void EveryErrorLineStoreExePrintsFailsTheRun()
    {
        string[][] failures =
        [
            ["Error executing command 'update': The operation was canceled."],
            ["\x1B[38;5;196mInstallation error: \x1B[0mThe package could not be installed."],
            ["❌ Cancelled"],
        ];
        foreach (string[] output in failures)
        {
            Assert.False(new StoreCommandResult(output, "", 0, TimedOut: false).Succeeded);
            Assert.Equal(
                OperationVeredict.Failure,
                MicrosoftStoreOutput.EvaluateOperationOutput(OperationType.Update, output, returnCode: 0)
            );
        }

        Assert.Equal(
            OperationVeredict.Failure,
            MicrosoftStoreOutput.EvaluateOperationOutput(OperationType.Install, ["Product not found."], returnCode: 0)
        );
    }

    [Fact]
    public void AWrappedErrorLineIsReportedWhole()
    {
        Assert.Equal(
            "Error: Installation failed: net_http_message_not_success_statuscode_reason, 404, Not Found",
            new StoreCommandResult(
                [
                    "",
                    "\x1B[38;5;8mError: Installation failed: net_http_message_not_success_statuscode_reason, 404,\x1B[0m",
                    "\x1B[38;5;8mNot Found\x1B[0m",
                ],
                "",
                0,
                TimedOut: false
            ).FailureMessage
        );
        Assert.Equal(
            "Error: first",
            new StoreCommandResult(["Error: first", "", "unrelated"], "", 0, TimedOut: false).FailureMessage
        );
        Assert.Equal(
            "Error: first",
            new StoreCommandResult(["Error: first", "❌ second"], "", 0, TimedOut: false).FailureMessage
        );
    }

    [Fact]
    public void UnownedPaidInstallShowsTheStoresOwnMessage()
    {
        // Verbatim store.exe output for an app the user has not bought, wrapped by the console.
        string[] output =
        [
            "Installation of Forza Motorsport Premium Add-Ons Bundle:",
            "Error: You don't own this product. You can purchase it from the Microsoft Store",
            "app.",
        ];
        Assert.Equal(
            OperationVeredict.Failure,
            MicrosoftStoreOutput.EvaluateOperationOutput(OperationType.Install, output, returnCode: 0)
        );
        Assert.True(MicrosoftStoreOutput.MentionsPurchaseRequired(output));
        Assert.True(MicrosoftStoreOutput.MentionsPurchaseRequired(["Error: You don’t own this product."]));
        Assert.False(MicrosoftStoreOutput.MentionsPurchaseRequired(["Error: Could not find installed product metadata."]));

        var manager = new MicrosoftStore();
        var pkg = new PackageBuilder()
            .WithManager(manager)
            .WithId("9N5MZM3J3LCQ")
            .WithName("Forza Motorsport Premium Add-Ons Bundle")
            .Build();
        Assert.Equal(
            "You don't own this product. You can purchase it from the Microsoft Store app.",
            manager.OperationHelper.GetFailureExplanation(pkg, OperationType.Install, output, 0)
        );
        Assert.Null(manager.OperationHelper.GetFailureExplanation(pkg, OperationType.Update, output, 0));
    }

    // MSIX packages registered for the test "machine": the AV1 extension and Spotify and
    // Windows Terminal; HEVC and the Russian language pack are listed by `store installed` but
    // have no package here, as a Win32 Store app would not.
    private static readonly InstalledAppxPackage[] TestMsixPackages =
    [
        new("Microsoft.AV1VideoExtension_2.0.35.0_x64__8wekyb3d8bbwe", "AV1 Video Extension", @"C:\Apps\AV1"),
        new("SpotifyAB.SpotifyMusic_1.312.2781.0_x64__zpdnekdrzrea0", "Spotify - Music and Podcasts", @"C:\Apps\Spotify"),
        new("Microsoft.WindowsTerminal_1.25.3131.0_x64__8wekyb3d8bbwe", "Windows Terminal", @"C:\Apps\Terminal"),
    ];

    private static string FamilyLookupJson(string? productId) =>
        productId is null
            ? """{"BigIds":[],"HasMorePages":false,"Products":[],"TotalResultCount":0}"""
            : $$"""{"BigIds":[],"HasMorePages":false,"Products":[{"ProductId":"{{productId}}","ProductKind":"Application"}],"TotalResultCount":1}""";

    /// <summary>A Store manager wired to a fake store.exe, MSIX index and catalog, kept inside the test sandbox.</summary>
    private static MicrosoftStore CreateManager(
        Func<string[], (List<string> Output, string Error, int ExitCode)?> run,
        IReadOnlyList<InstalledAppxPackage>? msix = null,
        Func<Uri, string?>? download = null
    )
    {
        var manager = new MicrosoftStore { ExecutablePathOverride = "store.exe" };
        manager.InstalledAppx.LoadPackages = () => msix ?? [];
        manager.InstalledAppx.ResolveIndirectString = _ => null;
        manager.Catalog.Download = (uri, _) => download?.Invoke(uri);
        manager.RunCommandOverride = (_, args) =>
            args is ["--version"] ? (Lines(VersionOutputFixture), "", 0) : run(args) ?? ([], "", 0);
        manager.Initialize();
        return manager;
    }

    [Fact]
    public void ManagerWorkflowLinksInstalledUpdatesAndDetailsThroughMockedCli()
    {
        RunWithIsolatedSettings(() =>
        {
            const string compactUpdatesOutput = """
                Checking for updates…

                ┌──────────────────────┬───────────────────────┬─────────────┬────────────┐
                │ Name                 │ Publisher             │ Version     │ Date       │
                ├──────────────────────┼───────────────────────┼─────────────┼────────────┤
                │ Windows Terminal     │ Microsoft Corporation │ 1.26.100.0  │ 2026-12-06 │
                │ Spotify - Music and  │ Spotify AB            │ 1.312.2781.0│ 2026-12-06 │
                │ Podcasts             │                       │             │            │
                │ HEVC Video           │ Microsoft Corporation │ 2.6.1.0     │ 2026-12-06 │
                │ Extensions from      │                       │             │            │
                │ Device Manufacturer  │                       │             │            │
                └──────────────────────┴───────────────────────┴─────────────┴────────────┘
                """;

            int installedRuns = 0;
            // Installed apps are resolved in parallel, so the lookups are recorded concurrently.
            ConcurrentQueue<string> lookups = new();
            Func<Uri, string?> download = uri =>
            {
                string url = uri.AbsoluteUri;
                if (!url.Contains("/products/lookup", StringComparison.Ordinal))
                    return null;
                lookups.Enqueue(url);
                if (url.Contains("SpotifyAB.SpotifyMusic_zpdnekdrzrea0", StringComparison.Ordinal))
                    return FamilyLookupJson("9NCBCSZSJRSB");
                if (url.Contains("Microsoft.WindowsTerminal_8wekyb3d8bbwe", StringComparison.Ordinal))
                    return FamilyLookupJson("9N0DX20HK701");
                return FamilyLookupJson(null);
            };

            // A skipped Windows Terminal update was keyed by its display name before.
            IgnoredUpdatesDatabase.Add("microsoftstore\\Windows Terminal", "1.26.100.0");

            (List<string>, string, int) Installed()
            {
                installedRuns++;
                return (Lines(InstalledOutputFixture), "", 0);
            }

            var manager = CreateManager(
                args =>
                    args switch
                    {
                        ["installed"] => Installed(),
                        ["updates"] => (Lines(compactUpdatesOutput), "", 0),
                        ["show", "SpotifyAB.SpotifyMusic_zpdnekdrzrea0"] => (Lines(ShowMsixFixture), "", 0),
                        ["show", "Microsoft.AV1VideoExtension_8wekyb3d8bbwe"] => (["No product found."], "", 0),
                        ["search", ..] => (Lines(SearchOutputFixture), "", 0),
                        _ => null,
                    },
                TestMsixPackages,
                download
            );
            Assert.True(manager.IsReady());
            Assert.Equal("22610.1401.18.0 - Preview", manager.Status.Version);

            var searchPackages = manager.FindPackages("Visual Studio Code");
            Assert.Equal(6, searchPackages.Count);
            Assert.Equal("XP9KHM4BK9FZ7Q", searchPackages[1].Id);
            Assert.Equal(CoreTools.Translate("Available once installed"), searchPackages[1].VersionString);
            Assert.Equal(CoreTools.Translate("Free"), manager.GetListPrice(searchPackages[1])?.Text);

            // Updates load before the Installed page: the installed listing is loaded for them.
            var updates = manager.GetAvailableUpdates();
            Assert.Equal(1, installedRuns);
            Assert.Equal(3, updates.Count);

            // The single version column is newer than the installed version: it is the new version.
            Assert.Equal("9N0DX20HK701", updates[0].Id);
            Assert.Equal("1.25.3131.0", updates[0].VersionString);
            Assert.Equal("1.26.100.0", updates[0].NewVersionString);

            // It matches the installed version: the new version is unknown, and the placeholder
            // does not depend on the UI language.
            Assert.Equal("9NCBCSZSJRSB", updates[1].Id);
            Assert.Equal("1.312.2781.0", updates[1].VersionString);
            Assert.Equal(MicrosoftStore.UnknownNewVersion, updates[1].NewVersionString);
            Assert.Equal("Latest", updates[1].NewVersionString);
            Assert.False(updates[1].IsUpdateMajor());
            Assert.IsType<StoreUpdatePackage>(updates[1]);

            // A Win32-like app without an MSIX package or known Product ID keeps its name.
            Assert.Equal("HEVC Video Extensions from Device Manufacturer", updates[2].Id);
            Assert.Equal("2.5.55.0", updates[2].VersionString);
            Assert.Equal("2.6.1.0", updates[2].NewVersionString);

            // The installed list uses the same identifiers, so Discover rows and update rows match.
            var installedPackages = manager.GetInstalledPackages();
            Assert.Equal(2, installedRuns);
            Assert.Equal(
                [
                    "AV1 Video Extension",
                    "HEVC Video Extensions from Device Manufacturer",
                    "9NCBCSZSJRSB",
                    "9N0DX20HK701",
                    "Пакет локализованного интерфейса на русском",
                ],
                installedPackages.Select(p => p.Id)
            );
            Assert.Equal(3, lookups.Count); // AV1, Spotify and Terminal once each, not again on reload
            Assert.False(manager.LastInstalledListingFailed);

            // The skipped update followed Windows Terminal to its Product ID.
            Assert.Null(IgnoredUpdatesDatabase.GetIgnoredVersion("microsoftstore\\Windows Terminal"));
            Assert.Equal("1.26.100.0", IgnoredUpdatesDatabase.GetIgnoredVersion("microsoftstore\\9N0DX20HK701"));

            // `store update` refuses an MSIX Product ID, so MSIX apps are updated by family name.
            IPackage spotify = installedPackages[2];
            Assert.Equal(
                ["update", "SpotifyAB.SpotifyMusic_zpdnekdrzrea0", "--apply"],
                manager.OperationHelper.GetParameters(spotify, new InstallOptions(), OperationType.Update)
            );
            Assert.Equal(
                ["update", "\"HEVC Video Extensions from Device Manufacturer\"", "--apply"],
                manager.OperationHelper.GetParameters(installedPackages[1], new InstallOptions(), OperationType.Update)
            );

            // Details of an installed MSIX app are looked up by family name.
            var spotifyDetails = new PackageDetails(spotify);
            manager.DetailsHelper.GetDetails(spotifyDetails);
            Assert.Equal("Spotify AB", spotifyDetails.Publisher);
            Assert.Equal(new Uri("https://apps.microsoft.com/detail/9NCBCSZSJRSB"), spotifyDetails.HomepageUrl);
            Assert.Equal("2026-12-03", spotifyDetails.UpdateDate);

            // When `store show` finds nothing, installed metadata still populates details.
            var av1Details = new PackageDetails(installedPackages[0]);
            manager.DetailsHelper.GetDetails(av1Details);
            Assert.Equal("Microsoft Corporation", av1Details.Publisher);
            Assert.Equal("2026-11-28", av1Details.UpdateDate);

            // Product IDs are kept on disk: a later session resolves them offline, so the
            // identifiers (and ignored-update keys) do not change back to display names.
            var offline = CreateManager(
                args => args is ["installed"] ? (Lines(InstalledOutputFixture), "", 0) : null,
                TestMsixPackages,
                _ => throw new HttpRequestException("offline")
            );
            Assert.Equal(
                installedPackages.Select(p => p.Id),
                offline.GetInstalledPackages().Select(p => p.Id)
            );
        });
    }

    [Fact]
    public void SingleNewerVersionColumnStillDetectsMajorUpdates()
    {
        RunWithIsolatedSettings(() =>
        {
            const string updatesOutput = """
                ┌──────────────────────┬───────────────────────┬─────────────┬────────────┐
                │ Name                 │ Publisher             │ Version     │ Date       │
                ├──────────────────────┼───────────────────────┼─────────────┼────────────┤
                │ Windows Terminal     │ Microsoft Corporation │ 2.0.10.0    │ 2026-12-06 │
                └──────────────────────┴───────────────────────┴─────────────┴────────────┘
                """;

            var manager = CreateManager(
                args =>
                    args switch
                    {
                        ["installed"] => (Lines(InstalledOutputFixture), "", 0),
                        ["updates"] => (Lines(updatesOutput), "", 0),
                        _ => null,
                    },
                TestMsixPackages
            );

            IPackage update = Assert.Single(manager.GetAvailableUpdates());
            Assert.Equal("1.25.3131.0", update.VersionString);
            Assert.Equal("2.0.10.0", update.NewVersionString);
            Assert.True(update.IsUpdateMajor());

            // An unknown new version is never taken for a major update. Skipping it cannot record
            // it, since every later update of the app would match: it pauses the app's updates.
            var unknown = new StoreUpdatePackage(
                "Spotify - Music and Podcasts",
                "9NCBCSZSJRSB",
                "1.312.2781.0",
                MicrosoftStore.UnknownNewVersion,
                manager.DefaultSource,
                manager
            );
            Assert.False(unknown.IsUpdateMajor());
            unknown.AddToIgnoredUpdatesAsync(unknown.NewVersionString).GetAwaiter().GetResult();
            string pausedUntil = DateTime.Now.AddDays(MicrosoftStore.UnknownVersionSkipDays).ToString("yyyy-MM-dd");
            Assert.Equal("<" + pausedUntil, IgnoredUpdatesDatabase.GetIgnoredVersion("microsoftstore\\9NCBCSZSJRSB"));
            Assert.True(IgnoredUpdatesDatabase.HasUpdatesIgnored("microsoftstore\\9NCBCSZSJRSB", MicrosoftStore.UnknownNewVersion));

            // Once the pause is over, the next update of unknown version is offered again.
            IgnoredUpdatesDatabase.Add("microsoftstore\\9NCBCSZSJRSB", "<" + DateTime.Now.AddDays(-1).ToString("yyyy-MM-dd"));
            Assert.False(IgnoredUpdatesDatabase.HasUpdatesIgnored("microsoftstore\\9NCBCSZSJRSB", MicrosoftStore.UnknownNewVersion));

            // A known version is still skipped as that version only.
            update.AddToIgnoredUpdatesAsync(update.NewVersionString).GetAwaiter().GetResult();
            Assert.Equal("2.0.10.0", IgnoredUpdatesDatabase.GetIgnoredVersion("microsoftstore\\" + update.Id));
        });
    }

    [Fact]
    public void StoreErrorsWithExitCodeZeroMarkListingsIncomplete()
    {
        Assert.Equal(
            "Error: Could not find installed product metadata.",
            new StoreCommandResult(
                ["Checking updates…", "", "Error: Could not find installed product metadata."],
                "",
                0,
                TimedOut: false
            ).FailureMessage
        );
        Assert.Equal(
            "Error: boom",
            new StoreCommandResult(["\x1B[31mError: boom\x1B[0m"], "", 0, TimedOut: false).FailureMessage
        );
        Assert.Equal(
            "❌ Installation failed",
            new StoreCommandResult(["❌ Installation failed"], "", 0, TimedOut: false).FailureMessage
        );
        Assert.Equal(
            "store.exe exited with code 5",
            new StoreCommandResult(["anything"], "", 5, TimedOut: false).FailureMessage
        );
        Assert.Equal(
            "store.exe did not finish in time",
            new StoreCommandResult([], "", -1, TimedOut: true).FailureMessage
        );
        Assert.True(new StoreCommandResult(["No updates found."], "", 0, TimedOut: false).Succeeded);
        Assert.True(new StoreCommandResult(["✅ 'Discord' is already up to date"], "", 0, TimedOut: false).Succeeded);

        RunWithIsolatedSettings(() =>
        {
            var manager = CreateManager(args =>
                args switch
                {
                    ["installed"] => (["Loading installed applications…", "", "Error: The Store service is unavailable."], "", 0),
                    ["updates"] => (["Checking for updates…", "❌ Could not check for updates"], "", 0),
                    _ => null,
                }
            );

            Assert.Empty(manager.GetInstalledPackages());
            Assert.True(manager.LastInstalledListingFailed);
            Assert.Empty(manager.GetAvailableUpdates());
            Assert.True(manager.LastUpdatesListingFailed);

            // A failing operation is reported as a failure even though store.exe exits with 0.
            var pkg = new PackageBuilder().WithManager(manager).WithId("9NCBCSZSJRSB").WithName("Spotify").Build();
            Assert.Equal(
                OperationVeredict.Failure,
                manager.OperationHelper.GetResult(pkg, OperationType.Update, ["Error: Could not find installed product metadata."], 0)
            );
        });
    }

    // ---- Apps both WinGet and the Microsoft Store manager list ----------------------------------
    //
    // The Store listing below is the verbatim `store installed` output of a real machine, and the
    // WinGet rows are copied from `winget list` on that machine: MSIX Store apps appear there as
    // `MSIX\<full name>` rows, Win32 Store apps under their Product ID from the msstore source.

    private static readonly InstalledAppxPackage[] RealMsixPackages =
    [
        new("SpotifyAB.SpotifyMusic_1.312.2781.0_x64__zpdnekdrzrea0", "Spotify - Music and Podcasts", @"C:\Apps\Spotify"),
        new("Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe", "Windows Calculator", @"C:\Apps\Calculator"),
        new("Microsoft.WindowsTerminal_1.25.3131.0_x64__8wekyb3d8bbwe", "Windows Terminal", @"C:\Apps\Terminal"),
    ];

    private static string? RealFamilyLookup(Uri uri)
    {
        string url = uri.AbsoluteUri;
        if (!url.Contains("/products/lookup", StringComparison.Ordinal))
            return null;
        if (url.Contains("SpotifyAB.SpotifyMusic_zpdnekdrzrea0", StringComparison.Ordinal))
            return FamilyLookupJson("9NCBCSZSJRSB");
        if (url.Contains("Microsoft.WindowsCalculator_8wekyb3d8bbwe", StringComparison.Ordinal))
            return FamilyLookupJson("9WZDNCRFHVN5");
        if (url.Contains("Microsoft.WindowsTerminal_8wekyb3d8bbwe", StringComparison.Ordinal))
            return FamilyLookupJson("9N0DX20HK701");
        return FamilyLookupJson(null);
    }

    private static IPackage WinGetRow(MicrosoftStore manager, string name, string id, string version) =>
        new PackageBuilder().WithManager(manager).WithName(name).WithId(id).WithVersion(version).Build();

    private static List<IPackage> RealWinGetRows(MicrosoftStore manager) =>
    [
        WinGetRow(manager, "Spotify - Music and Podcasts", @"MSIX\SpotifyAB.SpotifyMusic_1.312.2781.0_x64__zpdnekdrzrea0", "1.312.2781.0"),
        WinGetRow(manager, "Windows Calculator", @"MSIX\Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe", "11.2607.0.0"),
        WinGetRow(manager, "Discord", "XPDC2RH70K22MN", "1.0.9271"),
        WinGetRow(manager, "CrystalDiskInfo 9.9.5", "XP8K4RGX25G3GM", "9.9.5"),
        WinGetRow(manager, "Microsoft Edge", @"MSIX\Microsoft.MicrosoftEdge.Stable_152.0.4191.66_neutral__8wekyb3d8bbwe", "152.0.4191.66"),
        WinGetRow(manager, "LocalSend MSIX Helper", @"MSIX\LocalSend.App_1.19.0.0_x64__jmy6vbphemg6y", "1.19.0.0"),
        // Some MSIX Store apps are listed under a manifest of WinGet's own sources instead.
        WinGetRow(manager, "Windows Terminal", "Microsoft.WindowsTerminal", "1.25.3131.0"),
        WinGetRow(manager, "PowerShell 7-x64", "Microsoft.PowerShell", "7.5.4.0"), // a different app: not matched
    ];

    private static MicrosoftStore CreateRealMachineManager(Action? onInstalled = null) =>
        CreateManager(
            args =>
            {
                if (args is ["installed"])
                {
                    onInstalled?.Invoke();
                    return (StoreFixture("installed"), "", 0);
                }
                return null;
            },
            RealMsixPackages,
            RealFamilyLookup
        );

    [Fact]
    public void AnAppWinGetListsIsLeftToWinGet()
    {
        RunWithIsolatedSettings(() =>
        {
            int storeListings = 0;
            var store = CreateRealMachineManager(() => storeListings++);
            List<IPackage> wingetRows = RealWinGetRows(store);
            store.WinGetInstalledRows = _ => wingetRows;

            // WinGet shows the MSIX and Win32 Store apps it lists; the Store manager leaves them out.
            List<string> storeIds = [.. store.GetInstalledPackages().Select(p => p.Id)];
            Assert.Equal(1, storeListings);
            Assert.Equal(9 - 5, storeIds.Count);
            Assert.DoesNotContain("9NCBCSZSJRSB", storeIds); // Spotify (MSIX)
            Assert.DoesNotContain("9WZDNCRFHVN5", storeIds); // Windows Calculator (MSIX)
            Assert.DoesNotContain("9N0DX20HK701", storeIds); // Windows Terminal (MSIX, a winget manifest in WinGet)
            Assert.Contains("PowerShell", storeIds); // WinGet's PowerShell is another app (and version)
            Assert.DoesNotContain("Discord", storeIds); // Win32, same name and version
            Assert.DoesNotContain("CrystalDiskInfo", storeIds); // Win32, WinGet adds the version to the name
            Assert.Contains("OBS Studio", storeIds); // WinGet does not list it here: the Store manager keeps it

            // Installing through the Store manager does not move an app WinGet lists: it stays there.
            IPackage discord = new PackageBuilder().WithManager(store).WithId("XPDC2RH70K22MN").WithName("Discord").Build();
            Assert.Equal(
                OperationVeredict.Success,
                store.OperationHelper.GetResult(discord, OperationType.Install, ["Installation of Discord:", "Completed: 100%"], 0)
            );
            Assert.DoesNotContain("Discord", store.GetInstalledPackages().Select(p => p.Id));
        });
    }

    [Fact]
    public void NothingIsHiddenWhenWinGetHasNoListing()
    {
        RunWithIsolatedSettings(() =>
        {
            var store = CreateRealMachineManager();

            // WinGet not ready, not listed yet, or failed: the Store manager hides nothing.
            store.WinGetInstalledRows = _ => null;
            Assert.Equal(9, store.GetInstalledPackages().Count);
            store.WinGetInstalledRows = _ => throw new InvalidOperationException("winget failed");
            Assert.Equal(9, store.GetInstalledPackages().Count);

            // Rows that cannot be the same app are never matched.
            store.WinGetInstalledRows = _ => [WinGetRow(store, "Spotify", "Spotify.Spotify", "1.312.2781.0")];
            Assert.Equal(9, store.GetInstalledPackages().Count);
        });
    }

    [Fact]
    public void AStoreUpdateIsLeftOutOnlyWhenWinGetOffersItToo()
    {
        RunWithIsolatedSettings(() =>
        {
            const string updatesOutput = """
                Checking for updates…

                ┌──────────────────────┬──────────────────────┬───────────────────┬────────────┐
                │ Name                 │ Publisher            │ Version           │ Date       │
                ├──────────────────────┼──────────────────────┼───────────────────┼────────────┤
                │ Discord              │ Discord, Inc.        │ 1.0.9280          │ 2026-12-07 │
                │ OBS Studio           │ OBS Project          │ 33.0.2            │ 2026-12-07 │
                └──────────────────────┴──────────────────────┴───────────────────┴────────────┘
                """;
            var store = CreateManager(
                args =>
                    args switch
                    {
                        ["installed"] => (StoreFixture("installed"), "", 0),
                        ["updates"] => (Lines(updatesOutput), "", 0),
                        _ => null,
                    },
                RealMsixPackages,
                RealFamilyLookup
            );
            IPackage discordUpdate = new PackageBuilder()
                .WithManager(store)
                .WithName("Discord")
                .WithId("XPDC2RH70K22MN")
                .WithVersion("1.0.9271")
                .WithNewVersion("1.0.9280")
                .Build();

            // WinGet lists Discord as installed but offers no update for it: the Store's update
            // is offered, although the Installed page shows Discord under WinGet.
            store.WinGetInstalledRows = _ => RealWinGetRows(store);
            store.WinGetUpdateRows = _ => [];
            Assert.Equal(["Discord", "OBS Studio"], store.GetAvailableUpdates().Select(p => p.Id));

            // WinGet offers the Discord update too: WinGet's is the one shown.
            store.WinGetUpdateRows = _ => [discordUpdate];
            IPackage obs = Assert.Single(store.GetAvailableUpdates());
            Assert.Equal("OBS Studio", obs.Id);
            Assert.Equal("33.0.2", obs.NewVersionString);

            // Without WinGet's update rows, nothing is hidden.
            store.WinGetUpdateRows = _ => null;
            Assert.Equal(2, store.GetAvailableUpdates().Count);
        });
    }

    [Fact]
    public void AnUpdateWinGetOffersIsLeftOutEvenWhenTheInstalledListFailed()
    {
        RunWithIsolatedSettings(() =>
        {
            const string updatesOutput = """
                Checking for updates…

                ┌──────────────────────┬──────────────────────┬───────────────────┬────────────┐
                │ Name                 │ Publisher            │ Version           │ Date       │
                ├──────────────────────┼──────────────────────┼───────────────────┼────────────┤
                │ Discord              │ Discord, Inc.        │ 1.0.9280          │ 2026-12-07 │
                │ OBS Studio           │ OBS Project          │ 33.0.2            │ 2026-12-07 │
                └──────────────────────┴──────────────────────┴───────────────────┴────────────┘
                """;
            int installedRuns = 0;
            (List<string> Output, string Error, int ExitCode)? FailingInstalled()
            {
                installedRuns++;
                return (["Loading installed applications…", "", "Error: The Store service is unavailable."], "", 0);
            }

            var store = CreateManager(
                args =>
                    args switch
                    {
                        ["installed"] => FailingInstalled(),
                        ["updates"] => (Lines(updatesOutput), "", 0),
                        _ => null,
                    },
                RealMsixPackages,
                RealFamilyLookup
            );
            store.WinGetUpdateRows = _ =>
            [
                new PackageBuilder()
                    .WithManager(store)
                    .WithName("Discord")
                    .WithId("XPDC2RH70K22MN")
                    .WithVersion("1.0.9271")
                    .WithNewVersion("1.0.9280")
                    .Build(),
            ];

            // Nothing is known about the installed apps, but WinGet's Discord update has the same
            // name and new version: only OBS Studio is offered here.
            Assert.Equal(["OBS Studio"], store.GetAvailableUpdates().Select(p => p.Id));

            // The failed listing is not reused by the next update check.
            store.GetAvailableUpdates();
            Assert.Equal(2, installedRuns);
        });
    }

    [Fact]
    public void AStoreUpdateRowIsMatchedToWinGetsByIdentityThenByNameAndVersion()
    {
        var store = new MicrosoftStore();
        IPackage Row(string id, string name, string version, string newVersion) =>
            new PackageBuilder().WithManager(store).WithId(id).WithName(name).WithVersion(version).WithNewVersion(newVersion).Build();
        StoreUpdateItem Item(string name, string? updateId, string? current, string? next) =>
            new(name, updateId, "", current, next, "");

        // By package family name or Product ID, whatever the names and versions.
        Assert.True(
            MicrosoftStore.IsSameUpdate(
                Item("Spotify", "SpotifyAB.SpotifyMusic_zpdnekdrzrea0", null, null),
                Row(@"MSIX\SpotifyAB.SpotifyMusic_1.312.2781.0_x64__zpdnekdrzrea0", "Spotify Music", "1.312.2781.0", "1.313.0.0")
            )
        );
        Assert.False(
            MicrosoftStore.IsSameUpdate(
                Item("Discord", "XPDC2RH70K22MN", "1.0.9271", "1.0.9280"),
                Row("XP8K0HKJFRXGCK", "Discord", "1.0.9271", "1.0.9280")
            )
        );

        // Otherwise by name, and only with a version both rows report.
        Assert.True(MicrosoftStore.IsSameUpdate(Item("CrystalDiskInfo", null, "9.9.5", null), Row("XP8BTFNM0T53BJ", "CrystalDiskInfo 9.9.5", "9.9.5", "9.9.6")));
        Assert.False(MicrosoftStore.IsSameUpdate(Item("Discord", null, "1.0.9300", null), Row("XPDC2RH70K22MN", "Discord", "1.0.9271", "1.0.9280")));
        Assert.False(MicrosoftStore.IsSameUpdate(Item("OBS Studio", null, "1.0.9280", null), Row("XPDC2RH70K22MN", "Discord", "1.0.9271", "1.0.9280")));
    }

    [Fact]
    public void IdentityMapKeepsTheMostRecentlyUsedEntriesAndRetriesAFailedSave()
    {
        string folder = Path.Combine(Path.GetTempPath(), nameof(MicrosoftStoreManagerTests), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "ids.txt");
        try
        {
            // A full file of display-name entries, all last used on the first day.
            DateTime day = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var first = new StoreIdentityMap { FilePath = () => path, UtcNow = () => day };
            for (int i = 0; i < StoreIdentityMap.MaxPersistedEntries; i++)
                first.RememberShownProduct($"App {i:D4}", $"XP{i:D12}", null);
            first.Save();
            Assert.Equal(StoreIdentityMap.MaxPersistedEntries, File.ReadAllLines(path).Length);

            // Months later, one old entry is used again and a package family is learned. Display
            // names sort before package families, but the unused display names are what is dropped.
            day = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
            var later = new StoreIdentityMap { FilePath = () => path, UtcNow = () => day };
            Assert.Equal($"XP{4095:D12}", later.ProductIdForName("App 4095"));
            later.RememberFamily("Contoso.Notes_8wekyb3d8bbwe", "9WZDNCRFHVN5");

            // A failed write keeps the changes pending instead of losing them.
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                later.Save();
            Assert.DoesNotContain(File.ReadAllLines(path), line => line.StartsWith("pfn:", StringComparison.Ordinal));
            later.Save();

            string[] lines = File.ReadAllLines(path);
            Assert.Equal(StoreIdentityMap.MaxPersistedEntries, lines.Length);
            Assert.Contains("pfn:Contoso.Notes_8wekyb3d8bbwe\t9WZDNCRFHVN5\t2026-06-01", lines);
            Assert.Contains(lines, line => line.EndsWith($"\tXP{4095:D12}\t2026-06-01", StringComparison.Ordinal));
            Assert.Equal(StoreIdentityMap.MaxPersistedEntries - 2, lines.Count(line => line.EndsWith("\t2026-01-01", StringComparison.Ordinal)));

            var reread = new StoreIdentityMap { FilePath = () => path, UtcNow = () => day };
            Assert.Equal("9WZDNCRFHVN5", reread.ProductIdForFamily("Contoso.Notes_8wekyb3d8bbwe"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void WinGetMsixIdentifierResolvesToItsStoreProductId()
    {
        RunWithIsolatedSettings(() =>
        {
            // Asked of the catalog by family name, and remembered for the next listing.
            var manager = CreateManager(_ => null, download: _ => CalculatorFamilyLookupPayload);
            Assert.Equal(
                "9WZDNCRFHVN5",
                manager.ResolveWinGetMsixProductId(
                    @"MSIX\Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe"));
            Assert.Equal(
                "9WZDNCRFHVN5",
                manager.Identities.ProductIdForFamily("Microsoft.WindowsCalculator_8wekyb3d8bbwe"));

            // A remembered identity answers without the catalog (this download would fail it).
            var remembered = CreateManager(_ => null, download: _ => null);
            remembered.Identities.RememberFamily("49297T.Partl.AtomicClock_jr9bq2af9farr", "9WZDNCRFJ0CF");
            Assert.Equal(
                "9WZDNCRFJ0CF",
                remembered.ResolveWinGetMsixProductId(
                    @"MSIX\49297T.Partl.AtomicClock_3.5.14.0_x64__jr9bq2af9farr"));

            // Catalog identifiers and identifiers naming no MSIX package are not resolved.
            Assert.Null(manager.ResolveWinGetMsixProductId("Microsoft.VisualStudioCode"));
            Assert.Null(manager.ResolveWinGetMsixProductId(@"MSIX\NotAFullName"));
        });
    }

    [Fact]
    public void UninstallRemovesTheMsixPackageAndRefusesWin32StoreApps()
    {
        RunWithIsolatedSettings(() =>
        {
            List<string> removed = [];
            var manager = CreateManager(
                args => args is ["installed"] ? (Lines(InstalledOutputFixture), "", 0) : null,
                TestMsixPackages
            );
            manager.RemoveAppxPackage = (fullName, log, _) =>
            {
                removed.Add(fullName);
                log("removed");
                return 0;
            };

            var installed = manager.GetInstalledPackages();
            var helper = Assert.IsAssignableFrom<IManagedPackageOperationHelper>(manager.OperationHelper);
            List<string> log = [];

            OperationVeredict? spotify = helper
                .TryPerformAsync(installed[2], new InstallOptions(), OperationType.Uninstall, log.Add, _ => { }, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            Assert.Equal(OperationVeredict.Success, spotify);
            Assert.Equal(["SpotifyAB.SpotifyMusic_1.312.2781.0_x64__zpdnekdrzrea0"], removed);

            // HEVC has no MSIX package here, as a Win32 Store app would not: nothing is removed.
            log.Clear();
            OperationVeredict? hevc = helper
                .TryPerformAsync(installed[1], new InstallOptions(), OperationType.Uninstall, log.Add, _ => { }, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            Assert.Equal(OperationVeredict.Failure, hevc);
            Assert.Single(removed);
            Assert.Contains(log, line => line.Contains("Windows Settings", StringComparison.Ordinal));

            // Installs and updates still run store.exe.
            Assert.Null(
                helper
                    .TryPerformAsync(installed[2], new InstallOptions(), OperationType.Update, log.Add, _ => { }, CancellationToken.None)
                    .GetAwaiter()
                    .GetResult()
            );

            // A failing Remove-AppxPackage fails the operation.
            manager.RemoveAppxPackage = (_, _, _) => 1;
            Assert.Equal(
                OperationVeredict.Failure,
                helper
                    .TryPerformAsync(installed[3], new InstallOptions(), OperationType.Uninstall, log.Add, _ => { }, CancellationToken.None)
                    .GetAwaiter()
                    .GetResult()
            );

            // Canceling the operation reaches Remove-AppxPackage, and the uninstall ends canceled.
            using var cancel = new CancellationTokenSource();
            CancellationToken seen = default;
            manager.RemoveAppxPackage = (_, _, token) =>
            {
                seen = token;
                cancel.Cancel();
                return -1;
            };
            Assert.ThrowsAny<OperationCanceledException>(() =>
                helper
                    .TryPerformAsync(installed[2], new InstallOptions(), OperationType.Uninstall, log.Add, _ => { }, cancel.Token)
                    .GetAwaiter()
                    .GetResult()
            );
            Assert.Equal(cancel.Token, seen);
        });
    }

    [Fact]
    public void CancelingAnUninstallKillsRemoveAppxPackage()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        List<string> log = [];
        var watch = System.Diagnostics.Stopwatch.StartNew();
        int exitCode = MicrosoftStore.RunRemoveAppxPackage(
            "Test.Package_1.0.0.0_x64__abcdefghijklm",
            log.Add,
            cancel.Token,
            Path.Join(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            "Start-Sleep -Seconds 60"
        );
        watch.Stop();

        Assert.Equal(-1, exitCode);
        Assert.Contains(log, line => line.Contains("canceled", StringComparison.Ordinal));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"took {watch.Elapsed}");
    }

    [Fact]
    public void StoreCommandsCannotWaitForInput()
    {
        RunWithIsolatedSettings(() =>
        {
            var manager = CreateManager(_ => null);
            manager.RunCommandOverride = null;
            manager.ExecutablePathOverride = Path.Join(
                Environment.SystemDirectory,
                "WindowsPowerShell",
                "v1.0",
                "powershell.exe"
            );
            manager.Initialize();

            // store updates asks whether to install what it found; store.exe must see no input
            // rather than wait for an answer nobody can give.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            StoreCommandResult result = manager.RunStore(
                LoggableTaskType.ListUpdates,
                TimeSpan.FromSeconds(30),
                "-NoProfile",
                "-NonInteractive",
                "-Command",
                "'redirected=' + [Console]::IsInputRedirected; 'read=' + ($null -eq [Console]::In.ReadLine())"
            );
            watch.Stop();

            Assert.False(result.TimedOut);
            Assert.Contains("redirected=True", result.Output);
            Assert.Contains("read=True", result.Output);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"took {watch.Elapsed}");
        });
    }

    [Fact]
    public void UpdatesEndingWithTheUnansweredInstallPromptAreRead()
    {
        // `store updates` with no input: the table, then the prompt it could not ask.
        const string output = """
            Checking for updates…

            ┌──────────────────────┬──────────────────────┬───────────────────┬────────────┐
            │ Name                 │ Publisher            │ Version           │ Date       │
            ├──────────────────────┼──────────────────────┼───────────────────┼────────────┤
            │ Windows Clock        │ Microsoft            │ 1.1.192.0         │ 2026-11-28 │
            │                      │ Corporation          │                   │            │
            │ Xbox                 │ Microsoft            │ 2701.1001.36.0    │ 2026-12-04 │
            │                      │ Corporation          │                   │            │
            └──────────────────────┴──────────────────────┴───────────────────┴────────────┘

            Would you like to install the 2 Store update(s) now? [y/n] (y):
            Failed to read input in non-interactive mode.
            """;
        var result = new StoreCommandResult(Lines(output), "", 0, TimedOut: false);
        Assert.True(result.Succeeded);
        Assert.Equal(["Windows Clock", "Xbox"], MicrosoftStoreOutput.ParseUpdates(result.Output).Select(u => u.Name));
    }

    [Fact]
    public void StoreCommandsWithATimeoutAreKilled()
    {
        RunWithIsolatedSettings(() =>
        {
            var manager = CreateManager(_ => null);
            manager.RunCommandOverride = null;
            manager.ExecutablePathOverride = Path.Join(
                Environment.SystemDirectory,
                "WindowsPowerShell",
                "v1.0",
                "powershell.exe"
            );
            manager.Initialize(); // the version probe fails harmlessly; the path is what matters here

            var watch = System.Diagnostics.Stopwatch.StartNew();
            StoreCommandResult result = manager.RunStore(
                LoggableTaskType.LoadPackageDetails,
                TimeSpan.FromSeconds(2),
                "-NoProfile",
                "-NonInteractive",
                "-Command",
                "Start-Sleep -Seconds 60"
            );
            watch.Stop();

            Assert.True(result.TimedOut);
            Assert.False(result.Succeeded);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"took {watch.Elapsed}");
        });
    }

    [Fact]
    public void OperationParametersQuoteSpacesAndRouteUninstallInProcess()
    {
        var manager = new MicrosoftStore();
        Assert.True(manager.Capabilities.CanUninstall);
        Assert.True(manager.Capabilities.SerializesOperations);
        Assert.True(manager.IdentifiersAreQuotedOnCommandLine);
        Assert.IsAssignableFrom<IManagedPackageOperationHelper>(manager.OperationHelper);

        var storeIdPkg = new PackageBuilder()
            .WithManager(manager)
            .WithId("9NCBCSZSJRSB")
            .WithName("Spotify - Music and Podcasts")
            .Build();
        Assert.Equal(
            ["install", "9NCBCSZSJRSB"],
            manager.OperationHelper.GetParameters(storeIdPkg, new InstallOptions(), OperationType.Install)
        );
        Assert.Equal(
            "store install 9NCBCSZSJRSB",
            StandaloneCommand.Build(storeIdPkg, new InstallOptions(), OperationType.Install)
        );

        var spacedNamePkg = new PackageBuilder()
            .WithManager(manager)
            .WithId("Windows Terminal")
            .WithName("Windows Terminal")
            .Build();
        Assert.Equal(
            ["update", "\"Windows Terminal\"", "--apply"],
            manager.OperationHelper.GetParameters(spacedNamePkg, new InstallOptions(), OperationType.Update)
        );
        Assert.Equal(
            "store update \"Windows Terminal\" --apply",
            StandaloneCommand.Build(spacedNamePkg, new InstallOptions(), OperationType.Update)
        );

        // Uninstalls run in-process (Remove-AppxPackage); store.exe has no command to show for them.
        Assert.Equal(
            ["uninstall", "\"Windows Terminal\""],
            manager.OperationHelper.GetParameters(spacedNamePkg, new InstallOptions(), OperationType.Uninstall)
        );
        Assert.Throws<InvalidOperationException>(() =>
            StandaloneCommand.Build(spacedNamePkg, new InstallOptions(), OperationType.Uninstall)
        );

        var optionLikePkg = new PackageBuilder()
            .WithManager(manager)
            .WithId("--apply")
            .WithName("Sneaky")
            .Build();
        Assert.Throws<InvalidOperationException>(() =>
            manager.OperationHelper.GetParameters(optionLikePkg, new InstallOptions(), OperationType.Install)
        );

        // An imported bundle entry whose id is an option is refused for install too, in the
        // queued operation and in the command shown to the user.
        var importedOptionPkg = new PackageBuilder()
            .WithManager(manager)
            .WithId("--version")
            .WithName("Imported")
            .Build();
        Assert.Throws<InvalidOperationException>(() =>
            manager.OperationHelper.GetParameters(importedOptionPkg, new InstallOptions(), OperationType.Install)
        );
        Assert.Throws<InvalidOperationException>(() =>
            StandaloneCommand.Build(importedOptionPkg, new InstallOptions(), OperationType.Install)
        );
    }

    private static void RunWithIsolatedSettings(Action body)
    {
        string testRoot = Path.Combine(
            Path.GetTempPath(),
            nameof(MicrosoftStoreManagerTests),
            Guid.NewGuid().ToString("N")
        );
        CoreData.TEST_DataDirectoryOverride = Path.Combine(testRoot, "Data");
        SecureSettings.TEST_SecureSettingsRootOverride = Path.Combine(testRoot, "SecureSettings");
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        Settings.ResetSettings();
        // The manager is opt-in; these tests exercise it as a user who turned it on.
        Settings.SetDictionaryItem(Settings.K.DisabledManagers, "MicrosoftStore", false);

        try
        {
            body();
        }
        finally
        {
            Settings.ResetSettings();
            CoreData.TEST_DataDirectoryOverride = null;
            SecureSettings.TEST_SecureSettingsRootOverride = null;
            if (Directory.Exists(testRoot))
                Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public void LooksLikeStoreProductIdRecognizesNineXpAndCfqIds()
    {
        Assert.True(MicrosoftStoreOutput.LooksLikeStoreProductId("9NCBCSZSJRSB"));
        Assert.True(MicrosoftStoreOutput.LooksLikeStoreProductId("9n0dx20hk701"));
        Assert.True(MicrosoftStoreOutput.LooksLikeStoreProductId("XP89DCGQ3K6VLD"));
        Assert.True(MicrosoftStoreOutput.LooksLikeStoreProductId("  xp9khm4bk9fz7q  "));
        Assert.True(MicrosoftStoreOutput.LooksLikeStoreProductId("CFQ7TTBZZCMC"));
        Assert.True(MicrosoftStoreOutput.LooksLikeStoreProductId("cfq7ttbzzcmc"));

        Assert.False(MicrosoftStoreOutput.LooksLikeStoreProductId(null));
        Assert.False(MicrosoftStoreOutput.LooksLikeStoreProductId(""));
        Assert.False(MicrosoftStoreOutput.LooksLikeStoreProductId("   "));
        Assert.False(MicrosoftStoreOutput.LooksLikeStoreProductId("9SHORT123"));
        Assert.False(MicrosoftStoreOutput.LooksLikeStoreProductId("9TOOLONGPRODUCTID123"));
        Assert.False(MicrosoftStoreOutput.LooksLikeStoreProductId("AB1234567890"));
        Assert.False(MicrosoftStoreOutput.LooksLikeStoreProductId("SpotifyAB.SpotifyMusic_zpdnekdrzrea0"));
        Assert.False(MicrosoftStoreOutput.LooksLikeStoreProductId("Windows Terminal"));
        Assert.False(MicrosoftStoreOutput.LooksLikeStoreProductId("--apply"));
    }

    [Fact]
    public void StoreProductIdsAcceptOnlyStoreShapedIds()
    {
        foreach (string id in (string[])["9NCBCSZSJRSB", "9n0dx20hk701", "BX03760D0QGN", "XP89DCGQ3K6VLD", "  xp9khm4bk9fz7q  ", "XPDCFJDKLZJLP8", "CFQ7TTBZZCMC"])
            Assert.True(StoreProductIds.IsProductId(id), id);

        foreach (
            string? id in (string?[])
                [
                    null,
                    "",
                    "   ",
                    "9SHORT123",
                    "9ABCDEFGHIJ", // 11 characters
                    "9TOOLONGPRODUCTID123",
                    "AB1234567890",
                    "BUSINESSLIKE", // B + 11 letters: older game IDs have a digit
                    "XP123",
                    "CFQ7TTBZZCM",
                    "SpotifyAB.SpotifyMusic_zpdnekdrzrea0",
                    @"MSIX\Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe",
                    "Windows Terminal",
                    "--apply",
                ]
        )
        {
            Assert.False(StoreProductIds.IsProductId(id), id);
        }

        Assert.True(StoreProductIds.IsWin32ProductId("xpdc2rh70k22mn"));
        Assert.False(StoreProductIds.IsWin32ProductId("9NCBCSZSJRSB"));
        Assert.False(StoreProductIds.IsWin32ProductId("BX03760D0QGN"));
    }

    [Fact]
    public void ParsersReadVerbatimStoreCliOutput()
    {
        Assert.Equal("22610.1401.18.0 - Preview", MicrosoftStoreOutput.ParseVersion(string.Join('\n', StoreFixture("version"))));

        IReadOnlyList<StoreInstalledItem> installed = MicrosoftStoreOutput.ParseInstalled(StoreFixture("installed"));
        Assert.Equal(9, installed.Count);
        Assert.Contains(installed, i => i is { Name: "Discord", Publisher: "Discord, Inc.", Version: "1.0.9271" });
        Assert.Contains(installed, i => i is { Name: "Spotify - Music and Podcasts", Version: "1.312.2781.0" });
        Assert.Contains(installed, i => i is { Name: "Windows Calculator", Publisher: "Microsoft Corporation", Version: "11.2607.0.0" });

        Assert.Empty(MicrosoftStoreOutput.ParseUpdates(StoreFixture("updates")));
        Assert.True(new StoreCommandResult(StoreFixture("updates"), "", 0, TimedOut: false).Succeeded);

        IReadOnlyList<StoreSearchItem> vscode = MicrosoftStoreOutput.ParseSearch(StoreFixture("search-vscode"));
        Assert.Contains(vscode, i => i is { Name: "Visual Studio Code", ProductId: "XP9KHM4BK9FZ7Q", Publisher: "Microsoft Corporation" });
        Assert.All(vscode, i => Assert.True(StoreProductIds.IsProductId(i.ProductId), i.ProductId));

        // Games add a sixth "Gamepass" column.
        IReadOnlyList<StoreSearchItem> minecraft = MicrosoftStoreOutput.ParseSearch(StoreFixture("search-minecraft"));
        Assert.True(minecraft.Count > 5);
        Assert.Equal(new StoreSearchItem("Minecraft Dungeons II", "9PM3J18QM4Q3", "Xbox Game Studios", "Action & adventure", "29,99 €", GamePass: true), minecraft[0]);
        Assert.Contains(minecraft, i => i is { Name: "Minecraft Launcher", ProductId: "9PGW18NPBZV5", Price: "Free" });
        Assert.All(minecraft, i => Assert.True(StoreProductIds.IsProductId(i.ProductId), i.ProductId));

        StoreProductDetails? spotify = MicrosoftStoreOutput.ParseShow(StoreFixture("show-spotify"));
        Assert.NotNull(spotify);
        Assert.Equal("Spotify - Music and Podcasts", spotify.Name);
        Assert.Equal("9NCBCSZSJRSB", spotify.ProductId);
        Assert.Equal("SpotifyAB.SpotifyMusic_zpdnekdrzrea0", spotify.Pfn);

        StoreProductDetails? code = MicrosoftStoreOutput.ParseShow(StoreFixture("show-vscode"));
        Assert.NotNull(code);
        Assert.Equal("XP9KHM4BK9FZ7Q", code.ProductId);
        Assert.Null(code.Pfn);

        // No match is not an error line, but there is nothing to show.
        Assert.Null(MicrosoftStoreOutput.ParseShow(StoreFixture("show-nomatch")));
        Assert.True(new StoreCommandResult(StoreFixture("show-nomatch"), "", 0, TimedOut: false).Succeeded);

        // `store update` refuses an MSIX product's ID, and still exits with 0.
        Assert.Equal(
            "Error: Could not find installed product metadata.",
            new StoreCommandResult(StoreFixture("update-msix-product-id"), "", 0, TimedOut: false).FailureMessage
        );
    }

    [Fact]
    public void ParseSearchReassemblesSixColumnGamepassTableWithWrappedProductIds()
    {
        const string sixColumnFixture = """
            Searching for "tools"…

            ── Search Results for "tools" ──────────────────────────────────────────────────

            ┌──────────────┬─────────────┬──────────────┬──────────────┬──────────┬──────────┐
            │ Name         │ Product ID  │ Publisher    │ Categories   │ Price    │ Gamepass │
            ├──────────────┼─────────────┼──────────────┼──────────────┼──────────┼──────────┤
            │ Microsoft    │ XP89DCGQ3K6 │ Microsoft    │ Utilities &  │ Free     │ No       │
            │ PowerToys    │ VLD         │ Corporation  │ tools        │          │          │
            │ Minecraft    │ 9N1F85V9T8B │ Mojang       │ Action &     │ 29,99 €  │ Yes      │
            │ Launcher     │ N           │              │ adventure    │          │          │
            │ Microsoft    │ CFQ7TTBZZCM │ Microsoft    │ Productivity │ 99,00 €  │ No       │
            │ 365 Personal │ C           │ Corporation  │              │          │          │
            └──────────────┴─────────────┴──────────────┴──────────────┴──────────┴──────────┘
            """;

        var items = MicrosoftStoreOutput.ParseSearch(Lines(sixColumnFixture));

        Assert.Equal(3, items.Count);
        Assert.Equal(
            new StoreSearchItem(
                "Microsoft PowerToys",
                "XP89DCGQ3K6VLD",
                "Microsoft Corporation",
                "Utilities & tools",
                "Free"
            ),
            items[0]
        );
        Assert.Equal(
            new StoreSearchItem(
                "Minecraft Launcher",
                "9N1F85V9T8BN",
                "Mojang",
                "Action & adventure",
                "29,99 €",
                GamePass: true
            ),
            items[1]
        );
        Assert.Equal(
            new StoreSearchItem(
                "Microsoft 365 Personal",
                "CFQ7TTBZZCMC",
                "Microsoft Corporation",
                "Productivity",
                "99,00 €"
            ),
            items[2]
        );
    }

    [Fact]
    public void FindPackagesExactProductIdUsesShowFirstThenCatalogFallbackThenSearch()
    {
        RunWithIsolatedSettings(() =>
        {
            const string showWhatsApp = """
                Getting product 9WZDNCRDFX7F…

                Basic Information
                ────────────────────
                  Name            : WhatsApp
                  Publisher       : WhatsApp Inc.
                  Categories      : Social
                  Price           : Free

                Technical Information
                ─────────────────────────
                  Product ID      : 9WZDNCRDFX7F
                  PFN             : 5319275A.WhatsAppDesktop_cv1g1gvanyjgm
                """;

            const string catalogCfqJson = """
                {
                  "Payload": {
                    "ProductId": "CFQ7TTBZZCMC",
                    "Title": "Microsoft 365 Personal",
                    "PublisherName": "Microsoft Corporation",
                    "PackageFamilyNames": ["Microsoft.Office.Desktop_8wekyb3d8bbwe"]
                  }
                }
                """;

            List<string[]> commands = [];
            int catalogCalls = 0;

            var manager = new MicrosoftStore
            {
                ExecutablePathOverride = "store.exe",
            };
            manager.RunCommandOverride = (_, args) =>
            {
                commands.Add(args);
                return args switch
                {
                    ["--version"] => (Lines(VersionOutputFixture), "", 0),
                    ["show", "9WZDNCRDFX7F"] => (Lines(showWhatsApp), "", 0),
                    ["show", "CFQ7TTBZZCMC"] => (["No product found."], "", 0),
                    ["show", "9N0DX20HK701"] => (["No product found."], "", 0),
                    ["search", "9N0DX20HK701"] => (Lines(SearchOutputFixture), "", 0),
                    _ => ([], "", 0),
                };
            };
            manager.Catalog.Download = (uri, _) =>
            {
                catalogCalls++;
                return uri.AbsoluteUri.Contains("CFQ7TTBZZCMC", StringComparison.OrdinalIgnoreCase)
                    ? catalogCfqJson
                    : null;
            };

            manager.Initialize();
            commands.Clear();

            // 1. Exact ID resolved via `store show` without calling catalog or `store search`.
            var exactViaShow = manager.FindPackages("9WZDNCRDFX7F");
            var whatsApp = Assert.Single(exactViaShow);
            Assert.Equal("WhatsApp", whatsApp.Name);
            Assert.Equal("9WZDNCRDFX7F", whatsApp.Id);
            Assert.Equal(CoreTools.Translate("Available once installed"), whatsApp.VersionString);
            Assert.Equal(CoreTools.Translate("Free"), manager.GetListPrice(whatsApp)?.Text);
            Assert.Single(commands);
            Assert.Equal(["show", "9WZDNCRDFX7F"], commands[0]);
            Assert.Equal(0, catalogCalls);
            Assert.Equal("5319275A.WhatsAppDesktop_cv1g1gvanyjgm", manager.GetUpdateTarget(whatsApp));

            // 2. Exact ID where `store show` returns nothing falls back to Catalog without `store search`.
            commands.Clear();
            var exactViaCatalog = manager.FindPackages("CFQ7TTBZZCMC");
            var m365 = Assert.Single(exactViaCatalog);
            Assert.Equal("Microsoft 365 Personal", m365.Name);
            Assert.Equal("CFQ7TTBZZCMC", m365.Id);
            Assert.Equal(CoreTools.Translate("Unknown"), m365.VersionString);
            Assert.Single(commands);
            Assert.Equal(["show", "CFQ7TTBZZCMC"], commands[0]);
            Assert.Equal(1, catalogCalls);
            Assert.Equal("Microsoft.Office.Desktop_8wekyb3d8bbwe", manager.GetUpdateTarget(m365));

            // 3. Exact ID where both `store show` and Catalog fail falls back to `store search`.
            commands.Clear();
            var fallbackSearch = manager.FindPackages("9N0DX20HK701");
            Assert.Equal(6, fallbackSearch.Count);
            Assert.Equal(2, commands.Count);
            Assert.Equal(["show", "9N0DX20HK701"], commands[0]);
            Assert.Equal(["search", "9N0DX20HK701"], commands[1]);
        });
    }

    // Catalog fixtures are trimmed from real responses of
    // https://storeedgefd.dsx.mp.microsoft.com/v9.0/products/{id}?market=US&locale=en-US&deviceFamily=Windows.Desktop
    // and https://displaycatalog.mp.microsoft.com/v7.0/products/lookup?alternateId=PackageFamilyName&...&fieldsTemplate=browse,
    // fetched on 2026-12-07. Only fields UniGetUI reads (and a few neighbours) are kept.

    // Spotify (9NCBCSZSJRSB): an MSIX product without a Notes field.
    private const string SpotifyCatalogPayload = """
        {"Payload":{"ProductId":"9NCBCSZSJRSB","Title":"Spotify - Music and Podcasts","PublisherName":"Spotify AB",
        "Description":"Love music and podcasts? Play your favorite songs, podcasts and albums on Windows with Spotify.",
        "AppWebsiteUrl":"https://www.spotify.com","LastUpdateDateUtc":"2026-12-03T08:55:17Z",
        "ApproximateSizeInBytes":230019275,"MaxInstallSizeInBytes":468205568,"Version":"",
        "PackageFamilyNames":["SpotifyAB.SpotifyMusic_zpdnekdrzrea0"],
        "Images":[
        {"ImageType":"logo","Url":"https://store-images.s-microsoft.com/image/apps.52679.13571498826857201.ebadc309-c05b-4746-9461-e12a3baa05a1.37abf729-b8c2-4e0b-a779-dac55fedc974","Width":50,"Height":50},
        {"ImageType":"tile","Url":"https://store-images.s-microsoft.com/image/apps.65200.13571498826857201.ebadc309-c05b-4746-9461-e12a3baa05a1.9c63198e-9a00-492e-81b9-b034b52451a4","Width":300,"Height":300},
        {"ImageType":"BoxArt","Url":"https://store-images.s-microsoft.com/image/apps.24630.13571498826857201.240a1cdf-342f-4448-bf2a-8b69d503382b.a38632c0-3269-48ea-8790-6986c247282d","Width":2160,"Height":2160},
        {"ImageType":"logo","Url":"https://store-images.s-microsoft.com/image/apps.10546.13571498826857201.6603a5e2-631f-4f29-9b08-f96589723808.dc893fe0-ecbc-4846-9ac6-b13886604095","Width":300,"Height":300},
        {"ImageType":"screenshot","Url":"https://store-images.s-microsoft.com/image/apps.19060.13571498826857201.9e5279fd-e041-4012-99b9-9eea9e581054.f4dfc459-dae3-4ab8-8f40-18aa7ae9762f","Width":1920,"Height":1080},
        {"ImageType":"screenshot","Url":"https://store-images.s-microsoft.com/image/apps.10064.13571498826857201.9e5279fd-e041-4012-99b9-9eea9e581054.a62cf979-98df-4469-bf6d-a36785bc67b6","Width":1920,"Height":1080}
        ]}}
        """;

    // Calculator + (9WZDNCRDFX7F): release notes in Notes, an array of strings with CRLF line breaks.
    private const string CalculatorPlusCatalogPayload = """
        {"Payload":{"ProductId":"9WZDNCRDFX7F","Title":"Calculator +","PublisherName":"Jonas Zoche",
        "LastUpdateDateUtc":"2026-05-27T15:24:21Z","Version":"",
        "Notes":["4.1.7652\r\n- Register for ms-calculator protocol\r\n\r\n4.1.7508\r\n- Picture-in-picture mode"],
        "PackageFamilyNames":["14385JonasZoche.Rechner_7yjengah4ymn8"],"Images":[]}}
        """;

    // Visual Studio Code (XP9KHM4BK9FZ7Q): a Win32 product, Notes holding only null, no PFN.
    private const string VisualStudioCodeCatalogPayload = """
        {"Payload":{"ProductId":"XP9KHM4BK9FZ7Q","Title":"Visual Studio Code","PublisherName":"Microsoft Corporation",
        "DeveloperName":"Microsoft",
        "ShortDescription":"Free, lightweight, extensible code editor for building web, desktop, and mobile applications, using any programming language and framework.",
        "AppWebsiteUrl":"https://code.visualstudio.com/","LastUpdateDateUtc":"2021-08-16T19:35:01Z","Notes":[null],
        "Images":[
        {"ImageType":"logo","Url":"https://images-eds-ssl.xboxlive.com/image?url=4rt9.lXDC4H_93laV1_eHHFT949fUipzkiFOBH3fAiZZUCdYojwUyX2aTonS1aIwMrx6NUIsHfUHSLzjGJFxxj7kCzMIlSC20SNjaJf9GmESvWFqgy6FNrwzWSIu2lzePyWSz8zg09RAX43OFexidzEE3_7l3auaKk4w9ktJdqg-&format=source","Width":1080,"Height":1080}
        ]}}
        """;

    // CapCut (XP9KN75RRB9NHS): a Win32 product whose notes use LF line breaks.
    private const string CapCutCatalogPayload = """
        {"Payload":{"ProductId":"XP9KN75RRB9NHS","Title":"CapCut",
        "Notes":["- Fixed some known issues and improved the trimming experience.\nWe thank you for supporting CapCut and look forward to creating beautiful moments together."]}}
        """;

    // Discord (XPDC2RH70K22MN): a Win32 product whose PackageFamilyNames entry is not an MSIX family.
    private const string DiscordCatalogPayload = """
        {"Payload":{"ProductId":"XPDC2RH70K22MN","Title":"Discord","PublisherName":"Discord, Inc.",
        "PackageFamilyNames":["com.squirrel.Discord.Discord"],"Notes":[null]}}
        """;

    // displaycatalog lookup for Microsoft.WindowsCalculator_8wekyb3d8bbwe, and for an unknown family.
    private const string CalculatorFamilyLookupPayload = """
        {"BigIds":["9WZDNCRFHVN5"],"HasMorePages":false,"Products":[{"LastModifiedDate":"2026-12-02T19:17:12.0000000Z",
        "ProductId":"9WZDNCRFHVN5","PartD":"","ProductFamily":"Apps","ProductKind":"Application"}],"TotalResultCount":1}
        """;

    private const string EmptyFamilyLookupPayload = """{"BigIds":[],"HasMorePages":false,"Products":[],"TotalResultCount":0}""";

    [Fact]
    public void CatalogParsesRealPayloadsReleaseNotesAndFamilyLookups()
    {
        StoreCatalogRecord? spotify = MicrosoftStoreCatalog.ParseProductResponse(SpotifyCatalogPayload, "FALLBACK");
        Assert.NotNull(spotify);
        Assert.Equal("9NCBCSZSJRSB", spotify.ProductId);
        Assert.Equal("Spotify - Music and Podcasts", spotify.Title);
        Assert.Equal("Spotify AB", spotify.Publisher);
        Assert.Null(spotify.Developer);
        Assert.Null(spotify.ReleaseNotes);
        Assert.Equal(new Uri("https://www.spotify.com"), spotify.HomepageUrl);
        Assert.Equal("2026-12-03", spotify.UpdateDate);
        Assert.Equal(230019275L, spotify.InstallerSize);
        Assert.Equal("SpotifyAB.SpotifyMusic_zpdnekdrzrea0", spotify.Pfn);
        // The opaque 300px logo, not the 300px tile listed before it nor the BoxArt.
        Assert.Equal(
            new Uri("https://store-images.s-microsoft.com/image/apps.10546.13571498826857201.6603a5e2-631f-4f29-9b08-f96589723808.dc893fe0-ecbc-4846-9ac6-b13886604095"),
            spotify.IconUri
        );
        Assert.Equal(2, spotify.Screenshots.Count);

        StoreCatalogRecord? calculatorPlus = MicrosoftStoreCatalog.ParseProductResponse(CalculatorPlusCatalogPayload, "FALLBACK");
        Assert.NotNull(calculatorPlus);
        Assert.Equal(
            "4.1.7652\n- Register for ms-calculator protocol\n\n4.1.7508\n- Picture-in-picture mode",
            calculatorPlus.ReleaseNotes
        );
        Assert.Equal("14385JonasZoche.Rechner_7yjengah4ymn8", calculatorPlus.Pfn);
        Assert.Equal("2026-05-27", calculatorPlus.UpdateDate);

        StoreCatalogRecord? vscode = MicrosoftStoreCatalog.ParseProductResponse(VisualStudioCodeCatalogPayload, "FALLBACK");
        Assert.NotNull(vscode);
        Assert.Equal("XP9KHM4BK9FZ7Q", vscode.ProductId);
        Assert.Equal("Microsoft", vscode.Developer);
        Assert.StartsWith("Free, lightweight, extensible code editor", vscode.Description);
        Assert.Null(vscode.ReleaseNotes);
        Assert.Null(vscode.Pfn);
        Assert.Equal(new Uri("https://code.visualstudio.com/"), vscode.HomepageUrl);
        Assert.Equal("images-eds-ssl.xboxlive.com", vscode.IconUri?.Host);
        Assert.Empty(vscode.Screenshots);

        StoreCatalogRecord? capCut = MicrosoftStoreCatalog.ParseProductResponse(CapCutCatalogPayload, "FALLBACK");
        Assert.Equal(
            "- Fixed some known issues and improved the trimming experience.\nWe thank you for supporting CapCut and look forward to creating beautiful moments together.",
            capCut?.ReleaseNotes
        );

        // Several notes are joined; a single string (older payloads) is read as well.
        Assert.Equal(
            "First\n\nSecond",
            MicrosoftStoreCatalog
                .ParseProductResponse("""{"Payload":{"Title":"x","Notes":["First",null," ","Second"]}}""", "9WZDNCRFHVN5")
                ?.ReleaseNotes
        );
        Assert.Equal(
            "Single",
            MicrosoftStoreCatalog.ParseProductResponse("""{"Payload":{"Title":"x","Notes":"Single"}}""", "9WZDNCRFHVN5")?.ReleaseNotes
        );

        // A Win32 product's PackageFamilyNames entry is not an MSIX family name.
        StoreCatalogRecord? discord = MicrosoftStoreCatalog.ParseProductResponse(DiscordCatalogPayload, "FALLBACK");
        Assert.NotNull(discord);
        Assert.Null(discord.Pfn);

        Assert.Null(MicrosoftStoreCatalog.ParseProductResponse("{invalid", "9NCBCSZSJRSB"));
        Assert.Null(MicrosoftStoreCatalog.ParseProductResponse("""{"Payload": null}""", "9NCBCSZSJRSB"));
        Assert.Null(MicrosoftStoreCatalog.ParseProductResponse("""{"Payload": {}}""", "9NCBCSZSJRSB"));

        Assert.Equal("9WZDNCRFHVN5", MicrosoftStoreCatalog.ParseFamilyLookupResponse(CalculatorFamilyLookupPayload));
        Assert.Null(MicrosoftStoreCatalog.ParseFamilyLookupResponse(EmptyFamilyLookupPayload));
        Assert.Null(MicrosoftStoreCatalog.ParseFamilyLookupResponse("{invalid"));

        Assert.True(MicrosoftStoreCatalog.IsPackageFamilyName("SpotifyAB.SpotifyMusic_zpdnekdrzrea0"));
        Assert.True(MicrosoftStoreCatalog.IsPackageFamilyName("Microsoft.WindowsCalculator_8wekyb3d8bbwe"));
        Assert.False(MicrosoftStoreCatalog.IsPackageFamilyName("com.squirrel.Discord.Discord"));
        Assert.False(MicrosoftStoreCatalog.IsPackageFamilyName("Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe"));
        Assert.False(MicrosoftStoreCatalog.IsPackageFamilyName(null));
    }

    [Fact]
    public void CatalogCachesFoundNotFoundAndTransientResultsForDifferentLifetimes()
    {
        DateTime now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        int downloads = 0;
        bool online = true;
        var catalog = new MicrosoftStoreCatalog
        {
            UtcNow = () => now,
            Download = (uri, _) =>
            {
                downloads++;
                if (!online)
                    throw new HttpRequestException("No such host is known.");
                string url = uri.AbsoluteUri;
                if (url.Contains("/products/lookup", StringComparison.Ordinal))
                {
                    return url.Contains("Microsoft.WindowsCalculator_8wekyb3d8bbwe", StringComparison.Ordinal)
                        ? CalculatorFamilyLookupPayload
                        : EmptyFamilyLookupPayload;
                }
                return url.Contains("9NCBCSZSJRSB", StringComparison.Ordinal) ? SpotifyCatalogPayload : null;
            },
        };

        // A record is kept for 30 minutes.
        Assert.NotNull(catalog.Get("9NCBCSZSJRSB"));
        Assert.NotNull(catalog.Get("9NCBCSZSJRSB"));
        Assert.Equal(1, downloads);
        now = now.AddMinutes(31);
        Assert.NotNull(catalog.Get("9NCBCSZSJRSB"));
        Assert.Equal(2, downloads);

        // A 404 is remembered for hours.
        Assert.Null(catalog.Get("9MISSING0001"));
        now = now.AddHours(5);
        Assert.Null(catalog.Get("9MISSING0001"));
        Assert.Equal(3, downloads);
        now = now.AddHours(2);
        Assert.Null(catalog.Get("9MISSING0001"));
        Assert.Equal(4, downloads);

        // A transient failure keeps the stale record and is retried after a minute.
        online = false;
        now = now.AddMinutes(31);
        Assert.NotNull(catalog.Get("9NCBCSZSJRSB"));
        Assert.Equal(5, downloads);
        Assert.NotNull(catalog.Get("9NCBCSZSJRSB"));
        Assert.Equal(5, downloads);
        now = now.AddMinutes(2);
        Assert.NotNull(catalog.Get("9NCBCSZSJRSB"));
        Assert.Equal(6, downloads);
        Assert.Null(catalog.Get("9WZDNCRFHVN5"));
        Assert.Equal(7, downloads);

        // Family lookups: found, not found (an empty product list), offline.
        online = true;
        Assert.Equal("9WZDNCRFHVN5", catalog.LookupProductId("Microsoft.WindowsCalculator_8wekyb3d8bbwe"));
        Assert.Equal("9WZDNCRFHVN5", catalog.LookupProductId("Microsoft.WindowsCalculator_8wekyb3d8bbwe"));
        Assert.Null(catalog.LookupProductId("Contoso.Sideloaded_abcdefghjkmnp"));
        Assert.Null(catalog.LookupProductId("Contoso.Sideloaded_abcdefghjkmnp"));
        Assert.Equal(9, downloads);
        Assert.Null(catalog.LookupProductId("com.squirrel.Discord.Discord")); // not a family name: never asked
        Assert.Equal(9, downloads);

        catalog.ClearCache();
        Assert.Null(catalog.Peek("9NCBCSZSJRSB"));
        Assert.Equal(0, catalog.CachedProductCount);
    }

    [Fact]
    public void FamilyLookupFailuresAreRememberedLongerAndCancellationsAreNot()
    {
        DateTime now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        int downloads = 0;
        bool online = false;
        var catalog = new MicrosoftStoreCatalog
        {
            UtcNow = () => now,
            Download = (_, token) =>
            {
                downloads++;
                token.ThrowIfCancellationRequested();
                return online ? CalculatorFamilyLookupPayload : throw new HttpRequestException("The request timed out.");
            },
        };
        const string calculator = "Microsoft.WindowsCalculator_8wekyb3d8bbwe";

        // Every installed-apps listing asks for each unknown family, so an unreachable catalog is
        // remembered for half an hour, not a minute.
        Assert.Null(catalog.LookupProductId(calculator));
        online = true;
        now = now.AddMinutes(29);
        Assert.Null(catalog.LookupProductId(calculator));
        Assert.Equal(1, downloads);
        now = now.AddMinutes(2);
        Assert.Equal("9WZDNCRFHVN5", catalog.LookupProductId(calculator));
        Assert.Equal(2, downloads);

        // A canceled lookup is not remembered as a failure: the next one asks again.
        const string spotify = "SpotifyAB.SpotifyMusic_zpdnekdrzrea0";
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Null(catalog.LookupProductId(spotify, canceled.Token));
        Assert.NotNull(catalog.LookupProductId(spotify));
        Assert.Equal(3, downloads);
    }

    [Fact]
    public void ProductIdLookupsDoNotHoldTheInstalledSnapshot()
    {
        RunWithIsolatedSettings(() =>
        {
            using var lookupStarted = new ManualResetEventSlim();
            using var releaseLookups = new ManualResetEventSlim();
            var manager = CreateManager(
                args => args is ["installed"] ? (Lines(InstalledOutputFixture), "", 0) : null,
                TestMsixPackages,
                uri =>
                {
                    if (!uri.AbsoluteUri.Contains("/products/lookup", StringComparison.Ordinal))
                        return null;
                    lookupStarted.Set();
                    releaseLookups.Wait(TimeSpan.FromSeconds(30));
                    return uri.AbsoluteUri.Contains("SpotifyAB.SpotifyMusic", StringComparison.Ordinal)
                        ? CalculatorFamilyLookupPayload.Replace("9WZDNCRFHVN5", "9NCBCSZSJRSB", StringComparison.Ordinal)
                        : EmptyFamilyLookupPayload;
                }
            );
            List<string> removed = [];
            manager.RemoveAppxPackage = (fullName, _, _) =>
            {
                removed.Add(fullName);
                return 0;
            };

            // The Installed list waits on a slow catalog...
            Task<IReadOnlyList<IPackage>> listing = Task.Run(manager.GetInstalledPackages);
            Assert.True(lookupStarted.Wait(TimeSpan.FromSeconds(30)));

            // ...but an uninstall does not wait for it: it needs the app's package, found by name.
            IPackage spotify = new PackageBuilder()
                .WithManager(manager)
                .WithId("9NCBCSZSJRSB")
                .WithName("Spotify - Music and Podcasts")
                .Build();
            var uninstall = Task.Run(() => manager.UninstallPackage(spotify, _ => { }, CancellationToken.None));
            Assert.True(uninstall.Wait(TimeSpan.FromSeconds(10)), "the uninstall waited for the catalog");
            Assert.Equal(OperationVeredict.Success, uninstall.Result);
            Assert.Equal(["SpotifyAB.SpotifyMusic_1.312.2781.0_x64__zpdnekdrzrea0"], removed);

            // Once the catalog answers, the listing has the Product ID it found.
            releaseLookups.Set();
            Assert.Contains("9NCBCSZSJRSB", listing.GetAwaiter().GetResult().Select(p => p.Id));
        });
    }

    [Fact]
    public void CatalogBoundsItsCacheAndConcurrentDownloads()
    {
        int active = 0;
        int maxActive = 0;
        var catalog = new MicrosoftStoreCatalog
        {
            Download = (uri, _) =>
            {
                int now = Interlocked.Increment(ref active);
                int seen;
                while (now > (seen = Volatile.Read(ref maxActive)))
                    Interlocked.CompareExchange(ref maxActive, now, seen);
                Thread.Sleep(5);
                Interlocked.Decrement(ref active);
                return null;
            },
        };

        Parallel.For(
            0,
            MicrosoftStoreCatalog.MaxEntries + 200,
            new ParallelOptions { MaxDegreeOfParallelism = 16 },
            i => catalog.Get($"9N{i:D10}")
        );

        Assert.InRange(maxActive, 1, MicrosoftStoreCatalog.MaxConcurrentDownloads);
        Assert.InRange(catalog.CachedProductCount, 1, MicrosoftStoreCatalog.MaxEntries);
    }

    [Fact]
    public void DetailsHelperPopulatesCatalogMetadataIconsAndScreenshots()
    {
        RunWithIsolatedSettings(() =>
        {
            const string spotifyCatalogJson = """
                {
                  "Payload": {
                    "ProductId": "9NCBCSZSJRSB",
                    "Title": "Spotify - Music and Podcasts",
                    "PublisherName": "Spotify AB",
                    "Notes": ["Faster startup and offline playlists."],
                    "AppWebsiteUrl": "https://www.spotify.com",
                    "LastUpdateDateUtc": "2026-12-01T10:00:00Z",
                    "ApproximateSizeInBytes": 157286400,
                    "PackageFamilyNames": ["SpotifyAB.SpotifyMusic_zpdnekdrzrea0"],
                    "Images": [
                      { "ImageType": "tile", "Url": "https://store-images.s-microsoft.com/spotify-icon.png", "Width": 300, "Height": 300 },
                      { "ImageType": "screenshot", "Url": "https://store-images.s-microsoft.com/spotify-shot-1.png", "Width": 1920, "Height": 1080 },
                      { "ImageType": "screenshot", "Url": "https://store-images.s-microsoft.com/spotify-shot-2.png", "Width": 1920, "Height": 1080 }
                    ]
                  }
                }
                """;

            const string vscodeCatalogJson = """
                {
                  "Payload": {
                    "ProductId": "XP9KHM4BK9FZ7Q",
                    "Title": "Visual Studio Code",
                    "PublisherName": "Microsoft Corporation",
                    "Notes": [null, "November 2026 update."],
                    "LastUpdateDateUtc": "2026-11-20T00:00:00Z",
                    "MaxInstallSizeInBytes": 104857600,
                    "Images": [
                      { "ImageType": "logo", "Url": "https://store-images.s-microsoft.com/vscode-icon.png", "Width": 256, "Height": 256 }
                    ]
                  }
                }
                """;

            int showSpotifyCalls = 0;
            var manager = new MicrosoftStore
            {
                ExecutablePathOverride = "store.exe",
            };
            // Keep the host's installed MSIX packages out of this test.
            manager.InstalledAppx.LoadPackages = () => [];

            Assert.True(manager.Capabilities.SupportsCustomPackageIcons);
            Assert.True(manager.Capabilities.SupportsCustomPackageScreenshots);
            Assert.True(manager.Capabilities.SupportsReleaseNotes);

            manager.RunCommandOverride = (_, args) =>
            {
                if (args is ["show", "Spotify - Music and Podcasts"])
                {
                    showSpotifyCalls++;
                    return (Lines(ShowMsixFixture), "", 0);
                }

                return args switch
                {
                    ["--version"] => (Lines(VersionOutputFixture), "", 0),
                    ["show", "XP9KHM4BK9FZ7Q"] => (Lines(ShowWin32Fixture), "", 0),
                    ["show", "9NCBCSZSJRSB"] => (["No product found."], "", 0),
                    _ => ([], "", 0),
                };
            };
            manager.Catalog.Download = (uri, _) =>
            {
                if (uri.AbsoluteUri.Contains("9NCBCSZSJRSB", StringComparison.OrdinalIgnoreCase))
                    return spotifyCatalogJson;
                if (uri.AbsoluteUri.Contains("XP9KHM4BK9FZ7Q", StringComparison.OrdinalIgnoreCase))
                    return vscodeCatalogJson;
                return null;
            };

            manager.Initialize();

            // 1. GetIcon for a search package with a Product ID returns the catalog icon immediately.
            var vscodePkg = new PackageBuilder()
                .WithManager(manager)
                .WithId("XP9KHM4BK9FZ7Q")
                .WithName("Visual Studio Code")
                .Build();
            CacheableIcon? vscodeIcon = manager.DetailsHelper.GetIcon(vscodePkg);
            Assert.NotNull(vscodeIcon);
            Assert.Equal(new Uri("https://store-images.s-microsoft.com/vscode-icon.png?format=png&w=192&h=192"), vscodeIcon.Value.Url);

            // 2. GetDetails populates InstallerSize (bytes), UpdateDate, ReleaseNotes, HomepageUrl fallback, and ManifestUrl.
            var vscodeDetails = new PackageDetails(vscodePkg);
            manager.DetailsHelper.GetDetails(vscodeDetails);
            Assert.Equal(104857600L, vscodeDetails.InstallerSize);
            Assert.Equal("2026-11-20", vscodeDetails.UpdateDate);
            Assert.Equal("November 2026 update.", vscodeDetails.ReleaseNotes);
            Assert.Equal(new Uri("https://apps.microsoft.com/detail/XP9KHM4BK9FZ7Q"), vscodeDetails.HomepageUrl);
            Assert.Equal(new Uri("https://apps.microsoft.com/detail/XP9KHM4BK9FZ7Q"), vscodeDetails.ManifestUrl);

            // 3. Installed app whose Id is a display name: GetIcon does NOT invoke `store show` while uncached.
            var installedSpotify = new PackageBuilder()
                .WithManager(manager)
                .WithId("Spotify - Music and Podcasts")
                .WithName("Spotify - Music and Podcasts")
                .Build();
            Assert.Null(manager.DetailsHelper.GetIcon(installedSpotify));
            Assert.Equal(0, showSpotifyCalls);

            // 4. GetScreenshots resolves ProductId + PFN once via `store show`, caches them, and returns screenshots.
            IReadOnlyList<Uri> screenshots = manager.DetailsHelper.GetScreenshots(installedSpotify);
            Assert.Equal(
                [
                    new Uri("https://store-images.s-microsoft.com/spotify-shot-1.png"),
                    new Uri("https://store-images.s-microsoft.com/spotify-shot-2.png"),
                ],
                screenshots
            );
            Assert.Equal(1, showSpotifyCalls);
            Assert.Equal("SpotifyAB.SpotifyMusic_zpdnekdrzrea0", manager.GetUpdateTarget(installedSpotify));

            // Subsequent GetScreenshots and GetIcon hit the cached ProductId without calling `store show` again.
            Assert.Equal(2, manager.DetailsHelper.GetScreenshots(installedSpotify).Count);
            CacheableIcon? spotifyIcon = manager.DetailsHelper.GetIcon(installedSpotify);
            Assert.NotNull(spotifyIcon);
            Assert.Equal(new Uri("https://store-images.s-microsoft.com/spotify-icon.png?format=png&w=192&h=192"), spotifyIcon.Value.Url);
            Assert.Equal(1, showSpotifyCalls);

            // 5. GetDetails when `store show` fails still enriches from Catalog and caches PFN when not already cached.
            var spotifyById = new PackageBuilder()
                .WithManager(manager)
                .WithId("9NCBCSZSJRSB")
                .WithName("Spotify - Music and Podcasts")
                .Build();
            var spotifyDetails = new PackageDetails(spotifyById);
            manager.DetailsHelper.GetDetails(spotifyDetails);
            Assert.Equal(157286400L, spotifyDetails.InstallerSize);
            Assert.Equal("2026-12-01", spotifyDetails.UpdateDate);
            Assert.Equal("Faster startup and offline playlists.", spotifyDetails.ReleaseNotes);
            Assert.Equal(new Uri("https://www.spotify.com"), spotifyDetails.HomepageUrl);
            Assert.Equal(new Uri("https://apps.microsoft.com/detail/9NCBCSZSJRSB"), spotifyDetails.ManifestUrl);
            Assert.Equal("SpotifyAB.SpotifyMusic_zpdnekdrzrea0", manager.GetUpdateTarget(spotifyById));
        });
    }

    [Fact]
    public void CatalogPrefersSquare300LogoOverEarlierSquareTile()
    {
        // Mirrors real Calculator + (9WZDNCRDFX7F) payload: transparent white tile glyphs appear
        // before the opaque 300x300 Store Partner Center logo.
        const string calculatorPlusPayload = """
            {
              "Payload": {
                "ProductId": "9WZDNCRDFX7F",
                "Title": "Calculator +",
                "Images": [
                  { "ImageType": "tile", "Url": "https://store-images.s-microsoft.com/image/tile300-glyph.png", "Width": 300, "Height": 300 },
                  { "ImageType": "tile", "Url": "https://store-images.s-microsoft.com/image/tile620-glyph.png", "Width": 620, "Height": 620 },
                  { "ImageType": "logo", "Url": "https://store-images.s-microsoft.com/image/logo100.png", "Width": 100, "Height": 100 },
                  { "ImageType": "BoxArt", "Url": "https://store-images.s-microsoft.com/image/boxart2160.png", "Width": 2160, "Height": 2160 },
                  { "ImageType": "logo", "Url": "https://store-images.s-microsoft.com/image/logo300-opaque.png", "Width": 300, "Height": 300 }
                ]
              }
            }
            """;

        StoreCatalogRecord? calcPlus = MicrosoftStoreCatalog.ParseProductResponse(
            calculatorPlusPayload,
            "9WZDNCRDFX7F"
        );
        Assert.NotNull(calcPlus);
        Assert.Equal(
            new Uri("https://store-images.s-microsoft.com/image/logo300-opaque.png"),
            calcPlus.IconUri
        );

        // Windows Calculator lists a 100px logo and a 300px tile. The tile keeps its glyph at
        // about a third of the canvas, so the logo wins. A logo under 100px does not.
        const string windowsCalcPayload = """
            {
              "Payload": {
                "ProductId": "9WZDNCRFHVN5",
                "Title": "Windows Calculator",
                "Images": [
                  { "ImageType": "logo", "Url": "https://store-images.s-microsoft.com/image/logo50.png", "Width": 50, "Height": 50 },
                  { "ImageType": "logo", "Url": "https://store-images.s-microsoft.com/image/logo100.png", "Width": 100, "Height": 100 },
                  { "ImageType": "tile", "Url": "https://store-images.s-microsoft.com/image/tile300-fluent.png", "Width": 300, "Height": 300 },
                  { "ImageType": "tile", "Url": "https://store-images.s-microsoft.com/image/tile620-fluent.png", "Width": 620, "Height": 620 }
                ]
              }
            }
            """;

        StoreCatalogRecord? winCalc = MicrosoftStoreCatalog.ParseProductResponse(
            windowsCalcPayload,
            "9WZDNCRFHVN5"
        );
        Assert.NotNull(winCalc);
        Assert.Equal(
            new Uri("https://store-images.s-microsoft.com/image/logo100.png"),
            winCalc.IconUri
        );

        StoreCatalogRecord? smallLogoOnly = MicrosoftStoreCatalog.ParseProductResponse(
            windowsCalcPayload.Replace("logo100.png\", \"Width\": 100, \"Height\": 100", "logo75.png\", \"Width\": 75, \"Height\": 75"),
            "9WZDNCRFHVN5"
        );
        Assert.NotNull(smallLogoOnly);
        Assert.Equal(
            new Uri("https://store-images.s-microsoft.com/image/tile300-fluent.png"),
            smallLogoOnly.IconUri
        );
    }

    private const string CalculatorManifest = """
        <?xml version="1.0" encoding="utf-8"?>
        <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
                 xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10">
          <Identity Name="Microsoft.WindowsCalculator" Publisher="CN=Microsoft Corporation" Version="11.2607.0.0" />
          <Properties>
            <DisplayName>ms-resource:AppStoreName</DisplayName>
            <PublisherDisplayName>Microsoft Corporation</PublisherDisplayName>
            <Logo>Assets\CalculatorStoreLogo.png</Logo>
          </Properties>
          <Applications>
            <Application Id="App">
              <uap:VisualElements DisplayName="ms-resource:AppName" Square150x150Logo="Assets\CalculatorMedTile.png"
                                  Square44x44Logo="Assets\CalculatorAppList.png" Description="Calculator" BackgroundColor="transparent">
                <uap:DefaultTile Wide310x150Logo="Assets\CalculatorWideTile.png" />
              </uap:VisualElements>
            </Application>
            <Application Id="Second">
              <uap:VisualElements DisplayName="Second" Square150x150Logo="Assets\Other.png" Square44x44Logo="Assets\Other.png" Description="x" BackgroundColor="transparent" />
            </Application>
          </Applications>
        </Package>
        """;

    private static string CreatePackageFolder(string root, string manifest, params string[] assetFiles)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "AppxManifest.xml"), manifest);
        foreach (string asset in assetFiles)
        {
            string path = Path.Combine(root, asset);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [0x89, 0x50, 0x4E, 0x47]);
        }

        return root;
    }

    private static void WithTempDirectory(Action<string> body)
    {
        string root = Path.Combine(Path.GetTempPath(), nameof(MicrosoftStoreManagerTests), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            body(root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AppxManifestLogoReferencesComeFromPropertiesAndFirstVisualElements()
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(CalculatorManifest));
        IReadOnlyList<AppxLogoReference> references = AppxLogoPicker.ReadLogoReferences(stream);

        Assert.Equal(
            [
                new AppxLogoReference(@"Assets\CalculatorStoreLogo.png", AppxLogoKind.StoreLogo),
                new AppxLogoReference(@"Assets\CalculatorAppList.png", AppxLogoKind.Square44x44),
                new AppxLogoReference(@"Assets\CalculatorMedTile.png", AppxLogoKind.Square150x150),
            ],
            references
        );
    }

    [Fact]
    public void AppxLogoPickerPrefersLargeUnplatedVariantAndNeverHighContrast()
    {
        WithTempDirectory(root =>
        {
            string package = CreatePackageFolder(
                Path.Combine(root, "Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe"),
                CalculatorManifest,
                @"Assets\CalculatorAppList.scale-200.png",
                @"Assets\CalculatorAppList.targetsize-48_altform-unplated.png",
                @"Assets\CalculatorAppList.targetsize-256.png",
                @"Assets\CalculatorAppList.targetsize-256_altform-unplated.png",
                @"Assets\CalculatorAppList.targetsize-256_altform-lightunplated.png",
                @"Assets\CalculatorAppList.targetsize-256_altform-unplated_contrast-black.png",
                @"Assets\CalculatorAppList.targetsize-256_altform-unplated_contrast-white.png",
                @"Assets\CalculatorAppListExtra.targetsize-256_altform-unplated.png",
                @"Assets\CalculatorMedTile.scale-200.png",
                @"Assets\CalculatorStoreLogo.scale-200.png"
            );

            Assert.Equal(
                Path.Combine(package, "Assets", "CalculatorAppList.targetsize-256_altform-unplated.png"),
                AppxLogoPicker.FindBestLogo(package)
            );

            // Without unplated variants, the sharper medium tile beats a 44px plated list icon.
            File.Delete(Path.Combine(package, "Assets", "CalculatorAppList.targetsize-256_altform-unplated.png"));
            File.Delete(Path.Combine(package, "Assets", "CalculatorAppList.targetsize-256_altform-lightunplated.png"));
            File.Delete(Path.Combine(package, "Assets", "CalculatorAppList.targetsize-48_altform-unplated.png"));
            File.Delete(Path.Combine(package, "Assets", "CalculatorAppList.targetsize-256.png"));
            Assert.Equal(
                Path.Combine(package, "Assets", "CalculatorMedTile.scale-200.png"),
                AppxLogoPicker.FindBestLogo(package)
            );

            // Only high-contrast variants left for every logo: nothing usable.
            foreach (string file in Directory.GetFiles(Path.Combine(package, "Assets")))
                File.Delete(file);
            File.WriteAllBytes(Path.Combine(package, "Assets", "CalculatorAppList.scale-200_contrast-black.png"), [1]);
            Assert.Null(AppxLogoPicker.FindBestLogo(package));
        });
    }

    [Fact]
    public void AppxLogoPickerHandlesQualifiedManifestPathsCaseAndUnsafeReferences()
    {
        WithTempDirectory(root =>
        {
            // Language experience packs name an already-qualified file whose case differs on disk.
            const string languagePackManifest = """
                <?xml version="1.0" encoding="utf-8"?>
                <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
                         xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10">
                  <Properties><Logo>Assets\LockScreenLogo.scale-200.png</Logo></Properties>
                  <Applications><Application Id="App">
                    <uap:VisualElements Square150x150Logo="Assets\Square150x150Logo.scale-200.png" Square44x44Logo="Assets\Square44x44Logo.scale-200.png" />
                  </Application></Applications>
                </Package>
                """;
            string languagePack = CreatePackageFolder(
                Path.Combine(root, "LanguagePack"),
                languagePackManifest,
                @"Assets\square44x44logo.scale-200.png"
            );
            Assert.Equal(
                Path.Combine(languagePack, "Assets", "square44x44logo.scale-200.png"),
                AppxLogoPicker.FindBestLogo(languagePack)
            );

            // References escaping the package, resource references, and non-image files are ignored.
            const string hostileManifest = """
                <?xml version="1.0" encoding="utf-8"?>
                <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
                  <Properties><Logo>..\Outside\Logo.png</Logo></Properties>
                  <Applications><Application Id="App">
                    <VisualElements Square150x150Logo="ms-resource:Logo" Square44x44Logo="Assets\Logo.exe" />
                  </Application></Applications>
                </Package>
                """;
            string hostile = CreatePackageFolder(Path.Combine(root, "Hostile"), hostileManifest, @"Assets\Logo.exe");
            CreatePackageFolder(Path.Combine(root, "Outside"), "<x/>", "Logo.png");
            Assert.Null(AppxLogoPicker.FindBestLogo(hostile));

            // A DTD is refused instead of being processed.
            string withDtd = CreatePackageFolder(
                Path.Combine(root, "Dtd"),
                """<?xml version="1.0"?><!DOCTYPE Package [<!ENTITY x "y">]><Package><Properties><Logo>Logo.png</Logo></Properties></Package>""",
                "Logo.png"
            );
            Assert.Null(AppxLogoPicker.FindBestLogo(withDtd));

            Assert.Null(AppxLogoPicker.FindBestLogo(Path.Combine(root, "Missing")));
        });
    }

    [Fact]
    public void AppxLogoQualifierScoringAndStripping()
    {
        Assert.Equal("Square44x44Logo", AppxLogoPicker.StripQualifiers("Square44x44Logo.scale-200"));
        Assert.Equal("AppList", AppxLogoPicker.StripQualifiers("AppList.targetsize-48_altform-unplated"));
        Assert.Equal("Company.App.Logo", AppxLogoPicker.StripQualifiers("Company.App.Logo"));
        Assert.Equal("Logo", AppxLogoPicker.StripQualifiers("Logo"));

        Assert.Equal(44, AppxLogoPicker.ScoreQualifiers("", AppxLogoKind.Square44x44));
        Assert.Equal(88, AppxLogoPicker.ScoreQualifiers("scale-200", AppxLogoKind.Square44x44));
        Assert.Equal(256, AppxLogoPicker.ScoreQualifiers("scale-200", AppxLogoKind.Square150x150));
        Assert.Equal(100, AppxLogoPicker.ScoreQualifiers("scale-200", AppxLogoKind.StoreLogo));
        Assert.Equal(356, AppxLogoPicker.ScoreQualifiers("targetsize-256_altform-unplated", AppxLogoKind.Square44x44));
        Assert.Equal(306, AppxLogoPicker.ScoreQualifiers("targetsize-256_altform-lightunplated", AppxLogoKind.Square44x44));
        Assert.Equal(356, AppxLogoPicker.ScoreQualifiers("targetsize-1024_altform-unplated", AppxLogoKind.Square44x44));
        Assert.Equal(236, AppxLogoPicker.ScoreQualifiers("targetsize-256_theme-light", AppxLogoKind.Square44x44));
        Assert.Null(AppxLogoPicker.ScoreQualifiers("targetsize-256_contrast-white", AppxLogoKind.Square44x44));
        Assert.Null(AppxLogoPicker.ScoreQualifiers("scale-200_contrast-high", AppxLogoKind.Square44x44));
        Assert.Null(AppxLogoPicker.ScoreQualifiers("backup", AppxLogoKind.Square44x44));
        Assert.Null(AppxLogoPicker.ScoreQualifiers("weird-thing", AppxLogoKind.Square44x44));
    }

    [Fact]
    public void IndirectStringCandidatesFollowManifestResourceConventions()
    {
        const string calc = "Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe";
        Assert.Equal(
            [
                "@{" + calc + "?ms-resource://Microsoft.WindowsCalculator/Resources/AppStoreName}",
                "@{" + calc + "?ms-resource://Microsoft.WindowsCalculator/AppStoreName}",
            ],
            InstalledAppxIndex.BuildIndirectStringCandidates(calc, "ms-resource:AppStoreName")
        );

        const string notepad = "Microsoft.WindowsNotepad_11.2609.11.0_x64__8wekyb3d8bbwe";
        Assert.Equal(
            [
                "@{" + notepad + "?ms-resource://Microsoft.WindowsNotepad/Resources/AppStoreName}",
                "@{" + notepad + "?ms-resource://Microsoft.WindowsNotepad/Resources/Resources/AppStoreName}",
            ],
            InstalledAppxIndex.BuildIndirectStringCandidates(notepad, "ms-resource:Resources/AppStoreName")
        );

        const string camera = "Microsoft.WindowsCamera_2026.2610.4.0_x64__8wekyb3d8bbwe";
        Assert.Equal(
            "@{" + camera + "?ms-resource://Microsoft.WindowsCamera/LensSDK/Resources/AppStoreName}",
            InstalledAppxIndex.BuildIndirectStringCandidates(camera, "ms-resource:LensSDK/Resources/AppStoreName")[0]
        );

        Assert.Equal(
            ["@{" + calc + "?ms-resource://Microsoft.WindowsCalculator/Resources/AppStoreName}"],
            InstalledAppxIndex.BuildIndirectStringCandidates(calc, "ms-resource:/Resources/AppStoreName")
        );
        Assert.Equal(
            ["@{" + calc + "?ms-resource://Other/Resources/X}"],
            InstalledAppxIndex.BuildIndirectStringCandidates(calc, "ms-resource://Other/Resources/X")
        );

        const string indirect = "@{Microsoft.XboxGameCallableUI_1000.25128.1000.0_neutral_neutral_cw5n1h2txyewy?ms-resource://Microsoft.XboxGameCallableUI/resources/PkgDisplayName}";
        Assert.Equal([indirect], InstalledAppxIndex.BuildIndirectStringCandidates("ignored", indirect));

        Assert.Empty(InstalledAppxIndex.BuildIndirectStringCandidates(calc, "Windows Calculator"));
        Assert.Empty(InstalledAppxIndex.BuildIndirectStringCandidates(calc, "ms-resource:"));
    }

    [Fact]
    public void InstalledAppxPackageParsesFullNameParts()
    {
        var main = new InstalledAppxPackage("SpotifyAB.SpotifyMusic_1.312.2781.0_x64__zpdnekdrzrea0", "", @"C:\x");
        Assert.Equal("SpotifyAB.SpotifyMusic", main.Name);
        Assert.Equal("1.312.2781.0", main.Version);
        Assert.Equal("", main.ResourceId);
        Assert.Equal("SpotifyAB.SpotifyMusic_zpdnekdrzrea0", main.FamilyName);
        Assert.False(main.IsResourcePack);

        var split = new InstalledAppxPackage("Microsoft.WindowsNotepad_11.2609.11.0_neutral_split.language-af_8wekyb3d8bbwe", "", @"C:\x");
        Assert.True(split.IsResourcePack);

        var system = new InstalledAppxPackage("Microsoft.XboxGameCallableUI_1000.25128.1000.0_neutral_neutral_cw5n1h2txyewy", "", @"C:\x");
        Assert.False(system.IsResourcePack);
        Assert.Equal("Microsoft.XboxGameCallableUI_cw5n1h2txyewy", system.FamilyName);
    }

    [Fact]
    public void InstalledAppxIndexMatchesLiteralThenLazilyResolvedNames()
    {
        List<string> resolved = [];
        int loads = 0;
        DateTime now = new(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
        var index = new InstalledAppxIndex
        {
            LoadPackages = () =>
            {
                loads++;
                return
                [
                    new("Microsoft.GamingApp_2701.1001.36.0_x64__8wekyb3d8bbwe", "XBOX", @"C:\Apps\Xbox"),
                    new("Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe", "ms-resource:AppStoreName", @"C:\Apps\Calc"),
                    new("Microsoft.WindowsNotepad_11.2609.11.0_x64__8wekyb3d8bbwe", "ms-resource:Resources/AppStoreName", @"C:\Apps\Notepad"),
                    new("Microsoft.WindowsNotepad_11.2609.11.0_neutral_split.language-es_8wekyb3d8bbwe", "ms-resource:Resources/AppStoreName", @"C:\Apps\NotepadEs"),
                    new("Microsoft.ECApp_10.0.26100.1_neutral__8wekyb3d8bbwe", "Eye Control", @"C:\Apps\EcOld"),
                    new("Microsoft.ECApp_10.0.26100.9278_neutral__8wekyb3d8bbwe", "Eye Control", @"C:\Apps\EcNew"),
                    new("Microsoft.LanguageExperiencePackru-RU_26100.173.281.0_neutral__8wekyb3d8bbwe", "Пакет локализованного интерфейса на русском", @"C:\Apps\Ru"),
                    new("Broken_1.0.0.0_x64__abcdefghijklm", "ms-resource:Missing", @"C:\Apps\Broken"),
                    new("NoFolder_1.0.0.0_x64__abcdefghijklm", "No Folder", ""),
                ];
            },
            ResolveIndirectString = source =>
            {
                resolved.Add(source);
                return source switch
                {
                    "@{Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe?ms-resource://Microsoft.WindowsCalculator/Resources/AppStoreName}" => "Windows Calculator",
                    "@{Microsoft.WindowsNotepad_11.2609.11.0_x64__8wekyb3d8bbwe?ms-resource://Microsoft.WindowsNotepad/Resources/AppStoreName}" => "Windows Notepad",
                    _ => null,
                };
            },
            UtcNow = () => now,
        };

        // A literal name matches (case-insensitively) without resolving any resource string.
        Assert.Equal(@"C:\Apps\Xbox", index.Find([], "Xbox", null)?.InstallLocation);
        Assert.Equal(@"C:\Apps\Ru", index.Find([], "Пакет локализованного интерфейса на русском", null)?.InstallLocation);
        Assert.Empty(resolved);

        // A miss resolves every pending ms-resource name once; resource packs are never considered.
        Assert.Equal(@"C:\Apps\Calc", index.Find([], "Windows Calculator", "11.2607.0.0")?.InstallLocation);
        Assert.Equal(@"C:\Apps\Notepad", index.Find([], "Windows  Notepad", null)?.InstallLocation);
        int resolutions = resolved.Count;
        Assert.DoesNotContain(resolved, s => s.Contains("split.", StringComparison.Ordinal));
        Assert.Null(index.Find([], "Something Else", null));
        Assert.Equal(resolutions, resolved.Count);

        // Duplicate names pick the matching version, else the newest one.
        Assert.Equal(@"C:\Apps\EcOld", index.Find([], "Eye Control", "10.0.26100.1")?.InstallLocation);
        Assert.Equal(@"C:\Apps\EcNew", index.Find([], "Eye Control", "9.9")?.InstallLocation);

        // Family names win over display names.
        Assert.Equal(
            @"C:\Apps\Calc",
            index.Find(["not-a-pfn", "Microsoft.WindowsCalculator_8wekyb3d8bbwe"], "XBOX", null)?.InstallLocation
        );

        Assert.Null(index.Find([], "No Folder", null));
        Assert.Null(index.Find([], "", null));
        Assert.Equal(1, loads);

        // The list is re-read after Invalidate and after it expires.
        index.Invalidate();
        index.Find([], "XBOX", null);
        Assert.Equal(2, loads);
        now = now.AddMinutes(10);
        index.Find([], "XBOX", null);
        Assert.Equal(3, loads);
    }

    [Fact]
    public void InstalledAppxIndexCachesLogoPerPackage()
    {
        int logoLookups = 0;
        var index = new InstalledAppxIndex
        {
            LoadPackages = () => [new("Microsoft.WindowsCamera_2026.2610.4.0_x64__8wekyb3d8bbwe", "Windows Camera", @"C:\Apps\Camera")],
            FindLogo = location =>
            {
                logoLookups++;
                return location + @"\Assets\CameraAppList.targetsize-256_altform-unplated.png";
            },
        };

        InstalledAppxPackage? camera = index.Find([], "Windows Camera", null);
        Assert.NotNull(camera);
        Assert.Equal(@"C:\Apps\Camera\Assets\CameraAppList.targetsize-256_altform-unplated.png", index.GetLogoPath(camera));
        Assert.Equal(@"C:\Apps\Camera\Assets\CameraAppList.targetsize-256_altform-unplated.png", index.GetLogoPath(camera));
        Assert.Equal(1, logoLookups);
    }

    [Fact]
    public void InstalledStoreAppsGetLocalMsixIconsWithoutRunningStoreShow()
    {
        RunWithIsolatedSettings(() =>
        {
            WithTempDirectory(root =>
            {
                string calculator = CreatePackageFolder(
                    Path.Combine(root, "Calc"),
                    CalculatorManifest,
                    @"Assets\CalculatorAppList.targetsize-256_altform-unplated.png",
                    @"Assets\CalculatorMedTile.scale-200.png"
                );
                string spotify = CreatePackageFolder(
                    Path.Combine(root, "Spotify"),
                    """
                    <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10" xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10">
                      <Properties><Logo>Assets\StoreLogo.png</Logo></Properties>
                      <Applications><Application Id="Spotify">
                        <uap:VisualElements Square44x44Logo="Assets\Square44x44Logo.png" Square150x150Logo="Assets\Square150x150Logo.png" />
                      </Application></Applications>
                    </Package>
                    """,
                    @"Assets\Square44x44Logo.targetsize-256_altform-unplated.png",
                    @"Assets\StoreLogo.scale-100.png"
                );

                List<string[]> commands = [];
                var manager = new MicrosoftStore { ExecutablePathOverride = "store.exe" };
                manager.RunCommandOverride = (_, args) =>
                {
                    commands.Add(args);
                    return args switch
                    {
                        ["--version"] => (Lines(VersionOutputFixture), "", 0),
                        _ => ([], "", 0),
                    };
                };
                manager.Catalog.Download = (_, _) => null; // offline: the catalog has nothing
                manager.InstalledAppx.LoadPackages = () =>
                [
                    new("Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe", "ms-resource:AppStoreName", calculator),
                    new("SpotifyAB.SpotifyMusic_1.312.2781.0_x64__zpdnekdrzrea0", "ms-resource:AppTitle", spotify),
                ];
                manager.InstalledAppx.ResolveIndirectString = source =>
                    source.Contains("WindowsCalculator/Resources/AppStoreName", StringComparison.Ordinal)
                        ? "Windows Calculator"
                        : null;
                manager.Initialize();
                commands.Clear();

                // An installed row named only by its display name resolves through the localized name.
                var installedCalculator = new PackageBuilder()
                    .WithManager(manager)
                    .WithId("Windows Calculator")
                    .WithName("Windows Calculator")
                    .WithVersion("11.2607.0.0")
                    .Build();
                CacheableIcon? calculatorIcon = manager.DetailsHelper.GetIcon(installedCalculator);
                Assert.NotNull(calculatorIcon);
                Assert.True(calculatorIcon.Value.IsLocalPath);
                Assert.Equal(
                    Path.Combine(calculator, "Assets", "CalculatorAppList.targetsize-256_altform-unplated.png"),
                    calculatorIcon.Value.LocalPath
                );

                // A row whose name does not resolve still matches through a cached package family name.
                var installedSpotify = new PackageBuilder()
                    .WithManager(manager)
                    .WithId("Spotify - Music and Podcasts")
                    .WithName("Spotify - Music and Podcasts")
                    .Build();
                Assert.Null(manager.DetailsHelper.GetIcon(installedSpotify));
                manager.RememberUpdateTarget("Spotify - Music and Podcasts", "SpotifyAB.SpotifyMusic_zpdnekdrzrea0");
                CacheableIcon? spotifyIcon = manager.DetailsHelper.GetIcon(installedSpotify);
                Assert.NotNull(spotifyIcon);
                Assert.Equal(
                    Path.Combine(spotify, "Assets", "Square44x44Logo.targetsize-256_altform-unplated.png"),
                    spotifyIcon.Value.LocalPath
                );

                // When a Product ID is known but the catalog has no icon, the catalog's PFN still finds the package.
                var spotifyById = new PackageBuilder()
                    .WithManager(manager)
                    .WithId("9NCBCSZSJRSB")
                    .WithName("Spotify")
                    .Build();
                Assert.Null(manager.DetailsHelper.GetIcon(spotifyById));

                Assert.Empty(commands);
            });
        });
    }

    [Fact]
    public void CatalogIconStillWinsOverLocalMsixLogoWhenProductIdIsKnown()
    {
        RunWithIsolatedSettings(() =>
        {
            WithTempDirectory(root =>
            {
                string calculator = CreatePackageFolder(
                    Path.Combine(root, "Calc"),
                    CalculatorManifest,
                    @"Assets\CalculatorAppList.targetsize-256_altform-unplated.png"
                );

                var manager = new MicrosoftStore { ExecutablePathOverride = "store.exe" };
                manager.RunCommandOverride = (_, args) =>
                    args is ["--version"] ? (Lines(VersionOutputFixture), "", 0) : ([], "", 0);
                manager.InstalledAppx.LoadPackages = () =>
                    [new("Microsoft.WindowsCalculator_11.2607.0.0_x64__8wekyb3d8bbwe", "Windows Calculator", calculator)];

                bool catalogOnline = true;
                manager.Catalog.Download = (uri, _) =>
                    catalogOnline && uri.AbsoluteUri.Contains("9WZDNCRFHVN5", StringComparison.OrdinalIgnoreCase)
                        ? """
                          {
                            "Payload": {
                              "ProductId": "9WZDNCRFHVN5",
                              "Title": "Windows Calculator",
                              "PackageFamilyNames": ["Microsoft.WindowsCalculator_8wekyb3d8bbwe"],
                              "Images": [
                                { "ImageType": "tile", "Url": "https://store-images.s-microsoft.com/calc.png", "Width": 300, "Height": 300 }
                              ]
                            }
                          }
                          """
                        : null;
                manager.Initialize();

                var byProductId = new PackageBuilder()
                    .WithManager(manager)
                    .WithId("9WZDNCRFHVN5")
                    .WithName("Windows Calculator")
                    .Build();
                CacheableIcon? icon = manager.DetailsHelper.GetIcon(byProductId);
                Assert.NotNull(icon);
                Assert.False(icon.Value.IsLocalPath);
                Assert.Equal(new Uri("https://store-images.s-microsoft.com/calc.png?format=png&w=192&h=192"), icon.Value.Url);

                // With the catalog unreachable for another product, the local logo is the fallback.
                catalogOnline = false;
                var unknownProduct = new PackageBuilder()
                    .WithManager(manager)
                    .WithId("9NBLGGH4QGHW")
                    .WithName("Windows Calculator")
                    .Build();
                CacheableIcon? fallback = manager.DetailsHelper.GetIcon(unknownProduct);
                Assert.NotNull(fallback);
                Assert.True(fallback.Value.IsLocalPath);
                Assert.Equal(
                    Path.Combine(calculator, "Assets", "CalculatorAppList.targetsize-256_altform-unplated.png"),
                    fallback.Value.LocalPath
                );
            });
        });
    }

    [Fact]
    public void StoreSelfUpdateConfirmsSuccessWhenWindowsTerminatesStoreExeDuringRegistration()
    {
        RunWithIsolatedSettings(() =>
        {
            string registeredVersion = "22611.1401.4.0";
            int polls = 0;
            DateTime now = new(2026, 12, 10, 1, 13, 49, DateTimeKind.Utc);

            var manager = CreateManager(
                _ => null,
                msix: []
            );
            manager.InstalledAppx.LoadPackages = () =>
                [
                    new(
                        $"Microsoft.WindowsStore_{registeredVersion}_x64__8wekyb3d8bbwe",
                        "Microsoft Store",
                        @"C:\Apps\Store"
                    ),
                ];
            manager.UtcNow = () => now;
            manager.SelfUpdateRegistrationTimeout = TimeSpan.FromSeconds(5);
            manager.SelfUpdatePollInterval = TimeSpan.FromMilliseconds(250);
            manager.Sleep = delay =>
            {
                now += delay;
                polls++;
                if (polls == 2)
                    registeredVersion = "22611.1401.6.0";
            };

            string[] verbatimOutput =
            [
                "Checking updates…",
                "Checking updates for Microsoft Store…",
                "Downloading: 5%",
                "Downloading: 67%",
                "Installing: 95%",
            ];

            IPackage storePkg = new PackageBuilder()
                .WithManager(manager)
                .WithId("9WZDNCRFJBMP")
                .WithName("Microsoft Store")
                .WithVersion("22611.1401.4.0")
                .WithNewVersion(MicrosoftStore.UnknownNewVersion)
                .Build();

            Assert.Equal(
                OperationVeredict.Success,
                manager.OperationHelper.GetResult(
                    storePkg,
                    OperationType.Update,
                    verbatimOutput,
                    MicrosoftStore.StatusControlCExit
                )
            );
            Assert.Equal(2, polls);

            // Also recognized by its package family update target when the package id is a display name.
            registeredVersion = "22611.1401.8.0";
            manager.RememberUpdateTarget("Microsoft Store", MicrosoftStore.StorePackageFamilyName);
            IPackage storeByName = new PackageBuilder()
                .WithManager(manager)
                .WithId("Microsoft Store")
                .WithName("Microsoft Store")
                .WithVersion("22611.1401.6.0")
                .Build();
            polls = 0;
            Assert.Equal(
                OperationVeredict.Success,
                manager.OperationHelper.GetResult(
                    storeByName,
                    OperationType.Update,
                    ["Installing: 95%"],
                    MicrosoftStore.StatusControlCExit
                )
            );
            Assert.Equal(0, polls);
        });
    }

    [Fact]
    public void StoreSelfUpdateTerminationStillFailsWhenVersionDoesNotAdvanceOrErrorsAppear()
    {
        RunWithIsolatedSettings(() =>
        {
            string registeredVersion = "22611.1401.4.0";
            int polls = 0;
            DateTime now = new(2026, 12, 10, 1, 13, 49, DateTimeKind.Utc);

            var manager = CreateManager(_ => null, msix: []);
            manager.InstalledAppx.LoadPackages = () =>
                [
                    new(
                        $"Microsoft.WindowsStore_{registeredVersion}_x64__8wekyb3d8bbwe",
                        "Microsoft Store",
                        @"C:\Apps\Store"
                    ),
                ];
            manager.UtcNow = () => now;
            manager.SelfUpdateRegistrationTimeout = TimeSpan.FromSeconds(1);
            manager.SelfUpdatePollInterval = TimeSpan.FromMilliseconds(250);
            manager.Sleep = delay =>
            {
                now += delay;
                polls++;
            };

            IPackage storePkg = new PackageBuilder()
                .WithManager(manager)
                .WithId("9WZDNCRFJBMP")
                .WithName("Microsoft Store")
                .WithVersion("22611.1401.4.0")
                .Build();

            // Registration never advanced the version: times out and fails.
            Assert.Equal(
                OperationVeredict.Failure,
                manager.OperationHelper.GetResult(
                    storePkg,
                    OperationType.Update,
                    ["Downloading: 5%", "Installing: 95%"],
                    MicrosoftStore.StatusControlCExit
                )
            );
            Assert.Equal(4, polls);

            // Explicit error output fails immediately without polling, even if a newer version exists.
            registeredVersion = "22611.1401.6.0";
            polls = 0;
            Assert.Equal(
                OperationVeredict.Failure,
                manager.OperationHelper.GetResult(
                    storePkg,
                    OperationType.Update,
                    ["Error: Update failed."],
                    MicrosoftStore.StatusControlCExit
                )
            );
            Assert.Equal(0, polls);
            Assert.Equal(
                OperationVeredict.Failure,
                manager.OperationHelper.GetResult(
                    storePkg,
                    OperationType.Update,
                    ["Installation error: The package could not be installed because resources it", "modifies are currently in use. (0x80073D02)"],
                    MicrosoftStore.StatusControlCExit
                )
            );
            Assert.Equal(
                OperationVeredict.Failure,
                manager.OperationHelper.GetResult(
                    storePkg,
                    OperationType.Update,
                    ["Installation error: The package could not be installed because resources it", "modifies are currently in use. (0x80073D02)"],
                    0
                )
            );
            Assert.Equal(0, polls);

            // Non-update operations and other packages never trigger the self-update confirmation.
            Assert.Equal(
                OperationVeredict.Failure,
                manager.OperationHelper.GetResult(
                    storePkg,
                    OperationType.Install,
                    ["Installing: 95%"],
                    MicrosoftStore.StatusControlCExit
                )
            );

            IPackage otherPkg = new PackageBuilder()
                .WithManager(manager)
                .WithId("9NCBCSZSJRSB")
                .WithName("Spotify")
                .WithVersion("1.312.2781.0")
                .Build();
            Assert.Equal(
                OperationVeredict.Failure,
                manager.OperationHelper.GetResult(
                    otherPkg,
                    OperationType.Update,
                    ["Installing: 95%"],
                    MicrosoftStore.StatusControlCExit
                )
            );
            Assert.Equal(0, polls);
        });
    }
}
#endif
