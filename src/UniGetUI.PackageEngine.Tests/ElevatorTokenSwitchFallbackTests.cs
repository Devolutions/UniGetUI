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
    private readonly IsolatedUserConfigurationFixture _configuration;

    public ElevatorTokenSwitchFallbackTests(IsolatedUserConfigurationFixture configuration)
    {
        _configuration = configuration;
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
        CoreData.TEST_DataDirectoryOverride = _configuration.DataDirectory;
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
    public void TheEnvironmentRoundTrips()
    {
        Dictionary<string, string?> environment = new(StringComparer.OrdinalIgnoreCase)
        {
            ["TEMP"] = @"C:\Users\me\AppData\Local\Temp\UniGetUI\ElevatedWinGetTemp",
            ["HTTPS_PROXY"] = "http://user:p%40ss^&\"word@proxy:8080",
            ["UNICODE"] = "caf\u00e9 \u65e5\u672c",
            ["EMPTY"] = "",
            ["REMOVED"] = null,
        };

        var decoded = ElevatorTokenSwitchFallback.DecodeEnvironment(ElevatorTokenSwitchFallback.EncodeEnvironment(environment));

        Assert.Equal(
            environment.Where(entry => entry.Value is not null).OrderBy(entry => entry.Key),
            decoded.Select(entry => new KeyValuePair<string, string?>(entry.Key, entry.Value)).OrderBy(entry => entry.Key)
        );
        Assert.Empty(ElevatorTokenSwitchFallback.DecodeEnvironment(ElevatorTokenSwitchFallback.EncodeEnvironment([])));
    }

    [Fact]
    public void TheHeaderIsReadWithoutConsumingTheRestOfTheInput()
    {
        using MemoryStream input = new(System.Text.Encoding.ASCII.GetBytes("header\r\nrest of input"));

        Assert.Equal("header", ElevatorTokenSwitchFallback.ReadEnvironmentHeader(input));
        Assert.Equal("rest of input", new StreamReader(input).ReadToEnd());
        Assert.Null(ElevatorTokenSwitchFallback.ReadEnvironmentHeader(new MemoryStream("no newline"u8.ToArray())));
    }

    [WindowsFact]
    public void PipedModeKeepsTheEnvironmentOffTheCommandLine()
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
        startInfo.Environment["UNIGETUI_FALLBACK_TEST"] = "secret";

        PipedElevation? piped = ElevatorTokenSwitchFallback.ApplyPipedMode(startInfo);

        Assert.NotNull(piped);
        Assert.Equal(
            ["--piped", "--wait", "--integrity", "High", launcher, ElevatorTokenSwitchFallback.LauncherCommand, "winget.exe", "upgrade"],
            startInfo.ArgumentList
        );
        Assert.Equal(
            new Dictionary<string, string> { ["UNIGETUI_FALLBACK_TEST"] = "secret" },
            ElevatorTokenSwitchFallback.DecodeEnvironment(piped.StandardInputHeader!)
        );
    }

    [WindowsFact]
    public void TheLauncherReplacesTheEnvironmentForwardsInputAndRelaysTheExitCode()
    {
        string output = WriteLauncherChild();
        Environment.SetEnvironmentVariable("UNIGETUI_LAUNCHER_LEAK", "1");
        try
        {
            string header = ElevatorTokenSwitchFallback.EncodeEnvironment(
                new Dictionary<string, string?>
                {
                    ["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot"),
                    ["UNIGETUI_LAUNCHER_TEST"] = "a b&c\"%x%^",
                }
            );

            int exitCode = RunLauncher(header + "\r\nhello-from-stdin\r\n");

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
    public void TheLauncherRefusesToRunWithoutAnEnvironment()
    {
        string output = WriteLauncherChild();

        Assert.Equal(1, RunLauncher("not base64!\r\n"));
        Assert.Equal(1, RunLauncher(""));
        Assert.False(File.Exists(output));
    }

    [WindowsFact]
    public void TheLauncherReportsAProgramThatCannotStart()
    {
        int exitCode = ElevatorTokenSwitchFallback.RunEnvironmentLauncher(
            [Path.Combine(_testRoot, "missing.exe")],
            new MemoryStream(System.Text.Encoding.ASCII.GetBytes(ElevatorTokenSwitchFallback.EncodeEnvironment([]) + "\r\n")),
            killOnClose: false
        );

        Assert.Equal(2, exitCode);
    }

    [WindowsFact]
    public async Task APipedOperationSendsItsEnvironmentOnStandardInput()
    {
        ElevatorTokenSwitchFallback.RecordDenial();
        Directory.CreateDirectory(_testRoot);
        string launcher = Path.Combine(_testRoot, "UniGetUI.exe");
        File.WriteAllText(launcher, "");
        ElevatorTokenSwitchFallback.LauncherPath = launcher;
        string arguments = Path.Combine(_testRoot, "arguments");
        string header = Path.Combine(_testRoot, "header");
        string path = Path.Combine(_testRoot, "elevator.cmd");
        File.WriteAllLines(path,
        [
            "@echo off",
            $"echo %*>\"{arguments}\"",
            "set /p HEADER=",
            $"echo %HEADER%>\"{header}\"",
            "exit /b 0",
        ]);
        CoreData.ElevatorPath = path;
        CoreData.ElevatorArgs = "";

        using var operation = new ElevatedOperation(minimalEnvironment: true);
        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Succeeded, operation.Status);
        Assert.Equal(
            $"--piped --wait {launcher} {ElevatorTokenSwitchFallback.LauncherCommand} tool update",
            File.ReadAllText(arguments).Trim()
        );
        Assert.Equal(
            ElevatedOperation.EnvironmentValue,
            ElevatorTokenSwitchFallback.DecodeEnvironment(File.ReadAllText(header).Trim())[ElevatedOperation.EnvironmentName]
        );
    }

    [WindowsFact]
    public async Task ACancelledPromptStillReportsTheElevatorsOutput()
    {
        ElevatorTokenSwitchFallback.RecordDenial();
        Directory.CreateDirectory(_testRoot);
        string launcher = Path.Combine(_testRoot, "UniGetUI.exe");
        File.WriteAllText(launcher, "");
        ElevatorTokenSwitchFallback.LauncherPath = launcher;
        string path = Path.Combine(_testRoot, "elevator.cmd");
        File.WriteAllLines(path,
        [
            "@echo off",
            "echo Error: The operation was canceled by the user. 1>&2",
            "exit /b 999",
        ]);
        CoreData.ElevatorPath = path;
        CoreData.ElevatorArgs = "";

        using var operation = new ElevatedOperation(padding: new string('x', 30000));
        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Failed, operation.Status);
        Assert.Equal(999, operation.LastReturnCode);
        Assert.Contains(operation.GetOutput(), line => line.Item1.Contains("canceled by the user"));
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

    private int RunLauncher(string input) =>
        ElevatorTokenSwitchFallback.RunEnvironmentLauncher(
            [Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d", "/c", Path.Combine(_testRoot, "child.cmd")],
            new MemoryStream(System.Text.Encoding.UTF8.GetBytes(input)),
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
        private readonly bool _minimalEnvironment;
        private readonly string? _padding;

        public ElevatedOperation(bool minimalEnvironment = false, string? padding = null)
            : base(queue_enabled: false)
        {
            _minimalEnvironment = minimalEnvironment;
            _padding = padding;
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

        public const string EnvironmentName = "UNIGETUI_OPERATION_TEST";
        public const string EnvironmentValue = "user:secret@proxy";

        protected override void PrepareProcessStartInfo()
        {
            if (_minimalEnvironment)
            {
                string? systemRoot = process.StartInfo.Environment["SystemRoot"];
                process.StartInfo.Environment.Clear();
                process.StartInfo.Environment["SystemRoot"] = systemRoot;
            }
            process.StartInfo.Environment[EnvironmentName] = EnvironmentValue;
            if (_padding is not null)
                process.StartInfo.Environment["UNIGETUI_PADDING"] = _padding;
            process.StartInfo.FileName = CoreData.ElevatorPath;
            SetArgumentVector(["tool", "update"]);
        }

        protected override Task<OperationVeredict> GetProcessVeredict(
            int ReturnCode,
            List<string> Output
        ) => Task.FromResult(ReturnCode == 0 ? OperationVeredict.Success : OperationVeredict.Failure);
    }
}
