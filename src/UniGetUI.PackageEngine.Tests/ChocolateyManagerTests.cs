#if WINDOWS
using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Managers.Choco;
using UniGetUI.PackageEngine.Managers.ChocolateyManager;
using UniGetUI.PackageEngine.Classes.Manager.Providers;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Classes.Manager.ManagerHelpers;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Structs;
using UniGetUI.PackageEngine.Tests.Infrastructure.Assertions;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;
using UniGetUI.PackageEngine.Tests.Infrastructure.Helpers;
using Architecture = UniGetUI.PackageEngine.Enums.Architecture;

namespace UniGetUI.PackageEngine.Tests;

[CollectionDefinition("Chocolatey manager tests", DisableParallelization = true)]
public sealed class ChocolateyManagerTestCollection
{
    public const string Name = "Chocolatey manager tests";
}

[Collection(ChocolateyManagerTestCollection.Name)]
public sealed class ChocolateyManagerTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        AppContext.BaseDirectory,
        nameof(ChocolateyManagerTests),
        Guid.NewGuid().ToString("N")
    );

    private readonly Func<IPackageManager, string?> _originalFindRoot = ChocolateyPkgOperationHelper.FindChocolateyRoot;
    private readonly Func<string, bool> _originalCanWriteTo = ChocolateyPkgOperationHelper.CanWriteTo;
    private readonly Func<bool> _originalProcessIsElevated = ChocolateyPkgOperationHelper.ProcessIsElevated;

    public ChocolateyManagerTests()
    {
        Directory.CreateDirectory(_testRoot);
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        Settings.ResetSettings();
        Settings.Set(Settings.K.EnableProxy, false);
        Settings.Set(Settings.K.EnableProxyAuth, false);
        Settings.SetValue(Settings.K.ProxyURL, "");
        ChocolateyPkgOperationHelper.FindChocolateyRoot = _ => null;
        ChocolateyPkgOperationHelper.ProcessIsElevated = () => false;
    }

    public void Dispose()
    {
        ChocolateyPkgOperationHelper.FindChocolateyRoot = _originalFindRoot;
        ChocolateyPkgOperationHelper.CanWriteTo = _originalCanWriteTo;
        ChocolateyPkgOperationHelper.ProcessIsElevated = _originalProcessIsElevated;
        Settings.ResetSettings();
        CoreData.TEST_DataDirectoryOverride = null;
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData(@"C:\ProgramData\chocolatey\bin\choco.exe", "git", null, @"C:\ProgramData\chocolatey\lib\git")]
    [InlineData(@"C:\Tools\chocolatey\choco.exe", "git", null, @"C:\Tools\chocolatey\lib\git")]
    [InlineData(@"C:\Tools\chocolatey\choco.exe", "git", @"D:\choco\", @"D:\choco\lib\git")]
    [InlineData(@"C:\Tools\chocolatey\choco.exe", "git", @"\\server\choco", null)]
    [InlineData(@"E:\bin\choco.exe", "git", null, @"E:\lib\git")]
    [InlineData(@"E:\choco.exe", "git", null, @"E:\lib\git")]
    [InlineData(@"C:\Tools\chocolatey\choco.exe", "git", @"E:\", @"E:\lib\git")]
    [InlineData(@"C:\ProgramData\chocolatey\bin\choco.exe", "..", null, null)]
    [InlineData(@"\\server\share\chocolatey\choco.exe", "git", null, null)]
    [InlineData("", "git", null, null)]
    public void InstalledPackagesLiveInTheLibFolderOfTheChocolateyRoot(
        string executable, string id, string? configuredRoot, string? expected)
    {
        Assert.Equal(expected, Chocolatey.PackageFolder(executable, id, configuredRoot));
    }

    [Theory]
    [InlineData(@"C:\ProgramData\chocolatey\bin\choco.exe", null, @"C:\ProgramData\chocolatey")]
    [InlineData(@"C:\Tools\chocolatey\choco.exe", null, @"C:\Tools\chocolatey")]
    [InlineData(@"C:\Tools\chocolatey\choco.exe", @"D:\choco\", @"D:\choco")]
    [InlineData(@"E:\bin\choco.exe", null, "E:")]
    [InlineData(@"\\server\share\chocolatey\choco.exe", null, null)]
    [InlineData("", null, null)]
    public void RootFolderIsTheConfiguredRootElseTheFolderOfTheExecutable(
        string executable, string? configuredRoot, string? expected)
    {
        Assert.Equal(expected, Chocolatey.RootFolder(executable, configuredRoot));
    }

    [Theory]
    [InlineData(OperationType.Install)]
    [InlineData(OperationType.Update)]
    [InlineData(OperationType.Uninstall)]
    public void OperationsElevateUpFrontWhenTheChocolateyLibFolderIsNotWritable(OperationType operation)
    {
        string root = CreateChocolateyRoot(withLib: true);
        List<string> probed = [];
        UseChocolateyRoot(root, folder =>
        {
            probed.Add(folder);
            return false;
        });
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).WithId("chocolatey").Build();

        manager.OperationHelper.GetParameters(package, new InstallOptions(), operation);

        Assert.True(package.OverridenOptions.RunAsAdministrator);
        Assert.Equal([$@"{root}\lib"], probed);
    }

    [Fact]
    public void StandaloneCommandLinesDoNotProbeOrChangeElevation()
    {
        bool probed = false;
        UseChocolateyRoot(CreateChocolateyRoot(withLib: true), _ =>
        {
            probed = true;
            return false;
        });
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).Build();

        manager.OperationHelper.GetStandaloneParameters(package, new InstallOptions(), OperationType.Update);

        Assert.Null(package.OverridenOptions.RunAsAdministrator);
        Assert.False(probed);
    }

    [Fact]
    public void TheRootIsProbedWhenItHasNoLibFolderYet()
    {
        string root = CreateChocolateyRoot(withLib: false);
        List<string> probed = [];
        UseChocolateyRoot(root, folder =>
        {
            probed.Add(folder);
            return false;
        });
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).Build();

        manager.OperationHelper.GetParameters(package, new InstallOptions(), OperationType.Install);

        Assert.True(package.OverridenOptions.RunAsAdministrator);
        Assert.Equal([$@"{root}\"], probed);
    }

    [Fact]
    public void AWritableChocolateyRootRunsUnelevatedAndLeavesNoProbeBehind()
    {
        string root = CreateChocolateyRoot(withLib: true);
        UseChocolateyRoot(root, ChocolateyPkgOperationHelper.ProbeWriteAccess);
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).Build();

        manager.OperationHelper.GetParameters(package, new InstallOptions(), OperationType.Update);

        Assert.Null(package.OverridenOptions.RunAsAdministrator);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(root, "lib")));
    }

    [Fact]
    public void AMissingChocolateyRootIsNotElevated()
    {
        UseChocolateyRoot(Path.Combine(_testRoot, "missing"), _ => false);
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).Build();

        manager.OperationHelper.GetParameters(package, new InstallOptions(), OperationType.Update);

        Assert.Null(package.OverridenOptions.RunAsAdministrator);
    }

    [Fact]
    public void AnElevatedProcessIsNotAskedToElevateAgain()
    {
        UseChocolateyRoot(CreateChocolateyRoot(withLib: true), _ => false);
        ChocolateyPkgOperationHelper.ProcessIsElevated = () => true;
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).Build();

        manager.OperationHelper.GetParameters(package, new InstallOptions(), OperationType.Update);

        Assert.Null(package.OverridenOptions.RunAsAdministrator);
    }

    [Fact]
    public void UpFrontElevationIsSkippedWhenElevationIsProhibited()
    {
        UseChocolateyRoot(CreateChocolateyRoot(withLib: true), _ => false);
        Settings.Set(Settings.K.ProhibitElevation, true);
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).Build();

        manager.OperationHelper.GetParameters(package, new InstallOptions(), OperationType.Update);

        Assert.Null(package.OverridenOptions.RunAsAdministrator);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UpFrontElevationAppliesOnEitherRoute(bool throughAgent)
    {
        // The Agent may not stream the output that tells an unelevated update access was denied,
        // so its request starts elevated too.
        UseChocolateyRoot(CreateChocolateyRoot(withLib: true), _ => false);
        Settings.Set(Settings.K.UseAgentBroker, true);
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).Build();

        Task.Run(() =>
        {
            OperationRoute.Begin().Value = throughAgent;
            manager.OperationHelper.GetParameters(package, new InstallOptions(), OperationType.Update);
        }).GetAwaiter().GetResult();

        Assert.True(package.OverridenOptions.RunAsAdministrator);
    }

    [Fact]
    public async Task AnUpdateSentToTheAgentStartsElevatedWhenTheFolderNeedsIt()
    {
        string root = CreateChocolateyRoot(withLib: true);
        bool writable = false;
        UseChocolateyRoot(root, _ => writable);
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).Build();

        Assert.True(await UniGetUI.PackageEngine.Operations.PackageOperation.AgentUpdateStartsElevatedAsync(package, new InstallOptions()));
        writable = true;
        Assert.False(await UniGetUI.PackageEngine.Operations.PackageOperation.AgentUpdateStartsElevatedAsync(package, new InstallOptions()));
        Assert.Null(package.OverridenOptions.RunAsAdministrator);
    }

    [Fact]
    public void AnExplicitNoElevationOverrideIsKept()
    {
        bool probed = false;
        UseChocolateyRoot(CreateChocolateyRoot(withLib: true), _ =>
        {
            probed = true;
            return false;
        });
        var manager = new Chocolatey();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithOptions(new OverridenInstallationOptions(runAsAdministrator: false))
            .Build();

        manager.OperationHelper.GetParameters(package, new InstallOptions(), OperationType.Update);

        Assert.False(package.OverridenOptions.RunAsAdministrator);
        Assert.False(probed);
    }

    private string CreateChocolateyRoot(bool withLib)
    {
        string root = Path.Combine(_testRoot, "chocolatey");
        Directory.CreateDirectory(withLib ? Path.Combine(root, "lib") : root);
        return root;
    }

    private static void UseChocolateyRoot(string root, Func<string, bool> canWriteTo)
    {
        ChocolateyPkgOperationHelper.FindChocolateyRoot = _ => root;
        ChocolateyPkgOperationHelper.CanWriteTo = canWriteTo;
        ChocolateyPkgOperationHelper.ProcessIsElevated = () => false;
    }

    [Fact]
    public void GetProxyArgumentReturnsConfiguredProxyWhenAuthenticationIsDisabled()
    {
        Settings.Set(Settings.K.EnableProxy, true);
        Settings.Set(Settings.K.EnableProxyAuth, false);
        Settings.SetValue(Settings.K.ProxyURL, "http://proxy.example.test:3128/");

        Assert.Equal("--proxy http://proxy.example.test:3128/", Chocolatey.GetProxyArgument());
    }

    [Fact]
    public void ParseAvailableUpdatesFiltersNoiseAndBuildsPackagesFromFixture()
    {
        var manager = new Chocolatey();

        var packages = manager.ParseAvailableUpdates(
            ReadFixtureLines("Chocolatey\\outdated-output.txt")
        );

        Assert.Collection(
            packages,
            package =>
            {
                Assert.Equal("git", package.Id);
                Assert.Equal("2.47.0", package.VersionString);
                Assert.Equal("2.48.1", package.NewVersionString);
                PackageAssert.BelongsTo(package, manager, manager.DefaultSource);
            },
            package =>
            {
                Assert.Equal("7zip", package.Id);
                Assert.Equal("24.9.0", package.VersionString);
                Assert.Equal("25.0.0", package.NewVersionString);
                PackageAssert.BelongsTo(package, manager, manager.DefaultSource);
            }
        );
    }

    [Fact]
    public void ParseInstalledPackagesFiltersNoiseAndBuildsPackagesFromFixture()
    {
        var manager = new Chocolatey();

        var packages = manager.ParseInstalledPackages(ReadFixtureLines("Chocolatey\\list-output.txt"));

        Assert.Collection(
            packages,
            package =>
            {
                Assert.Equal("git", package.Id);
                Assert.Equal("2.47.0", package.VersionString);
                PackageAssert.BelongsTo(package, manager, manager.DefaultSource);
            },
            package =>
            {
                Assert.Equal("7zip", package.Id);
                Assert.Equal("24.9.0", package.VersionString);
                PackageAssert.BelongsTo(package, manager, manager.DefaultSource);
            }
        );
    }

    [Fact]
    public void ParsersKeepPackagesWhoseIdStartsWithChocolatey()
    {
        var manager = new Chocolatey();

        var installed = manager.ParseInstalledPackages(
            ["Chocolatey v2.4.3", "chocolatey 2.4.3", "ChocolateyGUI 2.1.1", "2 packages installed."]
        );
        var updates = manager.ParseAvailableUpdates(
            [
                "Chocolatey v2.4.3",
                "Outdated Packages",
                " Output is package name | current version | available version | pinned?",
                "",
                "ChocolateyGUI|2.1.1|3.3.0|false",
                "",
                "Chocolatey has determined 1 package(s) are outdated. ",
            ]
        );

        Assert.Equal(["chocolatey", "ChocolateyGUI"], installed.Select(p => p.Id));
        var update = Assert.Single(updates);
        Assert.Equal("ChocolateyGUI", update.Id);
        Assert.Equal("2.1.1", update.VersionString);
        Assert.Equal("3.3.0", update.NewVersionString);
    }

    [Fact]
    public void ParseSourcesNormalizesCommunityFeedsAndPreservesCustomFeeds()
    {
        var manager = new Chocolatey();
        var helper = Assert.IsType<ChocolateySourceHelper>(manager.SourcesHelper);

        var sources = helper.ParseSources(ReadFixtureLines("Chocolatey\\source-list-output.txt"));

        Assert.Collection(
            sources,
            source =>
            {
                Assert.Equal("community", source.Name);
                Assert.Equal(new Uri("https://community.chocolatey.org/api/v2/"), source.Url);
            },
            source =>
            {
                Assert.Equal("community", source.Name);
                Assert.Equal(new Uri("https://community.chocolatey.org/api/v2/"), source.Url);
            },
            source =>
            {
                Assert.Equal("internal repo", source.Name);
                Assert.Equal(new Uri("https://packages.example.test/api/v2/"), source.Url);
            },
            source =>
            {
                Assert.Equal("local folder", source.Name);
                Assert.True(source.Url.IsFile);
                Assert.Equal(@"C:\Shared Packages", source.Url.LocalPath);
            },
            source =>
            {
                Assert.Equal("network share", source.Name);
                Assert.True(source.Url.IsUnc);
                Assert.Equal(@"\\files\nuget\server", source.Url.LocalPath);
            },
            source =>
            {
                Assert.Equal("private feed", source.Name);
                Assert.Equal(
                    new Uri("https://packages.example.test/private/api/v2/"),
                    source.Url
                );
            }
        );
    }

    [Fact]
    public void ParseInstallableVersionsReadsApprovedVersionsFromFixture()
    {
        var versions = ChocolateyDetailsHelper.ParseInstallableVersions(
            ReadFixtureLines("Chocolatey\\search-versions-output.txt")
        );

        Assert.Equal(["2.46.0", "2.47.0", "2.48.1"], versions);
    }

    [Fact]
    public void InstallParametersIncludeChocolateySpecificFlagsAndCustomParameters()
    {
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).WithId("git").Build();
        var options = new InstallOptions
        {
            InteractiveInstallation = true,
            Architecture = Architecture.x86,
            PreRelease = true,
            SkipHashCheck = true,
            Version = "2.48.1",
            CustomParameters_Install = ["--install-arg"],
        };

        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Install);

        OperationAssert.HasParameters(
            parameters,
            "install",
            "git",
            "-y",
            "--notsilent",
            "--no-progress",
            "--forcex86",
            "--prerelease",
            "--ignore-checksums",
            "--force",
            "\"--version=2.48.1\"",
            "--allow-downgrade",
            "--install-arg"
        );
    }

    [Fact]
    public void UninstallParametersUseUninstallVerbAndOnlyUninstallCustomParameters()
    {
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).WithId("git").Build();
        var options = new InstallOptions
        {
            InteractiveInstallation = true,
            SkipHashCheck = true,
            CustomParameters_Install = ["--install-arg"],
            CustomParameters_Uninstall = ["--remove-arg"],
        };

        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Uninstall);

        OperationAssert.HasParameters(
            parameters,
            "uninstall",
            "git",
            "-y",
            "--notsilent",
            "--remove-arg"
        );
    }

    [Fact]
    public void UpdateParametersCarryAnExplicitVersion()
    {
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).WithId("ghidra").Build();
        var options = new InstallOptions { Version = "12.1.0", VersionIsExplicit = true };

        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Update);

        Assert.Contains("\"--version=12.1.0\"", parameters);
        Assert.Contains("--allow-downgrade", parameters);
    }

    [Fact]
    public void UpdateToAnExplicitVersionThatIsAlreadyInstalledIsASuccess()
    {
        var manager = new Chocolatey();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("ghidra")
            .WithVersion("12.0.4")
            .WithNewVersion("12.2.0")
            .Build();
        var options = new InstallOptions { Version = "12.0.4", VersionIsExplicit = true };
        string[] output =
        [
            "ghidra v12.0.4 is the latest version available based on your source(s).",
            "Chocolatey upgraded 0/1 packages. ",
        ];

        var veredict = manager.OperationHelper.GetResult(package, OperationType.Update, output, 0, options);

        OperationAssert.HasVeredict(veredict, OperationVeredict.Success);
        Assert.Null(
            manager.OperationHelper.GetFailureExplanation(package, OperationType.Update, output, 0, options)
        );
    }

    [Fact]
    public void OverlappingUpdatesOfOnePackageAreEachJudgedOnTheirOwnTarget()
    {
        var manager = new Chocolatey();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("ghidra")
            .WithVersion("12.0.4")
            .WithNewVersion("12.2.0")
            .Build();
        var explicitOptions = new InstallOptions { Version = "12.0.4", VersionIsExplicit = true };
        var ordinaryOptions = new InstallOptions();
        string[] output =
        [
            "ghidra v12.0.4 is the latest version available based on your source(s).",
            "Chocolatey upgraded 0/1 packages. ",
        ];

        manager.OperationHelper.GetParameters(package, explicitOptions, OperationType.Update);
        manager.OperationHelper.GetParameters(package, ordinaryOptions, OperationType.Update);

        OperationAssert.HasVeredict(
            manager.OperationHelper.GetResult(package, OperationType.Update, output, 0, explicitOptions),
            OperationVeredict.Success
        );
        OperationAssert.HasVeredict(
            manager.OperationHelper.GetResult(package, OperationType.Update, output, 0, ordinaryOptions),
            OperationVeredict.Failure
        );
    }

    [Theory]
    [InlineData(OperationType.Update, false, false)]
    [InlineData(OperationType.Update, true, true)]
    [InlineData(OperationType.Install, false, true)]
    public void StandaloneCommandsUseASavedVersionOnlyForInstalls(
        OperationType operation,
        bool versionIsExplicit,
        bool expectVersion
    )
    {
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).WithId("ghidra").Build();
        var options = new InstallOptions { Version = "12.0.4", VersionIsExplicit = versionIsExplicit };

        var standalone = manager.OperationHelper.GetStandaloneParameters(package, options, operation);
        var launched = manager.OperationHelper.GetParameters(package, options, operation);

        Assert.Equal(expectVersion, standalone.Contains("\"--version=12.0.4\""));
        Assert.Equal(expectVersion, launched.Contains("\"--version=12.0.4\""));
        Assert.Equal("12.0.4", options.Version);
    }

    [Fact]
    public void UpdateThatStayedBelowTheOfferedVersionIsAnExplainedFailure()
    {
        var manager = new Chocolatey();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("ghidra")
            .WithVersion("12.0.4")
            .WithNewVersion("12.2.0")
            .Build();
        string[] output =
        [
            "ghidra v12.0.4 is the latest version available based on your source(s).",
            "",
            "Chocolatey upgraded 0/1 packages.",
        ];

        var veredict = manager.OperationHelper.GetResult(package, OperationType.Update, output, 0);
        var explanation = manager.OperationHelper.GetFailureExplanation(
            package,
            OperationType.Update,
            output,
            0
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.NotNull(explanation);
        Assert.Contains("12.0.4", explanation);
    }

    [Fact]
    public void UpdateOfAPackageAlreadyAtTheOfferedVersionIsASuccess()
    {
        var manager = new Chocolatey();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("curl")
            .WithVersion("8.17.0")
            .WithNewVersion("8.23.0")
            .Build();
        string[] output =
        [
            "curl v8.23.0 is the latest version available based on your source(s).",
            "Chocolatey upgraded 0/1 packages. ",
        ];

        var veredict = manager.OperationHelper.GetResult(package, OperationType.Update, output, 0);

        OperationAssert.HasVeredict(veredict, OperationVeredict.Success);
        Assert.Null(
            manager.OperationHelper.GetFailureExplanation(package, OperationType.Update, output, 0)
        );
    }

    [Fact]
    public void UpdateThatUpgradedNothingWithoutAReasonIsAnExplainedFailure()
    {
        var manager = new Chocolatey();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("git")
            .WithVersion("2.47.0")
            .WithNewVersion("2.48.1")
            .Build();
        string[] output = ["Upgrading the following packages:", "git", "Chocolatey upgraded 0/1 packages. "];

        var veredict = manager.OperationHelper.GetResult(package, OperationType.Update, output, 0);
        var explanation = manager.OperationHelper.GetFailureExplanation(
            package,
            OperationType.Update,
            output,
            0
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.NotNull(explanation);
        Assert.Contains("pinned", explanation);
    }

    [Fact]
    public void ParseAvailableUpdatesSkipsPinnedPackages()
    {
        var manager = new Chocolatey();

        var packages = manager.ParseAvailableUpdates(
            ["git|2.47.0|2.48.1|true", "curl|8.17.0|8.23.0|false", "7zip|24.9.0|25.0.0"]
        );

        Assert.Equal(["curl", "7zip"], packages.Select(package => package.Id));
    }

    [Fact]
    public void UpdateThatUpgradedThePackageIsASuccess()
    {
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).WithId("ghidra").Build();

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            [" The upgrade of ghidra was successful.", "Chocolatey upgraded 1/1 packages."],
            0
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Success);
    }

    [Fact]
    public void UpdateRetriedElevatedIsJudgedOnTheLastAttempt()
    {
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).WithId("curl").Build();

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            [
                "Access to the path 'C:\\ProgramData\\chocolatey\\lib-bkp\\curl' is denied.",
                "Chocolatey upgraded 0/0 packages. ",
                "Chocolatey v2.7.4",
                " The upgrade of curl was successful.",
                "Chocolatey upgraded 1/1 packages. ",
            ],
            0
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Success);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1614)]
    [InlineData(1605)]
    public void OperationResultTreatsChocolateySuccessCodesAsSuccess(int returnCode)
    {
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).Build();

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Install,
            ["completed"],
            returnCode
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Success);
    }

    [Theory]
    [InlineData(3010)]
    [InlineData(1641)]
    public void OperationResultTreatsChocolateyRebootCodesAsRestartRequired(int returnCode)
    {
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).Build();

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Install,
            ["completed"],
            returnCode
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.RestartRequired);
    }

    [Fact]
    public void OperationResultPromotesElevationFailuresToAutoRetry()
    {
        var manager = new Chocolatey();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithOptions(new OverridenInstallationOptions(runAsAdministrator: false))
            .Build();

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Install,
            ["Access denied while installing package"],
            1
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.AutoRetry);
        Assert.True(package.OverridenOptions.RunAsAdministrator);
    }

    private static readonly string[] NonElevatedBanner =
    [
        "Chocolatey v2.4.3",
        "Chocolatey detected you are not running from an elevated command shell",
        " (cmd/powershell).",
        "",
        " You may experience errors - many functions/packages",
        " require admin rights. Only advanced users should run choco w/out an",
        " elevated shell. When you open the command shell, you should ensure",
        " that you do so with \"Run as Administrator\" selected. If you are",
        " attempting to use Chocolatey in a non-administrator setting, you",
        " must select a different location other than the default install",
        " location. See",
        " https://docs.chocolatey.org/en-us/choco/setup#non-administrative-install",
        " for details.",
        "For the question below, you have 20 seconds to make a selection.",
        " Do you want to continue?([Y]es/[N]o): ",
        "Timeout or your choice of '' is not a valid selection.",
    ];

    private const string PackageScriptAdminError =
        "ERROR: Installation of python314 to default folder requires Administrative permissions. Please run from elevated prompt.";

    private static string[] NonElevatedFailure(string errorLine) =>
        [
            .. NonElevatedBanner,
            "Installing 64-bit python314...",
            "python314 has been installed.",
            errorLine,
            "The upgrade of python314 was NOT successful.",
            "Chocolatey upgraded 0/3 packages. 3 packages failed.",
        ];

    [Theory]
    [InlineData(PackageScriptAdminError)]
    [InlineData("ERROR: Installation of examplepkg requires Administrative permissions.")]
    [InlineData("ERROR: examplepkg cannot be installed here. Please run from elevated prompt.")]
    public void OperationResultPromotesPackageScriptAdminRequirementToAutoRetry(string errorLine)
    {
        var manager = new Chocolatey();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithOptions(new OverridenInstallationOptions(runAsAdministrator: false))
            .Build();

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            NonElevatedFailure(errorLine),
            -1
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.AutoRetry);
        Assert.True(package.OverridenOptions.RunAsAdministrator);
    }

    [Fact]
    public void OperationResultDoesNotElevateOnTheNonElevatedBannerAlone()
    {
        var manager = new Chocolatey();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithOptions(new OverridenInstallationOptions(runAsAdministrator: false))
            .Build();

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            NonElevatedFailure(
                "ERROR: The install script of examplepkg exited with an unexpected error."
            ),
            -1
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.NotEqual(true, package.OverridenOptions.RunAsAdministrator);
    }

    [Fact]
    public void OperationResultDoesNotRetryWhenElevationIsProhibited()
    {
        Settings.Set(Settings.K.ProhibitElevation, true);
        var manager = new Chocolatey();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithOptions(new OverridenInstallationOptions(runAsAdministrator: false))
            .Build();

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            NonElevatedFailure(PackageScriptAdminError),
            -1
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
        Assert.NotEqual(true, package.OverridenOptions.RunAsAdministrator);
    }

    [Fact]
    public void OperationResultReturnsFailureWhenElevationWasAlreadyRequested()
    {
        var manager = new Chocolatey();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithOptions(new OverridenInstallationOptions(runAsAdministrator: true))
            .Build();

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Install,
            ["Access denied while installing package"],
            1
        );

        OperationAssert.HasVeredict(veredict, OperationVeredict.Failure);
    }

    [Fact]
    public void IsLegacyBundledChocolateyRootMatchesTheBundledUniGetUiLocation()
    {
        string legacyRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "UniGetUI",
            "Chocolatey"
        );

        Assert.True(Chocolatey.IsLegacyBundledChocolateyRoot(legacyRoot));
        Assert.True(
            Chocolatey.IsLegacyBundledChocolateyRoot(Path.Combine(legacyRoot, "bin"))
        );
        Assert.True(
            Chocolatey.IsLegacyBundledChocolateyRoot(legacyRoot + Path.DirectorySeparatorChar)
        );
        Assert.True(Chocolatey.IsLegacyBundledChocolateyRoot(legacyRoot.ToUpperInvariant()));
    }

    [Fact]
    public void IsLegacyBundledChocolateyRootMatchesTheBundledWingetUiLocation()
    {
        string legacyRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "WingetUI",
            "choco-cli"
        );

        Assert.True(Chocolatey.IsLegacyBundledChocolateyRoot(legacyRoot));
    }

    [Fact]
    public void IsLegacyBundledChocolateyRootIgnoresSystemAndUnrelatedLocations()
    {
        Assert.False(
            Chocolatey.IsLegacyBundledChocolateyRoot(@"C:\ProgramData\chocolatey")
        );
        Assert.False(Chocolatey.IsLegacyBundledChocolateyRoot(@"D:\Tools\chocolatey"));
        Assert.False(Chocolatey.IsLegacyBundledChocolateyRoot(null));
        Assert.False(Chocolatey.IsLegacyBundledChocolateyRoot(""));
        Assert.False(Chocolatey.IsLegacyBundledChocolateyRoot("   "));
    }

    [Fact]
    public void IsLegacyBundledChocolateyRootResolvesUnexpandedEnvironmentSyntax()
    {
        Assert.True(
            Chocolatey.IsLegacyBundledChocolateyRoot("%LOCALAPPDATA%\\UniGetUI\\Chocolatey")
        );
        Assert.False(
            Chocolatey.IsLegacyBundledChocolateyRoot("%PROGRAMDATA%\\chocolatey")
        );
    }

    private static string LegacyRoot =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "UniGetUI",
            "Chocolatey"
        );

    [Fact]
    public void PlanRemovesStaleUserValueAndLeavesAHealthyProcessValueAlone()
    {
        var plan = Chocolatey.PlanStaleLegacyInstallVariableRemoval(
            LegacyRoot,
            null,
            @"C:\ProgramData\chocolatey"
        );

        Assert.True(plan.RemoveUserValue);
        Assert.False(plan.ReplaceProcessValue);
    }

    [Fact]
    public void PlanFallsBackToTheMachineValueWhenTheProcessValueIsStale()
    {
        var plan = Chocolatey.PlanStaleLegacyInstallVariableRemoval(
            LegacyRoot,
            @"C:\ProgramData\chocolatey",
            LegacyRoot
        );

        Assert.True(plan.RemoveUserValue);
        Assert.True(plan.ReplaceProcessValue);
        Assert.Equal(@"C:\ProgramData\chocolatey", plan.NewProcessValue);
    }

    [Fact]
    public void PlanPrefersASurvivingUserValueOverTheMachineValue()
    {
        var plan = Chocolatey.PlanStaleLegacyInstallVariableRemoval(
            @"D:\Custom\chocolatey",
            @"C:\ProgramData\chocolatey",
            LegacyRoot
        );

        Assert.False(plan.RemoveUserValue);
        Assert.True(plan.ReplaceProcessValue);
        Assert.Equal(@"D:\Custom\chocolatey", plan.NewProcessValue);
    }

    [Fact]
    public void PlanClearsTheProcessValueWhenNoHealthyFallbackRemains()
    {
        var plan = Chocolatey.PlanStaleLegacyInstallVariableRemoval(
            LegacyRoot,
            null,
            LegacyRoot
        );

        Assert.True(plan.RemoveUserValue);
        Assert.True(plan.ReplaceProcessValue);
        Assert.Null(plan.NewProcessValue);
    }

    [Fact]
    public void PlanCleansAnInheritedProcessValueEvenWhenTheUserValueIsAlreadyGone()
    {
        var plan = Chocolatey.PlanStaleLegacyInstallVariableRemoval(null, null, LegacyRoot);

        Assert.False(plan.RemoveUserValue);
        Assert.True(plan.ReplaceProcessValue);
        Assert.Null(plan.NewProcessValue);
    }

    [Fact]
    public void PlanNeverRestoresALegacyMachineValue()
    {
        var plan = Chocolatey.PlanStaleLegacyInstallVariableRemoval(
            LegacyRoot,
            LegacyRoot,
            LegacyRoot
        );

        Assert.True(plan.ReplaceProcessValue);
        Assert.Null(plan.NewProcessValue);
    }

    [Fact]
    public void PlanLeavesUnrelatedValuesUntouched()
    {
        var plan = Chocolatey.PlanStaleLegacyInstallVariableRemoval(
            @"C:\ProgramData\chocolatey",
            @"C:\ProgramData\chocolatey",
            @"C:\ProgramData\chocolatey"
        );

        Assert.False(plan.RemoveUserValue);
        Assert.False(plan.ReplaceProcessValue);
    }

    [Fact]
    public void RemoveStaleLegacyInstallVariableClearsTheUserValueAndRefreshesTheProcessValue()
    {
        string? originalUser = Environment.GetEnvironmentVariable(
            "ChocolateyInstall",
            EnvironmentVariableTarget.User
        );
        string? originalProcess = Environment.GetEnvironmentVariable(
            "ChocolateyInstall",
            EnvironmentVariableTarget.Process
        );
        string? machineValue = Environment.GetEnvironmentVariable(
            "ChocolateyInstall",
            EnvironmentVariableTarget.Machine
        );

        try
        {
            Chocolatey.TEST_ResetInheritedProcessValueSanitation();
            Environment.SetEnvironmentVariable(
                "ChocolateyInstall",
                LegacyRoot,
                EnvironmentVariableTarget.User
            );
            Environment.SetEnvironmentVariable(
                "ChocolateyInstall",
                LegacyRoot,
                EnvironmentVariableTarget.Process
            );

            Chocolatey.RemoveStaleLegacyInstallVariable();

            Assert.Null(
                Environment.GetEnvironmentVariable(
                    "ChocolateyInstall",
                    EnvironmentVariableTarget.User
                )
            );
            Assert.Equal(
                string.IsNullOrWhiteSpace(machineValue) ? null : machineValue,
                Environment.GetEnvironmentVariable(
                    "ChocolateyInstall",
                    EnvironmentVariableTarget.Process
                )
            );
        }
        finally
        {
            Environment.SetEnvironmentVariable(
                "ChocolateyInstall",
                originalUser,
                EnvironmentVariableTarget.User
            );
            Environment.SetEnvironmentVariable(
                "ChocolateyInstall",
                originalProcess,
                EnvironmentVariableTarget.Process
            );
        }
    }

    [Fact]
    public void RemoveStaleLegacyInstallVariableLeavesAReloadedProcessValueAlone()
    {
        string? originalUser = Environment.GetEnvironmentVariable(
            "ChocolateyInstall",
            EnvironmentVariableTarget.User
        );
        string? originalProcess = Environment.GetEnvironmentVariable(
            "ChocolateyInstall",
            EnvironmentVariableTarget.Process
        );

        try
        {
            Chocolatey.TEST_ResetInheritedProcessValueSanitation();
            Environment.SetEnvironmentVariable(
                "ChocolateyInstall",
                LegacyRoot,
                EnvironmentVariableTarget.User
            );
            Environment.SetEnvironmentVariable(
                "ChocolateyInstall",
                LegacyRoot,
                EnvironmentVariableTarget.Process
            );

            Chocolatey.RemoveStaleLegacyInstallVariable();

            Environment.SetEnvironmentVariable(
                "ChocolateyInstall",
                LegacyRoot,
                EnvironmentVariableTarget.Process
            );

            Chocolatey.RemoveStaleLegacyInstallVariable();

            Assert.Equal(
                LegacyRoot,
                Environment.GetEnvironmentVariable(
                    "ChocolateyInstall",
                    EnvironmentVariableTarget.Process
                )
            );
        }
        finally
        {
            Environment.SetEnvironmentVariable(
                "ChocolateyInstall",
                originalUser,
                EnvironmentVariableTarget.User
            );
            Environment.SetEnvironmentVariable(
                "ChocolateyInstall",
                originalProcess,
                EnvironmentVariableTarget.Process
            );
        }
    }

    [Fact]
    public void SearchesALocalFolderSourceReportedByChocoSourceList()
    {
        using var feed = new LocalNuGetFeedBuilder();
        feed.WritePackage("Contoso.Internal", "1.0.0");
        feed.WritePackage("Contoso.Internal", "2.0.0");

        var helper = Assert.IsType<ChocolateySourceHelper>(new Chocolatey().SourcesHelper);
        var source = Assert.Single(
            helper.ParseSources(
                [
                    $"internal feed - {feed.Directory} | Priority 0|Bypass Proxy - false|"
                        + "Self-Service - false|Admin Only - false.",
                ]
            )
        );

        Assert.True(source.Url.IsFile);
        Assert.Equal(feed.Directory, source.Url.LocalPath);

        var manager = new LocalSourceChocolatey([source]);
        var found = manager.FindLocalPackages("contoso");

        Assert.Equal("Contoso.Internal", Assert.Single(found).Id);
        Assert.Equal("2.0.0", found[0].VersionString);
        Assert.Same(source, found[0].Source);
    }

    private sealed class LocalSourceChocolatey : Chocolatey
    {
        public LocalSourceChocolatey(IReadOnlyList<IManagerSource> sources)
        {
            SourcesHelper = new StubSourceHelper(this, sources);
        }

        public IReadOnlyList<Package> FindLocalPackages(string query) =>
            FindPackages_UnSafe(query);
    }

    private sealed class StubSourceHelper(
        IPackageManager manager,
        IReadOnlyList<IManagerSource> sources
    ) : BaseSourceHelper(manager)
    {
        public override IReadOnlyList<IManagerSource> GetSources() => sources;

        public override string[] GetAddSourceParameters(IManagerSource source) => [];

        public override string[] GetRemoveSourceParameters(IManagerSource source) => [];

        protected override OperationVeredict _getAddSourceOperationVeredict(
            IManagerSource source,
            int ReturnCode,
            string[] Output
        ) => OperationVeredict.Success;

        protected override OperationVeredict _getRemoveSourceOperationVeredict(
            IManagerSource source,
            int ReturnCode,
            string[] Output
        ) => OperationVeredict.Success;

        protected override IReadOnlyList<IManagerSource> GetSources_UnSafe() => sources;
    }

    private static string[] ReadFixtureLines(string relativePath)
    {
        return PackageEngineFixtureFiles.ReadAllText(relativePath).Replace("\r\n", "\n").Split('\n');
    }

    private sealed class ListingChocolatey : Chocolatey
    {
        public IReadOnlyList<Package> ListInstalled() => _getInstalledPackages_UnSafe();

        public IReadOnlyList<Package> ListUpdates() => GetAvailableUpdates_UnSafe();
    }

    [Fact]
    public void MalformedUpdateRowsKeepOtherRowsNormallyButFailListingOnly()
    {
        var manager = new Chocolatey();
        string[] output = ["first|1.0|2.0|false", "broken|1.0", "last|1.0|2.0|false"];
        List<Exception> failures = [];

        using (PackageListingScope.TrackFailures(failures.Add))
            Assert.Equal(["first", "last"], manager.ParseAvailableUpdates(output).Select(package => package.Id));
        Assert.IsType<InvalidDataException>(Assert.Single(failures));

        using var scope = PackageListingScope.EnterListingOnly();
        Assert.Throws<InvalidDataException>(() => manager.ParseAvailableUpdates(output));
    }

    private ListingChocolatey ChocolateyRunning(int exitCode, string stderr, params string[] stdout) =>
        new()
        {
            Status = new ManagerStatus
            {
                Found = true,
                ExecutablePath = FailingCommandScript.Create(_testRoot, exitCode, stderr, stdout),
                ExecutableCallArgs = "",
            },
        };

    [Fact]
    public void AFailingChocoListingIsAFailedListingRatherThanAnEmptyOne()
    {
        var choco = ChocolateyRunning(1, "choco is broken", "git 2.45.0", "git|2.45.0|2.46.0|false");

        Assert.Equal("git", Assert.Single(choco.ListInstalled()).Id);
        Assert.Equal("git", Assert.Single(choco.ListUpdates()).Id);
        using var scope = PackageListingScope.EnterListingOnly();
        Assert.Contains("choco is broken", Assert.Throws<InvalidOperationException>(choco.ListInstalled).Message);
        Assert.Throws<InvalidOperationException>(choco.ListUpdates);
    }

    [Fact]
    public void ChocoEnhancedExitCodeTwoIsASuccessfulListing()
    {
        var choco = ChocolateyRunning(2, "");

        Assert.Empty(choco.ListInstalled());
        Assert.Empty(choco.ListUpdates());
    }
}
#endif
