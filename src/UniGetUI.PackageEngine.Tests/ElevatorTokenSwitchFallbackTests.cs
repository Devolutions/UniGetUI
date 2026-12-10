using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.SettingsEngine.SecureSettings;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Tests.Infrastructure;
using UniGetUI.PackageOperations;

namespace UniGetUI.PackageEngine.Tests;

[Collection(nameof(OperationOrchestrationTestCollection))]
public sealed class ElevatorTokenSwitchFallbackTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        Path.GetTempPath(),
        nameof(ElevatorTokenSwitchFallbackTests),
        Guid.NewGuid().ToString("N")
    );
    private readonly string _previousElevator = CoreData.ElevatorPath;
    private readonly string _previousElevatorArgs = CoreData.ElevatorArgs;

    public ElevatorTokenSwitchFallbackTests()
    {
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        string secureSettingsRoot = Path.Combine(_testRoot, "SecureSettings");
        SecureSettings.TEST_SecureSettingsRootOverride = secureSettingsRoot;
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        Directory.CreateDirectory(secureSettingsRoot);
        Settings.ResetSettings();
        ElevatorTokenSwitchFallback.ResetForTests();
        ElevatorTokenSwitchFallback.LauncherPath = null;
    }

    public void Dispose()
    {
        ElevatorTokenSwitchFallback.LauncherPath = null;
        CoreData.ElevatorPath = _previousElevator;
        CoreData.ElevatorArgs = _previousElevatorArgs;
        Settings.ResetSettings();
        ElevatorTokenSwitchFallback.ResetForTests();
        CoreData.TEST_DataDirectoryOverride = null;
        SecureSettings.TEST_SecureSettingsRootOverride = null;
        try
        {
            Directory.Delete(_testRoot, recursive: true);
        }
        catch (IOException) { }
    }

    [Theory]
    [InlineData(999, new[] { "Server Error: Setting token failed.", "Access is denied.", "Error: Failed to substitute token. Connection from server lost." }, true)]
    [InlineData(999, new[] { "Server Error: Setting token failed.", "Error: Failed to substitute token." }, true)]
    [InlineData(999, new[] { "Error: Failed to substitute token. Connection from server lost." }, false)]
    [InlineData(999, new[] { "Error: The operation was canceled by the user." }, false)]
    [InlineData(1, new[] { "Server Error: Setting token failed.", "Error: Failed to substitute token." }, false)]
    public void RecognizesTheTokenSwitchDenial(int exitCode, string[] output, bool expected)
    {
        Assert.Equal(expected, ElevatorTokenSwitchFallback.IsDenial(exitCode, output));
    }

    [WindowsFact]
    public void TheDenialIsRememberedForTheSameWindowsBuildOnly()
    {
        ElevatorTokenSwitchFallback.RecordDenial();
        ElevatorTokenSwitchFallback.ResetForTests();
        Assert.True(ElevatorTokenSwitchFallback.IsDenied);

        Settings.SetValue(Settings.K.ElevatorTokenSwitchDeniedOnBuild, "1");
        ElevatorTokenSwitchFallback.ResetForTests();
        Assert.False(ElevatorTokenSwitchFallback.IsDenied);
    }

    [Fact]
    public void TheEnvironmentDeltaRoundTrips()
    {
        Dictionary<string, string?> desired = new(StringComparer.OrdinalIgnoreCase)
        {
            ["TEMP"] = @"C:\Users\me\AppData\Local\Temp\UniGetUI\ElevatedWinGetTemp",
            ["PATH"] = @"C:\Windows;C:\Tools",
            ["HTTPS_PROXY"] = "http://user:p%40ss^&\"word@proxy:8080",
            ["UNICODE"] = "caf\u00e9 \u65e5\u672c",
            ["REMOVED_HERE"] = null,
        };
        Dictionary<string, string> baseline = new(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = @"C:\Windows;C:\Tools",
            ["TEMP"] = @"C:\Users\me\AppData\Local\Temp",
            ["REMOVED_HERE"] = "x",
            ["ONLY_IN_BASELINE"] = "y",
        };

        var delta = ElevatorTokenSwitchFallback.ComputeDelta(desired, baseline);
        var decoded = ElevatorTokenSwitchFallback.DecodeDelta(ElevatorTokenSwitchFallback.EncodeDelta(delta));

        Assert.Equal(delta.OrderBy(entry => entry.Name), decoded.OrderBy(entry => entry.Name));
        Assert.DoesNotContain(decoded, entry => entry.Name == "PATH");
        Assert.Contains(decoded, entry => entry.Name == "HTTPS_PROXY" && entry.Value == desired["HTTPS_PROXY"]);
        Assert.Contains(decoded, entry => entry.Name == "REMOVED_HERE" && entry.Value is null);
        Assert.Contains(decoded, entry => entry.Name == "ONLY_IN_BASELINE" && entry.Value is null);
        Assert.Empty(ElevatorTokenSwitchFallback.DecodeDelta(ElevatorTokenSwitchFallback.EncodeDelta([])));
    }

    [Fact]
    public void LoggedArgumentsHideTheEnvironment()
    {
        string encoded = ElevatorTokenSwitchFallback.EncodeDelta([("HTTPS_PROXY", "http://user:secret@proxy")]);

        Assert.Equal(
            ["--piped", "launcher.exe", ElevatorTokenSwitchFallback.LauncherCommand, ElevatorTokenSwitchFallback.RedactedEnvironment, "winget.exe"],
            ElevatorTokenSwitchFallback.DescribeArguments(["--piped", "launcher.exe", ElevatorTokenSwitchFallback.LauncherCommand, encoded, "winget.exe"])
        );
        Assert.Equal(
            $"--piped \"launcher.exe\" {ElevatorTokenSwitchFallback.LauncherCommand} {ElevatorTokenSwitchFallback.RedactedEnvironment} winget.exe",
            ElevatorTokenSwitchFallback.DescribeArguments($"--piped \"launcher.exe\" {ElevatorTokenSwitchFallback.LauncherCommand} {encoded} winget.exe")
        );
    }

    [WindowsFact]
    public void PipedModeRunsThroughTheEnvironmentLauncher()
    {
        Directory.CreateDirectory(_testRoot);
        string launcher = Path.Combine(_testRoot, "UniGetUI.exe");
        File.WriteAllText(launcher, "");
        ElevatorTokenSwitchFallback.LauncherPath = launcher;
        CoreData.ElevatorPath = Path.Combine(_testRoot, "elevator.exe");
        CoreData.ElevatorArgs = "--integrity High";
        ElevatorTokenSwitchFallback.RecordDenial();

        System.Diagnostics.ProcessStartInfo startInfo = new(CoreData.ElevatorPath);
        foreach (string argument in new[] { "--integrity", "High", "winget.exe", "upgrade" })
            startInfo.ArgumentList.Add(argument);
        startInfo.Environment.Clear();
        startInfo.Environment["UNIGETUI_FALLBACK_TEST"] = "a b&c";

        Assert.True(ElevatorTokenSwitchFallback.ApplyPipedMode(startInfo));

        string[] arguments = [.. startInfo.ArgumentList];
        Assert.Equal(["--piped", "--wait", "--integrity", "High", launcher, ElevatorTokenSwitchFallback.LauncherCommand], arguments[..6]);
        Assert.Equal(["winget.exe", "upgrade"], arguments[7..]);
        var environment = ElevatorTokenSwitchFallback.DecodeDelta(arguments[6], out bool replace);
        Assert.True(replace);
        Assert.Equal([("UNIGETUI_FALLBACK_TEST", (string?)"a b&c")], environment);
    }

    [WindowsFact]
    public void TheLauncherReplacesTheEnvironmentForwardsInputAndRelaysTheExitCode()
    {
        string output = WriteLauncherChild();
        Environment.SetEnvironmentVariable("UNIGETUI_LAUNCHER_LEAK", "1");
        try
        {
            string encoded = ElevatorTokenSwitchFallback.EncodeDelta(
                [
                    ("SystemRoot", Environment.GetEnvironmentVariable("SystemRoot")),
                    ("UNIGETUI_LAUNCHER_TEST", "a b&c\"%x%^"),
                ],
                replace: true
            );

            int exitCode = RunLauncher(encoded, "hello-from-stdin");

            Assert.Equal(7, exitCode);
            Assert.Equal(
                ["UNIGETUI_LAUNCHER_TEST=a b&c\"%x%^", "STDIN=hello-from-stdin"],
                File.ReadAllLines(output)
            );
        }
        finally
        {
            Environment.SetEnvironmentVariable("UNIGETUI_LAUNCHER_LEAK", null);
        }
    }

    [WindowsFact]
    public void TheLauncherAppliesADeltaOnTopOfItsOwnEnvironment()
    {
        string output = WriteLauncherChild();
        Environment.SetEnvironmentVariable("UNIGETUI_LAUNCHER_LEAK", "1");
        Environment.SetEnvironmentVariable("UNIGETUI_LAUNCHER_KEPT", "kept");
        try
        {
            string encoded = ElevatorTokenSwitchFallback.EncodeDelta(
                [("UNIGETUI_LAUNCHER_LEAK", null), ("UNIGETUI_LAUNCHER_TEST", "value")]
            );

            Assert.Equal(7, RunLauncher(encoded, "x"));
            Assert.Equal(
                ["UNIGETUI_LAUNCHER_KEPT=kept", "UNIGETUI_LAUNCHER_TEST=value", "STDIN=x"],
                File.ReadAllLines(output)
            );
        }
        finally
        {
            Environment.SetEnvironmentVariable("UNIGETUI_LAUNCHER_LEAK", null);
            Environment.SetEnvironmentVariable("UNIGETUI_LAUNCHER_KEPT", null);
        }
    }

    [WindowsFact]
    public void TheLauncherReportsAProgramThatCannotStart()
    {
        int exitCode = ElevatorTokenSwitchFallback.RunEnvironmentLauncher(
            [ElevatorTokenSwitchFallback.EncodeDelta([]), Path.Combine(_testRoot, "missing.exe")],
            () => new MemoryStream(),
            killOnClose: false
        );

        Assert.Equal(2, exitCode);
    }

    private string WriteLauncherChild()
    {
        Directory.CreateDirectory(_testRoot);
        File.WriteAllLines(Path.Combine(_testRoot, "child.cmd"),
        [
            "@echo off",
            "set UNIGETUI_LAUNCHER_>\"%~dp0output.txt\"",
            "set /p LINE=",
            "echo STDIN=%LINE%>>\"%~dp0output.txt\"",
            "exit /b 7",
        ]);
        return Path.Combine(_testRoot, "output.txt");
    }

    private int RunLauncher(string encoded, string input) =>
        ElevatorTokenSwitchFallback.RunEnvironmentLauncher(
            [encoded, Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d", "/c", Path.Combine(_testRoot, "child.cmd")],
            () => new MemoryStream(System.Text.Encoding.ASCII.GetBytes(input + "\r\n")),
            killOnClose: false
        );

    [WindowsFact]
    public async Task ADeniedTokenSwitchIsRetriedInPipedMode()
    {
        string arguments = WriteElevator();

        using var first = new ElevatedOperation();
        await first.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Succeeded, first.Status);
        Assert.True(ElevatorTokenSwitchFallback.IsDenied);
        Assert.Equal(["--piped --wait tool update"], File.ReadAllLines(Path.Combine(_testRoot, "calls")));
        Assert.Equal("--piped --wait tool update", File.ReadAllText(arguments).Trim());
        Assert.Contains(first.GetOutput(), line => line.Item1.Contains("[--piped] [--wait] [tool] [update]"));

        using var second = new ElevatedOperation();
        await second.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Succeeded, second.Status);
        Assert.Equal(
            ["--piped --wait tool update", "--piped --wait tool update"],
            File.ReadAllLines(Path.Combine(_testRoot, "calls"))
        );
    }

    [WindowsFact]
    public async Task APipedRunThatStillFailsIsNotRetriedAgain()
    {
        ElevatorTokenSwitchFallback.RecordDenial();
        Directory.CreateDirectory(_testRoot);
        string path = Path.Combine(_testRoot, "elevator.cmd");
        File.WriteAllLines(path,
        [
            "@echo off",
            $"echo %*>>\"{Path.Combine(_testRoot, "calls")}\"",
            "echo Server Error: Setting token failed. 1>&2",
            "echo Error: Failed to substitute token. 1>&2",
            "exit /b 999",
        ]);
        CoreData.ElevatorPath = path;
        CoreData.ElevatorArgs = "";

        using var operation = new ElevatedOperation();
        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Failed, operation.Status);
        Assert.Single(File.ReadAllLines(Path.Combine(_testRoot, "calls")));
    }

    private string WriteElevator()
    {
        Directory.CreateDirectory(_testRoot);
        string calls = Path.Combine(_testRoot, "calls");
        string arguments = Path.Combine(_testRoot, "arguments");
        string path = Path.Combine(_testRoot, "elevator.cmd");
        File.WriteAllLines(path,
        [
            "@echo off",
            "if not \"%~1\"==\"--piped\" (",
            "  echo Server Error: Setting token failed. 1>&2",
            "  echo Access is denied. 1>&2",
            "  echo Error: Failed to substitute token. Connection from server lost. 1>&2",
            "  exit /b 999",
            ")",
            $"echo %*>>\"{calls}\"",
            $"echo %*>\"{arguments}\"",
            "exit /b 0",
        ]);
        CoreData.ElevatorPath = path;
        CoreData.ElevatorArgs = "";
        return arguments;
    }

    private sealed class ElevatedOperation : AbstractProcessOperation
    {
        public ElevatedOperation()
            : base(queue_enabled: false)
        {
            Metadata.Title = "Elevated operation";
            Metadata.Status = "Running";
            Metadata.OperationInformation = "Elevated operation";
            Metadata.SuccessTitle = "Succeeded";
            Metadata.SuccessMessage = "Succeeded";
            Metadata.FailureTitle = "Failed";
            Metadata.FailureMessage = "Failed";
        }

        protected override void ApplyRetryAction(string retryMode) { }

        public override Task<Uri> GetOperationIcon() => Task.FromResult(new Uri("about:blank"));

        protected override void PrepareProcessStartInfo()
        {
            process.StartInfo.FileName = CoreData.ElevatorPath;
            SetArgumentVector(["tool", "update"]);
        }

        protected override Task<OperationVeredict> GetProcessVeredict(
            int ReturnCode,
            List<string> Output
        ) => Task.FromResult(ReturnCode == 0 ? OperationVeredict.Success : OperationVeredict.Failure);
    }
}
