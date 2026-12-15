using System.Diagnostics;
using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.SettingsEngine.SecureSettings;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageOperations;

namespace UniGetUI.PackageEngine.Tests;

// A script named sudo stands in for the elevator: it must be stopped with SIGTERM, which sudo relays
// to its root command, must not be asked for a password twice, and must let a cancel close its prompt.
[Collection(nameof(OperationOrchestrationTestCollection))]
public sealed class ElevatedProcessCancelTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        Path.GetTempPath(),
        nameof(ElevatedProcessCancelTests),
        Guid.NewGuid().ToString("N")
    );
    private readonly string _previousElevator = CoreData.ElevatorPath;
    private readonly string _previousElevatorArgs = CoreData.ElevatorArgs;
    private readonly TimeSpan _previousGracePeriod = AbstractProcessOperation.ElevatedStopGracePeriod;
    private readonly IsolatedUserConfigurationFixture _configuration;

    public ElevatedProcessCancelTests(IsolatedUserConfigurationFixture configuration)
    {
        _configuration = configuration;
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        string secureSettingsRoot = Path.Combine(_testRoot, "SecureSettings");
        SecureSettings.TEST_SecureSettingsRootOverride = secureSettingsRoot;
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        Directory.CreateDirectory(secureSettingsRoot);
        Settings.ResetSettings();
    }

    public void Dispose()
    {
        CoreData.ElevatorPath = _previousElevator;
        CoreData.ElevatorArgs = _previousElevatorArgs;
        AbstractProcessOperation.ElevatedStopGracePeriod = _previousGracePeriod;
        Settings.ResetSettings();
        CoreData.TEST_DataDirectoryOverride = _configuration.DataDirectory;
        SecureSettings.TEST_SecureSettingsRootOverride = null;
        StopProcessFromFile("orphan");
        StopProcessFromFile("prompting");
        try
        {
            Directory.Delete(_testRoot, recursive: true);
        }
        catch (IOException) { }
    }

    [UnixFact]
    public async Task CancelingAnElevatedProcessSendsItSigterm()
    {
        WriteElevator(
            $"""
            sleep 60 &
            child=$!
            trap 'kill $child; echo terminated > "{_testRoot}/signal"; exit 143' TERM
            echo started > "{_testRoot}/started"
            wait $child
            """
        );

        using var operation = new ElevatedOperation(cacheCredentials: false);
        Task run = operation.MainThread();
        await WaitForFileAsync("started");

        operation.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(OperationStatus.Canceled, operation.Status);
        Assert.Equal("terminated", File.ReadAllText(Path.Combine(_testRoot, "signal")).Trim());
    }

    [UnixFact]
    public async Task AnElevatedProcessIgnoringSigtermIsKilledAfterTheGracePeriod()
    {
        AbstractProcessOperation.ElevatedStopGracePeriod = TimeSpan.FromSeconds(1);
        WriteElevator(
            $"""
            sleep 60 &
            child=$!
            trap '' TERM
            echo started > "{_testRoot}/started"
            wait $child
            """
        );

        using var operation = new ElevatedOperation(cacheCredentials: false);
        Task run = operation.MainThread();
        await WaitForFileAsync("started");

        operation.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(OperationStatus.Canceled, operation.Status);
    }

    // Like sudo's root command, the orphan cannot be killed with the elevator and keeps its output.
    [UnixFact]
    public async Task AnOrphanKeepingTheOutputOpenDoesNotHoldACanceledOperation()
    {
        WriteElevator(
            $"""
            ( sleep 60 & echo $! > "{_testRoot}/orphan" )
            trap 'exit 143' TERM
            echo started > "{_testRoot}/started"
            sleep 60 &
            wait $!
            """
        );

        using var operation = new ElevatedOperation(cacheCredentials: false);
        Task run = operation.MainThread();
        await WaitForFileAsync("started");

        operation.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(OperationStatus.Canceled, operation.Status);
    }

    [UnixFact]
    public async Task ARefusedPasswordPromptIsNotShownAgain()
    {
        WriteElevator(
            $"""
            if [ "$1" = "-Av" ]; then exit 1; fi
            echo "$@" > "{_testRoot}/arguments"
            """
        );

        using var operation = new ElevatedOperation(cacheCredentials: true);
        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("-n -A command", File.ReadAllText(Path.Combine(_testRoot, "arguments")).Trim());
    }

    [UnixFact]
    public async Task CancelingDuringThePasswordPromptClosesIt()
    {
        WriteElevator(
            $"""
            if [ "$1" = "-Av" ]; then echo $$ > "{_testRoot}/prompting"; exec sleep 60; fi
            echo ran > "{_testRoot}/arguments"
            """
        );

        using var operation = new ElevatedOperation(cacheCredentials: true);
        Task run = operation.MainThread();
        await WaitForFileAsync("prompting");

        operation.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(OperationStatus.Canceled, operation.Status);
        Assert.False(File.Exists(Path.Combine(_testRoot, "arguments")));
        int prompt = int.Parse(File.ReadAllText(Path.Combine(_testRoot, "prompting")).Trim());
        Assert.True(HasExited(prompt));
    }

    [UnixFact]
    public async Task CancelingWhileAnotherOperationPromptsDoesNotWaitForThatPrompt()
    {
        WriteElevator(
            $"""
            if [ "$1" = "-Av" ]; then echo $$ > "{_testRoot}/prompting"; exec sleep 60; fi
            """
        );

        using var prompting = new ElevatedOperation(cacheCredentials: true);
        Task promptingRun = prompting.MainThread();
        await WaitForFileAsync("prompting");

        using var waiting = new ElevatedOperation(cacheCredentials: true);
        Task waitingRun = waiting.MainThread();
        await Task.Delay(500);

        waiting.Cancel();
        await waitingRun.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(OperationStatus.Canceled, waiting.Status);
        Assert.False(promptingRun.IsCompleted);

        prompting.Cancel();
        await promptingRun.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private void WriteElevator(string body)
    {
        string directory = Path.Combine(_testRoot, "bin");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "sudo");
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        );
        CoreData.ElevatorPath = path;
        CoreData.ElevatorArgs = "-A";
    }

    private async Task WaitForFileAsync(string name)
    {
        string marker = Path.Combine(_testRoot, name);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!File.Exists(marker) || new FileInfo(marker).Length == 0)
            await Task.Delay(50, timeout.Token);
    }

    private static bool HasExited(int processId)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return process.WaitForExit(5000);
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private void StopProcessFromFile(string name)
    {
        try
        {
            string path = Path.Combine(_testRoot, name);
            if (File.Exists(path) && int.TryParse(File.ReadAllText(path).Trim(), out int processId))
            {
                using Process process = Process.GetProcessById(processId);
                process.Kill();
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException) { }
    }

    private sealed class ElevatedOperation : AbstractProcessOperation
    {
        private readonly bool _cacheCredentials;

        public ElevatedOperation(bool cacheCredentials)
            : base(queue_enabled: false)
        {
            _cacheCredentials = cacheCredentials;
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
            SetArgumentVector(["-A", "command"]);
            if (_cacheCredentials)
                RequestCachingOfUACPrompt();
        }

        protected override Task<OperationVeredict> GetProcessVeredict(
            int ReturnCode,
            List<string> Output
        ) => Task.FromResult(ReturnCode == 0 ? OperationVeredict.Success : OperationVeredict.Failure);
    }

    private sealed class UnixFactAttribute : FactAttribute
    {
        public UnixFactAttribute()
        {
            if (OperatingSystem.IsWindows())
                Skip = "Runs on Linux and macOS only";
        }
    }
}
