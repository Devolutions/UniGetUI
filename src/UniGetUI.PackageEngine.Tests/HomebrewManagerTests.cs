using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Managers.HomebrewManager;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Tests.Infrastructure.Assertions;
using UniGetUI.PackageEngine.Tests.Infrastructure.Helpers;

namespace UniGetUI.PackageEngine.Tests;

[CollectionDefinition("Homebrew manager tests", DisableParallelization = true)]
public sealed class HomebrewManagerTestCollection
{
    public const string Name = "Homebrew manager tests";
}

[Collection(HomebrewManagerTestCollection.Name)]
public sealed class HomebrewManagerTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        AppContext.BaseDirectory,
        nameof(HomebrewManagerTests),
        Guid.NewGuid().ToString("N")
    );

    public HomebrewManagerTests()
    {
        Directory.CreateDirectory(_testRoot);
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        Settings.ResetSettings();
    }

    public void Dispose()
    {
        Settings.ResetSettings();
        CoreData.TEST_DataDirectoryOverride = null;
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    // Regression test for issue #5127: "brew outdated --verbose" prints "<" for outdated
    // Formulae but "!=" for outdated Casks. The parser used to match only "<", so Cask
    // updates were silently dropped. Both operators must produce update packages.
    [Fact]
    public void ParseAvailableUpdatesDetectsBothFormulaAndCaskUpdates()
    {
        var manager = new Homebrew();
        IManagerSource formulaSource = manager.SourcesHelper.Factory.GetSourceOrDefault("Homebrew");
        IManagerSource caskSource = manager.SourcesHelper.Factory.GetSourceOrDefault("Homebrew Cask");

        // Installed packages carry the source (Formula vs Cask) that updates should inherit.
        var installed = new List<IPackage>
        {
            new Package("Fontconfig", "fontconfig", "2.17.1", formulaSource, manager),
            new Package("Shaderc", "shaderc", "2026.2", formulaSource, manager),
            new Package("Python@3.14", "python@3.14", "3.14.3_1", formulaSource, manager),
            new Package("Firefox", "firefox", "152.0.5", caskSource, manager),
            new Package("Visual Studio Code", "visual-studio-code", "1.90.0", caskSource, manager),
        };

        var updates = manager.ParseAvailableUpdates(
            ReadFixtureLines(Path.Combine("Homebrew", "outdated-verbose.txt")),
            installed
        );

        Assert.Collection(
            updates,
            package =>
            {
                PackageAssert.Matches(package, "Fontconfig", "fontconfig", "2.17.1", "2.18.2");
                PackageAssert.BelongsTo(package, manager, formulaSource);
            },
            package =>
            {
                PackageAssert.Matches(package, "Shaderc", "shaderc", "2026.2", "2026.3");
                PackageAssert.BelongsTo(package, manager, formulaSource);
            },
            package =>
            {
                PackageAssert.Matches(package, "Python@3.14", "python@3.14", "3.14.3_1", "3.14.6");
                PackageAssert.BelongsTo(package, manager, formulaSource);
            },
            // The two Casks below (matched via "!=") were the ones dropped by the old parser.
            package =>
            {
                PackageAssert.Matches(package, "Firefox", "firefox", "152.0.5", "152.0.6");
                PackageAssert.BelongsTo(package, manager, caskSource);
            },
            package =>
            {
                PackageAssert.Matches(
                    package,
                    "Visual Studio Code",
                    "visual-studio-code",
                    "1.90.0",
                    "1.91.0"
                );
                PackageAssert.BelongsTo(package, manager, caskSource);
            }
        );
    }

    [Fact]
    public void ParseAvailableUpdatesDisambiguatesFormulaAndCaskWithTheSameId()
    {
        var manager = new Homebrew();
        IManagerSource formulaSource = manager.SourcesHelper.Factory.GetSourceOrDefault("Homebrew");
        IManagerSource caskSource = manager.SourcesHelper.Factory.GetSourceOrDefault("Homebrew Cask");
        IPackage formula = new Package("Docker", "docker", "27.0.1", formulaSource, manager);
        IPackage cask = new Package("Docker", "docker", "4.33.0", caskSource, manager);

        IReadOnlyList<Package> updates = manager.ParseAvailableUpdates(
            ["docker (27.0.1) < 27.1.0", "docker (4.33.0) != 4.34.0"],
            [formula, cask]
        );

        Assert.Collection(
            updates,
            update =>
            {
                Assert.Equal("Homebrew", update.Source.Name);
                Assert.Equal("27.1.0", update.NewVersionString);
            },
            update =>
            {
                Assert.Equal("Homebrew Cask", update.Source.Name);
                Assert.Equal("4.34.0", update.NewVersionString);
            }
        );
    }

    [Fact]
    public void ParseAvailableUpdatesSkipsPinnedFormulae()
    {
        var manager = new Homebrew();
        IManagerSource formulaSource = manager.SourcesHelper.Factory.GetSourceOrDefault("Homebrew");
        var installed = new List<IPackage>
        {
            new Package("Node", "node", "20.1.0", formulaSource, manager),
            new Package("Fontconfig", "fontconfig", "2.17.1", formulaSource, manager),
        };

        // brew upgrade refuses a pinned formula, so offering it would only fail.
        IReadOnlyList<Package> updates = manager.ParseAvailableUpdates(
            ["node (20.1.0) < 21.0.0 [pinned at 20.1.0]", "fontconfig (2.17.1) < 2.18.2"],
            installed
        );

        var update = Assert.Single(updates);
        PackageAssert.Matches(update, "Fontconfig", "fontconfig", "2.17.1", "2.18.2");
    }

    [Fact]
    public void HeaderlessSearchResultsKeepTheirPackageType()
    {
        var manager = new ListingHomebrew(FakeTypedBrew());

        IReadOnlyList<Package> packages = manager.Search("shared");

        Assert.Equal(
            OperatingSystem.IsMacOS() ? ["Homebrew", "Homebrew Cask"] : new[] { "Homebrew" },
            packages.Select(p => p.Source.Name)
        );
        Assert.All(packages, p => Assert.Equal("shared", p.Id));
    }

    [Fact]
    public void BatchUpgradeArgumentsKeepAllPackagesInOneTypedBrewInvocation()
    {
        var manager = new Homebrew();
        IManagerSource caskSource = manager.SourcesHelper.Factory.GetSourceOrDefault("Homebrew Cask");
        var options = new InstallOptions();
        options.CustomParameters_Update.Add("--greedy");
        IPackage first = new Package("Slack", "slack", "4.0", caskSource, manager);
        IPackage second = new Package("Firefox", "firefox", "5.0", caskSource, manager);

        IReadOnlyList<string> arguments = HomebrewPkgOperationHelper.BuildBatchUpdateArguments(
            [(first, options), (second, options)]
        );

        Assert.Equal(["upgrade", "--cask", "slack", "firefox", "--greedy"], arguments);
    }

    [Fact]
    public void UpdatesWithPackageHooksAreNotBatched()
    {
        var manager = new Homebrew();
        IManagerSource caskSource = manager.SourcesHelper.Factory.GetSourceOrDefault("Homebrew Cask");
        var options = new InstallOptions { PreUpdateCommand = "echo check" };
        IPackage first = new Package("Slack", "slack", "4.0", caskSource, manager);
        IPackage second = new Package("Firefox", "firefox", "5.0", caskSource, manager);

        IReadOnlySet<IPackage> registered = manager.RegisterUpdateBatches(
            [(first, options), (second, options)]
        );

        Assert.Empty(registered);
    }

    [Fact]
    public async Task CompatibleMacOSUpdatesShareOneBrewProcess()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        string script = Path.Combine(_testRoot, $"brew-{Guid.NewGuid():N}.sh");
        File.WriteAllLines(script, ["#!/bin/sh", "printf '%s\\n' \"$@\""]);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var manager = new Homebrew
        {
            Status = new()
            {
                Found = true,
                ExecutablePath = script,
                ExecutableCallArgs = "",
            },
        };
        IManagerSource caskSource = manager.SourcesHelper.Factory.GetSourceOrDefault("Homebrew Cask");
        var options = new InstallOptions();
        IPackage first = new Package("Slack", "slack", "4.0", caskSource, manager);
        IPackage second = new Package("Firefox", "firefox", "5.0", caskSource, manager);
        manager.RegisterUpdateBatches([(first, options), (second, options)]);

        var helper = Assert.IsAssignableFrom<IManagedPackageOperationHelper>(manager.OperationHelper);
        List<string> output = [];
        Task<OperationVeredict?> firstOperation = helper.TryPerformAsync(
            first,
            options,
            OperationType.Update,
            output.Add,
            _ => { },
            CancellationToken.None
        );
        Task<OperationVeredict?> secondOperation = helper.TryPerformAsync(
            second,
            options,
            OperationType.Update,
            _ => { },
            _ => { },
            CancellationToken.None
        );
        OperationVeredict?[] results = await Task.WhenAll(firstOperation, secondOperation);

        Assert.All(results, result => Assert.Equal(OperationVeredict.Success, result));
        Assert.Equal(["upgrade", "--cask", "slack", "firefox"], output);
    }

    [Fact]
    public async Task CanceledPackageIsExcludedBeforeBatchStarts()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var (manager, first, second, options) = CreateBatchPackages(
            ["#!/bin/sh", "printf '%s\\n' \"$@\""]
        );
        manager.RegisterUpdateBatches([(first, options), (second, options)]);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var helper = Assert.IsAssignableFrom<IManagedPackageOperationHelper>(manager.OperationHelper);
        OperationVeredict? canceled = await helper.TryPerformAsync(
            first,
            options,
            OperationType.Update,
            _ => { },
            _ => { },
            cancellation.Token
        );
        List<string> output = [];
        OperationVeredict? remaining = await helper.TryPerformAsync(
            second,
            options,
            OperationType.Update,
            output.Add,
            _ => { },
            CancellationToken.None
        );

        Assert.Equal(OperationVeredict.Canceled, canceled);
        Assert.Equal(OperationVeredict.Success, remaining);
        Assert.Equal(["upgrade", "--cask", "firefox"], output);
    }

    [Fact]
    public async Task CancelingOneMemberDoesNotCancelTheOtherMembers()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var (manager, first, second, options) = CreateBatchPackages(
            ["#!/bin/sh", "printf '%s\\n' \"$@\"", "sleep 1"]
        );
        manager.RegisterUpdateBatches([(first, options), (second, options)]);

        var helper = Assert.IsAssignableFrom<IManagedPackageOperationHelper>(manager.OperationHelper);
        using var firstCancellation = new CancellationTokenSource();
        Task<OperationVeredict?> firstOperation = helper.TryPerformAsync(
            first,
            options,
            OperationType.Update,
            _ => { },
            _ => { },
            firstCancellation.Token
        );
        Task<OperationVeredict?> secondOperation = helper.TryPerformAsync(
            second,
            options,
            OperationType.Update,
            _ => { },
            _ => { },
            CancellationToken.None
        );
        await Task.Delay(100);
        firstCancellation.Cancel();

        OperationVeredict?[] results = await Task.WhenAll(firstOperation, secondOperation);

        Assert.Equal(OperationVeredict.Canceled, results[0]);
        Assert.Equal(OperationVeredict.Success, results[1]);
    }

    [Fact]
    public async Task FailedBatchReportsOnlyPackagesStillOutdatedAsFailures()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var (manager, first, second, options) = CreateBatchPackages(
            [
                "#!/bin/sh",
                "case \"$*\" in",
                "  'upgrade --cask slack firefox') echo 'one cask failed'; exit 1 ;;",
                "  'list --formula --versions'|'list --cask --versions') exit 0 ;;",
                "  'outdated --verbose') echo 'slack (4.0) != 4.1'; exit 0 ;;",
                "esac",
                "exit 0",
            ]
        );
        Assert.Contains(("Homebrew Cask", "slack"), manager.GetCurrentlyOutdatedPackages());
        manager.RegisterUpdateBatches([(first, options), (second, options)]);

        var helper = Assert.IsAssignableFrom<IManagedPackageOperationHelper>(manager.OperationHelper);
        Task<OperationVeredict?> firstOperation = helper.TryPerformAsync(
            first,
            options,
            OperationType.Update,
            _ => { },
            _ => { },
            CancellationToken.None
        );
        Task<OperationVeredict?> secondOperation = helper.TryPerformAsync(
            second,
            options,
            OperationType.Update,
            _ => { },
            _ => { },
            CancellationToken.None
        );

        OperationVeredict?[] results = await Task.WhenAll(firstOperation, secondOperation);

        Assert.Equal(OperationVeredict.Failure, results[0]);
        Assert.Equal(OperationVeredict.Success, results[1]);
    }

    private (ListingHomebrew Manager, IPackage First, IPackage Second, InstallOptions Options) CreateBatchPackages(
        IReadOnlyList<string> scriptLines
    )
    {
        string script = Path.Combine(_testRoot, $"brew-{Guid.NewGuid():N}.sh");
        File.WriteAllLines(script, scriptLines);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var manager = new ListingHomebrew(script);
        manager.Initialize();
        IManagerSource caskSource = manager.SourcesHelper.Factory.GetSourceOrDefault("Homebrew Cask");
        var options = new InstallOptions();
        IPackage first = new Package("Slack", "slack", "4.0", caskSource, manager);
        IPackage second = new Package("Firefox", "firefox", "5.0", caskSource, manager);
        return (manager, first, second, options);
    }

    [Theory]
    [InlineData("Homebrew", "--formula")]
    [InlineData("Homebrew Cask", "--cask")]
    public void DetailsDisambiguateFormulaeAndCasksWithTheSameName(string sourceName, string typeFlag)
    {
        var manager = new Homebrew();
        var source = new ManagerSource(manager, sourceName, new Uri("https://brew.sh"));
        var package = new Package("Shared", "shared", "1.0", source, manager);

        Assert.Equal(
            ["info", "--json=v2", typeFlag, "shared"],
            HomebrewPkgDetailsHelper.BuildInfoArguments(package)
        );
    }

    [Theory]
    [InlineData(OperationType.Install)]
    [InlineData(OperationType.Update)]
    [InlineData(OperationType.Uninstall)]
    public void OperationsDisambiguateFormulaeAndCasksWithTheSameName(OperationType operation)
    {
        var manager = new Homebrew();
        foreach (var (sourceName, typeFlag) in new[] { ("Homebrew", "--formula"), ("Homebrew Cask", "--cask") })
        {
            var source = new ManagerSource(manager, sourceName, new Uri("https://brew.sh"));
            var package = new Package("Shared", "shared", "1.0", source, manager);

            var parameters = manager.OperationHelper.GetParameters(package, new InstallOptions(), operation);

            Assert.Equal(typeFlag, parameters[1]);
            Assert.Equal("shared", parameters[2]);
        }
    }

    [Theory]
    [InlineData("Operation not permitted")]
    [InlineData("Permission denied")]
    public void CaskPermissionFailuresExplainTheAppManagementSetting(string error)
    {
        var manager = new Homebrew();
        var source = new ManagerSource(manager, "Homebrew Cask", new Uri("https://brew.sh"));
        var package = new Package("Shared", "shared", "1.0", source, manager);

        string? explanation = manager.OperationHelper.GetFailureExplanation(
            package,
            OperationType.Update,
            [$"Error: {error}"],
            1
        );

        Assert.NotNull(explanation);
        Assert.Contains("Privacy & Security > App Management", explanation);
        Assert.Contains("allow UniGetUI", explanation);
    }

    [Theory]
    [InlineData("Homebrew", "Operation not permitted")]
    [InlineData("Homebrew Cask", "No such file or directory")]
    public void UnrelatedFailuresDoNotSuggestAppManagement(string sourceName, string error)
    {
        var manager = new Homebrew();
        var source = new ManagerSource(manager, sourceName, new Uri("https://brew.sh"));
        var package = new Package("Shared", "shared", "1.0", source, manager);

        Assert.Null(
            manager.OperationHelper.GetFailureExplanation(
                package,
                OperationType.Install,
                [$"Error: {error}"],
                1
            )
        );
    }

    private static readonly string[] SlackWriteTestOutput =
    [
        "Error: slack: Failure while executing; `/usr/bin/sudo -E -- touch /Applications/Slack.app/.homebrew-write-test` exited with 1. Here's the output:",
        "sudo: a terminal is required to read the password; either use the -S option to read from standard input or configure an askpass helper",
        "sudo: a password is required",
    ];

    [Theory]
    [InlineData("Homebrew Cask", 0, "none was entered")]
    [InlineData("Homebrew", 1, "none was entered")]
    [InlineData("Homebrew Cask", 2, "macOS did not accept the password")]
    [InlineData("Homebrew Cask", 3, "this macOS account is not an administrator")]
    public void SudoFailuresExplainWhatHappenedToThePassword(string sourceName, int outputIndex, string expected)
    {
        string[][] outputs =
        [
            SlackWriteTestOutput,
            ["==> Uninstalling packages with sudo (which may request your password)...", "sudo: no password was provided", "sudo: a password is required"],
            ["Sorry, try again.", "Sorry, try again.", "sudo: 3 incorrect password attempts"],
            ["user is not in the sudoers file."],
        ];
        var manager = new Homebrew();
        var source = new ManagerSource(manager, sourceName, new Uri("https://brew.sh"));
        var package = new Package("Shared", "shared", "1.0", source, manager);

        string? explanation = manager.OperationHelper.GetFailureExplanation(
            package,
            OperationType.Update,
            outputs[outputIndex],
            1
        );

        Assert.NotNull(explanation);
        Assert.Contains(expected, explanation);
        Assert.DoesNotContain("App Management", explanation);
    }

    [Fact]
    public void SudoFailuresWhileElevationIsProhibitedPointToTheSetting()
    {
        Settings.Set(Settings.K.ProhibitElevation, true);
        var manager = new Homebrew();
        var source = new ManagerSource(manager, "Homebrew Cask", new Uri("https://brew.sh"));
        var package = new Package("Slack", "slack", "1.0", source, manager);

        string? explanation = manager.OperationHelper.GetFailureExplanation(
            package,
            OperationType.Update,
            SlackWriteTestOutput,
            1
        );

        Assert.Equal(
            "Homebrew asks for administrator rights on its own to finish this operation, and elevation is prohibited in UniGetUI's settings.",
            explanation
        );
    }

    [Fact]
    public void OperationsGetAPasswordPromptForSudoOnMacOS()
    {
        var manager = new Homebrew();
        var environment = new Dictionary<string, string?>();

        manager.PrepareProcessEnvironment(environment);

        if (!OperatingSystem.IsMacOS())
        {
            Assert.False(environment.ContainsKey("SUDO_ASKPASS"));
            return;
        }

        string script = Path.Combine(CoreData.UniGetUIDataDirectory, "homebrew-askpass.sh");
        Assert.Equal(script, environment["SUDO_ASKPASS"]);
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(script)
        );
        Assert.Contains("Homebrew needs your administrator password", File.ReadAllText(script));

        using var syntaxCheck = System.Diagnostics.Process.Start("/bin/sh", ["-n", script])!;
        syntaxCheck.WaitForExit();
        Assert.Equal(0, syntaxCheck.ExitCode);

        // A second operation reuses the helper rather than leaving temporary copies behind.
        manager.PrepareProcessEnvironment(new Dictionary<string, string?>());
        Assert.Equal([script], Directory.GetFiles(CoreData.UniGetUIDataDirectory, "homebrew-askpass*"));
    }

    [Fact]
    public void AnExistingAskpassHelperIsKept()
    {
        var environment = new Dictionary<string, string?> { ["SUDO_ASKPASS"] = "/usr/local/bin/my-askpass" };

        new Homebrew().PrepareProcessEnvironment(environment);

        Assert.Equal("/usr/local/bin/my-askpass", environment["SUDO_ASKPASS"]);
    }

    [Fact]
    public void TheElevatorsGenericPromptGivesWayToHomebrewsOwn()
    {
        string previous = CoreData.ElevatorAskpassPath;
        CoreData.ElevatorAskpassPath = "/tmp/unigetui-elevator-askpass.sh";
        try
        {
            var foreground = new Dictionary<string, string?> { ["SUDO_ASKPASS"] = CoreData.ElevatorAskpassPath };
            var background = new Dictionary<string, string?> { ["SUDO_ASKPASS"] = CoreData.ElevatorAskpassPath };

            new Homebrew().PrepareProcessEnvironment(foreground);
            new Homebrew().PrepareProcessEnvironment(background, isBackgroundOperation: true, "wget");

            if (!OperatingSystem.IsMacOS())
            {
                Assert.Equal(CoreData.ElevatorAskpassPath, foreground["SUDO_ASKPASS"]);
                return;
            }

            Assert.Equal(Path.Combine(CoreData.UniGetUIDataDirectory, "homebrew-askpass.sh"), foreground["SUDO_ASKPASS"]);
            Assert.False(background.ContainsKey("SUDO_ASKPASS"));
        }
        finally
        {
            CoreData.ElevatorAskpassPath = previous;
        }
    }

    [Fact]
    public void NoPasswordPromptIsOfferedWhileElevationIsProhibited()
    {
        Settings.Set(Settings.K.ProhibitElevation, true);
        var environment = new Dictionary<string, string?>();

        new Homebrew().PrepareProcessEnvironment(environment);

        Assert.False(environment.ContainsKey("SUDO_ASKPASS"));
    }

    [Fact]
    public void TapQualifiedUpdatesKeepTheInstalledPackageIdentityAndSource()
    {
        var manager = new Homebrew();
        IManagerSource source = manager.SourcesHelper.Factory.GetSourceOrDefault("Homebrew");
        IManagerSource caskSource = new ManagerSource(manager, "Homebrew Cask", new Uri("https://brew.sh"));
        var installed = new List<IPackage>
        {
            new Package("Acli", "acli", "1.3.40-stable", source, manager),
            new Package("Shared", "shared", "1.0", caskSource, manager),
            new Package("Other", "owner/tap/other", "1.0", source, manager),
        };

        var updates = manager.ParseAvailableUpdates(
            [
                "atlassian/acli/acli (1.3.40-stable) < 1.3.41-stable",
                "owner/tap/shared (1.0) != 2.0",
                "owner/tap/other (1.0) < 2.0",
                "owner/tap/unknown (1.0) < 2.0",
            ],
            installed
        );

        Assert.Equal(["acli", "shared", "owner/tap/other", "owner/tap/unknown"], updates.Select(p => p.Id));
        Assert.Equal("1.3.41-stable", updates[0].NewVersionString);
        Assert.Same(caskSource, updates[1].Source);
    }

    // Issue #5219: on Homebrew 4 and later `brew tap` prints nothing for homebrew/core, so the
    // sources page was empty and the default "Homebrew" source was reported as not configured.
    [Fact]
    public void SourcesListTheBuiltInSourcesWhenBrewTapPrintsNothing()
    {
        var manager = new Homebrew();
        var helper = (HomebrewSourceHelper)manager.SourcesHelper;

        IReadOnlyList<IManagerSource> sources = helper.BuildSourceList([]);

        Assert.Equal(manager.Properties.KnownSources, sources);
        Assert.Contains(sources, source => source.Name == "Homebrew");
    }

    [Fact]
    public void SourcesListOtherTapsOnceAndSkipTheBuiltInTaps()
    {
        var manager = new Homebrew();
        var helper = (HomebrewSourceHelper)manager.SourcesHelper;

        IReadOnlyList<IManagerSource> sources = helper.BuildSourceList(
            ["homebrew/core", "hashicorp/tap", "", "  ", "Homebrew/cask"]
        );

        Assert.Equal(manager.Properties.KnownSources.Length + 1, sources.Count);
        Assert.Equal(manager.Properties.KnownSources, sources.Take(manager.Properties.KnownSources.Length));
        IManagerSource tap = sources[^1];
        Assert.Equal("hashicorp/tap", tap.Name);
        Assert.Equal(new Uri("https://github.com/hashicorp/homebrew-tap"), tap.Url);
    }

    [Fact]
    public void CasksAreABuiltInSourceOnMacOsOnly()
    {
        var manager = new Homebrew();

        Assert.Equal(["Homebrew"], Homebrew.CreateBuiltInSources(manager, isMacOS: false).Select(s => s.Name));
        Assert.Equal(
            ["Homebrew", "Homebrew Cask"],
            Homebrew.CreateBuiltInSources(manager, isMacOS: true).Select(s => s.Name)
        );
        Assert.Equal(
            OperatingSystem.IsMacOS() ? 2 : 1,
            manager.Properties.KnownSources.Length
        );
    }

    // brew rejects "Homebrew" and "Homebrew Cask" ("Error: Invalid tap name: 'Homebrew'"); the
    // parameters must name the tap.
    [Theory]
    [InlineData("Homebrew", "https://github.com/Homebrew/homebrew-core", "tap homebrew/core", "untap homebrew/core")]
    [InlineData("Homebrew Cask", "https://github.com/Homebrew/homebrew-cask", "tap homebrew/cask", "untap homebrew/cask")]
    [InlineData(
        "hashicorp/tap",
        "https://github.com/hashicorp/homebrew-tap",
        "tap hashicorp/tap https://github.com/hashicorp/homebrew-tap",
        "untap hashicorp/tap"
    )]
    public void AddAndRemoveParametersUseTheTapName(string name, string url, string add, string remove)
    {
        var manager = new Homebrew();
        var source = new ManagerSource(manager, name, new Uri(url));

        Assert.Equal(add, string.Join(' ', manager.SourcesHelper.GetAddSourceParameters(source)));
        Assert.Equal(remove, string.Join(' ', manager.SourcesHelper.GetRemoveSourceParameters(source)));
    }

    private const string UnavailableCaskError =
        "Error: Cask 'powershell' is unavailable: No Cask with this name exists.";

    // A cask renamed or removed upstream makes `brew list --cask --versions` exit 1 before it prints
    // any cask, which used to empty the installed casks and fail the update check.
    [Fact]
    public void AnUnavailableCaskDoesNotHideTheOtherInstalledCasks()
    {
        string caskroom = Path.Combine(_testRoot, "Caskroom");
        CreateCask(caskroom, "firefox", "152.0.5", "20260101000000.000", "json");
        CreateCask(caskroom, "powershell", "7.4.6", "20250101000000.000", "rb");
        var brew = new ListingHomebrew(FakeBrew(caskroomExitCode: 0, caskroom));

        IReadOnlyList<Package> installed = brew.ListInstalled();

        Assert.Equal(
            ["wget 1.25.0", "firefox 152.0.5", "powershell 7.4.6"],
            installed.Select(p => $"{p.Id} {p.VersionString}")
        );
        Assert.Equal("Homebrew Cask", installed[1].Source.Name);
        // The broken cask is offered for removal on the Manager Health page, by name.
        Assert.Equal(["powershell"], brew.BrokenCasks);
        ManagerMaintenanceAction action = Assert.Single(
            brew.ExtraActions(),
            a => a.Id == "uninstall-broken-casks"
        );
        Assert.Contains("powershell", action.Description);
        // Recovered listings are complete, so a remote rescan must not fail on them.
        using var scope = PackageListingScope.EnterListingOnly();
        Assert.Equal(3, brew.ListInstalled().Count);
    }

    [Fact]
    public void ACaskListingThatCannotBeRecoveredIsStillAFailedListing()
    {
        var brew = new ListingHomebrew(FakeBrew(caskroomExitCode: 1, Path.Combine(_testRoot, "missing")));

        Assert.Equal(["wget"], brew.ListInstalled().Select(p => p.Id));
        Assert.Empty(brew.BrokenCasks);
        Assert.DoesNotContain(brew.ExtraActions(), a => a.Id == "uninstall-broken-casks");
        using var scope = PackageListingScope.EnterListingOnly();
        Assert.Throws<InvalidOperationException>(brew.ListInstalled);
    }

    [Fact]
    public void TheCaskroomIsReadLikeHomebrewReadsIt()
    {
        string caskroom = Path.Combine(_testRoot, "Caskroom");
        // The newest timestamp wins across versions, as in Caskroom.cask_installed_version.
        CreateCask(caskroom, "firefox", "151.0", "20260101000000.000", "json");
        CreateCask(caskroom, "firefox", "152.0.5", "20260201000000.000", "json");
        CreateCask(caskroom, "iterm2", "3.5.0", "20250101000000.000", "rb");
        // A half-removed cask whose newest install has no caskfile is not installed.
        CreateCask(caskroom, "broken", "1.0", "20240101000000.000", "json");
        Directory.CreateDirectory(Path.Combine(caskroom, "broken", ".metadata", "2.0", "20250101000000.000"));
        Directory.CreateDirectory(Path.Combine(caskroom, "no-metadata"));
        File.WriteAllText(Path.Combine(caskroom, ".DS_Store"), "");
        if (!OperatingSystem.IsWindows())
            Directory.CreateSymbolicLink(Path.Combine(caskroom, "iterm"), Path.Combine(caskroom, "iterm2"));

        Assert.Equal(
            [("firefox", "152.0.5"), ("iterm2", "3.5.0")],
            Homebrew.ReadInstalledCasks(caskroom)
        );
    }

    [Fact]
    public void BrokenCasksAreNamedFromBrewsErrors()
    {
        Assert.Equal(
            ["powershell", "old-app"],
            Homebrew.ParseBrokenCasks(
                $"Warning: something\n{UnavailableCaskError}\n"
                    + "Error: Cask 'old-app' definition is invalid: bad\n"
                    + UnavailableCaskError
            )
        );
        Assert.Empty(Homebrew.ParseBrokenCasks("Error: Another active Homebrew process is already in progress."));
        // Tokens go back to `brew uninstall`, so anything outside Homebrew's token charset is ignored.
        Assert.Empty(Homebrew.ParseBrokenCasks("Error: Cask 'x; rm -rf ~' is unavailable"));
    }

    [Fact]
    public void ListedVersionsWinOverTheCaskroom()
    {
        Assert.Equal(
            [("firefox", "152.0.5"), ("iterm2", "3.5.0")],
            Homebrew.MergeInstalledEntries(
                Homebrew.ParseListVersionsOutput(["firefox 152.0.5", "", "garbage"]),
                [("firefox", "151.0"), ("iterm2", "3.5.0")]
            )
        );
    }

    private sealed class ListingHomebrew : Homebrew
    {
        private readonly string _executable;

        public ListingHomebrew(string executable)
        {
            _executable = executable;
            Status = new UniGetUI.PackageEngine.Classes.Manager.ManagerHelpers.ManagerStatus
            {
                Found = true,
                ExecutablePath = executable,
                ExecutableCallArgs = "",
            };
        }

        protected override void _loadManagerExecutableFile(out bool found, out string path, out string callArguments)
        {
            found = true;
            path = _executable;
            callArguments = "";
        }

        protected override void _loadManagerVersion(out string version) => version = "7.0.18";

        public IReadOnlyList<Package> ListInstalled() => GetInstalledPackages_UnSafe();

        public IReadOnlyList<Package> Search(string query) => FindPackages_UnSafe(query);

        public IEnumerable<ManagerMaintenanceAction> ExtraActions() => GetExtraMaintenanceActions();
    }

    private string FakeTypedBrew()
    {
        const string formulaJson = """{"formulae":[{"desc":"--formula"}],"casks":[]}""";
        const string caskJson = """{"formulae":[],"casks":[{"desc":"--cask"}]}""";
        if (OperatingSystem.IsWindows())
        {
            string path = Path.Combine(_testRoot, $"brew-{Guid.NewGuid():N}.cmd");
            File.WriteAllLines(path,
            [
                "@echo off",
                "if \"%1\"==\"info\" goto info",
                "if \"%1 %2\"==\"search --formula\" echo shared",
                "if \"%1 %2\"==\"search --cask\" echo shared",
                "exit /b 0",
                ":info",
                $"if \"%3\"==\"--formula\" echo {formulaJson}",
                $"if \"%3\"==\"--cask\" echo {caskJson}",
                "exit /b 0",
            ]);
            return path;
        }

        string script = Path.Combine(_testRoot, $"brew-{Guid.NewGuid():N}.sh");
        File.WriteAllLines(script,
        [
            "#!/bin/sh",
            "if [ \"$1\" = search ]; then",
            "  if [ \"$2\" = --formula ] || [ \"$2\" = --cask ]; then echo shared; fi",
            "elif [ \"$1\" = info ]; then",
            $"  if [ \"$3\" = --formula ]; then echo '{formulaJson}'; fi",
            $"  if [ \"$3\" = --cask ]; then echo '{caskJson}'; fi",
            "fi",
        ]);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    private static void CreateCask(string caskroom, string token, string version, string timestamp, string ext)
    {
        string casks = Path.Combine(caskroom, token, ".metadata", version, timestamp, "Casks");
        Directory.CreateDirectory(casks);
        Directory.CreateDirectory(Path.Combine(caskroom, token, version));
        File.WriteAllText(Path.Combine(casks, $"{token}.{ext}"), "");
    }

    // Answers like Homebrew 7 with an unavailable cask installed: formulae list fine, casks fail.
    private string FakeBrew(int caskroomExitCode, string caskroom)
    {
        if (OperatingSystem.IsWindows())
        {
            string path = Path.Combine(_testRoot, $"brew-{Guid.NewGuid():N}.cmd");
            File.WriteAllLines(path,
            [
                // Labels instead of ( ) blocks, so a ")" in the test path cannot end a block early.
                "@echo off",
                "if \"%1\"==\"--caskroom\" goto caskroom",
                "if \"%2\"==\"--cask\" goto cask",
                "echo wget 1.25.0",
                "exit /b 0",
                ":caskroom",
                $"echo({EscapeBatch(caskroom)}",
                $"exit /b {caskroomExitCode}",
                ":cask",
                $"echo({UnavailableCaskError} 1>&2",
                "exit /b 1",
            ]);
            return path;
        }

        string script = Path.Combine(_testRoot, $"brew-{Guid.NewGuid():N}.sh");
        File.WriteAllLines(script,
        [
            "#!/bin/sh",
            $"if [ \"$1\" = --caskroom ]; then echo '{caskroom}'; exit {caskroomExitCode}; fi",
            $"if [ \"$2\" = --cask ]; then echo \"{UnavailableCaskError}\" >&2; exit 1; fi",
            "echo 'wget 1.25.0'",
        ]);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    private static string EscapeBatch(string value) =>
        value.Replace("^", "^^").Replace("%", "%%").Replace("&", "^&")
            .Replace("|", "^|").Replace("<", "^<").Replace(">", "^>");

    private static string[] ReadFixtureLines(string relativePath)
    {
        return PackageEngineFixtureFiles.ReadAllText(relativePath).Replace("\r\n", "\n").Split('\n');
    }
}
