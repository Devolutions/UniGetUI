#if WINDOWS
using System.Diagnostics;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Classes.Manager.ManagerHelpers;
using UniGetUI.PackageEngine.Classes.Manager.Providers;
using UniGetUI.PackageEngine.ManagerClasses.Classes;
using UniGetUI.PackageEngine.Managers.PowerShellManager;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Tests;

public sealed class PowerShellManagerTests
{
    [Fact]
    public void UnresolvedRepositoriesReportFailureUntilTheirSourceIsLoaded()
    {
        var manager = new TestPowerShell([]);
        var placeholder = manager.SourcesHelper.Factory.GetSourceOrDefault("PSGallery");
        var logger = manager.TaskLogger.CreateNew(LoggableTaskType.ListUpdates);
        List<Exception> failures = [];
        using var tracking = PackageListingScope.TrackFailures(failures.Add);
        using var listingOnly = PackageListingScope.EnterListingOnly();

        // An empty batch keeps this test offline even if the placeholder guard is removed.
        Assert.Empty(manager.GetAvailableUpdatesFromSource(placeholder, [], false, logger, out int errors));
        logger.Close(errors);

        Assert.Equal(1, errors);
        var failure = Assert.IsType<ListingSourceUnavailableException>(Assert.Single(failures));
        Assert.Equal("PSGallery", failure.SourceName);
        Assert.Contains("unresolved repository PSGallery", failure.Message);
        Assert.Contains(logger.AsColoredString(), line => line.Contains("unresolved repository PSGallery"));

        placeholder = manager.SourcesHelper.Factory.GetSourceOrDefault("PSGallery");
        manager.TestSourceHelper.Sources = [manager.Properties.DefaultSource];
        logger = manager.TaskLogger.CreateNew(LoggableTaskType.ListUpdates);
        Assert.Empty(manager.GetAvailableUpdatesFromSource(
            placeholder,
            [],
            false,
            logger,
            out errors
        ));
        logger.Close(errors);

        Assert.Equal(0, errors);
        Assert.Single(manager.SourcesHelper.Factory.GetAvailableSources());
        Assert.False(manager.SourcesHelper.Factory.IsPlaceholder(placeholder));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task SourceListingReportsCaughtRepositoryErrors(bool emitError, bool empty)
    {
        string command =
            "function Get-PSRepository {"
            + (emitError ? " try { throw 'unreadable repository configuration' } catch { Write-Warning $_ };" : "")
            + (empty || emitError ? "" : " [pscustomobject]@{Name='PSGallery';SourceLocation='https://www.powershellgallery.com/api/v2'};")
            + " };" + PowerShellSourceHelper.SourceListingCommand;

        var result = await RunPreparedPowerShell(command);

        Assert.Equal(emitError ? 1 : 0, result.ExitCode);
        if (emitError)
            Assert.Contains("unreadable repository configuration", result.Error);
        else
            Assert.Equal("", result.Error);
        var helper = Assert.IsType<PowerShellSourceHelper>(new PowerShell().SourcesHelper);
        var sources = helper.ParseSources(result.Output.Split('\n'));
        if (empty || emitError)
            Assert.Empty(sources);
        else
            Assert.Equal("https://www.powershellgallery.com/api/v2", Assert.Single(sources).Url.ToString());
    }

    [Fact]
    public async Task SourceListingKeepsNonAsciiRepositoryNames()
    {
        // Read as UTF-8, as the source helper reads it: the policy is asked about these names.
        string command =
            "function Get-PSRepository {"
            + " [pscustomobject]@{Name='D\u00e9p\u00f4t-\u00c9quipe';SourceLocation='https://example.invalid/nuget'}"
            + " };" + PowerShellSourceHelper.SourceListingCommand;

        var result = await RunPreparedPowerShell(command, outputEncoding: System.Text.Encoding.UTF8);

        Assert.Equal(0, result.ExitCode);
        var helper = Assert.IsType<PowerShellSourceHelper>(new PowerShell().SourcesHelper);
        Assert.Equal("D\u00e9p\u00f4t-\u00c9quipe", Assert.Single(helper.ParseSources(result.Output.Split('\n'))).Name);
    }

    [Fact]
    public async Task SourceListingReadsUriFromPowerShellGetThreeRepositoryObjects()
    {
        string command =
            "function Get-PSRepository {"
            + " [pscustomobject]@{Name='PSGallery';Uri=[uri]'https://www.powershellgallery.com/api/v2'}"
            + " }; function Get-PSResourceRepository { throw 'wrong repository store was queried' };"
            + PowerShellSourceHelper.SourceListingCommand;

        var result = await RunPreparedPowerShell(command);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("", result.Error);
        var helper = Assert.IsType<PowerShellSourceHelper>(new PowerShell().SourcesHelper);
        var source = Assert.Single(helper.ParseSources(result.Output.Split('\n')));
        Assert.Equal("PSGallery", source.Name);
        Assert.Equal("https://www.powershellgallery.com/api/v2", source.Url.ToString());
    }

    [Fact]
    public void ThePolicyIsAskedAboutEveryRepositoryEvenOneWhoseLocationIsNotAUrl()
    {
        // Update-Module may update from any registered repository, whatever its location says.
        string[] table =
        [
            "Name       SourceLocation",
            "----       --------------",
            "PSGallery  https://www.powershellgallery.com/api/v2",
            "Internal   not a url",
        ];

        Assert.Equal(
            [
                new LocalCommandSource("PSGallery", "https://www.powershellgallery.com/api/v2"),
                new LocalCommandSource("Internal", "not a url"),
            ],
            PowerShellSourceHelper.ParseConfiguredSources(table));
        // The sources shown keep only those with a location that is a URL.
        var helper = Assert.IsType<PowerShellSourceHelper>(new PowerShell().SourcesHelper);
        Assert.Equal("PSGallery", Assert.Single(helper.ParseSources(table)).Name);
    }

    [Fact]
    public void ARepositoryWhoseNameCannotBeReadFailsThePolicyListing()
    {
        string[] table =
        [
            "Name                 SourceLocation",
            "----                 --------------",
            "                     https://example.invalid/nuget",
        ];

        Assert.Throws<InvalidDataException>(() => PowerShellSourceHelper.ParseConfiguredSources(table));
    }

    private sealed class TestPowerShell : PowerShell
    {
        public TestPowerShell(IReadOnlyList<IManagerSource> sources)
        {
            TestSourceHelper = new TestPowerShellSourceHelper(this, sources);
            SourcesHelper = TestSourceHelper;
        }

        public TestPowerShellSourceHelper TestSourceHelper { get; }
    }

    private sealed class TestPowerShellSourceHelper(
        PowerShell manager,
        IReadOnlyList<IManagerSource> sources
    ) : BaseSourceHelper(manager)
    {
        public IReadOnlyList<IManagerSource> Sources { get; set; } = sources;

        public override string[] GetAddSourceParameters(IManagerSource source) => [];

        public override string[] GetRemoveSourceParameters(IManagerSource source) => [];

        protected override OperationVeredict _getAddSourceOperationVeredict(
            IManagerSource source,
            int ReturnCode,
            string[] Output
        ) => ReturnCode == 0 ? OperationVeredict.Success : OperationVeredict.Failure;

        protected override OperationVeredict _getRemoveSourceOperationVeredict(
            IManagerSource source,
            int ReturnCode,
            string[] Output
        ) => ReturnCode == 0 ? OperationVeredict.Success : OperationVeredict.Failure;

        protected override IReadOnlyList<IManagerSource> GetSources_UnSafe() => Sources;
    }

    [Theory]
    [InlineData("TEMP", "TMP")]
    [InlineData("TMP", "TEMP")]
    public void ProcessEnvironmentReplacesOnlyInheritedSystemTemp(string inherited, string custom)
    {
        string systemTemp = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
        string customTemp = @"D:\Custom Temp";
        var environment = new Dictionary<string, string?>
        {
            [inherited] = systemTemp.ToUpperInvariant() + @"\",
            [custom] = customTemp,
        };

        new PowerShell().PrepareProcessEnvironment(environment);

        Assert.Equal(
            Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp"),
            environment[inherited]
        );
        Assert.Equal(customTemp, environment[custom]);
    }

    [Fact]
    public async Task PreparedPowerShellCompilesTypesWithInheritedSystemTemp()
    {
        var result = await RunPreparedPowerShell(
            "$ErrorActionPreference = 'Stop';"
            + " Add-Type -TypeDefinition 'public static class UniGetUITempProbe { public static int Value() { return 42; } }';"
            + " [UniGetUITempProbe]::Value()",
            inheritSystemTemp: true
        );

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("42", result.Output.Trim());
        Assert.Equal("", result.Error);
    }

    [PowerShellModuleFact]
    public void InstalledListingDrainsLargeErrorsWithoutLosingPartialResults()
    {
        DirectoryInfo moduleRoot = Directory.CreateTempSubdirectory("unigetui-noisy-powershell-");
        try
        {
            DirectoryInfo module = moduleRoot.CreateSubdirectory("UniGetUINoisyModule");
            File.WriteAllText(
                Path.Join(module.FullName, "UniGetUINoisyModule.psm1"),
                """
                function Get-PSRepository {
                    [pscustomobject]@{Name='PSGallery';SourceLocation='https://www.powershellgallery.com/api/v2'}
                }
                function Get-InstalledModule {
                    Write-Error ('unreadable repository configuration ' * 4096)
                    [pscustomobject]@{Name='Fixture';Version='1.2.3';Repository='PSGallery'}
                }
                Export-ModuleMember -Function Get-PSRepository,Get-InstalledModule
                """
            );
            var manager = new NoisyListingPowerShell(moduleRoot.FullName);
            manager.Initialize();
            Assert.True(manager.IsReady());

            var packages = manager.GetInstalledPackages(out bool failed);

            Assert.True(failed);
            Assert.Equal("Fixture", Assert.Single(packages).Id);
        }
        finally
        {
            moduleRoot.Delete(recursive: true);
        }
    }

    private sealed class NoisyListingPowerShell(string modulePath) : PowerShell
    {
        protected override TimeSpan ListingTaskTimeout => TimeSpan.FromSeconds(15);
        protected override bool RetryListingTasksOnTimeout => false;

        public override void PrepareProcessEnvironment(IDictionary<string, string?> environment)
        {
            base.PrepareProcessEnvironment(environment);
            environment["PSModulePath"] = string.Join(
                Path.PathSeparator,
                modulePath,
                Path.Join(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "Modules")
            );
        }

        protected override void _loadManagerExecutableFile(out bool found, out string path, out string callArguments)
        {
            found = true;
            path = Path.Join(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            callArguments = " -NoProfile -NonInteractive -Command";
        }

        protected override void _loadManagerVersion(out string version) => version = "fixture";

        protected override IReadOnlyList<string> _getOperationCallArgs(string executablePath, string callArguments) => [];
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunPreparedPowerShell(
        string command,
        bool inheritSystemTemp = false,
        System.Text.Encoding? outputEncoding = null
    )
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = outputEncoding,
            },
        };
        if (inheritSystemTemp)
        {
            string systemTemp = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
            process.StartInfo.Environment["TEMP"] = systemTemp;
            process.StartInfo.Environment["TMP"] = systemTemp;
        }
        new PowerShell().PrepareProcessEnvironment(process.StartInfo.Environment);
        process.StartInfo.ArgumentList.Add("-NoProfile");
        process.StartInfo.ArgumentList.Add("-NonInteractive");
        process.StartInfo.ArgumentList.Add("-Command");
        process.StartInfo.ArgumentList.Add(command);
        process.Start();
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            if (!process.HasExited)
                process.Kill();
        }
        return (process.ExitCode, await stdout, await stderr);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void InstalledListingRetainsRowsButReportsNonTerminatingErrors(bool emitError, int expectedExit)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };
        process.StartInfo.ArgumentList.Add("-NoProfile");
        process.StartInfo.ArgumentList.Add("-NonInteractive");
        process.StartInfo.ArgumentList.Add("-Command");
        process.StartInfo.ArgumentList.Add(
            "function Get-InstalledModule {"
            + " [pscustomobject]@{Name='Before';Version='1.0';Repository='PSGallery'};"
            + (emitError ? " Write-Error 'unreadable module';" : "")
            + " [pscustomobject]@{Name='After';Version='1.0';Repository='PSGallery'} };"
            + PowerShell.InstalledListingCommand
        );
        process.Start();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(10000));
        Assert.Equal(expectedExit, process.ExitCode);
        Assert.Equal(emitError, stderr.GetAwaiter().GetResult().Contains("unreadable module"));
        Assert.Equal(["Before", "After"],
            PowerShell.ParseInstalledPackages(output.Split('\n'), new PowerShell()).Select(package => package.Id));
    }

    [Theory]
    [InlineData("$InstalledDate = $null", 0)]
    [InlineData("$UpdatedDate = $null", 0)]
    [InlineData("$InstalledDate = 'not a date'", 1)]
    public void InstalledListingToleratesOnlyPowerShellGetDateResets(string statement, int expectedExit)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };
        process.StartInfo.ArgumentList.Add("-NoProfile");
        process.StartInfo.ArgumentList.Add("-NonInteractive");
        process.StartInfo.ArgumentList.Add("-Command");
        process.StartInfo.ArgumentList.Add(
            "function New-PSGetItemInfo { param([string]$Name, [DateTime]$InstalledDate, [DateTime]$UpdatedDate)"
            + " $InstalledDate = Get-Date; $UpdatedDate = Get-Date;\n"
            + "                " + statement + "\n"
            + " [pscustomobject]@{Name=$Name;Version='1.0';Repository='PSGallery'} };"
            + " function Get-InstalledModule { New-PSGetItemInfo -Name 'Before'; New-PSGetItemInfo -Name 'After' };"
            + PowerShell.InstalledListingCommand
        );
        process.Start();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(10000));
        Assert.Equal(expectedExit, process.ExitCode);
        Assert.Contains("ArgumentTransformationMetadataException", stderr.GetAwaiter().GetResult());
        Assert.Equal(["Before", "After"],
            PowerShell.ParseInstalledPackages(output.Split('\n'), new PowerShell()).Select(package => package.Id));
    }

    [Fact]
    public void InstalledListingAcceptsNoInstalledModules()
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };
        process.StartInfo.ArgumentList.Add("-NoProfile");
        process.StartInfo.ArgumentList.Add("-NonInteractive");
        process.StartInfo.ArgumentList.Add("-Command");
        process.StartInfo.ArgumentList.Add("function Get-InstalledModule {};" + PowerShell.InstalledListingCommand);
        process.Start();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        Assert.Equal("", process.StandardOutput.ReadToEnd());
        Assert.True(process.WaitForExit(10000));
        Assert.Equal(0, process.ExitCode);
        Assert.Equal("", stderr.GetAwaiter().GetResult());
    }

    [PowerShellModuleFact]
    public async Task InstalledListingIgnoresHandledErrorsFromModuleAutoload()
    {
        DirectoryInfo moduleRoot = Directory.CreateTempSubdirectory("unigetui-powershell-");
        DirectoryInfo moduleDirectory = moduleRoot.CreateSubdirectory("UniGetUITestModules");
        string modulePath = Path.Combine(moduleDirectory.FullName, "UniGetUITestModules.psm1");
        try
        {
            File.WriteAllText(
                modulePath,
                """
                try { throw 'Optional module initialization failed' } catch {}
                function Get-InstalledModule {
                    [pscustomobject]@{Name='Fixture'; Version='1.2.3'; Repository='Local'}
                }
                Export-ModuleMember -Function Get-InstalledModule
                """
            );

            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                },
            };
            process.StartInfo.Environment["UNIGETUI_TEST_MODULE_PATH"] = moduleRoot.FullName;
            process.StartInfo.ArgumentList.Add("-NoProfile");
            process.StartInfo.ArgumentList.Add("-NonInteractive");
            process.StartInfo.ArgumentList.Add("-Command");
            process.StartInfo.ArgumentList.Add(
                "$env:PSModulePath = $env:UNIGETUI_TEST_MODULE_PATH; " + PowerShell.InstalledListingCommand
            );
            process.Start();
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill();
            }

            Assert.Equal(0, process.ExitCode);
            Assert.Equal("Fixture\t1.2.3\tLocal", (await stdout).Trim());
            Assert.Equal("", await stderr);
        }
        finally
        {
            File.Delete(modulePath);
            moduleDirectory.Delete();
            moduleRoot.Delete();
        }
    }

    [Fact]
    public void InstalledListingLoadsScriptModulesUnderARestrictedExecutionPolicy()
    {
        DirectoryInfo moduleRoot = Directory.CreateTempSubdirectory("unigetui-powershell-policy-");
        string? parentModulePath = Environment.GetEnvironmentVariable(WindowsPowerShellModulePath.VariableName);
        string? parentPolicy = Environment.GetEnvironmentVariable("PSExecutionPolicyPreference");
        try
        {
            DirectoryInfo moduleDirectory = moduleRoot.CreateSubdirectory("UniGetUIPolicyFixture");
            File.WriteAllText(
                Path.Join(moduleDirectory.FullName, "UniGetUIPolicyFixture.psm1"),
                """
                function Get-InstalledModule {
                    [pscustomobject]@{Name='Fixture'; Version='1.2.3'; Repository='Local'; InstalledLocation='C:\Fixture'}
                }
                Export-ModuleMember -Function Get-InstalledModule
                """
            );
            Environment.SetEnvironmentVariable(
                WindowsPowerShellModulePath.VariableName,
                string.Join(
                    Path.PathSeparator,
                    moduleRoot.FullName,
                    Path.Join(
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                        "WindowsPowerShell",
                        "Modules"
                    ),
                    Path.Join(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "Modules")
                )
            );
            Environment.SetEnvironmentVariable("PSExecutionPolicyPreference", "Restricted");
            var manager = new ListingPowerShell
            {
                Status = new ManagerStatus
                {
                    Found = true,
                    ExecutablePath = Path.Join(
                        Environment.SystemDirectory,
                        "WindowsPowerShell",
                        "v1.0",
                        "powershell.exe"
                    ),
                    ExecutableCallArgs = PowerShell.CallArguments,
                },
            };

            using var scope = PackageListingScope.EnterListingOnly();
            IReadOnlyList<Package> packages = manager.ListInstalled();

            Assert.Equal("Fixture", Assert.Single(packages).Id);
        }
        finally
        {
            Environment.SetEnvironmentVariable(WindowsPowerShellModulePath.VariableName, parentModulePath);
            Environment.SetEnvironmentVariable("PSExecutionPolicyPreference", parentPolicy);
            moduleRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public void InstalledListingWorksWhenStartedFromPowerShell7()
    {
        DirectoryInfo coreHome = Directory.CreateTempSubdirectory("unigetui-pwsh-home-");
        string? parentModulePath = Environment.GetEnvironmentVariable(WindowsPowerShellModulePath.VariableName);
        try
        {
            File.WriteAllBytes(Path.Join(coreHome.FullName, "pwsh.dll"), []);
            DirectoryInfo coreModule = Directory.CreateDirectory(
                Path.Join(coreHome.FullName, "Modules", "PowerShellGet", "99.0.0")
            );
            File.WriteAllText(
                Path.Join(coreModule.FullName, "PowerShellGet.psd1"),
                "@{ ModuleVersion = '99.0.0'; RootModule = 'Missing.psm1';"
                + " FunctionsToExport = @('Get-InstalledModule', 'Get-PSRepository') }"
            );
            Environment.SetEnvironmentVariable(
                WindowsPowerShellModulePath.VariableName,
                string.Join(
                    Path.PathSeparator,
                    Path.Join(
                        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                        "PowerShell",
                        "Modules"
                    ),
                    Path.Join(coreHome.FullName, "Modules"),
                    Path.Join(
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                        "WindowsPowerShell",
                        "Modules"
                    ),
                    Path.Join(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "Modules")
                )
            );
            var manager = new ListingPowerShell
            {
                Status = new ManagerStatus
                {
                    Found = true,
                    ExecutablePath = Path.Join(
                        Environment.SystemDirectory,
                        "WindowsPowerShell",
                        "v1.0",
                        "powershell.exe"
                    ),
                    ExecutableCallArgs = " -NoProfile -Command",
                },
            };

            using var scope = PackageListingScope.EnterListingOnly();
            manager.ListInstalled();
        }
        finally
        {
            Environment.SetEnvironmentVariable(WindowsPowerShellModulePath.VariableName, parentModulePath);
            coreHome.Delete(recursive: true);
        }
    }

    private const string Documents = @"C:\Users\Someone\Documents";
    private const string ProgramFiles = @"C:\Program Files";
    private const string WindowsUserModules = @"C:\Users\Someone\Documents\WindowsPowerShell\Modules";
    private const string WindowsSharedModules = @"C:\Program Files\WindowsPowerShell\Modules";
    private const string WindowsSystemModules = @"C:\Windows\system32\WindowsPowerShell\v1.0\Modules";

    private static bool IsCoreHome(string directory) =>
        directory is @"C:\Program Files\PowerShell\7" or @"c:\users\someone\scoop\apps\pwsh\current";

    [Fact]
    public void ModulePathDropsPowerShell7EntriesAndRestoresTheWindowsPowerShellUserFolder()
    {
        string inherited = string.Join(
            ';',
            @"C:\Users\Someone\Documents\PowerShell\Modules",
            @"C:\Program Files\PowerShell\Modules",
            @"c:\users\someone\scoop\apps\pwsh\current\Modules\",
            @"C:\Program Files\PowerShell\7\Modules",
            @"C:\Program Files\PowerShell\7\LegacyModules",
            @"D:\Team Modules",
            WindowsSharedModules,
            WindowsSystemModules
        );

        Assert.Equal(
            string.Join(
                ';',
                WindowsUserModules,
                @"C:\Program Files\PowerShell\7\LegacyModules",
                @"D:\Team Modules",
                WindowsSharedModules,
                WindowsSystemModules
            ),
            WindowsPowerShellModulePath.Repair(inherited, Documents, ProgramFiles, IsCoreHome)
        );
    }

    [Fact]
    public void ModulePathWithoutPowerShell7EntriesIsLeftAlone()
    {
        string inherited = string.Join(';', @"D:\Team Modules", WindowsSharedModules, WindowsSystemModules);

        Assert.Null(WindowsPowerShellModulePath.Repair(inherited, Documents, ProgramFiles, IsCoreHome));
    }

    [Fact]
    public void ModulePathKeepsAnExistingWindowsPowerShellUserFolderInPlace()
    {
        string inherited = string.Join(
            ';',
            @"C:\Program Files\PowerShell\7\Modules",
            @"D:\Team Modules",
            WindowsUserModules + @"\",
            WindowsSystemModules
        );

        Assert.Equal(
            string.Join(';', @"D:\Team Modules", WindowsUserModules + @"\", WindowsSystemModules),
            WindowsPowerShellModulePath.Repair(inherited, Documents, ProgramFiles, IsCoreHome)
        );
    }

    [Fact]
    public void ModulePathOfOnlyPowerShell7EntriesIsRemoved()
    {
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["PSModulePath"] = string.Join(
                ';',
                Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PowerShell", "Modules"),
                Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "Modules")
            ),
            ["Other"] = "kept",
        };

        new PowerShell().PrepareProcessEnvironment(environment);

        Assert.False(environment.ContainsKey("PSModulePath"));
        Assert.Equal("kept", environment["Other"]);
    }

    private sealed class ListingPowerShell : PowerShell
    {
        public IReadOnlyList<Package> ListInstalled() => _getInstalledPackages_UnSafe();
    }

    private sealed class PowerShellModuleFactAttribute : FactAttribute
    {
        public PowerShellModuleFactAttribute()
        {
            var startInfo = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add(
                "$env:PSModulePath = Join-Path $PSHOME Modules; Get-ExecutionPolicy"
            );
            using Process? process = Process.Start(startInfo);
            if (process is not null
                && process.WaitForExit(10000)
                && process.ExitCode == 0
                && process.StandardOutput.ReadToEnd().Trim() is "Restricted" or "AllSigned")
                Skip = "The active Windows PowerShell policy disallows the unsigned local test module.";
        }
    }

    [Fact]
    public void ParseSources_KeepsLocalAndUncRepositoryLocations()
    {
        var manager = new PowerShell();
        var helper = Assert.IsType<PowerShellSourceHelper>(manager.SourcesHelper);

        var sources = helper.ParseSources(
            [
                "",
                "Name".PadRight(25) + "SourceLocation",
                "----".PadRight(25) + "--------------",
                "PSGallery".PadRight(25) + "https://www.powershellgallery.com/api/v2",
                "Internal Modules".PadRight(25) + @"\\files\ps\modules",
                "Local Drop".PadRight(25) + @"C:\Shared Packages\PowerShell",
                "",
            ]
        );

        Assert.Collection(
            sources,
            source =>
            {
                Assert.Equal("PSGallery", source.Name);
                Assert.Equal("https://www.powershellgallery.com/api/v2", source.Url.ToString());
            },
            source =>
            {
                Assert.Equal("Internal Modules", source.Name);
                Assert.True(source.Url.IsUnc);
                Assert.Equal(@"\\files\ps\modules", source.Url.LocalPath);
            },
            source =>
            {
                Assert.Equal("Local Drop", source.Name);
                Assert.True(source.Url.IsFile);
                Assert.Equal(@"C:\Shared Packages\PowerShell", source.Url.LocalPath);
            }
        );
    }

    [Fact]
    public void ParseInstalledPackages_BuildsPackagesFromModuleList()
    {
        var manager = new PowerShell();
        var packages = PowerShell.ParseInstalledPackages(
            [
                "Pester\t5.5.0\tPSGallery",
                "PSReadLine\t2.2.5\tPSGallery",
            ],
            manager
        );

        Assert.Collection(
            packages,
            package =>
            {
                Assert.Equal("Pester", package.Id);
                Assert.Equal("5.5.0", package.VersionString);
                Assert.Equal("PSGallery", package.Source.Name);
            },
            package =>
            {
                Assert.Equal("PSReadLine", package.Id);
                Assert.Equal("2.2.5", package.VersionString);
                Assert.Equal("PSGallery", package.Source.Name);
            }
        );
    }

    [Fact]
    public void ParseInstalledPackages_SkipsMalformedLines()
    {
        var manager = new PowerShell();

        var package = Assert.Single(
            PowerShell.ParseInstalledPackages(
                [
                    "not-enough-columns",
                    "Pester\t5.5.0\tPSGallery",
                ],
                manager
            )
        );

        Assert.Equal("Pester", package.Id);
    }

    [Fact]
    public void ParseInstalledPackages_PreservesLongNamesAndVersionsVerbatim()
    {
        var manager = new PowerShell();

        var packages = PowerShell.ParseInstalledPackages(
            [
                "VMware.PowerCLI.VCenter.Types.ApplianceService\t12.6.0.19600125\tPSGallery",
                "Microsoft.Graph.Beta.DeviceManagement.Administration\t2.34.0\tPSGallery",
            ],
            manager
        );

        Assert.Collection(
            packages,
            package =>
            {
                Assert.Equal("VMware.PowerCLI.VCenter.Types.ApplianceService", package.Id);
                Assert.Equal("12.6.0.19600125", package.VersionString);
            },
            package =>
            {
                Assert.Equal(
                    "Microsoft.Graph.Beta.DeviceManagement.Administration",
                    package.Id
                );
                Assert.Equal("2.34.0", package.VersionString);
            }
        );
    }

    private static UniGetUI.PackageEngine.Interfaces.IPackage BuildInstalledPackage(PowerShell manager)
        => Assert.Single(PowerShell.ParseInstalledPackages(
            [
                "Devolutions.PowerShell\t1.0.0\tPSGallery",
            ],
            manager));

    [Fact]
    public void GetParameters_InstallHeldToTheAgentPolicyNamesItsRepository()
    {
        var manager = new PowerShell();
        var package = BuildInstalledPackage(manager);

        // Install-Module takes the module from any registered repository unless told: a run held
        // to the policy installs from the one it was asked about. Run in its own flow, so the
        // hold does not outlive the test.
        IReadOnlyList<string> held = Task.Run(() =>
        {
            UniGetUI.PackageEngine.Structs.OperationRoute.BeginPolicyHold().Value = true;
            return manager.OperationHelper.GetParameters(package, new InstallOptions(), OperationType.Install);
        }).GetAwaiter().GetResult();
        IReadOnlyList<string> plain = manager.OperationHelper.GetParameters(package, new InstallOptions(), OperationType.Install);

        Assert.Contains("-Repository", held);
        Assert.DoesNotContain("-Repository", plain);
    }

    [Fact]
    public void GetParameters_InstallRespectsExplicitScope()
    {
        var manager = new PowerShell();
        var package = BuildInstalledPackage(manager);

        var options = new InstallOptions { InstallationScope = PackageScope.Machine };
        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Install);

        Assert.Contains("-Scope", parameters);
        Assert.Contains("AllUsers", parameters);
    }

    // Regression for https://github.com/Devolutions/UniGetUI/issues/5110:
    // Update-Module (Windows PowerShell 5.x / PowerShellGet 1.0.0.1) has no -Scope parameter,
    // so no scope must be emitted for an update regardless of the selected scope.
    [Fact]
    public void GetParameters_UpdateOmitsScope()
    {
        var manager = new PowerShell();
        var package = BuildInstalledPackage(manager);

        var options = new InstallOptions { InstallationScope = PackageScope.Machine };
        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Update);

        Assert.DoesNotContain("-Scope", parameters);
    }

    [Fact]
    public void GetParameters_UpdateKeepsUpdateModuleWhenIntegrityChecksAreNotSkipped()
    {
        var manager = new PowerShell();
        var package = BuildInstalledPackage(manager);

        var parameters = manager.OperationHelper.GetParameters(
            package,
            new InstallOptions(),
            OperationType.Update
        );

        Assert.Contains("Update-Module", parameters);
        Assert.DoesNotContain("Install-Module", parameters);
        Assert.DoesNotContain("-SkipPublisherCheck", parameters);
    }

    [Fact]
    public void GetParameters_UpdateRunsThroughInstallModuleWhenIntegrityChecksAreSkipped()
    {
        var manager = new PowerShell();
        var package = BuildInstalledPackage(manager);

        var options = new InstallOptions { SkipHashCheck = true };
        var parameters = manager.OperationHelper.GetParameters(
            package,
            options,
            OperationType.Update
        );

        Assert.Contains("Install-Module", parameters);
        Assert.DoesNotContain("Update-Module", parameters);
        Assert.Contains("-SkipPublisherCheck", parameters);
        Assert.Contains("-Name", parameters);
        Assert.Contains(package.Id, parameters);
    }

    [Fact]
    public void GetParameters_UpdateThroughInstallModuleCarriesTheSelectedScope()
    {
        var manager = new PowerShell();
        var package = BuildInstalledPackage(manager);

        var options = new InstallOptions
        {
            SkipHashCheck = true,
            InstallationScope = PackageScope.Machine,
        };
        var parameters = manager.OperationHelper.GetParameters(
            package,
            options,
            OperationType.Update
        );

        Assert.Contains("-Scope", parameters);
        Assert.Contains("AllUsers", parameters);
    }

    [Fact]
    public void GetParameters_UpdateThroughInstallModuleOmitsScopeWhenNoneIsKnown()
    {
        var manager = new PowerShell();
        var package = BuildInstalledPackage(manager);

        var options = new InstallOptions { SkipHashCheck = true };
        var parameters = manager.OperationHelper.GetParameters(
            package,
            options,
            OperationType.Update
        );

        Assert.DoesNotContain("-Scope", parameters);
        Assert.DoesNotContain("CurrentUser", parameters);
    }

    [Fact]
    public void GetParameters_UpdateThroughInstallModuleKeepsTheInstalledRepository()
    {
        var manager = new PowerShell();
        var package = BuildInstalledPackage(manager);

        var options = new InstallOptions { SkipHashCheck = true };
        var parameters = manager.OperationHelper.GetParameters(
            package,
            options,
            OperationType.Update
        );

        int repositoryIndex = parameters.ToList().IndexOf("-Repository");
        Assert.NotEqual(-1, repositoryIndex);
        Assert.Contains(package.Source.Name, parameters[repositoryIndex + 1]);
    }

    [Fact]
    public void GetStandaloneParameters_UpdateThroughInstallModuleQuotesTheRepository()
    {
        var manager = new PowerShell();
        var package = Assert.Single(
            PowerShell.ParseInstalledPackages(
                ["Devolutions.PowerShell\t1.0.0\tInternal Modules"],
                manager
            )
        );

        var options = new InstallOptions { SkipHashCheck = true };
        var parameters = manager.OperationHelper.GetStandaloneParameters(
            package,
            options,
            OperationType.Update
        );

        int repositoryIndex = parameters.ToList().IndexOf("-Repository");
        Assert.NotEqual(-1, repositoryIndex);
        Assert.Equal("'Internal Modules'", parameters[repositoryIndex + 1]);
    }

    [Fact]
    public void GetParameters_UpdateThroughInstallModuleKeepsTheRepositoryRawForTheArgumentVector()
    {
        var manager = new PowerShell();
        manager.Status.OperationCallArgs = LauncherVector;

        var package = Assert.Single(
            PowerShell.ParseInstalledPackages(
                ["Devolutions.PowerShell\t1.0.0\tInternal Modules"],
                manager
            )
        );

        var options = new InstallOptions { SkipHashCheck = true };
        var parameters = manager.OperationHelper.GetParameters(
            package,
            options,
            OperationType.Update
        );

        int repositoryIndex = parameters.ToList().IndexOf("-Repository");
        Assert.NotEqual(-1, repositoryIndex);
        Assert.Equal("Internal Modules", parameters[repositoryIndex + 1]);
    }

    private static readonly string[] LauncherVector =
    [
        "-NoProfile",
        "-ExecutionPolicy",
        "Bypass",
        "-File",
        @"C:\App\Assets\Utilities\unigetui_ps_operation.ps1",
        "tls12",
    ];

    [Fact]
    public void GetStandaloneParameters_DoesNotRecordTheRoutingDecisionOnThePackage()
    {
        var manager = new PowerShell();
        var package = BuildInstalledPackage(manager);

        var options = new InstallOptions { SkipHashCheck = true };
        manager.OperationHelper.GetStandaloneParameters(package, options, OperationType.Update);

        Assert.False(package.OverridenOptions.PowerShell_UpdateThroughInstall);

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            ClobberFailureOutput,
            1
        );

        Assert.Equal(OperationVeredict.Failure, veredict);
        Assert.False(package.OverridenOptions.PowerShell_AllowClobber);
    }

    [Fact]
    public void GetResult_ClearsTheRoutingDecisionSoItCannotLeakIntoALaterOperation()
    {
        var manager = new PowerShell();
        var package = BuildInstalledPackage(manager);

        var options = new InstallOptions { SkipHashCheck = true };
        manager.OperationHelper.GetParameters(package, options, OperationType.Update);
        Assert.True(package.OverridenOptions.PowerShell_UpdateThroughInstall);

        manager.OperationHelper.GetResult(package, OperationType.Update, ["done"], 0);

        Assert.False(package.OverridenOptions.PowerShell_UpdateThroughInstall);

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            ClobberFailureOutput,
            1
        );

        Assert.Equal(OperationVeredict.Failure, veredict);
    }

    [Fact]
    public void GetStandaloneParameters_UpdateThroughInstallModuleEscapesAQuotedRepository()
    {
        var manager = new PowerShell();
        var package = Assert.Single(
            PowerShell.ParseInstalledPackages(
                ["Devolutions.PowerShell\t1.0.0\tBob's Modules"],
                manager
            )
        );

        var options = new InstallOptions { SkipHashCheck = true };
        var parameters = manager.OperationHelper.GetStandaloneParameters(
            package,
            options,
            OperationType.Update
        );

        int repositoryIndex = parameters.ToList().IndexOf("-Repository");
        Assert.NotEqual(-1, repositoryIndex);
        Assert.Equal("'Bob''s Modules'", parameters[repositoryIndex + 1]);
    }

    [Fact]
    public void GetParameters_UpdateThroughInstallModuleIgnoresAPinnedVersion()
    {
        var manager = new PowerShell();
        var package = BuildInstalledPackage(manager);

        var options = new InstallOptions { SkipHashCheck = true, Version = "1.0.0" };
        var parameters = manager.OperationHelper.GetParameters(
            package,
            options,
            OperationType.Update
        );

        Assert.DoesNotContain("-RequiredVersion", parameters);
        Assert.DoesNotContain("1.0.0", parameters);
    }

    [Fact]
    public void GetResult_RetriesWithAllowClobberOnAnUpdateRoutedThroughInstallModule()
    {
        var manager = new PowerShell();
        var package = BuildInstalledPackage(manager);

        var options = new InstallOptions { SkipHashCheck = true };
        manager.OperationHelper.GetParameters(package, options, OperationType.Update);

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            ClobberFailureOutput,
            1
        );

        Assert.Equal(OperationVeredict.AutoRetry, veredict);
        Assert.True(package.OverridenOptions.PowerShell_AllowClobber);

        var parameters = manager.OperationHelper.GetParameters(
            package,
            options,
            OperationType.Update
        );

        Assert.Contains("-AllowClobber", parameters);
    }

    [Fact]
    public void GetResult_DoesNotRetryWithAllowClobberOnAPlainUpdate()
    {
        var manager = new PowerShell();
        var package = BuildInstalledPackage(manager);

        manager.OperationHelper.GetParameters(
            package,
            new InstallOptions(),
            OperationType.Update
        );

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            ClobberFailureOutput,
            1
        );

        Assert.Equal(OperationVeredict.Failure, veredict);
        Assert.False(package.OverridenOptions.PowerShell_AllowClobber);
    }

    [Theory]
    [InlineData(OperationType.Install)]
    [InlineData(OperationType.Update)]
    [InlineData(OperationType.Uninstall)]
    public void GetParameters_PropagatesNonTerminatingErrorsToTheExitCode(OperationType operation)
    {
        var manager = new PowerShell();
        var package = BuildInstalledPackage(manager);

        var parameters = manager.OperationHelper.GetParameters(package, new InstallOptions(), operation);

        var errorVariableIndex = parameters.ToList().IndexOf("-ErrorVariable");
        Assert.True(errorVariableIndex >= 0);
        Assert.Equal(PowerShellPkgOperationHelper.ErrorVariableName, parameters[errorVariableIndex + 1]);
        Assert.Equal(
            $";if(${PowerShellPkgOperationHelper.ErrorVariableName}){{exit(1)}}",
            parameters[^1]
        );
    }

    [Theory]
    [InlineData("-ErrorVariable")]
    [InlineData("-ev")]
    [InlineData("-errorvariable:mine")]
    public void GetParameters_YieldsToACustomErrorVariable(string customParameter)
    {
        var manager = new PowerShell();
        var package = BuildInstalledPackage(manager);

        var options = new InstallOptions { CustomParameters_Update = [customParameter, "mine"] };
        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Update);

        Assert.DoesNotContain(PowerShellPkgOperationHelper.ErrorVariableName, parameters);
        Assert.DoesNotContain(
            $";if(${PowerShellPkgOperationHelper.ErrorVariableName}){{exit(1)}}",
            parameters
        );
    }

    [Fact]
    public void GetParameters_KeepsCustomParametersBoundToTheCmdlet()
    {
        var manager = new PowerShell();
        var package = BuildInstalledPackage(manager);

        var options = new InstallOptions { CustomParameters_Update = ["-Proxy", "http://proxy"] };
        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Update);

        Assert.Equal("-Proxy", parameters[^3]);
        Assert.Equal("http://proxy", parameters[^2]);
    }

    private static readonly string[] ClobberFailureOutput =
    [
        "PackageManagement\\Install-Package : The following commands are already available on this ",
        "system:'Find-Package,Install-Package,Uninstall-Package'. This module 'PackageManagement' may override the existing ",
        "commands. If you still want to install this module 'PackageManagement', use -AllowClobber parameter.",
        "    + FullyQualifiedErrorId : CommandAlreadyAvailable,Validate-ModuleCommandAlreadyAvailable,Microsoft.PowerShell.Pack ",
        "   ageManagement.Cmdlets.InstallPackage",
    ];

    [Fact]
    public void GetResult_RetriesWithAllowClobberOnAClobberFailure()
    {
        var manager = new PowerShell();
        var package = BuildInstalledPackage(manager);

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Install,
            ClobberFailureOutput,
            1
        );

        Assert.Equal(OperationVeredict.AutoRetry, veredict);
        Assert.True(package.OverridenOptions.PowerShell_AllowClobber);

        var parameters = manager.OperationHelper.GetParameters(
            package,
            new InstallOptions(),
            OperationType.Install
        );

        Assert.Contains("-AllowClobber", parameters);
    }

    [Fact]
    public void GetResult_DoesNotRetryAClobberFailureTwice()
    {
        var manager = new PowerShell();
        var package = BuildInstalledPackage(manager);
        package.OverridenOptions.PowerShell_AllowClobber = true;

        var veredict = manager.OperationHelper.GetResult(
            package,
            OperationType.Install,
            ClobberFailureOutput,
            1
        );

        Assert.Equal(OperationVeredict.Failure, veredict);
    }

    [Fact]
    public void GetParameters_DoesNotSendAllowClobberOnUpdate()
    {
        var manager = new PowerShell();
        var package = BuildInstalledPackage(manager);
        package.OverridenOptions.PowerShell_AllowClobber = true;

        var parameters = manager.OperationHelper.GetParameters(
            package,
            new InstallOptions(),
            OperationType.Update
        );

        Assert.DoesNotContain("-AllowClobber", parameters);
    }

    [Fact]
    public void Capabilities_ScopeAppliesToInstallOnly()
    {
        var manager = new PowerShell();
        Assert.True(manager.Capabilities.SupportsCustomScopes);
        Assert.False(manager.Capabilities.SupportsCustomScopesOnUpdate);
        Assert.False(manager.Capabilities.SupportsCustomScopesOnUninstall);
    }
}
#endif
