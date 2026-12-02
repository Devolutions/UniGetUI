using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.SettingsEngine.SecureSettings;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageOperations;

namespace UniGetUI.PackageEngine.Tests;

// A script stands in for sudo: canceling must reach it as SIGTERM, which sudo relays to its root
// command, and kill it only if it is still running after the grace period.
[Collection(nameof(OperationOrchestrationTestCollection))]
public sealed class ElevatedProcessCancelTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        Path.GetTempPath(),
        nameof(ElevatedProcessCancelTests),
        Guid.NewGuid().ToString("N")
    );
    private readonly string _previousElevator = CoreData.ElevatorPath;
    private readonly TimeSpan _previousGracePeriod = AbstractProcessOperation.ElevatedStopGracePeriod;

    public ElevatedProcessCancelTests()
    {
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
        AbstractProcessOperation.ElevatedStopGracePeriod = _previousGracePeriod;
        Settings.ResetSettings();
        CoreData.TEST_DataDirectoryOverride = null;
        SecureSettings.TEST_SecureSettingsRootOverride = null;
        try
        {
            Directory.Delete(_testRoot, recursive: true);
        }
        catch (IOException) { }
    }

    [UnixFact]
    public async Task CancelingAnElevatedProcessSendsItSigterm()
    {
        string elevator = WriteElevator(
            """
            trap 'kill $child; echo terminated > "$1/signal"; exit 143' TERM
            """
        );

        using var operation = new ElevatedOperation(elevator, _testRoot);
        Task run = operation.MainThread();
        await WaitForStartAsync();

        operation.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(OperationStatus.Canceled, operation.Status);
        Assert.Equal("terminated", File.ReadAllText(Path.Combine(_testRoot, "signal")).Trim());
    }

    [UnixFact]
    public async Task AnElevatedProcessIgnoringSigtermIsKilledAfterTheGracePeriod()
    {
        AbstractProcessOperation.ElevatedStopGracePeriod = TimeSpan.FromSeconds(1);
        string elevator = WriteElevator("trap '' TERM");

        using var operation = new ElevatedOperation(elevator, _testRoot);
        Task run = operation.MainThread();
        await WaitForStartAsync();

        operation.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(OperationStatus.Canceled, operation.Status);
    }

    private string WriteElevator(string trap)
    {
        string path = Path.Combine(_testRoot, "fake-sudo.sh");
        File.WriteAllText(
            path,
            $"""
            #!/bin/sh
            sleep 60 &
            child=$!
            {trap}
            echo started > "$1/started"
            wait $child

            """
        );
        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        );
        CoreData.ElevatorPath = path;
        return path;
    }

    private async Task WaitForStartAsync()
    {
        string marker = Path.Combine(_testRoot, "started");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!File.Exists(marker))
            await Task.Delay(50, timeout.Token);
    }

    private sealed class ElevatedOperation : AbstractProcessOperation
    {
        private readonly string _elevator;
        private readonly string _markerDirectory;

        public ElevatedOperation(string elevator, string markerDirectory)
            : base(queue_enabled: false)
        {
            _elevator = elevator;
            _markerDirectory = markerDirectory;
            Metadata.Title = "Elevated cancel";
            Metadata.Status = "Running";
            Metadata.OperationInformation = "Elevated cancel";
            Metadata.SuccessTitle = "Succeeded";
            Metadata.SuccessMessage = "Succeeded";
            Metadata.FailureTitle = "Failed";
            Metadata.FailureMessage = "Failed";
        }

        protected override void ApplyRetryAction(string retryMode) { }

        public override Task<Uri> GetOperationIcon() => Task.FromResult(new Uri("about:blank"));

        protected override void PrepareProcessStartInfo()
        {
            process.StartInfo.FileName = _elevator;
            SetArgumentVector([_markerDirectory]);
        }

        protected override Task<OperationVeredict> GetProcessVeredict(
            int ReturnCode,
            List<string> Output
        ) => Task.FromResult(ReturnCode == 0 ? OperationVeredict.Success : OperationVeredict.Failure);
    }
}

file sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows())
            Skip = "Runs on Linux and macOS only";
    }
}
