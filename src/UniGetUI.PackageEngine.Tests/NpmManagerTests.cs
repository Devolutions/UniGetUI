using System.Text.Json.Nodes;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.NpmManager;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Structs;
using UniGetUI.PackageEngine.Tests.Infrastructure.Assertions;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;
using UniGetUI.PackageEngine.Tests.Infrastructure.Helpers;

namespace UniGetUI.PackageEngine.Tests;

public sealed class NpmManagerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MalformedListingRecordsKeepOtherRowsNormallyButFailListingOnly(bool updates)
    {
        var manager = new Npm();
        string output = updates
            ? """{"first":{"current":"1.0","latest":"2.0"},"bad":17,"last":{"current":"1.0","latest":"2.0"}}"""
            : """{"dependencies":{"first":{"version":"1.0"},"bad":17,"last":{"version":"1.0"}}}""";
        IReadOnlyList<Package> Parse() => updates
            ? Npm.ParseAvailableUpdatesOutput(output, manager.DefaultSource, manager, new(PackageScope.Global))
            : Npm.ParseInstalledPackagesOutput(output, manager.DefaultSource, manager, new(PackageScope.Global));
        List<Exception> failures = [];

        using (PackageListingScope.TrackFailures(failures.Add))
            Assert.Equal(["first", "last"], Parse().Select(package => package.Id));
        Assert.IsAssignableFrom<InvalidOperationException>(Assert.Single(failures));

        using var scope = PackageListingScope.EnterListingOnly();
        Assert.Throws<InvalidOperationException>(Parse);
    }

    [Theory]
    [InlineData(false, "{")]
    [InlineData(true, "{")]
    [InlineData(false, "[]")]
    [InlineData(true, "[]")]
    public void InvalidListingJsonIsReportedWithoutThrowingNormally(bool updates, string output)
    {
        var manager = new Npm();
        IReadOnlyList<Package> Parse() => updates
            ? Npm.ParseAvailableUpdatesOutput(output, manager.DefaultSource, manager, new(PackageScope.Global))
            : Npm.ParseInstalledPackagesOutput(output, manager.DefaultSource, manager, new(PackageScope.Global));
        List<Exception> failures = [];

        using (PackageListingScope.TrackFailures(failures.Add))
            Assert.Empty(Parse());
        Assert.IsAssignableFrom<System.Text.Json.JsonException>(Assert.Single(failures));

        using var scope = PackageListingScope.EnterListingOnly();
        Assert.ThrowsAny<System.Text.Json.JsonException>(Parse);
    }

    [Fact]
    public void ParseSearchOutputParsesJsonArrayAfterWarningPrefix()
    {
        var manager = new Npm();

        var packages = Npm.ParseSearchOutput(
            File.ReadAllText(PackageEngineFixtureFiles.GetPath(Path.Combine("Npm", "search-array-with-warning.txt"))),
            manager.DefaultSource,
            manager
        );

        var packageList = packages.ToArray();
        Assert.Equal(2, packageList.Length);
        PackageAssert.BelongsTo(packageList[0], manager, manager.DefaultSource);
        Assert.Equal("left-pad", packageList[0].Id);
        Assert.Equal("1.3.0", packageList[0].VersionString);
        PackageAssert.BelongsTo(packageList[1], manager, manager.DefaultSource);
        Assert.Equal("@types/node", packageList[1].Id);
        Assert.Equal("24.0.0", packageList[1].VersionString);
    }

    [Fact]
    public void ParseSearchOutputFallsBackToNdjsonAndSkipsInvalidEntries()
    {
        var manager = new Npm();

        var packages = Npm.ParseSearchOutput(
            File.ReadAllText(PackageEngineFixtureFiles.GetPath(Path.Combine("Npm", "search-ndjson.txt"))),
            manager.DefaultSource,
            manager
        );

        var packageList = packages.ToArray();
        Assert.Equal(2, packageList.Length);
        Assert.Equal("chalk", packageList[0].Id);
        Assert.Equal("5.4.1", packageList[0].VersionString);
        Assert.Equal("npm-check-updates", packageList[1].Id);
        Assert.Equal("17.1.1", packageList[1].VersionString);
    }

    [Fact]
    public void ParseAvailableUpdatesOutputCreatesPackagesWithRequestedScope()
    {
        var manager = new Npm();

        var packages = Npm.ParseAvailableUpdatesOutput(
            File.ReadAllText(PackageEngineFixtureFiles.GetPath(Path.Combine("Npm", "outdated.json"))),
            manager.DefaultSource,
            manager,
            new OverridenInstallationOptions(PackageScope.Global)
        );

        var package = Assert.Single(packages);
        PackageAssert.BelongsTo(package, manager, manager.DefaultSource);
        Assert.Equal("npm", package.Id);
        Assert.Equal("10.9.0", package.VersionString);
        Assert.Equal("11.0.0", package.NewVersionString);
        Assert.Equal(PackageScope.Global, package.OverridenOptions.Scope);
    }

    [Fact]
    public void ParseInstalledPackagesOutputCreatesPackagesWithRequestedScope()
    {
        var manager = new Npm();

        var packages = Npm.ParseInstalledPackagesOutput(
            File.ReadAllText(PackageEngineFixtureFiles.GetPath(Path.Combine("Npm", "installed.json"))),
            manager.DefaultSource,
            manager,
            new OverridenInstallationOptions(PackageScope.Local)
        );

        var package = Assert.Single(packages);
        PackageAssert.BelongsTo(package, manager, manager.DefaultSource);
        Assert.Equal("rimraf", package.Id);
        Assert.Equal("6.0.1", package.VersionString);
        Assert.Equal(PackageScope.Local, package.OverridenOptions.Scope);
    }

    [Fact]
    public void OperationHelperBuildsInstallParametersFromOptions()
    {
        var manager = new Npm();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("contoso-tool")
            .WithVersion("1.0.0")
            .Build();
        var options = new InstallOptions
        {
            Version = "2.0.0",
            InstallationScope = PackageScope.Global,
            PreRelease = true,
        };
        options.CustomParameters_Install.Add("--foreground-scripts");

        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Install);

        Assert.Equal(
            [
                "install",
                "contoso-tool@2.0.0",
                "--global",
                "--include",
                "dev",
                "--foreground-scripts",
            ],
            parameters
        );
    }

    private static readonly string[] GlobalBlockedFridaOutput =
    [
        "changed 41 packages in 3s",
        "npm warn install-scripts 1 package had install scripts blocked because they are not covered by allowScripts:",
        "npm warn install-scripts   frida@17.30.0 (install: node scripts/install.js)",
        "npm warn install-scripts",
        "npm warn install-scripts Run `npm install -g --allow-scripts=frida` to allow these scripts once, or `npm config set allow-scripts=frida --location=user` to allow them for all global installs.",
    ];

    private static readonly string[] LocalBlockedFridaOutput =
    [
        "added 1 package, and audited 43 packages in 2s",
        "npm warn install-scripts 1 package had install scripts blocked because they are not covered by allowScripts:",
        "npm warn install-scripts   frida@17.30.0 (install: node scripts/install.js)",
        "npm warn install-scripts",
        "npm warn install-scripts Run `npm install-scripts ls` to review, or `npm install-scripts approve <pkg>` to allow.",
    ];

    private static readonly InstallOptions GlobalOptions = new() { InstallationScope = PackageScope.Global };
    private static readonly InstallOptions LocalOptions = new() { InstallationScope = PackageScope.Local };

    [Theory]
    [InlineData(OperationType.Install)]
    [InlineData(OperationType.Update)]
    public void OperationHelperFailsWhenInstallScriptsWereBlocked(OperationType operation)
    {
        var manager = new Npm();
        var package = new PackageBuilder().WithManager(manager).WithId("frida").Build();

        var result = manager.OperationHelper.GetResult(package, operation, GlobalBlockedFridaOutput, 0, GlobalOptions);

        Assert.Equal(OperationVeredict.Failure, result);
        Assert.True(
            manager.OperationHelper.FailedOperationChangedPackage(package, operation, GlobalBlockedFridaOutput, 0, GlobalOptions)
        );
        Assert.Contains(
            "frida",
            manager.OperationHelper.GetFailureExplanation(package, operation, GlobalBlockedFridaOutput, 0, GlobalOptions)
        );
    }

    [Fact]
    public void OperationHelperFailsWhenScopeIsUnknown()
    {
        var manager = new Npm();
        var package = new PackageBuilder().WithManager(manager).WithId("contoso-tool").Build();

        var result = manager.OperationHelper.GetResult(package, OperationType.Install, LocalBlockedFridaOutput, 0);

        Assert.Equal(OperationVeredict.Failure, result);
    }

    [Fact]
    public void OperationHelperSucceedsWithoutBlockedInstallScripts()
    {
        var manager = new Npm();
        var package = new PackageBuilder().WithManager(manager).WithId("contoso-tool").Build();
        string[] unrelatedWarnings =
        [
            "npm warn install-scripts .npmrc: ignoring unparseable entry \"???\"",
            "npm warn install-scripts .npmrc allow-scripts setting is being ignored because --allow-scripts was passed on the command line",
            "added 1 package in 2s",
        ];

        var install = manager.OperationHelper.GetResult(package, OperationType.Install, unrelatedWarnings, 0, GlobalOptions);
        var uninstall = manager.OperationHelper.GetResult(
            package,
            OperationType.Uninstall,
            GlobalBlockedFridaOutput,
            0,
            GlobalOptions
        );

        Assert.Equal(OperationVeredict.Success, install);
        Assert.Equal(OperationVeredict.Success, uninstall);
        Assert.False(
            manager.OperationHelper.FailedOperationChangedPackage(package, OperationType.Install, GlobalBlockedFridaOutput, 1, GlobalOptions)
        );
        Assert.Null(manager.OperationHelper.GetFailureExplanation(package, OperationType.Install, unrelatedWarnings, 0, GlobalOptions));
    }

    [Theory]
    [InlineData(OperationType.Install)]
    [InlineData(OperationType.Update)]
    public void OperationHelperSucceedsWhenInstallScriptsWereOnlyReportedAsUnreviewed(OperationType operation)
    {
        var manager = new Npm();
        var package = new PackageBuilder().WithManager(manager).WithId("@bitwarden/cli").Build();
        // npm 11.21.3, which runs the scripts it lists here
        string[] output =
        [
            "added 217 packages in 34s",
            "npm warn install-scripts 1 package has install scripts not yet covered by allowScripts:",
            "npm warn install-scripts   core-js@3.51.0 (postinstall: node -e \"try{require('./postinstall')}catch(e){}\")",
            "npm warn install-scripts",
            "npm warn install-scripts Run `npm install-scripts ls` to review, or `npm install-scripts approve <pkg>` to allow.",
        ];

        var result = manager.OperationHelper.GetResult(package, operation, output, 0, GlobalOptions);

        Assert.Equal(OperationVeredict.Success, result);
        Assert.False(manager.OperationHelper.FailedOperationChangedPackage(package, operation, output, 0, GlobalOptions));
        Assert.Null(manager.OperationHelper.GetFailureExplanation(package, operation, output, 0, GlobalOptions));
        Assert.Equal(
            OperationVeredict.Failure,
            manager.OperationHelper.GetResult(package, operation, output, 1, GlobalOptions)
        );
    }

    [Fact]
    public void OperationHelperFailsWhenOnlyTheHeaderCanBeRead()
    {
        var manager = new Npm();
        var package = new PackageBuilder().WithManager(manager).WithId("frida").Build();
        string[] output =
        [
            "npm warn install-scripts 1 package had install scripts blocked because they are not covered by allowScripts:",
            "npm warn install-scripts   - frida, version 17.30.0",
        ];

        var result = manager.OperationHelper.GetResult(package, OperationType.Install, output, 0, LocalOptions);

        Assert.Equal(OperationVeredict.Failure, result);
    }

    [Fact]
    public void OperationHelperFailsOnEntriesUnderARewordedHeader()
    {
        var manager = new Npm();
        var package = new PackageBuilder().WithManager(manager).WithId("frida").Build();
        string[] output =
        [
            "npm warn install-scripts 1 package has unapproved install scripts:",
            "npm warn install-scripts   frida@17.30.0 (install: node scripts/install.js)",
        ];

        var result = manager.OperationHelper.GetResult(package, OperationType.Install, output, 0, GlobalOptions);

        Assert.Equal(OperationVeredict.Failure, result);
    }

    [Fact]
    public void OperationHelperReadsBlockedScriptsFromJsonOutput()
    {
        var manager = new Npm();
        var package = new PackageBuilder().WithManager(manager).WithId("frida").Build();
        string[] output =
        [
            "{",
            "\"add\": [",
            "{",
            "\"name\": \"frida\",",
            "\"version\": \"17.30.0\",",
            "\"path\": \"C:\\\\npm\\\\node_modules\\\\frida\"",
            "}",
            "],",
            "\"added\": 41,",
            "\"unreviewedScripts\": [",
            "{",
            "\"name\": \"frida\",",
            "\"version\": \"17.30.0\",",
            "\"path\": \"C:\\\\npm\\\\node_modules\\\\frida\",",
            "\"scripts\": {",
            "\"install\": \"node scripts/install.js\"",
            "}",
            "}",
            "]",
            "}",
        ];

        var result = manager.OperationHelper.GetResult(package, OperationType.Install, output, 0, GlobalOptions);

        Assert.Equal(OperationVeredict.Failure, result);
        Assert.Contains(
            "frida",
            manager.OperationHelper.GetFailureExplanation(package, OperationType.Install, output, 0, GlobalOptions)
        );
    }

    [Fact]
    public void OperationHelperIgnoresBlockedScriptsOfUnrelatedLocalPackages()
    {
        string project = CreateLocalProject();
        var previousStart = NpmPkgOperationHelper.LocalProjectSearchStart;
        NpmPkgOperationHelper.LocalProjectSearchStart = () => project;
        try
        {
            var manager = new Npm();
            var unrelated = new PackageBuilder().WithManager(manager).WithId("is-number").Build();
            var dependent = new PackageBuilder().WithManager(manager).WithId("rea-agents").Build();
            var blocked = new PackageBuilder().WithManager(manager).WithId("frida").Build();
            var missing = new PackageBuilder().WithManager(manager).WithId("not-in-lockfile").Build();
            var linked = new PackageBuilder().WithManager(manager).WithId("subpkg").Build();
            var brokenLink = new PackageBuilder().WithManager(manager).WithId("dangling").Build();

            Assert.Equal(
                OperationVeredict.Failure,
                manager.OperationHelper.GetResult(linked, OperationType.Install, LocalBlockedFridaOutput, 0, LocalOptions)
            );
            Assert.Equal(
                OperationVeredict.Failure,
                manager.OperationHelper.GetResult(brokenLink, OperationType.Install, LocalBlockedFridaOutput, 0, LocalOptions)
            );

            Assert.Equal(
                OperationVeredict.Success,
                manager.OperationHelper.GetResult(unrelated, OperationType.Install, LocalBlockedFridaOutput, 0, LocalOptions)
            );
            Assert.False(
                manager.OperationHelper.FailedOperationChangedPackage(unrelated, OperationType.Install, LocalBlockedFridaOutput, 0, LocalOptions)
            );
            Assert.Equal(
                OperationVeredict.Failure,
                manager.OperationHelper.GetResult(dependent, OperationType.Update, LocalBlockedFridaOutput, 0, LocalOptions)
            );
            Assert.Equal(
                OperationVeredict.Failure,
                manager.OperationHelper.GetResult(blocked, OperationType.Install, LocalBlockedFridaOutput, 0, LocalOptions)
            );
            Assert.Equal(
                OperationVeredict.Failure,
                manager.OperationHelper.GetResult(missing, OperationType.Install, LocalBlockedFridaOutput, 0, LocalOptions)
            );
        }
        finally
        {
            NpmPkgOperationHelper.LocalProjectSearchStart = previousStart;
            Directory.Delete(project, recursive: true);
        }
    }

    [Theory]
    [InlineData("--silent")]
    [InlineData("-s")]
    [InlineData("--loglevel=error")]
    [InlineData("--loglevel", "silent")]
    public void OperationHelperAsksNpmToFailWhenWarningsAreSilenced(params string[] customParameters)
    {
        var manager = new Npm();
        var package = new PackageBuilder().WithManager(manager).WithId("frida").WithVersion("17.30.0").Build();
        var options = new InstallOptions { InstallationScope = PackageScope.Global };
        options.CustomParameters_Install.AddRange(customParameters);

        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Install);

        Assert.Equal(["install", "frida@17.30.0", "--global", "--strict-allow-scripts", .. customParameters], parameters);
    }

    [Fact]
    public void OperationHelperLeavesStrictModeToTheUser()
    {
        var manager = new Npm();
        var package = new PackageBuilder().WithManager(manager).WithId("frida").WithVersion("17.30.0").Build();
        var silenced = new InstallOptions { InstallationScope = PackageScope.Global };
        silenced.CustomParameters_Install.AddRange(["--silent", "--strict-allow-scripts=false"]);
        var uninstall = new InstallOptions { InstallationScope = PackageScope.Global };
        uninstall.CustomParameters_Uninstall.Add("--silent");

        Assert.DoesNotContain(
            "--strict-allow-scripts",
            manager.OperationHelper.GetParameters(package, GlobalOptions, OperationType.Install)
        );
        Assert.Equal(
            ["install", "frida@17.30.0", "--global", "--silent", "--strict-allow-scripts=false"],
            manager.OperationHelper.GetParameters(package, silenced, OperationType.Install)
        );
        Assert.DoesNotContain(
            "--strict-allow-scripts",
            manager.OperationHelper.GetParameters(package, uninstall, OperationType.Uninstall)
        );
    }

    private static string CreateLocalProject()
    {
        string project = Path.Combine(Path.GetTempPath(), "UniGetUI-npm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(project, "node_modules"));
        File.WriteAllText(Path.Combine(project, "package.json"), "{\"name\":\"localproj\",\"version\":\"1.0.0\"}");
        File.WriteAllText(
            Path.Combine(project, "node_modules", ".package-lock.json"),
            """
            {
              "name": "localproj",
              "lockfileVersion": 3,
              "packages": {
                "node_modules/rea-agents": {
                  "version": "7.0.0",
                  "dependencies": { "frida": "^17.0.0", "@scope/helper": "^1.0.0" }
                },
                "node_modules/rea-agents/node_modules/@scope/helper": { "version": "1.2.0" },
                "node_modules/frida": {
                  "version": "17.30.0",
                  "hasInstallScript": true,
                  "dependencies": { "bindings": "^1.5.0" }
                },
                "node_modules/bindings": { "version": "1.5.0" },
                "node_modules/is-number": { "version": "7.0.0" },
                "node_modules/subpkg": { "resolved": "sub", "link": true },
                "sub": { "name": "subpkg", "version": "2.0.0", "dependencies": { "frida": "17.30.0" } },
                "node_modules/dangling": { "resolved": "gone", "link": true }
              }
            }
            """
        );
        return project;
    }

    [Fact]
    public void OperationHelperLetsPackageScopeOverrideUpdateScope()
    {
        var manager = new Npm();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("contoso-tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .WithOptions(new OverridenInstallationOptions(PackageScope.Global))
            .Build();
        var options = new InstallOptions
        {
            InstallationScope = PackageScope.Local,
        };
        options.CustomParameters_Update.Add("--audit");

        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Update);

        Assert.Equal(
            [
                "install",
                "contoso-tool@3.0.0",
                "--global",
                "--audit",
            ],
            parameters
        );
    }

    [Fact]
    public void OperationHelperReconstructsAliasSyntaxForUpdate()
    {
        // `npm outdated --json` reports npm-aliased dependencies (package.json entries like
        // "eslint-v9": "npm:eslint@^9.39.4") with this exact "localName:targetName@targetRange"
        // shape as the package id -- see Npm.ParseAvailableUpdatesOutput.
        var manager = new Npm();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("eslint-v9:eslint@^9.39.4")
            .WithVersion("9.39.4")
            .WithNewVersion("10.6.0")
            .Build();
        var options = new InstallOptions();

        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Update);

        Assert.Equal(
            [
                "install",
                "eslint-v9@npm:eslint@10.6.0",
            ],
            parameters
        );
    }

    [Fact]
    public void OperationHelperReconstructsAliasSyntaxForScopedTarget()
    {
        // The alias target itself can be scoped (e.g. "npm:@babel/core@^7.20.0"), which contains
        // its own '@'. Splitting on the *last* '@' must still separate the scoped target name
        // from the version, not the scope prefix from the rest of the name.
        var manager = new Npm();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("babel-core-legacy:@babel/core@^7.20.0")
            .WithVersion("7.20.0")
            .WithNewVersion("7.28.0")
            .Build();
        var options = new InstallOptions();

        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Update);

        Assert.Equal(
            [
                "install",
                "babel-core-legacy@npm:@babel/core@7.28.0",
            ],
            parameters
        );
    }

    [Fact]
    public void OperationHelperUsesLocalNameForAliasUninstall()
    {
        var manager = new Npm();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("eslint-v9:eslint@^9.39.4")
            .WithVersion("9.39.4")
            .Build();
        var options = new InstallOptions();

        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Uninstall);

        Assert.Equal(["uninstall", "eslint-v9"], parameters);
    }

    [Fact]
    public void OperationHelperLeavesOrdinaryPackageIdsUntouched()
    {
        // Sanity check: ordinary (non-aliased) package ids never contain a colon, so the alias
        // path must not be reachable for them.
        var manager = new Npm();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("contoso-tool")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        var options = new InstallOptions();

        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Update);

        Assert.Equal(
            ["install", "contoso-tool@2.0.0"],
            parameters
        );
    }

    [Fact]
    public void DetailsHelperUsesAliasLocalNameForInstallLocation()
    {
        var manager = new Npm();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("eslint-v9:eslint@^9.39.4")
            .WithVersion("9.39.4")
            .WithOptions(new OverridenInstallationOptions(PackageScope.Local))
            .Build();
        string expectedLocation = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "node_modules",
            "eslint-v9"
        );
        bool existed = Directory.Exists(expectedLocation);
        Directory.CreateDirectory(expectedLocation);

        try
        {
            var location = manager.DetailsHelper.GetInstallLocation(package);

            Assert.Equal(expectedLocation, location);
        }
        finally
        {
            if (!existed)
            {
                Directory.Delete(expectedLocation, recursive: true);
            }
        }
    }

    [Fact]
    public void OperationHelperReturnsSuccessOnlyForZeroExitCode()
    {
        var manager = new Npm();
        var package = new PackageBuilder().WithManager(manager).Build();

        var success = manager.OperationHelper.GetResult(package, OperationType.Install, [], 0);
        var failure = manager.OperationHelper.GetResult(package, OperationType.Install, [], 1);

        Assert.Equal(OperationVeredict.Success, success);
        Assert.Equal(OperationVeredict.Failure, failure);
    }

    [Theory]
    [InlineData(0, "", false)]
    [InlineData(1, "{\"typescript\":{\"current\":\"5.2.0\",\"wanted\":\"5.3.0\",\"latest\":\"5.3.0\"}}", false)]
    [InlineData(1, "{\"dependencies\":{},\"error\":{\"code\":\"ELSPROBLEMS\",\"summary\":\"extraneous: x\"}}", false)]
    [InlineData(1, "", true)]
    [InlineData(1, "npm ERR! code EACCES", true)]
    [InlineData(1, "[]", true)]
    [InlineData(1, "{\"error\":{\"code\":\"ENOENT\",\"summary\":\"no such file or directory\"}}", true)]
    public void OnlyNpmsOwnNonzeroResultsAreSuccessfulListings(int exitCode, string output, bool failed)
    {
        Assert.Equal(failed, Npm.IsListingFailure(exitCode, output, PackageScope.Local));
    }

    // What `npm list --json --global` and `npm outdated --json --global` print, exiting 1, when
    // the global prefix folder (%APPDATA%\npm on Windows) does not exist. A missing path inside
    // its node_modules folder is still a failed listing.
    [Theory]
    [InlineData(@"C:\Users\user\AppData\Roaming\npm", PackageScope.Global, false)]
    [InlineData(@"C:\Users\user\AppData\Roaming\npm", PackageScope.Local, true)]
    [InlineData(@"C:\Users\user\AppData\Roaming\npm\node_modules\typescript", PackageScope.Global, true)]
    public void MissingGlobalPrefixFolderIsAnEmptyGlobalListing(string path, string scope, bool failed)
    {
        string output = new JsonObject
        {
            ["error"] = new JsonObject
            {
                ["code"] = "ENOENT",
                ["summary"] = $"ENOENT: no such file or directory, lstat '{path}'",
                ["detail"] = "This is related to npm not being able to find a file.",
            },
        }.ToJsonString();

        Assert.Equal(failed, Npm.IsListingFailure(1, output, scope));
    }
}
