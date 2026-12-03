using System.ComponentModel;
using System.Diagnostics;
using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.ManagerHelpers;
using UniGetUI.PackageEngine.Managers.VcpkgManager;

namespace UniGetUI.PackageEngine.Tests;

[Collection(VcpkgGitDependencyTestCollection.Name)]
public sealed class VcpkgBootstrapTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        AppContext.BaseDirectory,
        nameof(VcpkgBootstrapTests),
        Guid.NewGuid().ToString("N")
    );

    private readonly string _vcpkgRoot;
    private readonly string _runLog;
    private readonly TimeSpan _originalTimeout = Vcpkg.BootstrapTimeout;

    public VcpkgBootstrapTests()
    {
        Directory.CreateDirectory(_testRoot);
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        Settings.ResetSettings();

        _vcpkgRoot = Path.Combine(_testRoot, "vcpkg");
        _runLog = Path.Combine(_vcpkgRoot, "bootstrap-runs.txt");
        Directory.CreateDirectory(Path.Combine(_vcpkgRoot, "triplets"));
        Settings.SetValue(Settings.K.CustomVcpkgRoot, _vcpkgRoot);
    }

    public void Dispose()
    {
        Vcpkg.BootstrapTimeout = _originalTimeout;
        Settings.ResetSettings();
        CoreData.TEST_DataDirectoryOverride = null;
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    private sealed class LoadingVcpkg : Vcpkg
    {
        public (bool Found, string Path) LoadExecutable()
        {
            _loadManagerExecutableFile(out bool found, out string path, out _);
            return (found, path);
        }

        public void LoadVersion(string executablePath)
        {
            Status = new ManagerStatus { ExecutablePath = executablePath, ExecutableCallArgs = "" };
            _loadManagerVersion(out _);
        }

        public void RunExtraLoadingSteps() => _performExtraLoadingSteps();
    }

    private sealed class LaunchSimulatingVcpkg : Vcpkg
    {
        protected override string RunVersionCommand()
        {
            string firstLine = File.ReadLines(Status.ExecutablePath).FirstOrDefault() ?? "";
            if (firstLine.Length == 0)
            {
                throw new Win32Exception(193, "The specified executable is not a valid application");
            }

            return firstLine.Trim();
        }
    }

    private const string RestoredVersion = "vcpkg version 2099-01-01";

    private static string ExecutableName => OperatingSystem.IsWindows() ? "vcpkg.exe" : "vcpkg";

    private string ExecutablePath => Path.Combine(_vcpkgRoot, ExecutableName);

    private static void MarkVcpkgEnabledBefore() =>
        Settings.SetDictionaryItem(Settings.K.DisabledManagers, "vcpkg", false);

    private void PlantBootstrapScript(string extraCommand = "", bool launchable = false)
    {
        if (OperatingSystem.IsWindows())
        {
            string restore = launchable ? $"echo {RestoredVersion}> vcpkg.exe" : "type nul > vcpkg.exe";
            File.WriteAllText(
                Path.Combine(_vcpkgRoot, "bootstrap-vcpkg.bat"),
                $"@echo off\r\necho run>>bootstrap-runs.txt\r\n{extraCommand}\r\n{restore}\r\n"
            );
        }
        else
        {
            string restore = launchable ? $"echo \"{RestoredVersion}\" > vcpkg" : ": > vcpkg";
            File.WriteAllText(
                Path.Combine(_vcpkgRoot, "bootstrap-vcpkg.sh"),
                $"echo run >> bootstrap-runs.txt\n{extraCommand}\n{restore}\n"
            );
        }
    }

    private int BootstrapRuns() => File.Exists(_runLog) ? File.ReadAllLines(_runLog).Length : 0;

    private static bool VcpkgIsOnPath() => CoreTools.WhichMultiple(ExecutableName).Count > 0;

    [Fact]
    public void MissingExecutableUnderARootWithABootstrapScriptIsBootstrappedOnce()
    {
        if (VcpkgIsOnPath())
        {
            return;
        }

        MarkVcpkgEnabledBefore();
        PlantBootstrapScript();
        var vcpkg = new LoadingVcpkg();

        var (found, path) = vcpkg.LoadExecutable();
        vcpkg.RunExtraLoadingSteps();

        Assert.True(found);
        Assert.Equal(ExecutablePath, path, ignoreCase: true);
        Assert.Equal(1, BootstrapRuns());
    }

    [Fact]
    public void InitializeMakesVcpkgReadyAfterRestoringAMissingExecutable()
    {
        if (VcpkgIsOnPath())
        {
            return;
        }

        MarkVcpkgEnabledBefore();
        PlantBootstrapScript(launchable: true);
        var vcpkg = new LaunchSimulatingVcpkg();

        vcpkg.Initialize();

        Assert.True(vcpkg.IsReady());
        Assert.Equal(ExecutablePath, vcpkg.Status.ExecutablePath, ignoreCase: true);
        Assert.StartsWith(RestoredVersion, vcpkg.Status.Version);
        Assert.Equal(1, BootstrapRuns());
    }

    [Fact]
    public void InitializeMakesVcpkgReadyAfterRestoringAnUnlaunchableExecutable()
    {
        if (VcpkgIsOnPath())
        {
            return;
        }

        MarkVcpkgEnabledBefore();
        PlantBootstrapScript(launchable: true);
        File.WriteAllText(ExecutablePath, "");
        var vcpkg = new LaunchSimulatingVcpkg();

        vcpkg.Initialize();

        Assert.True(vcpkg.IsReady());
        Assert.StartsWith(RestoredVersion, vcpkg.Status.Version);
        Assert.Equal(1, BootstrapRuns());
    }

    [Fact]
    public void MissingExecutableIsNotBootstrappedBeforeVcpkgWasEverEnabled()
    {
        if (VcpkgIsOnPath())
        {
            return;
        }

        PlantBootstrapScript();

        var (found, _) = new LoadingVcpkg().LoadExecutable();

        Assert.False(found);
        Assert.Equal(0, BootstrapRuns());
    }

    [Fact]
    public void PresentExecutableIsStillBootstrappedByTheExtraLoadingSteps()
    {
        MarkVcpkgEnabledBefore();
        PlantBootstrapScript();
        File.WriteAllText(ExecutablePath, "");
        var vcpkg = new LoadingVcpkg();

        var (found, _) = vcpkg.LoadExecutable();
        Assert.Equal(0, BootstrapRuns());
        vcpkg.RunExtraLoadingSteps();

        Assert.True(found);
        Assert.Equal(1, BootstrapRuns());
    }

    [Fact]
    public void MissingExecutableWithoutABootstrapScriptStaysNotFound()
    {
        if (VcpkgIsOnPath())
        {
            return;
        }

        MarkVcpkgEnabledBefore();

        var (found, _) = new LoadingVcpkg().LoadExecutable();

        Assert.False(found);
        Assert.False(File.Exists(ExecutablePath));
    }

    [Fact]
    public void UnlaunchableRootExecutableIsBootstrappedOnceThenTheLoadFails()
    {
        PlantBootstrapScript();
        File.WriteAllText(ExecutablePath, "");
        var vcpkg = new LoadingVcpkg();

        Assert.Throws<Win32Exception>(() => vcpkg.LoadVersion(ExecutablePath));
        Assert.Equal(1, BootstrapRuns());

        vcpkg.RunExtraLoadingSteps();
        Assert.Equal(1, BootstrapRuns());
    }

    [Fact]
    public void UnlaunchableExecutableOutsideTheRootIsNotBootstrapped()
    {
        PlantBootstrapScript();
        string elsewhere = Path.Combine(_testRoot, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        string executable = Path.Combine(elsewhere, ExecutableName);
        File.WriteAllText(executable, "");

        Assert.Throws<Win32Exception>(() => new LoadingVcpkg().LoadVersion(executable));
        Assert.Equal(0, BootstrapRuns());
    }

    [Fact]
    public void AHangingBootstrapIsStoppedAtTheTimeout()
    {
        PlantBootstrapScript(
            OperatingSystem.IsWindows() ? "ping -n 60 127.0.0.1 >nul" : "sleep 60"
        );
        File.WriteAllText(ExecutablePath, "");
        Vcpkg.BootstrapTimeout = TimeSpan.FromSeconds(2);

        var stopwatch = Stopwatch.StartNew();
        new LoadingVcpkg().RunExtraLoadingSteps();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30), stopwatch.Elapsed.ToString());
        Assert.Equal(1, BootstrapRuns());
    }

    [Fact]
    public void ADescendantHoldingTheOutputOpenDoesNotOutlastTheTimeout()
    {
        PlantBootstrapScript(
            OperatingSystem.IsWindows()
                ? "start \"\" /b /d \"%TEMP%\" ping -n 20 127.0.0.1"
                : "(cd /tmp && sleep 20) &"
        );
        File.WriteAllText(ExecutablePath, "");
        Vcpkg.BootstrapTimeout = TimeSpan.FromSeconds(2);

        var stopwatch = Stopwatch.StartNew();
        new LoadingVcpkg().RunExtraLoadingSteps();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(12), stopwatch.Elapsed.ToString());
        Assert.Equal(1, BootstrapRuns());
    }
}
