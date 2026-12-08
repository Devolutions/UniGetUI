using System.Diagnostics;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.Operations.LockedFiles;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;
using UniGetUI.PackageOperations;

namespace UniGetUI.PackageEngine.Tests;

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
    [InlineData(PackageScope.Machine, null)]
    [InlineData(PackageScope.Machine, PackageScope.User)]
    [InlineData("", "--global")]
    [InlineData("", "-g")]
    [InlineData("", "-Scope:AllUsers")]
    [InlineData("", "--prefix=C:\\tools")]
    public void AnOperationThatMayTargetAnotherInstallDoesNotLookForProgramsUsingTheFolder(
        string requestedScope,
        string? argumentOrDetectedScope)
    {
        UseLockingProcesses(Locking(101, "Visual Studio Code", "Code.exe", LockingProcessKind.Window));
        var package = CreatePackage();
        var options = new InstallOptions { InstallationScope = requestedScope };
        if (requestedScope.Length > 0)
            package.OverridenOptions.Scope = argumentOrDetectedScope;
        else
            options.CustomParameters_Update = [argumentOrDetectedScope!];
        using var operation = new InspectableUpdateOperation(package, options);

        Assert.Equal(OperationVeredict.Failure, operation.GetProcessVeredictForTests(1, []));

        Assert.Empty(operation.LockingProcesses);
        Assert.False(PackageOperation.CanRetryClosingLockingApps(operation));
    }

    [Theory]
    [InlineData(PackageScope.Machine, PackageScope.Machine, "--force")]
    [InlineData("", PackageScope.User, "--force")]
    [InlineData("", null, "")]
    public void AnOperationOnTheInstallUniGetUIFoundLooksForProgramsUsingTheFolder(
        string requestedScope,
        string? detectedScope,
        string argument)
    {
        UseLockingProcesses(Locking(101, "Visual Studio Code", "Code.exe", LockingProcessKind.Window));
        var package = CreatePackage();
        package.OverridenOptions.Scope = detectedScope;
        var options = new InstallOptions { InstallationScope = requestedScope };
        if (argument.Length > 0)
            options.CustomParameters_Update = [argument];
        using var operation = new InspectableUpdateOperation(package, options);

        Assert.Equal(OperationVeredict.Failure, operation.GetProcessVeredictForTests(1, []));

        Assert.Equal([101], operation.LockingProcesses.Select(process => process.ProcessId));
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
    [InlineData(LockingProcessKind.Window, "", true)]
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
    public void RetryingToCloseThemClosesOnlyTheClosablePrograms()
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
        closeStep.MainThread().GetAwaiter().GetResult();

        Assert.Equal(OperationStatus.Succeeded, closeStep.Status);
        Assert.Equal([101], closed!.Select(process => process.ProcessId));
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
    public void AProgramThatRefusesToCloseFailsTheCloseStepWithoutBlockingTheRetry()
    {
        var code = Locking(101, "Visual Studio Code", "Code.exe", LockingProcessKind.Window);
        UseLockingProcesses(code);
        LockingProcessFinder.CloseOverride = _ => [code];
        using var operation = new InspectableUpdateOperation(CreatePackage(), new InstallOptions());
        operation.GetProcessVeredictForTests(1, []);

        operation.ApplyRetryActionForTests(AbstractOperation.RetryMode.Retry_CloseLockingApps);
        var step = Assert.Single(operation.AttemptPreOperationsForTests());
        step.Operation.MainThread().GetAwaiter().GetResult();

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

    [Theory]
    [InlineData(LockingProcessKind.Window)]
    [InlineData(LockingProcessKind.Console)]
    [InlineData(LockingProcessKind.Unknown)]
    public void AProgramWithNoNameIsNeverClosed(LockingProcessKind kind)
    {
        Assert.False(Locking(42, "", "", kind).CanBeClosed);
    }

    [Theory]
    [InlineData(LockingProcessKind.Window)]
    [InlineData(LockingProcessKind.Console)]
    [InlineData(LockingProcessKind.Unknown)]
    public void AProgramOfAnotherUserSessionIsNeverClosed(LockingProcessKind kind)
    {
        Assert.True(Locking(42, "Terminal", "bash.exe", kind).CanBeClosed);
        Assert.False((Locking(42, "Terminal", "bash.exe", kind) with { InAnotherSession = true }).CanBeClosed);
    }

    [Fact]
    public void AFolderTheManagerOnlyGuessesIsNotScanned()
    {
        UseLockingProcesses(Locking(101, "Visual Studio Code", "Code.exe", LockingProcessKind.Window));
        string folder = _installFolder;
        var manager = new PackageManagerBuilder()
            .ConfigureDetails(helper =>
            {
                helper.InstallLocationFactory = _ => folder;
                helper.OwnsInstallLocation = false;
            })
            .Build();
        using var operation = new InspectableUpdateOperation(CreatePackage(manager), new InstallOptions());

        Assert.Equal(OperationVeredict.Failure, operation.GetProcessVeredictForTests(1, []));

        Assert.Equal(folder, manager.DetailsHelper.GetInstallLocation(operation.Package));
        Assert.Empty(operation.LockingProcesses);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(PackageScope.User, true)]
    public void AFreshInstallLooksForProgramsOnlyWhenItsInstallIsKnown(string? detectedScope, bool scanned)
    {
        UseLockingProcesses(Locking(101, "Visual Studio Code", "Code.exe", LockingProcessKind.Window));
        var package = CreatePackage();
        package.OverridenOptions.Scope = detectedScope;
        using var operation = new InspectableInstallOperation(package, new InstallOptions());

        Assert.Equal(OperationVeredict.Failure, operation.GetProcessVeredictForTests(1, []));

        Assert.Equal(scanned, operation.LockingProcesses.Count > 0);
    }

    [Fact]
    public void NamesTheBrokerWasToldToCloseAreNotKeptForALaterRetry()
    {
        using var operation = new InspectableUpdateOperation(
            CreatePackage(),
            new InstallOptions { KillBeforeOperation = ["code.exe"] }
        );
        operation.AddBrokerKillBeforeOperation(["bash.exe"]);

        Assert.Equal(["code.exe", "bash.exe"], operation.Options.KillBeforeOperation);
        Assert.Equal(["code.exe"], operation.OptionsToRetryLater().KillBeforeOperation);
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

    [Theory]
    [InlineData("venv", "site-packages")]
    [InlineData(".cargo", "bin")]
    [InlineData(".dotnet", "tools")]
    [InlineData("chocolatey", "bin")]
    [InlineData("npm", "node_modules")]
    public void FoldersSharedByManyPackagesAreNeverScanned(string parent, string shared)
    {
        string folder = Path.Join(_installFolder, parent, shared);
        Directory.CreateDirectory(folder);

        Assert.False(LockingProcessFinder.IsScannableFolder(folder));
        Assert.True(LockingProcessFinder.IsScannableFolder(Path.Join(_installFolder, parent)));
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

    private sealed class InspectableInstallOperation : InstallPackageOperation
    {
        public InspectableInstallOperation(IPackage package, InstallOptions options)
            : base(package, options, IgnoreParallelInstalls: true) { }

        public OperationVeredict GetProcessVeredictForTests(int returnCode, List<string> output)
            => GetProcessVeredict(returnCode, output).GetAwaiter().GetResult();
    }
}
