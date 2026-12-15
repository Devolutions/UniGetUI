using System.Diagnostics;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.Operations.LockedFiles;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;
using UniGetUI.PackageOperations;

namespace UniGetUI.PackageEngine.Tests;

[Collection(nameof(OperationOrchestrationTestCollection))]
public sealed class LockingProcessesTests : IDisposable
{
    private readonly string _installFolder;

    public LockingProcessesTests()
    {
        _installFolder = Path.Join(Path.GetTempPath(), "UniGetUI-locking-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_installFolder);
    }

    public void Dispose()
    {
        LockingProcessFinder.FindOverride = null;
        LockingProcessFinder.CloseOverride = null;
        try
        {
            Directory.Delete(_installFolder, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void AFailedUpdateNamesTheProgramsUsingTheInstallFolder()
    {
        UseLockingProcesses(
            Locking(101, "Visual Studio Code", "Code.exe", LockingProcessKind.Window),
            Locking(102, "", "bash.exe", LockingProcessKind.Console)
        );
        using var operation = new InspectableUpdateOperation(CreatePackage(), new InstallOptions());

        Assert.Equal(OperationVeredict.Failure, operation.GetProcessVeredictForTests(1, []));

        Assert.Equal([101, 102], operation.LockingProcesses.Select(process => process.ProcessId));
        Assert.Equal(
            [
                "Git is in use by these programs:",
                "• Visual Studio Code (Code.exe)",
                "• bash.exe",
                "Close them, then try again",
            ],
            operation.Metadata.FailureMessage.Split('\n')
        );
        Assert.True(PackageOperation.CanRetryClosingLockingApps(operation));
    }

    [Theory]
    [InlineData("Terminal", "mintty.exe", "Terminal (mintty.exe)")]
    [InlineData("bash", "bash.exe", "bash.exe")]
    [InlineData("", "bash.exe", "bash.exe")]
    [InlineData("Windows PowerShell 5.1", "", "Windows PowerShell 5.1")]
    [InlineData("", "", "PID 42")]
    public void ProgramsAreNamedByTheirAppNameAndExecutable(string appName, string executable, string expected)
    {
        var process = new LockingProcess(42, 0, appName, executable, LockingProcessKind.Window);

        Assert.Equal(expected, process.DisplayName);
    }

    [Fact]
    public void AManagerExplanationIsNotReplacedByTheProgramsUsingTheFolder()
    {
        int lookups = 0;
        LockingProcessFinder.FindOverride = folder =>
        {
            lookups++;
            return [Locking(101, "Visual Studio Code", "Code.exe", LockingProcessKind.Window)];
        };
        var manager = new PackageManagerBuilder()
            .ConfigureDetails(helper => helper.InstallLocationFactory = _ => _installFolder)
            .ConfigureOperation(helper =>
                helper.FailureExplanationFactory = (_, _, _, _) => "Nothing newer is available")
            .Build();
        using var operation = new InspectableUpdateOperation(CreatePackage(manager), new InstallOptions());

        operation.GetProcessVeredictForTests(1, []);

        Assert.Equal("Nothing newer is available", operation.Metadata.FailureMessage);
        Assert.Empty(operation.LockingProcesses);
        Assert.Equal(0, lookups);
    }

    [Fact]
    public void ASuccessfulOperationDoesNotLookForProgramsUsingTheFolder()
    {
        int lookups = 0;
        LockingProcessFinder.FindOverride = _ =>
        {
            lookups++;
            return [Locking(101, "Visual Studio Code", "Code.exe", LockingProcessKind.Window)];
        };
        using var operation = new InspectableUpdateOperation(CreatePackage(), new InstallOptions());

        Assert.Equal(OperationVeredict.Success, operation.GetProcessVeredictForTests(0, []));

        Assert.Empty(operation.LockingProcesses);
        Assert.Equal(0, lookups);
    }

    [Fact]
    public void ALaterAttemptForgetsTheProgramsFoundByAnEarlierOne()
    {
        UseLockingProcesses(Locking(101, "Visual Studio Code", "Code.exe", LockingProcessKind.Window));
        using var operation = new InspectableUpdateOperation(CreatePackage(), new InstallOptions());
        string genericMessage = operation.Metadata.FailureMessage;

        operation.GetProcessVeredictForTests(1, []);
        Assert.NotEmpty(operation.LockingProcesses);

        UseLockingProcesses();
        operation.GetProcessVeredictForTests(1, []);

        Assert.Empty(operation.LockingProcesses);
        Assert.Equal(genericMessage, operation.Metadata.FailureMessage);
        Assert.False(PackageOperation.CanRetryClosingLockingApps(operation));
    }

    [Fact]
    public void ProgramsThatCannotBeClosedKeepTheGenericMessageAndOfferNoCloseRetry()
    {
        UseLockingProcesses(
            Locking(201, "Contoso Sync Service", "sync.exe", LockingProcessKind.Service),
            Locking(202, "Windows Explorer", "explorer.exe", LockingProcessKind.Explorer),
            Locking(203, "", "", LockingProcessKind.Unknown),
            Locking(4, "System", "System.exe", LockingProcessKind.Critical)
        );
        using var operation = new InspectableUpdateOperation(CreatePackage(), new InstallOptions());
        string genericMessage = operation.Metadata.FailureMessage;

        operation.GetProcessVeredictForTests(1, []);

        Assert.Equal(genericMessage, operation.Metadata.FailureMessage);
        Assert.Empty(operation.LockingProcesses);
        Assert.False(PackageOperation.CanRetryClosingLockingApps(operation));
    }

    [Fact]
    public void OnlyTheProgramsThatCanBeClosedAreListed()
    {
        UseLockingProcesses(
            Locking(4, "System", "System.exe", LockingProcessKind.Critical),
            Locking(203, "", "", LockingProcessKind.Unknown),
            Locking(201, "Defender", "MsSense.exe", LockingProcessKind.Service),
            Locking(102, "", "bash.exe", LockingProcessKind.Console),
            Locking(103, "Terminal", "mintty.exe", LockingProcessKind.Window)
        );
        using var operation = new InspectableUpdateOperation(CreatePackage(), new InstallOptions());

        operation.GetProcessVeredictForTests(1, []);

        Assert.Equal([102, 103], operation.LockingProcesses.Select(process => process.ProcessId).Order());
        Assert.Equal(
            [
                "Git is in use by these programs:",
                "• bash.exe",
                "• Terminal (mintty.exe)",
                "Close them, then try again",
            ],
            operation.Metadata.FailureMessage.Split('\n')
        );
    }

    [Theory]
    [InlineData(LockingProcessKind.Window, "app.exe", true)]
    [InlineData(LockingProcessKind.Console, "app.exe", true)]
    [InlineData(LockingProcessKind.Unknown, "git-bash.exe", true)]
    [InlineData(LockingProcessKind.Unknown, "", false)]
    [InlineData(LockingProcessKind.Service, "app.exe", false)]
    [InlineData(LockingProcessKind.Explorer, "explorer.exe", false)]
    [InlineData(LockingProcessKind.Critical, "System.exe", false)]
    public void OnlyProgramsThatCanBeIdentifiedAndSafelyEndedCanBeClosed(
        LockingProcessKind kind,
        string executable,
        bool canBeClosed)
    {
        Assert.Equal(canBeClosed, Locking(42, "App", executable, kind).CanBeClosed);
    }

    [Fact]
    public async Task RetryingToCloseThemClosesOnlyTheClosablePrograms()
    {
        UseLockingProcesses(
            Locking(101, "Visual Studio Code", "Code.exe", LockingProcessKind.Window),
            Locking(201, "Contoso Sync Service", "sync.exe", LockingProcessKind.Service)
        );
        IReadOnlyList<LockingProcess>? closed = null;
        LockingProcessFinder.CloseOverride = processes =>
        {
            closed = processes;
            return [];
        };
        using var operation = new InspectableUpdateOperation(CreatePackage(), new InstallOptions());
        operation.GetProcessVeredictForTests(1, []);

        operation.ApplyRetryActionForTests(AbstractOperation.RetryMode.Retry_CloseLockingApps);
        var closeStep = Assert.IsType<CloseLockingProcessesOperation>(
            Assert.Single(operation.AttemptPreOperationsForTests()).Operation
        );
        await closeStep.MainThread().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(OperationStatus.Succeeded, closeStep.Status);
        Assert.Equal([101], closed!.Select(process => process.ProcessId));
    }

    [Fact]
    public void ARunHereWithDelegationOnStillOffersToCloseThePrograms()
    {
        // With delegation on, an operation the Agent would not take runs here, and can find
        // programs locking its files like any other run here.
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            UseLockingProcesses(Locking(101, "Visual Studio Code", "Code.exe", LockingProcessKind.Window));
            string folder = _installFolder;
            var manager = new PackageManagerBuilder()
                .WithName("Chocolatey")
                .ConfigureDetails(helper => helper.InstallLocationFactory = _ => folder)
                .Build();
            using var operation = new InspectableUpdateOperation(CreatePackage(manager), new InstallOptions());

            operation.GetProcessVeredictForTests(1, []);

            Assert.False(operation.RanThroughAgent);
            Assert.True(PackageOperation.CanRetryClosingLockingApps(operation));
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
        }
    }

    [Fact]
    public void AnAttemptThatClosesProgramsFirstSaysSo()
    {
        // The elevated-updates tip leaves out such updates: the programs are not in its options.
        UseLockingProcesses(Locking(101, "Visual Studio Code", "Code.exe", LockingProcessKind.Window));
        using var operation = new InspectableUpdateOperation(CreatePackage(), new InstallOptions());
        operation.GetProcessVeredictForTests(1, []);
        Assert.False(operation.ClosedProgramsFirst);

        operation.ApplyRetryActionForTests(AbstractOperation.RetryMode.Retry_CloseLockingApps);
        Assert.True(operation.ClosedProgramsFirst);
        Assert.Empty(operation.Options.KillBeforeOperation);

        operation.ApplyRetryActionForTests(AbstractOperation.RetryMode.Retry);
        Assert.False(operation.ClosedProgramsFirst);
    }

    [Fact]
    public void APlainRetryDoesNotCloseAnything()
    {
        UseLockingProcesses(Locking(101, "Visual Studio Code", "Code.exe", LockingProcessKind.Window));
        using var operation = new InspectableUpdateOperation(CreatePackage(), new InstallOptions());
        operation.GetProcessVeredictForTests(1, []);
        operation.ApplyRetryActionForTests(AbstractOperation.RetryMode.Retry_CloseLockingApps);

        operation.ApplyRetryActionForTests(AbstractOperation.RetryMode.Retry);

        Assert.Empty(operation.AttemptPreOperationsForTests());
    }

    [Fact]
    public async Task AProgramThatRefusesToCloseFailsTheCloseStepWithoutBlockingTheRetry()
    {
        var code = Locking(101, "Visual Studio Code", "Code.exe", LockingProcessKind.Window);
        UseLockingProcesses(code);
        LockingProcessFinder.CloseOverride = _ => [code];
        using var operation = new InspectableUpdateOperation(CreatePackage(), new InstallOptions());
        operation.GetProcessVeredictForTests(1, []);

        operation.ApplyRetryActionForTests(AbstractOperation.RetryMode.Retry_CloseLockingApps);
        var step = Assert.Single(operation.AttemptPreOperationsForTests());
        await step.Operation.MainThread().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(step.MustSucceed);
        Assert.Equal(OperationStatus.Failed, step.Operation.Status);
    }

    [Fact]
    public void LongListsOfProgramsAreShortened()
    {
        var processes = Enumerable.Range(1, 8)
            .Select(i => Locking(i, "", $"tool{i}.exe", LockingProcessKind.Console))
            .Append(Locking(9, "", "tool1.exe", LockingProcessKind.Console))
            .ToArray();

        string list = LockingProcessNames.BulletList(processes);

        Assert.Equal(["• tool1.exe", "• tool2.exe", "• tool3.exe", "• 5 more"], list.Split('\n'));
    }

    [Fact]
    public void ShortListsOfProgramsAreListedInFull()
    {
        var processes = Enumerable.Range(1, 4)
            .Select(i => Locking(i, "", $"tool{i}.exe", LockingProcessKind.Console))
            .ToArray();

        string list = LockingProcessNames.BulletList(processes);

        Assert.Equal(["• tool1.exe", "• tool2.exe", "• tool3.exe", "• tool4.exe"], list.Split('\n'));
    }

    [Fact]
    public void BroadFoldersAreNeverScanned()
    {
        if (!OperatingSystem.IsWindows())
            return;

        Assert.False(LockingProcessFinder.IsScannableFolder(Path.GetPathRoot(Environment.SystemDirectory)!));
        Assert.False(LockingProcessFinder.IsScannableFolder(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)));
        Assert.False(LockingProcessFinder.IsScannableFolder(Environment.GetFolderPath(Environment.SpecialFolder.Windows)));
        Assert.False(LockingProcessFinder.IsScannableFolder(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        Assert.False(LockingProcessFinder.IsScannableFolder(Directory.GetParent(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))!.FullName));
        Assert.False(LockingProcessFinder.IsScannableFolder(Path.GetTempPath()));
        Assert.False(LockingProcessFinder.IsScannableFolder(Path.Join(_installFolder, "missing")));
        Assert.True(LockingProcessFinder.IsScannableFolder(_installFolder));
    }

    [Fact]
    public void AFolderSharedByEveryPythonPackageIsNeverScanned()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string sitePackages = Directory.CreateDirectory(Path.Join(_installFolder, "Lib", "site-packages")).FullName;
        string package = Directory.CreateDirectory(Path.Join(sitePackages, "numpy")).FullName;

        Assert.False(LockingProcessFinder.IsScannableFolder(sitePackages));
        Assert.True(LockingProcessFinder.IsScannableFolder(package));
    }

    [Fact]
    public void AFolderOfProgramsSharedByManyPackagesIsNeverScanned()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string sharedBin = Directory.CreateDirectory(Path.Join(_installFolder, ".cargo", "bin")).FullName;

        Assert.False(LockingProcessFinder.IsScannableFolder(sharedBin));
        Assert.True(LockingProcessFinder.IsScannableFolder(Path.GetDirectoryName(sharedBin)!));
    }

    [Fact]
    public void AVcpkgTripletFolderSharedByEveryLibraryIsNeverScanned()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string root = Directory.CreateDirectory(Path.Join(_installFolder, "vcpkg")).FullName;
        File.WriteAllText(Path.Join(root, ".vcpkg-root"), "");
        string triplet = Directory.CreateDirectory(Path.Join(root, "installed", "x64-windows")).FullName;
        string package = Directory.CreateDirectory(Path.Join(root, "packages", "zlib_x64-windows")).FullName;

        Assert.False(LockingProcessFinder.IsScannableFolder(triplet));
        Assert.True(LockingProcessFinder.IsScannableFolder(package));
    }

    [Fact]
    public void AClosingCanceledBeforeItStartsEndsNothing()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string library = Path.Join(_installFolder, "contoso.dll");
        File.WriteAllBytes(library, [0x4D, 0x5A]);

        using var holder = StartFileHolder(library);
        try
        {
            var locking = Assert.Single(
                LockingProcessFinder.FindInFolder(_installFolder),
                process => process.ProcessId == holder.Id);
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();

            Assert.Throws<OperationCanceledException>(() => LockingProcessFinder.Close([locking], canceled.Token));
            Assert.False(holder.HasExited);
        }
        finally
        {
            if (!holder.HasExited)
                holder.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void RestartManagerFindsAndEndsAConsoleProgramHoldingAFileOfTheFolder()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string library = Path.Join(_installFolder, "bin", "contoso.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(library)!);
        File.WriteAllBytes(library, [0x4D, 0x5A]);
        File.WriteAllText(Path.Join(_installFolder, "readme.txt"), "not scanned");

        using var holder = StartFileHolder(library);
        try
        {
            var found = LockingProcessFinder.FindInFolder(_installFolder);

            var locking = Assert.Single(found, process => process.ProcessId == holder.Id);
            Assert.Equal("powershell.exe", locking.ExecutableName, ignoreCase: true);
            Assert.Equal(LockingProcessKind.Console, locking.Kind);
            Assert.True(locking.CanBeClosed);
            Assert.DoesNotContain(found, process => process.ProcessId == Environment.ProcessId);

            var stillRunning = LockingProcessFinder.Close([locking]);

            Assert.Empty(stillRunning);
            Assert.True(holder.WaitForExit(10_000));
            Assert.Empty(LockingProcessFinder.FindInFolder(_installFolder));
        }
        finally
        {
            if (!holder.HasExited)
                holder.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void TheCurrentProcessIsNeverListed()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string library = Path.Join(_installFolder, "contoso.dll");
        File.WriteAllBytes(library, [0x4D, 0x5A]);
        using var handle = File.Open(library, FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.Empty(LockingProcessFinder.FindInFolder(_installFolder));
    }

    private static Process StartFileHolder(string path)
    {
        string script =
            $"$f = [IO.File]::Open('{path.Replace("'", "''")}', 'Open', 'Read', 'None'); "
            + "[Console]::Out.WriteLine('ready'); [Console]::Out.Flush(); Start-Sleep -Seconds 60";
        var process = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Join(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", script },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        })!;
        var ready = process.StandardOutput.ReadLineAsync();
        if (!ready.Wait(TimeSpan.FromSeconds(30)) || ready.Result != "ready")
        {
            process.Kill(entireProcessTree: true);
            throw new InvalidOperationException("The file holder did not start");
        }
        return process;
    }

    private void UseLockingProcesses(params LockingProcess[] processes)
    {
        string folder = _installFolder;
        LockingProcessFinder.FindOverride = requested =>
            string.Equals(requested, folder, StringComparison.OrdinalIgnoreCase) ? processes : [];
    }

    private IPackage CreatePackage(IPackageManager? manager = null)
    {
        string folder = _installFolder;
        manager ??= new PackageManagerBuilder()
            .ConfigureDetails(helper => helper.InstallLocationFactory = _ => folder)
            .Build();
        return new PackageBuilder()
            .WithManager(manager)
            .WithId("Git.Git")
            .WithName("Git")
            .WithVersion("2.50.0")
            .WithNewVersion("2.51.0")
            .Build();
    }

    private static LockingProcess Locking(int processId, string appName, string executable, LockingProcessKind kind)
        => new(processId, 0, appName, executable, kind);

    private sealed class InspectableUpdateOperation : UpdatePackageOperation
    {
        public InspectableUpdateOperation(IPackage package, InstallOptions options)
            : base(package, options, IgnoreParallelInstalls: true) { }

        public IReadOnlyList<InnerOperation> AttemptPreOperationsForTests() => GetAttemptPreOperations();

        public void ApplyRetryActionForTests(string retryMode) => ApplyRetryAction(retryMode);

        public OperationVeredict GetProcessVeredictForTests(int returnCode, List<string> output)
            => GetProcessVeredict(returnCode, output).GetAwaiter().GetResult();
    }
}
