using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Text;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine.AgentBroker;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Managers.BunManager;
using UniGetUI.PackageEngine.Managers.NpmManager;
using UniGetUI.PackageEngine.Managers.PipManager;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.Operations.LockedFiles;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Structs;
using UniGetUI.PackageEngine.Tests.Infrastructure;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;
using UniGetUI.PackageEngine.Tests.Infrastructure.Fakes;
using UniGetUI.PackageOperations;
using BrokerApiArchitecture = Devolutions.Now.Policy.Api.Architecture;
using BrokerApiCancelResponse = Devolutions.Now.Policy.Api.CancelResponse;
using BrokerApiCapabilitiesResponse = Devolutions.Now.Policy.Api.CapabilitiesResponse;
using BrokerApiConstants = Devolutions.Now.Policy.Api.BrokerApi;
using BrokerApiDecision = Devolutions.Now.Policy.Api.Decision;
using BrokerApiDecisionInfo = Devolutions.Now.Policy.Api.DecisionInfo;
using BrokerApiElevation = Devolutions.Now.Policy.Api.Elevation;
using BrokerApiErrorCode = Devolutions.Now.Policy.Api.ErrorCode;
using BrokerApiErrorResponse = Devolutions.Now.Policy.Api.ErrorResponse;
using BrokerApiEvaluationResponse = Devolutions.Now.Policy.Api.EvaluationResponse;
using BrokerApiEventChannel = Devolutions.Now.Policy.Api.EventChannel;
using BrokerApiEventChannelKind = Devolutions.Now.Policy.Api.EventChannelKind;
using BrokerApiExecutionResponse = Devolutions.Now.Policy.Api.ExecutionResponse;
using BrokerApiHealthResponse = Devolutions.Now.Policy.Api.HealthResponse;
using BrokerApiHealthStatus = Devolutions.Now.Policy.Api.HealthStatus;
using BrokerApiManagerCapability = Devolutions.Now.Policy.Api.ManagerCapability;
using BrokerApiManagerName = Devolutions.Now.Policy.Api.ManagerName;
using BrokerApiOperation = Devolutions.Now.Policy.Api.Operation;
using BrokerApiOperationStatus = Devolutions.Now.Policy.Api.OperationStatus;
using BrokerApiOperationSubmission = Devolutions.Now.Policy.Api.OperationSubmission;
using BrokerApiPackageRequest = Devolutions.Now.Policy.Api.PackageRequest;
using BrokerApiScope = Devolutions.Now.Policy.Api.Scope;
using BrokerApiServerContext = Devolutions.Now.Policy.Api.ServerContext;
using BrokerApiStatusResponse = Devolutions.Now.Policy.Api.StatusResponse;
using BrokerClientErrorKind = Devolutions.Now.Policy.Client.BrokerClientErrorKind;
using BrokerClientException = Devolutions.Now.Policy.Client.BrokerClientException;
using BrokerSerializer = Devolutions.Now.Policy.Api.BrokerSerializer;
using BrokerTransportKind = Devolutions.Now.Policy.Api.Transport;
using BrokerTransportRequest = Devolutions.Now.Policy.Client.BrokerTransportRequest;
using BrokerTransportResponse = Devolutions.Now.Policy.Client.BrokerTransportResponse;
using IBrokerTransport = Devolutions.Now.Policy.Client.IBrokerTransport;
using LineType = UniGetUI.PackageOperations.AbstractOperation.LineType;

namespace UniGetUI.PackageEngine.Tests;

[CollectionDefinition(nameof(OperationOrchestrationTestCollection), DisableParallelization = true)]
public sealed class OperationOrchestrationTestCollection
    : ICollectionFixture<IsolatedUserConfigurationFixture>;

/// <summary>
/// Redirects the settings store to a throwaway directory for every test in the collection.
/// These tests toggle real setting keys (UseAgentBroker, ProhibitElevation) and restore them in a
/// finally block, which never runs when a test host is killed — without this the developer's own
/// configuration keeps the toggled value.
/// </summary>
public sealed class IsolatedUserConfigurationFixture : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        nameof(IsolatedUserConfigurationFixture),
        Guid.NewGuid().ToString("N")
    );

    public string DataDirectory => Path.Combine(_root, "Data");

    public IsolatedUserConfigurationFixture()
    {
        Directory.CreateDirectory(_root);
        CoreData.TEST_DataDirectoryOverride = DataDirectory;
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        Settings.ResetSettings();
    }

    public void Dispose()
    {
        Settings.ResetSettings();
        CoreData.TEST_DataDirectoryOverride = null;
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}

[Collection(nameof(OperationOrchestrationTestCollection))]
public sealed class PackageOperationsTests
{
    [Fact]
    public void RetryModesMutateInstallOptionsAndMetadata()
    {
        var package = CreatePackage();
        var options = new InstallOptions();
        var operation = new InspectableInstallPackageOperation(package, options);

        operation.Retry(AbstractOperation.RetryMode.Retry_AsAdmin);
        operation.Retry(AbstractOperation.RetryMode.Retry_Interactive);
        operation.Retry(AbstractOperation.RetryMode.Retry_SkipIntegrity);

        Assert.True(options.RunAsAdministrator);
        Assert.True(options.InteractiveInstallation);
        Assert.True(options.SkipHashCheck);
        Assert.Contains("Retried package operation", operation.Metadata.OperationInformation);
        Assert.Contains(package.Id, operation.Metadata.OperationInformation);
        Assert.Throws<InvalidOperationException>(() => operation.Retry("InvalidRetryMode"));
    }

    [Fact]
    public void InstallOperationBuildsPrerequisitesKillListAndPreCommand()
    {
        var package = CreatePackage();
        var options = new InstallOptions
        {
            PreInstallCommand = "echo before install",
            AbortOnPreInstallFail = false,
        };
        options.KillBeforeOperation.Add("proc-one");
        options.KillBeforeOperation.Add("proc-two");
        using var prerequisite = new StubOperation();
        using var operation = new InspectableInstallPackageOperation(package, options, req: prerequisite);

        var preOperations = GetInnerOperations(operation, "PreOperations");

        Assert.Collection(
            preOperations,
            inner =>
            {
                Assert.Same(prerequisite, inner.Operation);
                Assert.True(inner.MustSucceed);
            },
            inner =>
            {
                Assert.IsType<KillProcessOperation>(inner.Operation);
                Assert.True(inner.MustSucceed);
            },
            inner =>
            {
                Assert.IsType<KillProcessOperation>(inner.Operation);
                Assert.True(inner.MustSucceed);
            },
            inner =>
            {
                var preCommand = Assert.IsType<PrePostOperation>(inner.Operation);
                Assert.False(inner.MustSucceed);
                Assert.Contains("echo before install", preCommand.Metadata.Status);
            }
        );
    }

    [Fact]
    public async Task UpdateOperationBuildsPostOperationsForCommandAndPreviousVersions()
    {
        var manager = CreateManager();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        var olderInstalledVersion = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("2.0.0")
            .Build();
        var newerInstalledVersion = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("3.1.0")
            .Build();
        InitializeLoaders();
        await InstalledPackagesLoader.Instance.AddForeign(olderInstalledVersion);
        await InstalledPackagesLoader.Instance.AddForeign(newerInstalledVersion);
        var options = new InstallOptions
        {
            PostUpdateCommand = "echo after update",
            UninstallPreviousVersionsOnUpdate = true,
        };

        using var operation = new UpdatePackageOperation(package, options);
        var postOperations = GetInnerOperations(operation, "PostOperations");

        Assert.Collection(
            postOperations,
            inner =>
            {
                var postCommand = Assert.IsType<PrePostOperation>(inner.Operation);
                Assert.False(inner.MustSucceed);
                Assert.Contains("echo after update", postCommand.Metadata.Status);
            },
            inner =>
            {
                var uninstall = Assert.IsType<UninstallPackageOperation>(inner.Operation);
                Assert.False(inner.MustSucceed);
                Assert.Equal("2.0.0", uninstall.Package.VersionString);
            }
        );
        Assert.Contains("1.0.0 -> 3.0.0", operation.Metadata.OperationInformation);
    }

    [Theory]
    [InlineData(true, true, "install Contoso.Tool 3.0.0")]
    [InlineData(false, true, "update Contoso.Tool")]
    [InlineData(true, false, "update Contoso.Tool")]
    public void UpdateOperationUninstallsThenInstallsTheNewVersionWhenAsked(
        bool uninstallBeforeUpdate,
        bool canUninstall,
        string expectedArguments
    )
    {
        var manager = new PackageManagerBuilder()
            .ConfigureCapabilities(capabilities =>
            {
                capabilities.CanUninstall = canUninstall;
                return capabilities;
            })
            .ConfigureManager(manager => manager.ExecutablePath = "C:\\tools\\pkgmgr.exe")
            .ConfigureOperation(helper =>
                helper.ParametersFactory = (package, options, operation) =>
                    new[] { operation.ToString().ToLowerInvariant(), package.Id, options.Version }
                        .Where(part => part.Length > 0)
                        .ToList())
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        var options = new InstallOptions { UninstallBeforeUpdate = uninstallBeforeUpdate };

        using var operation = new InspectableUpdatePackageOperation(package, options);
        var startInfo = operation.PrepareProcessStartInfoForTests();
        var uninstalls = GetInnerOperations(operation, "PreOperations")
            .Concat(operation.AttemptPreOperationsForTests())
            .Where(inner => inner.Operation is UninstallPackageOperation)
            .ToList();

        Assert.Equal(expectedArguments, startInfo.Arguments.Trim());
        Assert.Equal("", options.Version);
        if (uninstallBeforeUpdate && canUninstall)
        {
            var inner = Assert.Single(uninstalls);
            Assert.True(inner.MustSucceed);
            var uninstall = Assert.IsType<UninstallPackageOperation>(inner.Operation);
            Assert.Equal("1.0.0", uninstall.Package.VersionString);
        }
        else
        {
            Assert.Empty(uninstalls);
        }
    }

    [Fact]
    public void UpdateOperationDoesNotUninstallAgainWhenRetriedAfterTheUninstallSucceeded()
    {
        var manager = CreateManager();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();

        using var operation = new InspectableUpdatePackageOperation(
            package,
            new InstallOptions { UninstallBeforeUpdate = true }
        );
        var uninstall = Assert.Single(operation.AttemptPreOperationsForTests()).Operation;

        uninstall.Status = OperationStatus.Failed;
        Assert.Single(operation.AttemptPreOperationsForTests());

        uninstall.Status = OperationStatus.Succeeded;
        Assert.Empty(operation.AttemptPreOperationsForTests());
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    public void UpdateOperationReinstallsWhenTheUpdateRequiresItOrTheOptionIsOn(
        bool requiresReinstall,
        bool uninstallBeforeUpdate,
        bool expectsUninstallFirst
    )
    {
        var builder = new PackageBuilder()
            .WithManager(CreateManager())
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0");
        if (requiresReinstall)
            builder.RequiringReinstallToUpdate();

        using var operation = new InspectableUpdatePackageOperation(
            builder.Build(),
            new InstallOptions { UninstallBeforeUpdate = uninstallBeforeUpdate }
        );

        var preOperations = operation.AttemptPreOperationsForTests();
        if (expectsUninstallFirst)
            Assert.IsType<UninstallPackageOperation>(Assert.Single(preOperations).Operation);
        else
            Assert.Empty(preOperations);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public void BulkUpdatesLeaveOutUpdatesThatNeedAReinstallUnlessTheOptionIsOn(
        bool requiresReinstall,
        bool uninstallBeforeUpdate,
        bool expected
    )
    {
        var builder = new PackageBuilder()
            .WithManager(CreateManager())
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0");
        if (requiresReinstall)
            builder.RequiringReinstallToUpdate();

        Assert.Equal(
            expected,
            PackageOperation.IsLeftOutOfBulkUpdates(
                builder.Build(),
                new InstallOptions { UninstallBeforeUpdate = uninstallBeforeUpdate }
            )
        );
    }

    [Fact]
    public async Task BulkUpdateNotificationsOnlyNameTheUpdatesThatRun()
    {
        var manager = CreateManager();
        var regular = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Regular")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        var reinstall = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Reinstall")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .RequiringReinstallToUpdate()
            .Build();

        var kept = await PackageOperation.WithoutUpdatesLeftOutOfBulkAsync([regular, reinstall]);

        Assert.Same(regular, Assert.Single(kept));
    }

    [Fact]
    public async Task UpdatesThatNeedAReinstallAreNotCheckedByDefault()
    {
        InitializeLoaders();
        var manager = CreateManager();
        var regular = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Regular")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        var reinstall = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Reinstall")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .RequiringReinstallToUpdate()
            .Build();

        await UpgradablePackagesLoader.Instance.AddForeign(regular);
        await UpgradablePackagesLoader.Instance.AddForeign(reinstall);

        Assert.True(regular.IsChecked);
        Assert.False(reinstall.IsChecked);
    }

    [Theory]
    [InlineData(false, false, "install Contoso.Tool 3.0.0")]
    [InlineData(true, false, "install Contoso.Tool 3.0.0")]
    [InlineData(false, true, "install Contoso.Tool 3.0.0")]
    [InlineData(true, true, "install Contoso.Tool 2.0.0")]
    public void ReinstallKeepsOnlyAnExplicitVersionAndOnlyWhenTheManagerHonoursItOnUpdates(
        bool supportsCustomVersionsOnUpdate,
        bool versionIsExplicit,
        string expectedArguments
    )
    {
        var manager = new PackageManagerBuilder()
            .ConfigureCapabilities(capabilities =>
            {
                capabilities.SupportsCustomVersionsOnUpdate = supportsCustomVersionsOnUpdate;
                return capabilities;
            })
            .ConfigureManager(manager => manager.ExecutablePath = "C:\\tools\\pkgmgr.exe")
            .ConfigureOperation(helper =>
                helper.ParametersFactory = (package, options, operation) =>
                    new[] { operation.ToString().ToLowerInvariant(), package.Id, options.Version }
                        .Where(part => part.Length > 0)
                        .ToList())
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();

        using var operation = new InspectableUpdatePackageOperation(
            package,
            new InstallOptions
            {
                UninstallBeforeUpdate = true,
                Version = "2.0.0",
                VersionIsExplicit = versionIsExplicit,
            }
        );

        Assert.Equal(expectedArguments, operation.PrepareProcessStartInfoForTests().Arguments.Trim());
    }

    [Theory]
    [InlineData(OperationType.Update, false, "update Contoso.Tool")]
    [InlineData(OperationType.Update, true, "update Contoso.Tool 2.0.0")]
    [InlineData(OperationType.Install, false, "install Contoso.Tool 2.0.0")]
    public void ASavedVersionIsUsedForInstallsButNotForUpdates(
        OperationType role,
        bool versionIsExplicit,
        string expectedArguments
    )
    {
        var manager = new PackageManagerBuilder()
            .ConfigureManager(manager => manager.ExecutablePath = "C:\\tools\\pkgmgr.exe")
            .ConfigureOperation(helper =>
                helper.ParametersFactory = (package, options, operation) =>
                    new[] { operation.ToString().ToLowerInvariant(), package.Id, options.Version }
                        .Where(part => part.Length > 0)
                        .ToList())
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        var options = new InstallOptions { Version = "2.0.0", VersionIsExplicit = versionIsExplicit };

        string arguments;
        if (role is OperationType.Install)
        {
            using var install = new InspectableInstallPackageOperation(package, options);
            arguments = install.PrepareProcessStartInfoForTests().Arguments.Trim();
        }
        else
        {
            using var update = new InspectableUpdatePackageOperation(package, options);
            arguments = update.PrepareProcessStartInfoForTests().Arguments.Trim();
        }

        Assert.Equal(expectedArguments, arguments);
        Assert.Equal("2.0.0", options.Version);
    }

    [Fact]
    public void AFailureExplanationDoesNotOutliveTheAttemptThatProducedIt()
    {
        var manager = new PackageManagerBuilder()
            .ConfigureOperation(helper =>
                helper.FailureExplanationFactory = (_, _, output, _) =>
                    output.Contains("sources offer nothing newer") ? "Nothing newer is available" : null)
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        using var operation = new InspectableUpdatePackageOperation(package, new InstallOptions());
        string genericMessage = operation.Metadata.FailureMessage;

        operation.GetProcessVeredictForTests(1, ["sources offer nothing newer"]);
        Assert.Equal("Nothing newer is available", operation.Metadata.FailureMessage);

        operation.GetProcessVeredictForTests(1, ["network error"]);
        Assert.Equal(genericMessage, operation.Metadata.FailureMessage);
    }

    [Fact]
    public async Task AnAutomaticRetryIsJudgedOnlyOnItsOwnOutput()
    {
        if (!OperatingSystem.IsWindows())
            return;

        int attempts = 0;
        var outputsSeen = new List<IReadOnlyList<string>>();
        var manager = new PackageManagerBuilder()
            .WithName($"RetryOutputManager{Guid.NewGuid():N}")
            .ConfigureManager(manager =>
            {
                manager.ExecutablePath = Path.Join(Environment.SystemDirectory, "cmd.exe");
                manager.ExecutableArguments = "/c";
            })
            .ConfigureOperation(helper =>
            {
                // Numbered by the commands that run: one built only to show it (a probe) is not.
                helper.ParametersFactory = (_, _, _) =>
                    ["echo", $"attempt-{(OperationRoute.Probing ? attempts + 1 : ++attempts)}"];
                helper.ResultFactory = (_, _, output, _) =>
                {
                    outputsSeen.Add(output.ToList());
                    return outputsSeen.Count == 1 ? OperationVeredict.AutoRetry : OperationVeredict.Success;
                };
            })
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        InitializeLoaders();
        using var operation = new UpdatePackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Succeeded, operation.Status);
        Assert.Equal(2, outputsSeen.Count);
        Assert.Contains(outputsSeen[1], line => line.Contains("attempt-2"));
        Assert.DoesNotContain(outputsSeen[1], line => line.Contains("attempt-1"));
    }

    [Fact]
    public async Task ARunRefusedBeforeItStartsHasNoExitCodeFromThePreviousRun()
    {
        if (!OperatingSystem.IsWindows())
            return;

        bool originalProhibitElevation = Settings.Get(Settings.K.ProhibitElevation);
        Settings.Set(Settings.K.ProhibitElevation, false);
        try
        {
            var manager = new PackageManagerBuilder()
                .WithName($"ExitCodeManager{Guid.NewGuid():N}")
                .ConfigureManager(manager =>
                {
                    manager.ExecutablePath = Path.Join(Environment.SystemDirectory, "cmd.exe");
                    manager.ExecutableArguments = "/c";
                })
                .ConfigureCapabilities(capabilities => capabilities with { ElevatesItself = true })
                .ConfigureOperation(helper =>
                {
                    helper.ParametersFactory = (_, _, _) => ["exit", "3"];
                    helper.ResultFactory = (_, _, _, _) => OperationVeredict.Failure;
                })
                .Build();
            var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Tool").Build();
            InitializeLoaders();
            using var operation = new InstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);

            await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Equal(3, operation.LastReturnCode);

            // The retry is refused before it starts a process.
            Settings.Set(Settings.K.ProhibitElevation, true);
            await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Equal(OperationStatus.Failed, operation.Status);
            Assert.Null(operation.LastReturnCode);
        }
        finally
        {
            Settings.Set(Settings.K.ProhibitElevation, originalProhibitElevation);
        }
    }

#if WINDOWS
    [Theory]
    [InlineData("command-started", true)]
    [InlineData(null, false)]
    // What the elevator prints, its password prompt for one, does not show that its command started.
    [InlineData("sudo: a password is required", false)]
    public async Task ACanceledRunKeepsItsExitCodeOnlyOnceItsCommandPrintedSomething(string? firstLine, bool keepsExitCode)
    {
        // ping stands in for a long command; cmd.exe and the ping it starts are this test's own,
        // and canceling kills that tree only.
        var manager = new PackageManagerBuilder()
            .WithName($"CancelManager{Guid.NewGuid():N}")
            .ConfigureManager(manager =>
            {
                manager.ExecutablePath = Path.Join(Environment.SystemDirectory, "cmd.exe");
                manager.ExecutableArguments = "/c";
            })
            .ConfigureOperation(helper =>
            {
                helper.ParametersFactory = (_, _, _) => firstLine is null
                    ? ["ping -n 60 127.0.0.1 >nul"]
                    : [$"echo {firstLine}& ping -n 60 127.0.0.1 >nul"];
                helper.ResultFactory = (_, _, _, _) => OperationVeredict.Success;
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Tool").Build();
        InitializeLoaders();
        using var operation = new InstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);

        Task run = operation.MainThread();
        DateTime deadline = DateTime.UtcNow.AddSeconds(30);
        // The arguments are logged before the process starts; a printed line is the process's own.
        while (firstLine is null
            ? !operation.GetOutput().Any(line => line.Item1.Contains("ping", StringComparison.OrdinalIgnoreCase))
            : !operation.GetOutput().Any(line => line.Item1.Trim() == firstLine))
        {
            Assert.True(DateTime.UtcNow < deadline, "The command did not start");
            await Task.Delay(50);
        }

        // Let a silent command start and run.
        if (firstLine is null)
            await Task.Delay(TimeSpan.FromSeconds(2));
        operation.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(OperationStatus.Canceled, operation.Status);
        Assert.Equal(keepsExitCode, operation.LastReturnCode is not null);
    }

    [Fact]
    public async Task ACanceledRunWhoseCommandPrintedNoNewlineYetKeepsItsExitCode()
    {
        // set /p prints its prompt without a newline: the command started all the same.
        var manager = new PackageManagerBuilder()
            .WithName($"CancelManager{Guid.NewGuid():N}")
            .ConfigureManager(manager =>
            {
                manager.ExecutablePath = Path.Join(Environment.SystemDirectory, "cmd.exe");
                manager.ExecutableArguments = "/c";
            })
            .ConfigureOperation(helper =>
            {
                helper.ParametersFactory = (_, _, _) => ["set /p =partial-output<nul& ping -n 60 127.0.0.1 >nul"];
                helper.ResultFactory = (_, _, _, _) => OperationVeredict.Success;
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Tool").Build();
        InitializeLoaders();
        using var operation = new InstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);

        Task run = operation.MainThread();
        DateTime deadline = DateTime.UtcNow.AddSeconds(30);
        while (!operation.GetOutput().Any(line => line.Item1.Contains("partial-output", StringComparison.Ordinal)))
        {
            Assert.True(DateTime.UtcNow < deadline, "The command did not start");
            await Task.Delay(50);
        }
        // The arguments are logged before the process starts; give it time to print.
        await Task.Delay(TimeSpan.FromSeconds(3));
        operation.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(OperationStatus.Canceled, operation.Status);
        Assert.NotNull(operation.LastReturnCode);
        Assert.Contains(operation.GetOutput(), line => line.Item1 == "partial-output");
    }
#endif

    [Fact]
    public void TheElevatorsOwnLinesDoNotShowItsCommandStarted()
    {
        Assert.True(AbstractProcessOperation.IsElevatorLine("sudo: a password is required"));
        Assert.True(AbstractProcessOperation.IsElevatorLine("[sudo] password for user: "));
        Assert.True(AbstractProcessOperation.IsElevatorLine("Error executing command as another user: Request dismissed"));
        Assert.True(AbstractProcessOperation.IsElevatorLine("This incident has been reported."));
        Assert.False(AbstractProcessOperation.IsElevatorLine("This incident has been reported. Details follow"));
        Assert.False(AbstractProcessOperation.IsElevatorLine("Reading package lists..."));
        // A wrong password, and what sudo says the first time it asks for one.
        Assert.True(AbstractProcessOperation.IsElevatorLine("Sorry, try again."));
        Assert.True(AbstractProcessOperation.IsElevatorLine("    #1) Respect the privacy of others."));
        Assert.True(AbstractProcessOperation.IsElevatorLine("For security reasons, the password you type will not be visible."));
        Assert.False(AbstractProcessOperation.IsElevatorLine("Sorry, try again. The mirror is busy"));
    }

    [Fact]
    public async Task ADismissedElevationPromptIsRecordedAsSuch()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // What the elevator reports when the user dismisses the prompt.
        var manager = new PackageManagerBuilder()
            .WithName($"DismissedPromptManager{Guid.NewGuid():N}")
            .ConfigureManager(manager =>
            {
                manager.ExecutablePath = Path.Join(Environment.SystemDirectory, "cmd.exe");
                manager.ExecutableArguments = "/c";
            })
            .ConfigureOperation(helper => helper.ParametersFactory = (_, _, _) =>
                ["echo", "Error:", "The", "operation", "was", "canceled", "by", "the", "user.&", "exit", "999"])
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Tool").Build();
        InitializeLoaders();
        using var operation = new InstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Canceled, operation.Status);
        Assert.True(operation.ElevationPromptDismissed);
        Assert.True(UniGetUI.PackageEngine.Operations.History.OperationHistoryRecord.FromOperation(
            operation, UniGetUI.PackageEngine.Operations.History.OperationHistoryRecord.StatusCanceled).ElevationPromptDismissed);
    }

    [Fact]
    public async Task OnlyWhatTheProcessPrintedCountsTowardsAnElevatorRefusal()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // pkexec's refusal, as two lines on standard error, after UniGetUI's own lines.
        var manager = new PackageManagerBuilder()
            .WithName($"RefusingElevatorManager{Guid.NewGuid():N}")
            .ConfigureManager(manager =>
            {
                manager.ExecutablePath = Path.Join(Environment.SystemDirectory, "cmd.exe");
                manager.ExecutableArguments = "/c";
            })
            .ConfigureOperation(helper => helper.ParametersFactory = (_, _, _) =>
                ["(echo", "Error", "executing", "command", "as", "another", "user:", "Not", "authorized&", "echo", "This", "incident", "has", "been", "reported.)", "1>&2&", "exit", "127"])
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Tool").Build();
        InitializeLoaders();
        using var operation = new InstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(operation.GetOutput().Count > operation.LastProcessOutput.Count);
        Assert.Equal(2, operation.LastProcessOutput.Count);
        Assert.True(AbstractProcessOperation.IsElevatorRefusal("pkexec", 127, operation.LastProcessOutput, refusedBeforeStart: false));
    }

    [Fact]
    public async Task ALastLineWithoutANewlineCountsTowardsTheElevatorCheck()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // Three lines, the last unterminated, then pkexec's exit code: the command ran.
        var manager = new PackageManagerBuilder()
            .WithName($"UnterminatedManager{Guid.NewGuid():N}")
            .ConfigureManager(manager =>
            {
                manager.ExecutablePath = Path.Join(Environment.SystemDirectory, "cmd.exe");
                manager.ExecutableArguments = "/c";
            })
            .ConfigureOperation(helper => helper.ParametersFactory = (_, _, _) =>
                ["echo", "one&", "echo", "two&", "<nul", "set", "/p", "=three&", "exit", "127"])
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Tool").Build();
        InitializeLoaders();
        using var operation = new InstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(3, operation.LastProcessOutput.Count);
        Assert.Contains(operation.GetOutput(), line => line.Item1 == "three");
        Assert.False(AbstractProcessOperation.IsElevatorRefusal("pkexec", 127, operation.LastProcessOutput, refusedBeforeStart: false));
    }

    [Fact]
    public async Task ALongRunKeepsOnlyWhatTheElevatorCheckReads()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var manager = new PackageManagerBuilder()
            .WithName($"VerboseManager{Guid.NewGuid():N}")
            .ConfigureManager(manager =>
            {
                manager.ExecutablePath = Path.Join(Environment.SystemDirectory, "cmd.exe");
                manager.ExecutableArguments = "/c";
            })
            .ConfigureOperation(helper => helper.ParametersFactory = (_, _, _) =>
                ["for", "/L", "%i", "in", "(1,1,500)", "do", "@echo", "progress", "%i"])
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Tool").Build();
        InitializeLoaders();
        using var operation = new InstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(operation.LastProcessOutput.Count <= 3);
        Assert.False(AbstractProcessOperation.IsElevatorRefusal("pkexec", 127, operation.LastProcessOutput, refusedBeforeStart: false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AManagedInstallerReportsWhetherItRanElevated(bool elevated)
    {
        // An elevated UniGetUI runs everything elevated.
        if (!elevated && CoreTools.IsAdministrator())
            return;

        var manager = new PackageManagerBuilder()
            .ConfigureManager(m => m.SetOperationHelper(new ControlledManagedOperationHelper(m, (_, _) =>
            {
                // An MSI started through runas from an unelevated UniGetUI.
                if (elevated)
                    ManagedRunElevation.ReportElevated();
                return Task.CompletedTask;
            })))
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Msi").Build();
        InitializeLoaders();
        using var operation = new InstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(OperationStatus.Succeeded, operation.Status);
        Assert.True(operation.CompletedInProcess);
        Assert.Equal(elevated, operation.WillRunElevated);
    }

    [Fact]
    public async Task ARunThatGoesHereShowsTheElevationItsCommandWillRequest()
    {
        // An elevated UniGetUI shows the shield whatever the command requests.
        if (CoreTools.IsAdministrator())
            return;

        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        var transport = new ScriptedBrokerTransport { Denial = DefaultDenial() };
        // Building the command makes it elevated, as Scoop's global scope does; the route
        // decision gives that back once it has found it.
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.SetOperationHelper(new ControlledManagedOperationHelper(
                    m, (_, _) => Task.CompletedTask,
                    onParameters: package => package.OverridenOptions.RunAsAdministrator = true));
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.LocalElevationAvailability = () => true;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions());
            AbstractOperation.BadgeCollection? badges = null;
            operation.BadgesChanged += (_, updated) => badges = updated;

            Assert.Null(await operation.InvokeRefusalBeforeStartForTests().WaitAsync(TimeSpan.FromSeconds(10)));

            Assert.NotEqual(true, package.OverridenOptions.RunAsAdministrator);
            Assert.NotNull(badges);
            Assert.True(badges!.AsAdministrator);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.LocalElevationAvailability = null;
        }
    }

    [Fact]
    public async Task ALocalRunShowsTheElevationItsCommandWillRequestWithoutDelegation()
    {
        // Without delegation the Agent's route probes nothing: the badge is probed on its own.
        if (CoreTools.IsAdministrator())
            return;

        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.SetOperationHelper(new ControlledManagedOperationHelper(
                    m, (_, _) => Task.CompletedTask,
                    onParameters: package => package.OverridenOptions.RunAsAdministrator = true));
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        Settings.Set(Settings.K.UseAgentBroker, false);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions());
            AbstractOperation.BadgeCollection? badges = null;
            operation.BadgesChanged += (_, updated) => badges = updated;

            Assert.Null(await operation.InvokeRefusalBeforeStartForTests().WaitAsync(TimeSpan.FromSeconds(10)));

            Assert.NotEqual(true, package.OverridenOptions.RunAsAdministrator);
            Assert.NotNull(badges);
            Assert.True(badges!.AsAdministrator);
            Assert.False(badges.ThroughAgent);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
        }
    }

    [Fact]
    public async Task TheBadgeProbeChangesNoOptionAndDoesNotBlockTheCallingThread()
    {
        // Some helpers change the options while building the command (Apt's elevation): the badge
        // probe must not keep that for a run a pre-operation may stop. Building a command can wait
        // for a catalog (WinGet), so the probe runs off the calling thread, which may be the UI's.
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        bool? probedOnPoolThread = null;
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.SetOperationHelper(new ControlledManagedOperationHelper(
                    m, (_, _) => Task.CompletedTask,
                    onParametersWithOptions: (_, options) =>
                    {
                        probedOnPoolThread ??= Thread.CurrentThread.IsThreadPoolThread;
                        options.RunAsAdministrator = true;
                    }));
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        Settings.Set(Settings.K.UseAgentBroker, false);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions());
            AbstractOperation.BadgeCollection? badges = null;
            operation.BadgesChanged += (_, updated) => badges = updated;

            // Started from a thread that is not the pool's, as from the UI thread.
            Task<string?>? refusal = null;
            var caller = new Thread(() => refusal = operation.InvokeRefusalBeforeStartForTests());
            caller.Start();
            caller.Join();
            Assert.Null(await refusal!.WaitAsync(TimeSpan.FromSeconds(10)));

            Assert.True(probedOnPoolThread);
            Assert.False(operation.Options.RunAsAdministrator);
            Assert.NotNull(badges);
            Assert.True(badges!.AsAdministrator);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
        }
    }

    [Fact]
    public async Task AStalledBadgeProbeDoesNotHoldTheRouteDecision()
    {
        // Building a WinGet command can wait for its catalog indefinitely; the pre-command, which
        // comes after the route decision, may be what restores it.
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        TimeSpan originalTimeout = PackageOperation.BadgeProbeTimeout;
        using var gate = new ManualResetEventSlim();
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.SetOperationHelper(new ControlledManagedOperationHelper(
                    m, (_, _) => Task.CompletedTask,
                    onParametersWithOptions: (probed, options) =>
                    {
                        // What the probe sets stays its own while it waits.
                        probed.OverridenOptions.RunAsAdministrator = true;
                        gate.Wait(TimeSpan.FromSeconds(20));
                        options.RunAsAdministrator = true;
                    }));
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Stalled").Build();
        Settings.Set(Settings.K.UseAgentBroker, false);
        PackageOperation.BadgeProbeTimeout = TimeSpan.FromMilliseconds(200);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions());

            Assert.Null(await operation.InvokeRefusalBeforeStartForTests().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(gate.IsSet);
            // The stalled probe holds no lock other operations wait for, and changed nothing they see.
            Lock overridesLock = PackageOperation.OverridesLockForTests(package);
            Assert.True(overridesLock.TryEnter(TimeSpan.Zero));
            overridesLock.Exit();
            Assert.NotEqual(true, package.OverridenOptions.RunAsAdministrator);
        }
        finally
        {
            gate.Set();
            PackageOperation.BadgeProbeTimeout = originalTimeout;
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AManagedInstallerThatStartsElevatedShowsTheShield(bool startsElevated)
    {
        // Installer feeds launch a per-machine installer through runas: their placeholder command
        // asks for no elevation, so the helper says so itself.
        var manager = new PackageManagerBuilder()
            .WithName($"FeedManager{Guid.NewGuid():N}")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\feed.exe";
                m.SetOperationHelper(new ControlledManagedOperationHelper(
                    m, (_, _) => Task.CompletedTask, startsElevated: _ => startsElevated));
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Feed").Build();
        using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions());
        AbstractOperation.BadgeCollection? badges = null;
        operation.BadgesChanged += (_, updated) => badges = updated;

        Assert.Null(await operation.InvokeRefusalBeforeStartForTests().WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.NotNull(badges);
        Assert.Equal(startsElevated || CoreTools.IsAdministrator(), badges!.AsAdministrator);
        // Preparing its placeholder command, which asks for no elevation, keeps the shield.
        operation.PrepareProcessStartInfoForTests();
        Assert.Equal(startsElevated || CoreTools.IsAdministrator(), badges!.AsAdministrator);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task AManagedInstallerThatStartedElevatedAndFailedKeepsItsElevation(bool started, bool recorded)
    {
        // An MSI started through runas that returned 1603 ran elevated; a failure from the checks
        // made before anything is installed did not run at all.
        if (CoreTools.IsAdministrator())
            return;
        var manager = new PackageManagerBuilder()
            .ConfigureManager(m => m.SetOperationHelper(new ControlledManagedOperationHelper(m, (_, _) =>
            {
                if (started)
                    ManagedRunElevation.ReportElevated();
                return Task.CompletedTask;
            }, veredict: _ => OperationVeredict.Failure)))
            .Build();
        using var operation = new BrokerProbingInstallPackageOperation(
            new PackageBuilder().WithManager(manager).WithId("Contoso.Msi").Build(), new InstallOptions());

        Assert.Equal(OperationVeredict.Failure, await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(recorded, operation.CompletedInProcess);
        var record = UniGetUI.PackageEngine.Operations.History.OperationHistoryRecord.FromOperation(
            operation, UniGetUI.PackageEngine.Operations.History.OperationHistoryRecord.StatusFailed);
        Assert.Equal(recorded ? true : null, record.CompletedInProcess);
        if (recorded)
            Assert.True(record.RanElevated);
    }

    [Fact]
    public async Task ARunEndsBeforeAnythingAwaitingItResumes()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var manager = new PackageManagerBuilder()
            .WithName($"RunEndedManager{Guid.NewGuid():N}")
            .ConfigureManager(manager =>
            {
                manager.ExecutablePath = Path.Join(Environment.SystemDirectory, "cmd.exe");
                manager.ExecutableArguments = "/c";
            })
            .ConfigureOperation(helper => helper.ParametersFactory = (_, _, _) => ["exit", "0"])
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Tool").Build();
        InitializeLoaders();
        using var operation = new InstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);
        var started = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool? runTaskCompletedWhenEnded = null;
        OperationStatus? statusWhenEnded = null;
        operation.RunEnded += (_, _) =>
        {
            // A run that ends before MainThread() returns has not handed its task to anyone yet,
            // so nothing awaiting it can have resumed; blocking on it here would deadlock.
            runTaskCompletedWhenEnded = started.Task.IsCompleted && started.Task.Result.IsCompleted;
            statusWhenEnded = operation.Status;
        };

        Task run = operation.MainThread();
        started.SetResult(run);
        await run.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.False(runTaskCompletedWhenEnded);
        Assert.Equal(OperationStatus.Succeeded, statusWhenEnded);
    }

    [Theory]
    [InlineData("sudo: no password was provided", true)]
    [InlineData("sudo: a password is required", true)]
    [InlineData("sudo: 3 incorrect password attempts", true)]
    [InlineData("sudo: 1 incorrect password attempt", true)]
    [InlineData("sudo: no tty present and no askpass program specified", true)]
    [InlineData("sudo: unable to resolve host password-server: Name or service not known", false)]
    [InlineData("sudo: setrlimit(RLIMIT_CORE): Operation not permitted; password policy unchanged", false)]
    [InlineData("sudo: a terminal is required to read the password; either use the -S option to read from standard input or configure an askpass helper", true)]
    [InlineData("E: Unable to locate package contoso", false)]
    [InlineData("Enter the new password for the database:", false)]
    public void SudoRefusingThePasswordPromptIsRecognised(string line, bool refused)
    {
        Assert.Equal(refused, AbstractProcessOperation.IsSudoAuthenticationFailure(line));
        Assert.Equal(refused, AbstractProcessOperation.IsElevatorRefusal("sudo", 1, [line], refusedBeforeStart: false));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void AfterSudoVWasRefusedACommandThatPrintedRan(bool commandPrinted, bool refused)
    {
        // sudo -n runs a command a NOPASSWD rule allows even after sudo -v was refused.
        Assert.Equal(refused, AbstractProcessOperation.IsElevatorRefusal(
            "sudo",
            1,
            ["sudo: unable to resolve host build-01: Name or service not known", "E: Unable to locate package contoso"],
            refusedBeforeStart: true,
            commandPrinted: commandPrinted));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ASudoTheCommandCalledItselfIsNotTheElevatorRefusing(bool commandPrinted, bool refused)
    {
        // A package's install script may call sudo, whose failure reads the same and gives 1 too.
        Assert.Equal(refused, AbstractProcessOperation.IsElevatorRefusal(
            "sudo",
            1,
            ["Unpacking contoso...", "sudo: a terminal is required to read the password", "sudo: a password is required"],
            refusedBeforeStart: false,
            commandPrinted: commandPrinted));
    }

    [Fact]
    public void ASudoWarningBeforeTheCommandFailsIsNotARefusal()
    {
        // sudo warns, then runs the command, which fails with 1 on its own.
        Assert.False(AbstractProcessOperation.IsElevatorRefusal(
            "sudo",
            1,
            ["sudo: unable to resolve host password-server: Name or service not known", "E: Unable to locate package contoso"],
            refusedBeforeStart: false));
    }

    [Theory]
    // A localized refusal counts once this attempt's sudo -v was refused.
    [InlineData("sudo", 1, "sudo: Ein Passwort ist notwendig", true, true)]
    [InlineData("sudo", 1, "sudo: Ein Passwort ist notwendig", false, false)]
    // The command's own failure is not a refusal, whatever happened before.
    [InlineData("sudo", 1, "E: Paket contoso kann nicht gefunden werden.", true, false)]
    [InlineData("sudo", 100, "sudo: a password is required", true, false)]
    // pkexec: 126 for a dismissed dialog, 127 for refused authentication, in English whatever
    // the language; a command it ran passes its own 126 or 127 through, however little it printed.
    [InlineData("pkexec", 126, "Error executing command as another user: Request dismissed", false, true)]
    [InlineData("pkexec", 127, "Error executing command as another user: Not authorized", false, true)]
    [InlineData("pkexec", 127, "Error checking for authorization org.freedesktop.policykit.exec: GDBus.Error", false, true)]
    [InlineData("pkexec", 127, "E: Sub-process /usr/bin/dpkg returned an error code (1)", false, false)]
    [InlineData("pkexec", 126, "/usr/bin/contoso: Permission denied", false, false)]
    [InlineData("pkexec", 1, "E: Unable to locate package contoso", false, false)]
    [InlineData("Elevator.exe", 126, "", false, false)]
    public void AnElevatorRefusingItsPromptIsRecognisedInAnyLanguage(
        string elevator, int exitCode, string line, bool refusedBeforeStart, bool refused)
    {
        Assert.Equal(refused, AbstractProcessOperation.IsElevatorRefusal(elevator, exitCode, [line], refusedBeforeStart));
    }

    [Fact]
    public async Task ABadgeReadWhileAnotherOperationHoldsTheOverridesShowsWhatItLastReadUnderTheLock()
    {
        var package = new PackageBuilder().WithId("Contoso.Badge").Build();
        using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions());
        AbstractOperation.BadgeCollection? badges = null;
        operation.BadgesChanged += (_, updated) => badges = updated;
        Lock overridesLock = PackageOperation.OverridesLockForTests(package);

        // Another operation's probe sets elevation on the package for a moment, under the lock.
        async Task WhileAProbeHoldsTheLock(Action check)
        {
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            Task probe = Task.Run(() =>
            {
                lock (overridesLock)
                {
                    var before = package.OverridenOptions;
                    var probing = before;
                    probing.RunAsAdministrator = true;
                    package.OverridenOptions = probing;
                    held.Set();
                    release.Wait(TimeSpan.FromSeconds(20));
                    package.OverridenOptions = before;
                }
            });
            Assert.True(held.Wait(TimeSpan.FromSeconds(20)));
            try { check(); }
            finally { release.Set(); }
            await probe.WaitAsync(TimeSpan.FromSeconds(20));
        }

        // Before anything was read under the lock, the badges are left as they are.
        await WhileAProbeHoldsTheLock(operation.ApplyRouteCapabilitiesForTests);
        Assert.Null(badges);

        operation.ApplyRouteCapabilitiesForTests();
        Assert.False(badges!.AsAdministrator);

        badges = null;
        await WhileAProbeHoldsTheLock(operation.ApplyRouteCapabilitiesForTests);
        Assert.NotNull(badges);
        Assert.False(badges!.AsAdministrator);
    }

    [Fact]
    public async Task AnInstallTheManagersOwnCodeCompletedIsRecordedAsCompletedInProcess()
    {
        var manager = CreateControlledManagedManager(serializesOperations: false, (_, _) => Task.CompletedTask);
        using var operation = new BrokerProbingInstallPackageOperation(
            new PackageBuilder().WithManager(manager).WithId("Contoso.Managed").Build(),
            new InstallOptions());

        OperationVeredict veredict = await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(OperationVeredict.Success, veredict);
        Assert.True(operation.CompletedInProcess);
        Assert.True(UniGetUI.PackageEngine.Operations.History.OperationHistoryRecord.FromOperation(
            operation, UniGetUI.PackageEngine.Operations.History.OperationHistoryRecord.StatusSucceeded).CompletedInProcess);
    }

    [Fact]
    public void PkexecRefusingTheRequestIsToldApartFromACommandThatReturned126()
    {
        // pkexec's own report: its error, and on some systems a notice that it was reported.
        Assert.True(AbstractProcessOperation.IsElevatorRefusal(
            "pkexec", 127, ["Error executing command as another user: Not authorized", "", "This incident has been reported."], false));

        // The package manager started and failed with 126 after saying what it was doing.
        Assert.False(AbstractProcessOperation.IsElevatorRefusal(
            "pkexec", 126, ["Reading package lists...", "Building dependency tree...", "E: contoso: permission denied"], false));
    }

    [Fact]
    public async Task PackageOperationsStartWithTheManagersProcessEnvironment()
    {
        if (!OperatingSystem.IsWindows())
            return;

        IReadOnlyList<string> output = [];
        var manager = new PackageManagerBuilder()
            .WithName($"EnvironmentManager{Guid.NewGuid():N}")
            .ConfigureManager(manager =>
            {
                manager.ExecutablePath = Path.Join(Environment.SystemDirectory, "cmd.exe");
                manager.ExecutableArguments = "/c";
                manager.ProcessEnvironment = environment =>
                    environment["UNIGETUI_OPERATION_ENVIRONMENT_TEST"] = "prepared-by-manager";
            })
            .ConfigureOperation(helper =>
            {
                helper.ParametersFactory = (_, _, _) => ["echo", "%UNIGETUI_OPERATION_ENVIRONMENT_TEST%"];
                helper.ResultFactory = (_, _, lines, _) =>
                {
                    output = lines.ToList();
                    return OperationVeredict.Success;
                };
            })
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .Build();
        InitializeLoaders();
        using var operation = new InstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Succeeded, operation.Status);
        Assert.Contains(output, line => line.Contains("prepared-by-manager"));
    }

    [Fact]
    public void ReinstallUninstallKeepsDataAndTheUpdateListing()
    {
        var manager = CreateManager();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        var options = new InstallOptions
        {
            UninstallBeforeUpdate = true,
            RemoveDataOnUninstall = true,
            KillBeforeOperation = ["contoso.exe"],
        };

        using var operation = new InspectableUpdatePackageOperation(package, options);
        var uninstall = Assert.IsType<UninstallPackageOperation>(
            Assert.Single(operation.AttemptPreOperationsForTests()).Operation
        );

        Assert.False(uninstall.Options.RemoveDataOnUninstall);
        Assert.Empty(uninstall.Options.KillBeforeOperation);
        Assert.True(uninstall.IsReinstallStep);
        Assert.True(options.RemoveDataOnUninstall);
        Assert.Equal(["contoso.exe"], options.KillBeforeOperation);
    }

    [Fact]
    public void ReinstallDoesNotUninstallLocallyWhenTheBrokerIsEnabledAfterQueueing()
    {
        bool originalSetting = Settings.Get(Settings.K.UseAgentBroker);
        var manager = new PackageManagerBuilder().WithName("Chocolatey").Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        try
        {
            Settings.Set(Settings.K.UseAgentBroker, false);
            using var operation = new InspectableUpdatePackageOperation(
                package,
                new InstallOptions { UninstallBeforeUpdate = true }
            );
            Assert.Single(operation.AttemptPreOperationsForTests());

            Settings.Set(Settings.K.UseAgentBroker, true);

            Assert.Empty(operation.AttemptPreOperationsForTests());
            Assert.False(PackageOperation.SupportsUninstallBeforeUpdate(package));
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalSetting);
        }
    }

    [Fact]
    public async Task ReinstallDoesNotQueueTheAlreadyUninstalledVersionAsAPreviousVersion()
    {
        var manager = CreateManager();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        var otherInstalledVersion = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("2.0.0")
            .Build();
        InitializeLoaders();
        await InstalledPackagesLoader.Instance.AddForeign(
            new PackageBuilder()
                .WithManager(manager)
                .WithId("Contoso.Tool")
                .WithVersion("1.0.0")
                .Build()
        );
        await InstalledPackagesLoader.Instance.AddForeign(otherInstalledVersion);

        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions
            {
                UninstallBeforeUpdate = true,
                UninstallPreviousVersionsOnUpdate = true,
            }
        );

        var inner = Assert.Single(GetInnerOperations(operation, "PostOperations"));
        var uninstall = Assert.IsType<UninstallPackageOperation>(inner.Operation);
        Assert.Equal("2.0.0", uninstall.Package.VersionString);
    }

    private static TestPackageManager CreateRecordingProcessManager(
        List<string> executed,
        Func<OperationType, bool> succeeds,
        Func<IPackage, InstallOptions, string?>? reinstallRefusal = null
    ) =>
        new PackageManagerBuilder()
            .WithName($"RecordingManager{Guid.NewGuid():N}")
            .ConfigureManager(manager =>
            {
                manager.ExecutablePath = Path.Join(Environment.SystemDirectory, "cmd.exe");
                manager.ExecutableArguments = "/c";
            })
            .ConfigureOperation(helper =>
            {
                helper.ParametersFactory = (package, options, operation) =>
                    ["echo", $"RAN-{operation}-{package.Id}-{options.Version}"];
                helper.ResultFactory = (_, operation, output, _) =>
                {
                    lock (executed)
                        executed.Add(
                            $"{operation}|"
                                + (
                                    output.LastOrDefault(line => line.StartsWith("RAN-", StringComparison.Ordinal))?.Trim()
                                    ?? "NO-OUTPUT"
                                )
                        );
                    return succeeds(operation) ? OperationVeredict.Success : OperationVeredict.Failure;
                };
                if (reinstallRefusal is not null)
                    helper.ReinstallRefusalFactory = reinstallRefusal;
            })
            .Build();

    [Fact]
    public async Task ReinstallingUpdateRunsTheUninstallThenTheInstallOfTheNewVersion()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        var manager = CreateRecordingProcessManager(executed, _ => true);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        InitializeLoaders();
        await UpgradablePackagesLoader.Instance.AddForeign(package);
        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions { UninstallBeforeUpdate = true },
            IgnoreParallelInstalls: true
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Succeeded, operation.Status);
        Assert.Equal(["Uninstall|RAN-Uninstall-Contoso.Tool-", "Install|RAN-Install-Contoso.Tool-3.0.0"], executed);
        Assert.False(UpgradablePackagesLoader.Instance.Contains(package));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUpdateThatUpgradesOtherPackagesRefreshesTheirRows(bool upgradesOthers)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        var manager = CreateRecordingProcessManager(executed, _ => true);
        manager.Capabilities = manager.Capabilities with { UpdateUpgradesOtherPackages = upgradesOthers };
        Package Row(string id, string version, string? newVersion = null)
        {
            var builder = new PackageBuilder().WithManager(manager).WithId(id).WithVersion(version);
            return (newVersion is null ? builder : builder.WithNewVersion(newVersion)).Build();
        }
        manager.SetInstalledPackages(() => [Row("Contoso.Tool", "3.0.0"), Row("Contoso.Other", "2.0.0"), Row("Contoso.Held", "1.0.0")]);

        var target = Row("Contoso.Tool", "1.0.0", "3.0.0");
        var otherUpdate = Row("Contoso.Other", "1.0.0", "2.0.0");
        var heldUpdate = Row("Contoso.Held", "1.0.0", "2.0.0");
        var otherInstalled = Row("Contoso.Other", "1.0.0");
        InitializeLoaders();
        await UpgradablePackagesLoader.Instance.AddForeign(target);
        await UpgradablePackagesLoader.Instance.AddForeign(otherUpdate);
        await UpgradablePackagesLoader.Instance.AddForeign(heldUpdate);
        await InstalledPackagesLoader.Instance.AddForeign(otherInstalled);
        using var operation = new UpdatePackageOperation(target, new InstallOptions(), IgnoreParallelInstalls: true);

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));
        await operation.SuccessHandled.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Succeeded, operation.Status);
        Assert.False(UpgradablePackagesLoader.Instance.Contains(target));
        Assert.True(UpgradablePackagesLoader.Instance.Contains(heldUpdate));
        Assert.Equal(!upgradesOthers, UpgradablePackagesLoader.Instance.Contains(otherUpdate));
        Assert.Equal(
            upgradesOthers ? "2.0.0" : "1.0.0",
            Assert.Single(InstalledPackagesLoader.Instance.Packages, p => p.Id == "Contoso.Other").VersionString
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMajorUpdateIsRefusedBeforeAnythingRunsWhenMajorUpdatesAreSkipped(bool reinstalls)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        var manager = CreateRecordingProcessManager(executed, _ => true);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Licensed")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        InitializeLoaders();
        await UpgradablePackagesLoader.Instance.AddForeign(package);
        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions
            {
                SkipMajorUpdates = true,
                UninstallBeforeUpdate = reinstalls,
                PreUpdateCommand = "echo RAN-PreUpdate",
            },
            IgnoreParallelInstalls: true
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Failed, operation.Status);
        Assert.Empty(executed);
        Assert.DoesNotContain(operation.GetOutput(), line => line.Item1.Trim() == "RAN-PreUpdate");
        Assert.DoesNotContain(operation.GetOutput(), line => line.Item1.StartsWith("Running PreOperation", StringComparison.Ordinal));
        Assert.True(UpgradablePackagesLoader.Instance.Contains(package));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("1.5.0", true)]
    public async Task AnUpdateWithNoKnownTargetIsRefusedWhileMajorUpdatesAreSkipped(string requestedVersion, bool runs)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        var manager = CreateRecordingProcessManager(executed, _ => true);
        var installedOnly = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Licensed")
            .WithVersion("1.0.0")
            .Build();
        InitializeLoaders();
        var options = new InstallOptions { SkipMajorUpdates = true };
        if (requestedVersion.Length > 0)
        {
            options.Version = requestedVersion;
            options.VersionIsExplicit = true;
        }
        using var operation = new UpdatePackageOperation(installedOnly, options, IgnoreParallelInstalls: true);

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(runs ? OperationStatus.Succeeded : OperationStatus.Failed, operation.Status);
        Assert.Equal(runs, executed.Count > 0);
    }

    [Fact]
    public async Task ARequestedVersionTheManagerCannotTargetDoesNotLetAMajorUpdateThrough()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        var manager = new PackageManagerBuilder()
            .WithName($"RecordingManager{Guid.NewGuid():N}")
            .ConfigureCapabilities(capabilities =>
            {
                capabilities.SupportsCustomVersionsOnUpdate = false;
                return capabilities;
            })
            .ConfigureManager(fake =>
            {
                fake.ExecutablePath = Path.Join(Environment.SystemDirectory, "cmd.exe");
                fake.ExecutableArguments = "/c";
            })
            .ConfigureOperation(helper =>
            {
                helper.ParametersFactory = (package, options, operation) => ["echo", $"RAN-{operation}"];
                helper.ResultFactory = (_, operation, _, _) =>
                {
                    lock (executed)
                        executed.Add(operation.ToString());
                    return OperationVeredict.Success;
                };
            })
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Licensed")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        InitializeLoaders();
        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions { SkipMajorUpdates = true, Version = "1.5.0", VersionIsExplicit = true },
            IgnoreParallelInstalls: true
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.False(manager.CanUpdateToExactVersion);
        Assert.Equal(OperationStatus.Failed, operation.Status);
        Assert.Empty(executed);
    }

    [Fact]
    public async Task APinnedUpdateIsRefusedWhenANewerVersionIsAlreadyInstalled()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        var manager = CreateRecordingProcessManager(executed, _ => true);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Licensed")
            .WithVersion("1.0.0")
            .WithNewVersion("1.5.0")
            .Build();
        package.OverridenOptions.PinUpdateToNewVersion = true;
        InitializeLoaders();
        await InstalledPackagesLoader.Instance.AddForeign(
            new PackageBuilder().WithManager(manager).WithId("Contoso.Licensed").WithVersion("2.0.0").Build()
        );
        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions { SkipMajorUpdates = true },
            IgnoreParallelInstalls: true
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Failed, operation.Status);
        Assert.Empty(executed);
    }

    [Theory]
    [InlineData("1.5.0", true, false, "1.5.0")]
    [InlineData("3.0.0", false, true, "3.0.0")]
    [InlineData("3.0.0", false, false, "")]
    public async Task UpdatesThatSkipMajorUpdatesAllowStillRun(
        string newVersion,
        bool pinned,
        bool explicitVersion,
        string expectedVersion
    )
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        var manager = CreateRecordingProcessManager(executed, _ => true);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Licensed")
            .WithVersion("1.0.0")
            .WithNewVersion(newVersion)
            .Build();
        package.OverridenOptions.PinUpdateToNewVersion = pinned;
        InitializeLoaders();
        await UpgradablePackagesLoader.Instance.AddForeign(package);
        var options = explicitVersion
            ? new InstallOptions { SkipMajorUpdates = true, Version = "3.0.0", VersionIsExplicit = true }
            : new InstallOptions { SkipMajorUpdates = pinned };
        using var operation = new UpdatePackageOperation(package, options, IgnoreParallelInstalls: true);

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Succeeded, operation.Status);
        Assert.Equal([$"Update|RAN-Update-Contoso.Licensed-{expectedVersion}"], executed);
    }

    [Fact]
    public async Task RetryingAReinstallAfterAFailedInstallOnlyRunsTheInstall()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        bool installSucceeds = false;
        var manager = CreateRecordingProcessManager(
            executed,
            operation => operation is not OperationType.Install || installSucceeds
        );
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        InitializeLoaders();
        await UpgradablePackagesLoader.Instance.AddForeign(package);
        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions { UninstallBeforeUpdate = true, RemoveDataOnUninstall = true },
            IgnoreParallelInstalls: true
        );
        await InstalledPackagesLoader.Instance.AddForeign(
            new PackageBuilder()
                .WithManager(manager)
                .WithId("Contoso.Tool")
                .WithVersion("1.0.0")
                .Build()
        );
        Assert.True(InstalledPackagesLoader.Instance.Contains(package));

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Failed, operation.Status);
        Assert.Equal(["Uninstall|RAN-Uninstall-Contoso.Tool-", "Install|RAN-Install-Contoso.Tool-3.0.0"], executed);
        Assert.True(UpgradablePackagesLoader.Instance.Contains(package));
        Assert.False(InstalledPackagesLoader.Instance.Contains(package));

        installSucceeds = true;
        operation.Retry(AbstractOperation.RetryMode.Retry);
        await WaitForConditionAsync(() => operation.Status is OperationStatus.Succeeded);

        Assert.Equal(
            [
                "Uninstall|RAN-Uninstall-Contoso.Tool-",
                "Install|RAN-Install-Contoso.Tool-3.0.0",
                "Install|RAN-Install-Contoso.Tool-3.0.0",
            ],
            executed
        );
    }

    [Fact]
    public async Task AReinstallWhoseInstallFailsSaysThePackageIsNoLongerInstalled()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        var manager = CreateRecordingProcessManager(
            executed,
            operation => operation is not OperationType.Install
        );
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithName("Contoso Tool")
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        InitializeLoaders();
        await UpgradablePackagesLoader.Instance.AddForeign(package);
        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions { UninstallBeforeUpdate = true },
            IgnoreParallelInstalls: true
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Failed, operation.Status);
        Assert.Equal(["Uninstall|RAN-Uninstall-Contoso.Tool-", "Install|RAN-Install-Contoso.Tool-3.0.0"], executed);
        Assert.Equal(
            "Contoso Tool was uninstalled so that version 3.0.0 could be installed, but the installation failed, so Contoso Tool is no longer installed. Retry, or install it again.",
            operation.Metadata.FailureMessage
        );
    }

    [Fact]
    public async Task AReinstallWhoseFailedInstallStillInstalledThePackageDoesNotSayItIsGone()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        var manager = CreateRecordingProcessManager(
            executed,
            operation => operation is not OperationType.Install
        );
        var helper = manager.TestOperationHelper;
        helper.FailureExplanationFactory = (_, operation, _, _) =>
            operation is OperationType.Install ? "Installed, but its install scripts were blocked." : null;
        helper.FailureChangedPackageFactory = (_, operation, _, _) => operation is OperationType.Install;
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithName("Contoso Tool")
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        InitializeLoaders();
        await UpgradablePackagesLoader.Instance.AddForeign(package);
        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions { UninstallBeforeUpdate = true },
            IgnoreParallelInstalls: true
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));
        await WaitForConditionAsync(() => !UpgradablePackagesLoader.Instance.Contains(package));

        Assert.Equal(OperationStatus.Failed, operation.Status);
        Assert.Equal("Installed, but its install scripts were blocked.", operation.Metadata.FailureMessage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReinstallWhoseNewVersionCannotBeInstalledUninstallsNothing(bool requiredByTheUpdate)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        var asked = new List<string>();
        var manager = CreateRecordingProcessManager(
            executed,
            _ => true,
            (package, options) =>
            {
                lock (asked)
                    asked.Add($"{package.Id}-{options.Version}");
                return "REFUSED";
            }
        );
        var builder = new PackageBuilder()
            .WithManager(manager)
            .WithName("Visual Studio Code")
            .WithId("XP9KHM4BK9FZ7Q")
            .WithVersion("1.145.0")
            .WithNewVersion("1.146.0");
        if (requiredByTheUpdate)
            builder.RequiringReinstallToUpdate();
        var package = builder.Build();
        InitializeLoaders();
        await UpgradablePackagesLoader.Instance.AddForeign(package);
        await InstalledPackagesLoader.Instance.AddForeign(
            new PackageBuilder().WithManager(manager).WithId("XP9KHM4BK9FZ7Q").WithVersion("1.145.0").Build()
        );
        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions { UninstallBeforeUpdate = !requiredByTheUpdate },
            IgnoreParallelInstalls: true
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Failed, operation.Status);
        Assert.Empty(executed);
        Assert.Equal(["XP9KHM4BK9FZ7Q-1.146.0"], asked);
        Assert.Equal("REFUSED", operation.Metadata.FailureMessage);
        Assert.True(UpgradablePackagesLoader.Instance.Contains(package));
        Assert.True(InstalledPackagesLoader.Instance.Contains(package));
    }

    [Fact]
    public async Task AnUninstallThenInstallWhoseInstallCannotBeResolvedRunsNeither()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        var asked = new List<string>();
        var manager = CreateRecordingProcessManager(
            executed,
            _ => true,
            (package, options) =>
            {
                lock (asked)
                    asked.Add($"{package.Id}-{options.Version}");
                return "REFUSED";
            }
        );
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("XPDBVSS44R0L9H")
            .WithVersion("7.41.1")
            .WithNewVersion("7.43.2")
            .Build();
        InitializeLoaders();
        await InstalledPackagesLoader.Instance.AddForeign(
            new PackageBuilder().WithManager(manager).WithId("XPDBVSS44R0L9H").WithVersion("7.41.1").Build()
        );
        var uninstall = new UninstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);
        using var install = new InstallPackageOperation(
            package,
            new InstallOptions { Version = "7.43.2" },
            IgnoreParallelInstalls: true,
            req: uninstall
        );

        await install.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Failed, install.Status);
        Assert.Empty(executed);
        Assert.Equal(["XPDBVSS44R0L9H-7.43.2"], asked);
        Assert.Equal("REFUSED", install.Metadata.FailureMessage);
        Assert.True(InstalledPackagesLoader.Instance.Contains(package));
    }

    [Fact]
    public async Task AnUninstallThenInstallIsCheckedEvenWhenTheInstalledListMissesThePackage()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        int asked = 0;
        var manager = CreateRecordingProcessManager(
            executed,
            _ => true,
            (_, _) =>
            {
                Interlocked.Increment(ref asked);
                return "REFUSED";
            }
        );
        var package = new PackageBuilder().WithManager(manager).WithId("XPDP2QW12DFSFK").WithVersion("174.0.13368").Build();
        InitializeLoaders();
        await InstalledPackagesLoader.Instance.AddForeign(
            new PackageBuilder().WithManager(manager).WithId("Unrelated.App").WithVersion("1.0").Build()
        );
        var isLoaded = typeof(AbstractPackageLoader).GetProperty(nameof(AbstractPackageLoader.IsLoaded))!;
        isLoaded.SetValue(InstalledPackagesLoader.Instance, true);
        try
        {
            var uninstall = new UninstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);
            using var install = new InstallPackageOperation(
                package,
                new InstallOptions(),
                IgnoreParallelInstalls: true,
                req: uninstall
            );

            await install.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Equal(OperationStatus.Failed, install.Status);
            Assert.Empty(executed);
            Assert.Equal(1, asked);
        }
        finally
        {
            isLoaded.SetValue(InstalledPackagesLoader.Instance, false);
        }
    }

    [Fact]
    public async Task ARetriedUninstallThenInstallIsCheckedAgainBeforeItsFailedUninstallRunsAgain()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        string? refusal = null;
        var manager = CreateRecordingProcessManager(
            executed,
            operation => operation is not OperationType.Uninstall,
            (_, _) => refusal
        );
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithName("Contoso Tool")
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .Build();
        InitializeLoaders();
        var uninstall = new UninstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);
        using var install = new InstallPackageOperation(
            package,
            new InstallOptions(),
            IgnoreParallelInstalls: true,
            req: uninstall
        );

        await install.MainThread().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(OperationStatus.Failed, install.Status);

        refusal = "REFUSED";
        install.Retry(AbstractOperation.RetryMode.Retry);
        await WaitForConditionAsync(() => install.Status is OperationStatus.Failed && install.Metadata.FailureMessage == "REFUSED");

        Assert.Equal(["Uninstall|RAN-Uninstall-Contoso.Tool-"], executed);
    }

    [Fact]
    public async Task ARetriedUninstallThenInstallDoesNotUninstallAgainOnceTheUninstallSucceeded()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        bool installSucceeds = false;
        string? refusal = null;
        var manager = CreateRecordingProcessManager(
            executed,
            operation => operation is not OperationType.Install || installSucceeds,
            (_, _) => refusal
        );
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithName("Contoso Tool")
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .Build();
        InitializeLoaders();
        var uninstall = new UninstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);
        using var install = new InstallPackageOperation(
            package,
            new InstallOptions(),
            IgnoreParallelInstalls: true,
            req: uninstall
        );

        await install.MainThread().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(OperationStatus.Failed, install.Status);
        Assert.Equal(
            "Contoso Tool was uninstalled so that it could be installed again, but the installation failed, so Contoso Tool is no longer installed. Retry, or install it again.",
            install.Metadata.FailureMessage
        );

        refusal = "REFUSED";
        installSucceeds = true;
        install.Retry(AbstractOperation.RetryMode.Retry);
        await WaitForConditionAsync(() => install.Status is OperationStatus.Succeeded);

        Assert.Equal(
            [
                "Uninstall|RAN-Uninstall-Contoso.Tool-",
                "Install|RAN-Install-Contoso.Tool-",
                "Install|RAN-Install-Contoso.Tool-",
            ],
            executed
        );
    }

    [Fact]
    public async Task AFailedUpdateThroughUninstallThenInstallSaysThePackageIsNoLongerInstalled()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        var manager = CreateRecordingProcessManager(executed, operation => operation is not OperationType.Install);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithName("Notion")
            .WithId("Notion.Notion")
            .WithVersion("7.41.1")
            .WithNewVersion("7.43.2")
            .Build();
        InitializeLoaders();
        var uninstall = new UninstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);
        using var install = new InstallPackageOperation(
            package,
            new InstallOptions(),
            IgnoreParallelInstalls: true,
            req: uninstall
        );

        await install.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Failed, install.Status);
        Assert.Equal(
            "Notion was uninstalled so that version 7.43.2 could be installed, but the installation failed, so Notion is no longer installed. Retry, or install it again.",
            install.Metadata.FailureMessage
        );
    }

    [Fact]
    public async Task AReinstallCheckThatTakesTooLongUninstallsNothing()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        using var release = new ManualResetEventSlim(false);
        var manager = CreateRecordingProcessManager(
            executed,
            _ => true,
            (_, _) =>
            {
                release.Wait(TimeSpan.FromSeconds(30));
                return null;
            }
        );
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithName("Ubisoft Connect")
            .WithId("Ubisoft.Connect")
            .WithVersion("174.0.13368")
            .Build();
        InitializeLoaders();
        var previousTimeout = PackageOperation.ReinstallCheckTimeout;
        PackageOperation.ReinstallCheckTimeout = TimeSpan.FromMilliseconds(200);
        try
        {
            var uninstall = new UninstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);
            using var install = new InstallPackageOperation(
                package,
                new InstallOptions(),
                IgnoreParallelInstalls: true,
                req: uninstall
            );

            await install.MainThread().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(OperationStatus.Failed, install.Status);
            Assert.Empty(executed);
            Assert.Equal(
                "Ubisoft Connect was not uninstalled: checking that it could be installed again afterwards took longer than 1 seconds. Try again later.",
                install.Metadata.FailureMessage
            );
        }
        finally
        {
            PackageOperation.ReinstallCheckTimeout = previousTimeout;
            release.Set();
        }
    }

    [Fact]
    public async Task ARetryReusesTheReinstallCheckStillRunningInsteadOfStartingAnother()
    {
        if (!OperatingSystem.IsWindows())
            return;

        int started = 0;
        using var release = new ManualResetEventSlim(false);
        var manager = CreateRecordingProcessManager(
            [],
            _ => true,
            (_, _) =>
            {
                Interlocked.Increment(ref started);
                release.Wait(TimeSpan.FromSeconds(30));
                return null;
            }
        );
        var package = new PackageBuilder().WithManager(manager).WithId("Ubisoft.Connect").WithVersion("174.0.13368").Build();
        var options = new InstallOptions { Version = "175.1.0.13416" };
        try
        {
            var first = PackageOperation.GetReinstallCheck(package, options);
            var second = PackageOperation.GetReinstallCheck(package, new InstallOptions { Version = "175.1.0.13416" });
            var other = PackageOperation.GetReinstallCheck(package, new InstallOptions { Version = "175.0.0" });

            Assert.Same(first, second);
            Assert.NotSame(first, other);
            release.Set();
            await Task.WhenAll(first, other).WaitAsync(TimeSpan.FromSeconds(30));
            Task<string?> fresh = first;
            await WaitForConditionAsync(() => !ReferenceEquals(fresh = PackageOperation.GetReinstallCheck(package, options), first));
            await fresh.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(3, Volatile.Read(ref started));
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task CancelingDuringTheReinstallCheckCancelsWithoutUninstalling()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        using var checking = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var manager = CreateRecordingProcessManager(
            executed,
            _ => true,
            (_, _) =>
            {
                checking.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                return null;
            }
        );
        var package = new PackageBuilder().WithManager(manager).WithId("Ubisoft.Connect").WithVersion("174.0.13368").Build();
        InitializeLoaders();
        try
        {
            var uninstall = new UninstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);
            using var install = new InstallPackageOperation(
                package,
                new InstallOptions(),
                IgnoreParallelInstalls: true,
                req: uninstall
            );

            var run = install.MainThread();
            Assert.True(checking.Wait(TimeSpan.FromSeconds(30)));
            install.Cancel();
            await run.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(OperationStatus.Canceled, install.Status);
            Assert.Empty(executed);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task ARetriedReinstallStillInstallsOnceTheUninstallHasRun()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        bool installSucceeds = false;
        string? refusal = null;
        var manager = CreateRecordingProcessManager(
            executed,
            operation => operation is not OperationType.Install || installSucceeds,
            (_, _) => refusal
        );
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        InitializeLoaders();
        await UpgradablePackagesLoader.Instance.AddForeign(package);
        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions { UninstallBeforeUpdate = true },
            IgnoreParallelInstalls: true
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(OperationStatus.Failed, operation.Status);

        refusal = "REFUSED";
        installSucceeds = true;
        operation.Retry(AbstractOperation.RetryMode.Retry);
        await WaitForConditionAsync(() => operation.Status is OperationStatus.Succeeded);

        Assert.Equal(
            [
                "Uninstall|RAN-Uninstall-Contoso.Tool-",
                "Install|RAN-Install-Contoso.Tool-3.0.0",
                "Install|RAN-Install-Contoso.Tool-3.0.0",
            ],
            executed
        );
    }

    [Fact]
    public async Task AFailedUpdateThatUninstalledNothingKeepsTheGenericFailureMessage()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var executed = new List<string>();
        var manager = CreateRecordingProcessManager(
            executed,
            operation => operation is not OperationType.Uninstall
        );
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithName("Contoso Tool")
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        InitializeLoaders();
        await UpgradablePackagesLoader.Instance.AddForeign(package);
        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions { UninstallBeforeUpdate = true },
            IgnoreParallelInstalls: true
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Failed, operation.Status);
        Assert.Equal(["Uninstall|RAN-Uninstall-Contoso.Tool-"], executed);
        Assert.Equal("Contoso Tool could not be updated", operation.Metadata.FailureMessage);
    }

    [Fact]
    public async Task ReinstallDoesNotCarryTheUninstallRetryStateIntoTheInstall()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var installSawLocalIdentifier = new List<bool>();
        var manager = new PackageManagerBuilder()
            .WithName($"LocalIdManager{Guid.NewGuid():N}")
            .ConfigureManager(manager =>
            {
                manager.ExecutablePath = Path.Join(Environment.SystemDirectory, "cmd.exe");
                manager.ExecutableArguments = "/c";
            })
            .ConfigureOperation(helper =>
            {
                helper.ParametersFactory = (package, _, operation) =>
                {
                    // The command that runs: one built only to show it (a probe) is not.
                    if (operation is OperationType.Install && !OperationRoute.Probing)
                        installSawLocalIdentifier.Add(package.OverridenOptions.WinGet_UseLocalIdentifier);
                    return ["echo", operation.ToString()];
                };
                helper.ResultFactory = (package, operation, _, _) =>
                {
                    if (operation is not OperationType.Uninstall || package.OverridenOptions.WinGet_UseLocalIdentifier)
                        return OperationVeredict.Success;
                    package.OverridenOptions.WinGet_UseLocalIdentifier = true;
                    return OperationVeredict.AutoRetry;
                };
            })
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        InitializeLoaders();
        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions { UninstallBeforeUpdate = true },
            IgnoreParallelInstalls: true
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Succeeded, operation.Status);
        Assert.Equal([false], installSawLocalIdentifier);
    }

    [Fact]
    public void APrerequisiteGivesBackOnlyTheOverridesItChangedItself()
    {
        // The uninstall changed the scope; an update of the same package set WinGet's local
        // identifier meanwhile, which is that update's to keep.
        var before = new OverridenInstallationOptions();
        var own = new PackageOperation.OwnOverrides();
        own.Note(before, new OverridenInstallationOptions(scope: PackageScope.User));
        var current = new OverridenInstallationOptions(scope: PackageScope.User) { WinGet_UseLocalIdentifier = true };

        var given = PackageOperation.GiveBackOwnChanges(current, before, own);

        Assert.Null(given.Scope);
        Assert.True(given.WinGet_UseLocalIdentifier);
        // A run that left nothing gives nothing back.
        Assert.Equal(PackageScope.User, PackageOperation.GiveBackOwnChanges(current, before, null).Scope);
    }

    [Fact]
    public void AFieldAnotherOperationSetIsNotARunsOwnEvenWhenItsLaterCallsLeaveIt()
    {
        // Another operation asked for elevation between two helper calls of this run, and the
        // second call left it as it was: giving it back would drop the other run's elevation.
        var atStart = new OverridenInstallationOptions();
        var own = new PackageOperation.OwnOverrides();
        own.Note(atStart, atStart with { Scope = PackageScope.User });
        var elevatedByAnother = atStart with { Scope = PackageScope.User, RunAsAdministrator = true };
        own.Note(elevatedByAnother, elevatedByAnother);

        var given = PackageOperation.GiveBackOwnChanges(elevatedByAnother, atStart, own);

        Assert.True(given.RunAsAdministrator);
        Assert.Null(given.Scope);
    }

    [Fact]
    public async Task ReinstallUninstallRefusesToRunThroughTheBrokerEnabledAfterQueueing()
    {
        bool originalSetting = Settings.Get(Settings.K.UseAgentBroker);
        var originalFactory = PackageOperation.BrokerTransportFactory;
        bool brokerContacted = false;
        var manager = new PackageManagerBuilder().WithName("Chocolatey").Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        try
        {
            Settings.Set(Settings.K.UseAgentBroker, false);
            using var operation = new InspectableUpdatePackageOperation(
                package,
                new InstallOptions { UninstallBeforeUpdate = true }
            );
            var uninstall = Assert.Single(operation.AttemptPreOperationsForTests()).Operation;
            PackageOperation.BrokerTransportFactory = () =>
            {
                brokerContacted = true;
                throw new InvalidOperationException("The broker must not be contacted");
            };
            Settings.Set(Settings.K.UseAgentBroker, true);

            await uninstall.MainThread().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(OperationStatus.Failed, uninstall.Status);
            Assert.False(brokerContacted);
        }
        finally
        {
            PackageOperation.BrokerTransportFactory = originalFactory;
            Settings.Set(Settings.K.UseAgentBroker, originalSetting);
        }
    }

    [Fact]
    public void ReinstallSendsAnInstallOnceTheUninstallHasRunEvenIfTheBrokerIsEnabledLater()
    {
        bool originalSetting = Settings.Get(Settings.K.UseAgentBroker);
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(manager => manager.ExecutablePath = "C:\\tools\\choco.exe")
            .ConfigureOperation(helper =>
                helper.ParametersFactory = (_, _, operation) => [operation.ToString().ToLowerInvariant()])
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        try
        {
            Settings.Set(Settings.K.UseAgentBroker, false);
            using var operation = new InspectableUpdatePackageOperation(
                package,
                new InstallOptions { UninstallBeforeUpdate = true }
            );
            var uninstall = Assert.Single(operation.AttemptPreOperationsForTests()).Operation;
            uninstall.Status = OperationStatus.Succeeded;
            Settings.Set(Settings.K.UseAgentBroker, true);

            Assert.Empty(operation.AttemptPreOperationsForTests());
            Assert.Equal("install", operation.PrepareProcessStartInfoForTests().Arguments.Trim());
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalSetting);
        }
    }

    [Fact]
    public void ReinstallIsUnavailableWhenTheManagerDoesNotOfferIt()
    {
        var manager = new PackageManagerBuilder()
            .ConfigureCapabilities(capabilities =>
            {
                capabilities.CanReinstallOnUpdate = false;
                return capabilities;
            })
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();

        using var operation = new InspectableUpdatePackageOperation(
            package,
            new InstallOptions { UninstallBeforeUpdate = true }
        );

        Assert.False(PackageOperation.SupportsUninstallBeforeUpdate(package));
        Assert.Empty(operation.AttemptPreOperationsForTests());
    }

    [Fact]
    public void ReinstallOnNpmAndBunInstallsTheUpdateTargetRatherThanASavedVersion()
    {
        foreach (IPackageManager manager in new IPackageManager[] { new Npm(), new Bun() })
        {
            Assert.False(manager.Capabilities.SupportsCustomVersionsOnUpdate);
            var package = new PackageBuilder()
                .WithManager(manager)
                .WithId("contoso-tool")
                .WithVersion("1.0.0")
                .WithNewVersion("3.0.0")
                .WithOptions(new OverridenInstallationOptions(PackageScope.Global))
                .Build();

            using var operation = new UpdatePackageOperation(
                package,
                new InstallOptions { UninstallBeforeUpdate = true, Version = "1.0.0" }
            );
            var parameters = string.Join(
                " ",
                manager.OperationHelper.GetParameters(package, operation.Options, OperationType.Install)
            );

            Assert.Contains("contoso-tool@3.0.0", parameters);
            Assert.DoesNotContain("@1.0.0", parameters);
        }
    }

    [Fact]
    public void AFailedReinstallUninstallBecauseTheAppIsRunningOffersTheCloseAppRetryOnTheUpdate()
    {
        var manager = CreateManager();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        using var operation = new InspectableUpdatePackageOperation(
            package,
            new InstallOptions { UninstallBeforeUpdate = true }
        );
        var uninstall = Assert.IsType<UninstallPackageOperation>(
            Assert.Single(operation.AttemptPreOperationsForTests()).Operation
        );
        typeof(PackageOperation)
            .GetProperty(nameof(PackageOperation.FailedBecauseApplicationRunning))!
            .SetValue(uninstall, true);
        uninstall.Metadata.FailureMessage = "Contoso Tool is currently running";

        Assert.False(operation.FailedBecauseApplicationRunning);
        operation.AdoptReinstallStepFailure();

        Assert.True(operation.FailedBecauseApplicationRunning);
        Assert.Equal("Contoso Tool is currently running", operation.Metadata.FailureMessage);
    }

    [Fact]
    public void AFailedReinstallUninstallBecauseWindowsInstallerWasBusyExplainsTheUpdateFailure()
    {
        var manager = CreateManager();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        using var operation = new InspectableUpdatePackageOperation(
            package,
            new InstallOptions { UninstallBeforeUpdate = true }
        );
        var uninstall = Assert.IsType<UninstallPackageOperation>(
            Assert.Single(operation.AttemptPreOperationsForTests()).Operation
        );
        typeof(PackageOperation)
            .GetProperty(
                nameof(PackageOperation.FailedBecauseWindowsInstallerBusy),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
            )!
            .SetValue(uninstall, true);
        uninstall.Metadata.FailureMessage = "Another installation was still in progress";
        string defaultMessage = operation.Metadata.FailureMessage;

        operation.AdoptReinstallStepFailure();

        Assert.True(operation.FailedBecauseWindowsInstallerBusy);
        Assert.False(operation.FailedBecauseApplicationRunning);
        Assert.NotEqual(defaultMessage, operation.Metadata.FailureMessage);
        Assert.Equal("Another installation was still in progress", operation.Metadata.FailureMessage);
    }

    [Fact]
    public void AnUnexplainedReinstallUninstallFailureKeepsTheUpdateMessage()
    {
        var manager = CreateManager();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        using var operation = new InspectableUpdatePackageOperation(
            package,
            new InstallOptions { UninstallBeforeUpdate = true }
        );
        var uninstall = Assert.IsType<UninstallPackageOperation>(
            Assert.Single(operation.AttemptPreOperationsForTests()).Operation
        );
        uninstall.Metadata.FailureMessage = "Something else went wrong";
        string defaultMessage = operation.Metadata.FailureMessage;

        operation.AdoptReinstallStepFailure();

        Assert.False(operation.FailedBecauseWindowsInstallerBusy);
        Assert.Equal(defaultMessage, operation.Metadata.FailureMessage);
    }

    [Fact]
    public void AnUpdateWithoutANewVersionRunsAsANormalUpdate()
    {
        var manager = new PackageManagerBuilder()
            .ConfigureManager(manager => manager.ExecutablePath = "C:\\tools\\pkgmgr.exe")
            .ConfigureOperation(helper =>
                helper.ParametersFactory = (_, _, operation) => [operation.ToString().ToLowerInvariant()])
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .Build();

        using var operation = new InspectableUpdatePackageOperation(
            package,
            new InstallOptions { UninstallBeforeUpdate = true }
        );

        Assert.Empty(operation.AttemptPreOperationsForTests());
        Assert.Equal("update", operation.PrepareProcessStartInfoForTests().Arguments.Trim());
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task ARetriedReinstallSkipsTheUninstallWhenTheLoadedInstalledListNoLongerHasThePackage(
        bool stillInstalled,
        int expectedUninstalls
    )
    {
        var manager = CreateManager();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        InitializeLoaders();
        if (stillInstalled)
            await InstalledPackagesLoader.Instance.AddForeign(
                new PackageBuilder()
                    .WithManager(manager)
                    .WithId("Contoso.Tool")
                    .WithVersion("1.0.0")
                    .Build()
            );
        var isLoaded = typeof(AbstractPackageLoader).GetProperty(nameof(AbstractPackageLoader.IsLoaded))!;
        isLoaded.SetValue(InstalledPackagesLoader.Instance, true);
        try
        {
            using var operation = new InspectableUpdatePackageOperation(
                package,
                new InstallOptions { UninstallBeforeUpdate = true }
            );

            Assert.Equal(expectedUninstalls, operation.AttemptPreOperationsForTests().Count);
        }
        finally
        {
            isLoaded.SetValue(InstalledPackagesLoader.Instance, false);
        }
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task ARetriedReinstallMatchesTheInstalledPackageAcrossFeedsBeforeSkippingTheUninstall(
        bool installedPackagesKeepTheirSource,
        int expectedUninstalls
    )
    {
        var manager = new PackageManagerBuilder()
            .ConfigureCapabilities(capabilities =>
            {
                capabilities.InstalledPackagesKeepTheirSource = installedPackagesKeepTheirSource;
                return capabilities;
            })
            .Build();
        var otherFeed = new ManagerSource(manager, "other", new Uri("https://example.test/other"));
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        InitializeLoaders();
        await InstalledPackagesLoader.Instance.AddForeign(
            new PackageBuilder()
                .WithManager(manager)
                .WithSource(otherFeed)
                .WithId("Contoso.Tool")
                .WithVersion("1.0.0")
                .Build()
        );
        var isLoaded = typeof(AbstractPackageLoader).GetProperty(nameof(AbstractPackageLoader.IsLoaded))!;
        isLoaded.SetValue(InstalledPackagesLoader.Instance, true);
        try
        {
            using var operation = new InspectableUpdatePackageOperation(
                package,
                new InstallOptions { UninstallBeforeUpdate = true }
            );

            Assert.Equal(expectedUninstalls, operation.AttemptPreOperationsForTests().Count);
        }
        finally
        {
            isLoaded.SetValue(InstalledPackagesLoader.Instance, false);
        }
    }

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("2.0.0")]
    public async Task ARetriedReinstallKeepsTheUninstallWhenAnyVersionOfThePackageIsStillInstalled(
        string installedVersion
    )
    {
        var manager = CreateManager();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        InitializeLoaders();
        await InstalledPackagesLoader.Instance.AddForeign(
            new PackageBuilder()
                .WithManager(manager)
                .WithId("Contoso.Tool")
                .WithVersion(installedVersion)
                .Build()
        );
        var isLoaded = typeof(AbstractPackageLoader).GetProperty(nameof(AbstractPackageLoader.IsLoaded))!;
        isLoaded.SetValue(InstalledPackagesLoader.Instance, true);
        try
        {
            using var operation = new InspectableUpdatePackageOperation(
                package,
                new InstallOptions { UninstallBeforeUpdate = true }
            );

            Assert.Single(operation.AttemptPreOperationsForTests());
        }
        finally
        {
            isLoaded.SetValue(InstalledPackagesLoader.Instance, false);
        }
    }

    [Fact]
    public void AFailedInstalledListingIsNotTakenAsProofThePackageWasUninstalled()
    {
        var manager = new PackageManagerBuilder().Build();
        manager.SetInstalledPackages(() => throw new InvalidOperationException("listing failed"));
        manager.GetInstalledPackages();
        Assert.True(manager.LastInstalledListingFailed);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        InitializeLoaders();
        var isLoaded = typeof(AbstractPackageLoader).GetProperty(nameof(AbstractPackageLoader.IsLoaded))!;
        isLoaded.SetValue(InstalledPackagesLoader.Instance, true);
        try
        {
            using var operation = new InspectableUpdatePackageOperation(
                package,
                new InstallOptions { UninstallBeforeUpdate = true }
            );

            Assert.Single(operation.AttemptPreOperationsForTests());
        }
        finally
        {
            isLoaded.SetValue(InstalledPackagesLoader.Instance, false);
        }
    }

    [Fact]
    public async Task TheReinstallUninstallRemovesTheInstalledEntryListedUnderAnotherFeed()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var manager = new PackageManagerBuilder()
            .WithName($"CrossFeedManager{Guid.NewGuid():N}")
            .ConfigureCapabilities(capabilities =>
            {
                capabilities.InstalledPackagesKeepTheirSource = false;
                return capabilities;
            })
            .ConfigureManager(manager =>
            {
                manager.ExecutablePath = Path.Join(Environment.SystemDirectory, "cmd.exe");
                manager.ExecutableArguments = "/c";
            })
            .ConfigureOperation(helper =>
            {
                helper.ParametersFactory = (_, _, operation) => ["echo", operation.ToString()];
                helper.ResultFactory = (_, operation, _, _) =>
                    operation is OperationType.Install ? OperationVeredict.Failure : OperationVeredict.Success;
            })
            .Build();
        var otherFeed = new ManagerSource(manager, "other", new Uri("https://example.test/other"));
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        var listed = new PackageBuilder()
            .WithManager(manager)
            .WithSource(otherFeed)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .Build();
        InitializeLoaders();
        await InstalledPackagesLoader.Instance.AddForeign(listed);
        Assert.NotNull(InstalledPackagesLoader.Instance.GetEquivalentPackage(package));
        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions { UninstallBeforeUpdate = true },
            IgnoreParallelInstalls: true
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Failed, operation.Status);
        Assert.Null(InstalledPackagesLoader.Instance.GetEquivalentPackage(package));
    }

    [Theory]
    [InlineData(AbstractOperation.RetryMode.Retry_AsAdmin, true, false)]
    [InlineData(AbstractOperation.RetryMode.Retry_Interactive, false, true)]
    public void RetryingAFailedReinstallUninstallAppliesTheRetryChoiceToTheUninstall(
        string retryMode,
        bool expectAdmin,
        bool expectInteractive
    )
    {
        var manager = CreateManager();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        using var operation = new InspectableUpdatePackageOperation(
            package,
            new InstallOptions { UninstallBeforeUpdate = true }
        );
        var uninstall = Assert.IsType<UninstallPackageOperation>(
            Assert.Single(operation.AttemptPreOperationsForTests()).Operation
        );
        uninstall.Status = OperationStatus.Failed;

        operation.ApplyRetryActionForTests(retryMode);

        Assert.Equal(expectAdmin, uninstall.Options.RunAsAdministrator);
        Assert.Equal(expectInteractive, uninstall.Options.InteractiveInstallation);
    }

    // UninstallPreviousVersionsOnUpdate is the one destructive consumer of the per-manager
    // version comparison: it queues every installed copy it considers superseded for removal.
    // On a SemVer registry the pre-release IS superseded by its stable release and must be
    // cleaned up, which the shared numeric comparison could never see.
    [Fact]
    public async Task UpdateOperationQueuesASupersededPreReleaseForUninstallOnSemVerManagers()
    {
        var manager = new Npm();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("contoso-tool")
            .WithVersion("2.0.0-rc1")
            .WithNewVersion("2.0.0")
            .Build();
        InitializeLoaders();
        await InstalledPackagesLoader.Instance.AddForeign(
            new PackageBuilder()
                .WithManager(manager)
                .WithId("contoso-tool")
                .WithVersion("2.0.0-rc1")
                .Build()
        );

        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions { UninstallPreviousVersionsOnUpdate = true }
        );

        var inner = Assert.Single(GetInnerOperations(operation, "PostOperations"));
        var uninstall = Assert.IsType<UninstallPackageOperation>(inner.Operation);
        Assert.Equal("2.0.0-rc1", uninstall.Package.VersionString);
    }

    // The mirror image, and the reason this had to be per-manager: on PyPI a bare trailing
    // dash-number is an implicit POST-release, so "1.0.0-1" is NEWER than "1.0.0" and must
    // never be queued for removal when updating onto it.
    [Fact]
    public async Task UpdateOperationLeavesANewerPostReleaseInstalledOnPip()
    {
        var manager = new Pip();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("contoso-tool")
            .WithVersion("0.9.0")
            .WithNewVersion("1.0.0")
            .Build();
        InitializeLoaders();
        await InstalledPackagesLoader.Instance.AddForeign(
            new PackageBuilder()
                .WithManager(manager)
                .WithId("contoso-tool")
                .WithVersion("1.0.0-1")
                .Build()
        );

        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions { UninstallPreviousVersionsOnUpdate = true }
        );

        Assert.Empty(GetInnerOperations(operation, "PostOperations"));
    }

    // Pins pre-existing behaviour rather than endorsing it: when an installed version cannot be
    // parsed at all, it is still treated as superseded and queued for removal. Left as-is
    // deliberately - changing what a destructive operation does to unparseable input belongs in
    // its own change, not in a version-comparison fix.
    [Fact]
    public async Task UpdateOperationStillQueuesAnUnparseableInstalledVersionForUninstall()
    {
        var manager = CreateManager();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("1.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        InitializeLoaders();
        await InstalledPackagesLoader.Instance.AddForeign(
            new PackageBuilder()
                .WithManager(manager)
                .WithId("Contoso.Tool")
                .WithVersion("10c8e557")
                .Build()
        );

        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions { UninstallPreviousVersionsOnUpdate = true }
        );

        var inner = Assert.Single(GetInnerOperations(operation, "PostOperations"));
        var uninstall = Assert.IsType<UninstallPackageOperation>(inner.Operation);
        Assert.Equal("10c8e557", uninstall.Package.VersionString);
    }

    [Fact]
    public async Task UpdateOperationOnlyQueuesPreviousVersionsFromTheSameScope()
    {
        var manager = CreateManager();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("2.0.0")
            .WithNewVersion("3.0.0")
            .WithOptions(new OverridenInstallationOptions(PackageScope.User))
            .Build();
        InitializeLoaders();
        await InstalledPackagesLoader.Instance.AddForeign(
            new PackageBuilder()
                .WithManager(manager)
                .WithId("Contoso.Tool")
                .WithVersion("1.0.0")
                .WithOptions(new OverridenInstallationOptions(PackageScope.Machine))
                .Build()
        );
        await InstalledPackagesLoader.Instance.AddForeign(
            new PackageBuilder()
                .WithManager(manager)
                .WithId("Contoso.Tool")
                .WithVersion("1.5.0")
                .WithOptions(new OverridenInstallationOptions(PackageScope.User))
                .Build()
        );
        await InstalledPackagesLoader.Instance.AddForeign(
            new PackageBuilder()
                .WithManager(manager)
                .WithId("Contoso.Tool")
                .WithVersion("1.7.0")
                .Build()
        );

        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions { UninstallPreviousVersionsOnUpdate = true }
        );

        var uninstalled = GetInnerOperations(operation, "PostOperations")
            .Select(inner => Assert.IsType<UninstallPackageOperation>(inner.Operation).Package.VersionString)
            .Order()
            .ToArray();
        Assert.Equal(["1.5.0", "1.7.0"], uninstalled);
    }

    [Fact]
    public async Task UpdateOperationQueuesPreviousVersionsFromTheScopeChosenForTheUpdate()
    {
        var manager = CreateManager();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("2.0.0")
            .WithNewVersion("3.0.0")
            .WithOptions(new OverridenInstallationOptions(PackageScope.User))
            .Build();
        InitializeLoaders();
        await InstalledPackagesLoader.Instance.AddForeign(
            new PackageBuilder()
                .WithManager(manager)
                .WithId("Contoso.Tool")
                .WithVersion("1.0.0")
                .WithOptions(new OverridenInstallationOptions(PackageScope.Machine))
                .Build()
        );
        await InstalledPackagesLoader.Instance.AddForeign(
            new PackageBuilder()
                .WithManager(manager)
                .WithId("Contoso.Tool")
                .WithVersion("1.5.0")
                .WithOptions(new OverridenInstallationOptions(PackageScope.User))
                .Build()
        );

        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions
            {
                UninstallPreviousVersionsOnUpdate = true,
                InstallationScope = PackageScope.Machine,
            }
        );

        var inner = Assert.Single(GetInnerOperations(operation, "PostOperations"));
        var uninstall = Assert.IsType<UninstallPackageOperation>(inner.Operation);
        Assert.Equal("1.0.0", uninstall.Package.VersionString);
    }

    [Fact]
    public async Task UpdateOperationWithoutAScopeQueuesPreviousVersionsFromEveryScope()
    {
        var manager = CreateManager();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("2.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        InitializeLoaders();
        await InstalledPackagesLoader.Instance.AddForeign(
            new PackageBuilder()
                .WithManager(manager)
                .WithId("Contoso.Tool")
                .WithVersion("1.0.0")
                .WithOptions(new OverridenInstallationOptions(PackageScope.Machine))
                .Build()
        );
        await InstalledPackagesLoader.Instance.AddForeign(
            new PackageBuilder()
                .WithManager(manager)
                .WithId("Contoso.Tool")
                .WithVersion("1.5.0")
                .WithOptions(new OverridenInstallationOptions(PackageScope.User))
                .Build()
        );

        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions { UninstallPreviousVersionsOnUpdate = true }
        );

        var uninstalled = GetInnerOperations(operation, "PostOperations")
            .Select(inner => Assert.IsType<UninstallPackageOperation>(inner.Operation).Package.VersionString)
            .Order()
            .ToArray();
        Assert.Equal(["1.0.0", "1.5.0"], uninstalled);
    }

    [Fact]
    public async Task UpdateOperationDoesNotQueueACopyWhoseVersionIsUnknown()
    {
        var manager = CreateManager();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Tool")
            .WithVersion("2.0.0")
            .WithNewVersion("3.0.0")
            .Build();
        InitializeLoaders();
        await InstalledPackagesLoader.Instance.AddForeign(
            new PackageBuilder().WithManager(manager).WithId("Contoso.Tool").WithVersion("Unknown").Build()
        );

        using var operation = new UpdatePackageOperation(
            package,
            new InstallOptions { UninstallPreviousVersionsOnUpdate = true }
        );

        Assert.Empty(GetInnerOperations(operation, "PostOperations"));
    }

    [Fact]
    public async Task AnUninstallPreviousStepNamesTheVersionAnEarlierUninstallDropped()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // An earlier uninstall of the row retried without its version; the step names it again.
        var seen = new List<bool?>();
        var manager = new PackageManagerBuilder()
            .WithName($"CleanupManager{Guid.NewGuid():N}")
            .ConfigureManager(manager =>
            {
                manager.ExecutablePath = Path.Join(Environment.SystemDirectory, "cmd.exe");
                manager.ExecutableArguments = "/c";
            })
            .ConfigureOperation(helper =>
            {
                helper.ParametersFactory = (package, _, _) =>
                {
                    seen.Add(package.OverridenOptions.WinGet_SpecifyVersion);
                    return ["echo", "uninstall"];
                };
                helper.ResultFactory = (_, _, _, _) => OperationVeredict.Success;
            })
            .Build();
        var row = new PackageBuilder().WithManager(manager).WithId("Contoso.Tool").WithVersion("1.0.0").Build();
        row.OverridenOptions.WinGet_SpecifyVersion = false;
        InitializeLoaders();
        using var step = new UninstallPackageOperation(row, new InstallOptions(), IgnoreParallelInstalls: true)
        {
            KeepsLocalRoute = true,
        };

        await step.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Succeeded, step.Status);
        Assert.DoesNotContain(false, seen);
    }

    [Fact]
    public void UninstallOperationBuildsPreAndPostCommandsForUninstallPath()
    {
        var package = CreatePackage();
        var options = new InstallOptions
        {
            PreUninstallCommand = "echo before uninstall",
            AbortOnPreUninstallFail = false,
            PostUninstallCommand = "echo after uninstall",
        };
        using var operation = new UninstallPackageOperation(package, options);

        var preOperations = GetInnerOperations(operation, "PreOperations");
        var postOperations = GetInnerOperations(operation, "PostOperations");

        var preOperation = Assert.Single(preOperations);
        var preCommand = Assert.IsType<PrePostOperation>(preOperation.Operation);
        Assert.False(preOperation.MustSucceed);
        Assert.Contains("echo before uninstall", preCommand.Metadata.Status);

        var postOperation = Assert.Single(postOperations);
        var postCommand = Assert.IsType<PrePostOperation>(postOperation.Operation);
        Assert.False(postOperation.MustSucceed);
        Assert.Contains("echo after uninstall", postCommand.Metadata.Status);
    }

    [Fact]
    public void InstallOperationPrepareProcessStartInfoUsesManagerCommandLineAndSetsBadges()
    {
        var manager = new PackageManagerBuilder()
            .ConfigureManager(manager =>
            {
                manager.ExecutablePath = "C:\\tools\\pkgmgr.exe";
                manager.ExecutableArguments = "--cli";
            })
            .ConfigureOperation(helper =>
                helper.ParametersFactory = (package, _, operation) =>
                [
                    operation.ToString().ToLowerInvariant(),
                    package.Id,
                ])
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithOptions(new OverridenInstallationOptions(scope: PackageScope.Machine))
            .Build();
        var options = new InstallOptions
        {
            InstallationScope = PackageScope.User,
            InteractiveInstallation = true,
            SkipHashCheck = true,
        };
        using var operation = new InspectableInstallPackageOperation(package, options);
        AbstractOperation.BadgeCollection? badges = null;
        operation.BadgesChanged += (_, updatedBadges) => badges = updatedBadges;

        var startInfo = operation.PrepareProcessStartInfoForTests();

        Assert.Equal("C:\\tools\\pkgmgr.exe", startInfo.FileName);
        Assert.Equal("--cli install Contoso.Test", startInfo.Arguments.Trim());
        Assert.Equal(PackageTag.OnQueue, package.Tag);
        Assert.NotNull(badges);
        Assert.Equal(CoreTools.IsAdministrator(), badges!.AsAdministrator);
        Assert.True(badges.Interactive);
        Assert.True(badges.SkipHashCheck);
        Assert.Equal(PackageScope.Machine, badges.Scope);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueuedBadgeShowsElevationOnlyFromHelpersThatApplyItWhenQueued(bool appliesWhenQueued)
    {
        int calls = 0;
        var manager = new PackageManagerBuilder()
            .ConfigureOperation(helper =>
            {
                helper.AppliesWhenQueued = appliesWhenQueued;
                helper.ElevationRequirementsAction = (package, _, _) =>
                {
                    calls++;
                    package.OverridenOptions.RunAsAdministrator = true;
                };
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).Build();
        InitializeLoaders();
        using var operation = new SimulatedInstallPackageOperation(
            package,
            new InstallOptions(),
            OperationVeredict.Success
        );
        AbstractOperation.BadgeCollection? queuedBadges = null;
        operation.BadgesChanged += (_, updatedBadges) => queuedBadges ??= updatedBadges;

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.NotNull(queuedBadges);
        Assert.Equal(appliesWhenQueued, queuedBadges!.AsAdministrator);
        Assert.Equal(appliesWhenQueued ? 1 : 0, calls);
    }

    [Fact]
    public void AnOperationElevatedByThePackageOverrideReportsThatItRanElevated()
    {
        var manager = new PackageManagerBuilder()
            .ConfigureManager(manager => manager.ExecutablePath = "C:\\tools\\pkgmgr.exe")
            .ConfigureOperation(helper =>
                helper.ParametersFactory = (package, _, operation) =>
                {
                    package.OverridenOptions.RunAsAdministrator = true;
                    return [operation.ToString().ToLowerInvariant(), package.Id];
                })
            .Build();
        var package = new PackageBuilder().WithManager(manager).Build();
        using var operation = new InspectableInstallPackageOperation(package, new InstallOptions());

        operation.PrepareProcessStartInfoForTests();

        Assert.False(operation.Options.RunAsAdministrator);
        Assert.True(operation.WillRunElevated);

        // The next run, refused before its command is prepared, did not run elevated because
        // this one did.
        var overrides = package.OverridenOptions;
        overrides.RunAsAdministrator = false;
        package.OverridenOptions = overrides;
        PackageOperation.ProcessElevationForTests = () => false;
        try
        {
            operation.OnRunStartingForTests();
            Assert.False(operation.WillRunElevated);
        }
        finally
        {
            PackageOperation.ProcessElevationForTests = null;
        }
    }

    private static TestPackageManager CreateSlowProcessManager(
        bool serializesOperations,
        HeldFirstProcess? heldFirst = null
    )
    {
        return new PackageManagerBuilder()
            .WithName($"SlowManager{Guid.NewGuid():N}")
            .ConfigureCapabilities(capabilities =>
            {
                capabilities.SerializesOperations = serializesOperations;
                return capabilities;
            })
            .ConfigureManager(manager =>
            {
                manager.ExecutablePath = Path.Join(Environment.SystemDirectory, "cmd.exe");
                manager.ExecutableArguments = "/c";
            })
            .ConfigureOperation(helper =>
            {
                helper.ParametersFactory = (package, _, _) =>
                    heldFirst is not null && package.Id == "first"
                        ? [$"\"{heldFirst.ScriptPath}\""]
                        : ["ping", "-n", "3", "127.0.0.1"];
                helper.ResultFactory = (_, _, _, _) => OperationVeredict.Success;
            })
            .Build();
    }

    private sealed class HeldFirstProcess : IDisposable
    {
        private readonly string _directory = Path.Join(
            Path.GetTempPath(),
            "UNIGETUI_HELD_PROCESS_" + Guid.NewGuid().ToString("N")
        );
        private readonly string _releasePath;

        public string ScriptPath { get; }

        public HeldFirstProcess()
        {
            _releasePath = Path.Join(_directory, "release");
            ScriptPath = Path.Join(_directory, "first.cmd");
            Directory.CreateDirectory(_directory);
            File.WriteAllText(
                ScriptPath,
                $"""
                @echo off
                for /l %%i in (1,1,120) do (
                    if exist "{_releasePath}" goto release
                    ping -n 2 127.0.0.1 >nul
                )
                exit /b 1
                :release
                exit /b 0
                """
            );
        }

        public void Release()
        {
            if (!File.Exists(_releasePath))
                File.WriteAllText(_releasePath, "");
        }

        public void Dispose()
        {
            Release();
            try { Directory.Delete(_directory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static TestPackageManager CreateControlledManagedManager(
        bool serializesOperations,
        Func<IPackage, CancellationToken, Task> perform
    )
    {
        return new PackageManagerBuilder()
            .WithName($"ControlledManager{Guid.NewGuid():N}")
            .ConfigureCapabilities(capabilities =>
            {
                capabilities.SerializesOperations = serializesOperations;
                return capabilities;
            })
            .ConfigureManager(manager =>
                manager.SetOperationHelper(new ControlledManagedOperationHelper(manager, perform))
            )
            .Build();
    }

    private sealed class ControlledManagedOperationHelper(
        TestPackageManager manager,
        Func<IPackage, CancellationToken, Task> perform,
        Action<IPackage>? onParameters = null,
        Func<IPackage, OperationVeredict>? veredict = null,
        Func<IPackage, LocalCommandShape?>? describe = null,
        Func<IPackage, OperationType, LocalCommandShape?>? describeFor = null,
        Action<IPackage, InstallOptions>? onParametersWithOptions = null,
        Func<IPackage, bool?>? startsElevated = null,
        Func<IPackage, bool>? fallsBack = null
    ) : BasePkgOperationHelper(manager), IManagedPackageOperationHelper
    {
        public bool? StartsElevated(IPackage package, InstallOptions options, OperationType operation) =>
            startsElevated?.Invoke(package);

        public override LocalCommandShape? DescribeLocalCommand(
            IPackage package,
            InstallOptions options,
            OperationType operation) => describeFor?.Invoke(package, operation) ?? describe?.Invoke(package);

        public async Task<OperationVeredict?> TryPerformAsync(
            IPackage package,
            InstallOptions options,
            OperationType operation,
            Action<string> log,
            Action<OperationProgress> progress,
            CancellationToken cancellationToken
        )
        {
            // Leaves the operation to the process command, as Cargo does for a source build.
            if (fallsBack?.Invoke(package) is true)
                return null;
            await perform(package, cancellationToken);
            return veredict?.Invoke(package) ?? OperationVeredict.Success;
        }

        protected override IReadOnlyList<string> _getOperationParameters(
            IPackage package,
            InstallOptions options,
            OperationType operation
        )
        {
            onParameters?.Invoke(package);
            onParametersWithOptions?.Invoke(package, options);
            return [];
        }

        protected override OperationVeredict _getOperationResult(
            IPackage package,
            OperationType operation,
            IReadOnlyList<string> processOutput,
            int returnCode
        ) => OperationVeredict.Failure;
    }

    private static bool HasLine(AbstractOperation operation, string prefix) =>
        operation.GetOutput().Any(line => line.Item1.StartsWith(prefix, StringComparison.Ordinal));

    private static async Task WaitForConditionAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!condition())
            await Task.Delay(25, timeout.Token);
    }

    private static Func<bool> ReportsWaitingOnTheGate(AbstractOperation operation)
    {
        bool reported = false;
        operation.LogLineAdded += (_, line) =>
        {
            if (line.Item1.StartsWith("Waiting for another", StringComparison.Ordinal))
                reported = true;
        };
        return () => reported;
    }

    [Fact]
    public async Task ASuccessfulOperationInvalidatesTheInstalledPackagesOfItsManager()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var manager = CreateSlowProcessManager(serializesOperations: false);
        InitializeLoaders();
        long generationBefore = manager.InstalledPackagesGeneration;
        using var operation = new UpdatePackageOperation(
            new PackageBuilder().WithManager(manager).WithId("updated").Build(),
            new InstallOptions(),
            IgnoreParallelInstalls: true
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(OperationStatus.Succeeded, operation.Status);
        Assert.NotEqual(generationBefore, manager.InstalledPackagesGeneration);
    }

    [Fact]
    public async Task OperationsOfASerializingManagerNeverRunTheirProcessesConcurrently()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var heldFirst = new HeldFirstProcess();
        var manager = CreateSlowProcessManager(serializesOperations: true, heldFirst);
        InitializeLoaders();
        using var first = new InstallPackageOperation(
            new PackageBuilder().WithManager(manager).WithId("first").Build(),
            new InstallOptions(),
            IgnoreParallelInstalls: true
        );
        using var second = new InstallPackageOperation(
            new PackageBuilder().WithManager(manager).WithId("second").Build(),
            new InstallOptions(),
            IgnoreParallelInstalls: true
        );
        var secondWaited = ReportsWaitingOnTheGate(second);
        bool? firstFinishedWhenSecondStarted = null;
        second.LogLineAdded += (_, line) =>
        {
            if (line.Item1.StartsWith("Executing process", StringComparison.Ordinal))
                firstFinishedWhenSecondStarted = HasLine(first, "Process return value");
        };

        try
        {
            Task firstRun = first.MainThread();
            await WaitForConditionAsync(() => HasLine(first, "Start Time"));
            Task secondRun = second.MainThread();
            await WaitForConditionAsync(secondWaited);
            heldFirst.Release();
            await Task.WhenAll(firstRun, secondRun).WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            heldFirst.Release();
        }

        Assert.Equal(OperationStatus.Succeeded, first.Status);
        Assert.Equal(OperationStatus.Succeeded, second.Status);
        Assert.True(firstFinishedWhenSecondStarted);
        Assert.True(secondWaited());
    }

    [WindowsFact]
    public async Task AnOperationWaitingOnTheManagerGateSeesVariablesPersistedWhileItWaited()
    {
        string name = "UNIGETUI_GATE_ENVIRONMENT_TEST_" + Guid.NewGuid().ToString("N");
        string directory = Path.Join(Path.GetTempPath(), name);
        string release = Path.Join(directory, "release");
        string script = Path.Join(directory, "first.cmd");
        Environment.SetEnvironmentVariable(name, null, EnvironmentVariableTarget.User);
        Environment.SetEnvironmentVariable(name, null, EnvironmentVariableTarget.Process);
        try
        {
            // The first operation holds the gate until the test releases it, so the second one
            // waits on the gate however late a loaded thread pool lets it start.
            Directory.CreateDirectory(directory);
            File.WriteAllText(
                script,
                $"""
                @echo off
                for /l %%i in (1,1,120) do (
                    if exist "{release}" goto release
                    ping -n 2 127.0.0.1 >nul
                )
                exit /b 1
                :release
                setx {name} fromfirst
                """
            );
            var manager = new PackageManagerBuilder()
                .WithName($"GateManager{Guid.NewGuid():N}")
                .ConfigureCapabilities(capabilities =>
                {
                    capabilities.SerializesOperations = true;
                    return capabilities;
                })
                .ConfigureManager(fake =>
                {
                    fake.ExecutablePath = Path.Join(Environment.SystemDirectory, "cmd.exe");
                    fake.ExecutableArguments = "/c";
                })
                .ConfigureOperation(helper =>
                {
                    helper.ParametersFactory = (package, _, _) =>
                        package.Id == "first"
                            ? [$"\"{script}\""]
                            : ["echo", $"value=%{name}%"];
                    helper.ResultFactory = (_, _, _, _) => OperationVeredict.Success;
                })
                .Build();
            InitializeLoaders();
            PersistedEnvironment.TEST_ResetBaseline();
            using var first = new InstallPackageOperation(
                new PackageBuilder().WithManager(manager).WithId("first").Build(),
                new InstallOptions(),
                IgnoreParallelInstalls: true
            );
            using var second = new InstallPackageOperation(
                new PackageBuilder().WithManager(manager).WithId("second").Build(),
                new InstallOptions(),
                IgnoreParallelInstalls: true
            );
            var secondWaited = ReportsWaitingOnTheGate(second);

            Task firstRun = first.MainThread();
            await WaitForConditionAsync(() => HasLine(first, "Start Time"));
            Task secondRun = second.MainThread();
            await WaitForConditionAsync(secondWaited);
            File.WriteAllText(release, "");
            await Task.WhenAll(firstRun, secondRun).WaitAsync(TimeSpan.FromSeconds(60));

            Assert.True(secondWaited());
            Assert.Equal(OperationStatus.Succeeded, second.Status);
            Assert.True(HasLine(second, "value=fromfirst"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null, EnvironmentVariableTarget.User);
            Environment.SetEnvironmentVariable(name, null, EnvironmentVariableTarget.Process);
            PersistedEnvironment.TEST_ResetBaseline();
            try { Directory.Delete(directory, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task OperationsOfANonSerializingManagerRunTheirProcessesConcurrently()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var heldFirst = new HeldFirstProcess();
        var manager = CreateSlowProcessManager(serializesOperations: false, heldFirst);
        InitializeLoaders();
        using var first = new InstallPackageOperation(
            new PackageBuilder().WithManager(manager).WithId("first").Build(),
            new InstallOptions(),
            IgnoreParallelInstalls: true
        );
        using var second = new InstallPackageOperation(
            new PackageBuilder().WithManager(manager).WithId("second").Build(),
            new InstallOptions(),
            IgnoreParallelInstalls: true
        );
        var secondWaited = ReportsWaitingOnTheGate(second);
        bool? firstFinishedWhenSecondStarted = null;
        second.LogLineAdded += (_, line) =>
        {
            if (line.Item1.StartsWith("Executing process", StringComparison.Ordinal))
                firstFinishedWhenSecondStarted = HasLine(first, "Process return value");
        };

        try
        {
            Task firstRun = first.MainThread();
            await WaitForConditionAsync(() => HasLine(first, "Start Time"));
            Task secondRun = second.MainThread();
            await WaitForConditionAsync(() => HasLine(second, "Executing process") || secondRun.IsCompleted);
            heldFirst.Release();
            await Task.WhenAll(firstRun, secondRun).WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            heldFirst.Release();
        }

        Assert.False(firstFinishedWhenSecondStarted);
        Assert.False(secondWaited());
    }

    [Fact]
    public async Task CancelingAnOperationWaitingOnASerializingManagerLeavesTheGateUsable()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var heldFirst = new HeldFirstProcess();
        var manager = CreateSlowProcessManager(serializesOperations: true, heldFirst);
        InitializeLoaders();
        using var first = new InstallPackageOperation(
            new PackageBuilder().WithManager(manager).WithId("first").Build(),
            new InstallOptions(),
            IgnoreParallelInstalls: true
        );
        using var waiting = new InstallPackageOperation(
            new PackageBuilder().WithManager(manager).WithId("waiting").Build(),
            new InstallOptions(),
            IgnoreParallelInstalls: true
        );
        using var third = new InstallPackageOperation(
            new PackageBuilder().WithManager(manager).WithId("third").Build(),
            new InstallOptions(),
            IgnoreParallelInstalls: true
        );
        var waitingReported = ReportsWaitingOnTheGate(waiting);
        var thirdWaited = ReportsWaitingOnTheGate(third);

        try
        {
            Task firstRun = first.MainThread();
            await WaitForConditionAsync(() => HasLine(first, "Start Time"));
            Task waitingRun = waiting.MainThread();
            await WaitForConditionAsync(waitingReported);
            waiting.Cancel();
            await waitingRun.WaitAsync(TimeSpan.FromSeconds(30));
            heldFirst.Release();
            await firstRun.WaitAsync(TimeSpan.FromSeconds(60));
            await third.MainThread().WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            heldFirst.Release();
        }

        Assert.Equal(OperationStatus.Canceled, waiting.Status);
        Assert.False(HasLine(waiting, "Executing process"));
        Assert.DoesNotContain(
            waiting.GetOutput(),
            line => line.Item1.Contains("CanceledException", StringComparison.Ordinal)
        );
        Assert.Equal(OperationStatus.Succeeded, first.Status);
        Assert.Equal(OperationStatus.Succeeded, third.Status);
        Assert.False(thirdWaited());
    }

    [Fact]
    public async Task AnOperationWaitingOnASerializingManagerDoesNotHoldAParallelSlot()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unrelatedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serialized = CreateControlledManagedManager(
            serializesOperations: true,
            async (package, cancellationToken) =>
            {
                if (package.Id == "first")
                {
                    firstStarted.TrySetResult();
                    await releaseFirst.Task.WaitAsync(cancellationToken);
                }
                else
                {
                    waitingStarted.TrySetResult();
                }
            }
        );
        var other = CreateControlledManagedManager(
            serializesOperations: false,
            (_, _) =>
            {
                unrelatedStarted.TrySetResult();
                return Task.CompletedTask;
            }
        );
        InitializeLoaders();
        using var first = new InstallPackageOperation(
            new PackageBuilder().WithManager(serialized).WithId("first").Build(),
            new InstallOptions()
        );
        using var waiting = new InstallPackageOperation(
            new PackageBuilder().WithManager(serialized).WithId("waiting").Build(),
            new InstallOptions()
        );
        using var unrelated = new InstallPackageOperation(
            new PackageBuilder().WithManager(other).WithId("unrelated").Build(),
            new InstallOptions()
        );

        AbstractOperation.OperationQueue.Clear();
        int previousMax = AbstractOperation.MAX_OPERATIONS;
        AbstractOperation.MAX_OPERATIONS = 2;
        Task? firstRun = null;
        Task? waitingRun = null;
        Task? unrelatedRun = null;
        try
        {
            firstRun = first.MainThread();
            await Task.WhenAny(firstStarted.Task, firstRun, Task.Delay(TimeSpan.FromSeconds(15)));
            Assert.True(
                firstStarted.Task.IsCompletedSuccessfully,
                $"The first operation did not enter its managed helper; status: {first.Status}."
            );

            waitingRun = waiting.MainThread();
            await WaitForConditionAsync(() => waiting.IsWaitingForManager || waitingRun.IsCompleted);
            Assert.True(waiting.IsWaitingForManager, "The second operation did not wait for its manager.");
            Assert.False(waitingStarted.Task.IsCompleted);

            unrelatedRun = unrelated.MainThread();
            await Task.WhenAny(unrelatedStarted.Task, unrelatedRun, Task.Delay(TimeSpan.FromSeconds(15)));
            Assert.True(
                unrelatedStarted.Task.IsCompletedSuccessfully,
                $"The unrelated operation did not start while the first held its manager gate; status: {unrelated.Status}."
            );
            Assert.False(firstRun.IsCompleted);
            Assert.True(waiting.IsWaitingForManager);
            Assert.False(waitingStarted.Task.IsCompleted);

            releaseFirst.TrySetResult();
            await Task.WhenAll(firstRun, waitingRun, unrelatedRun).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.True(waitingStarted.Task.IsCompletedSuccessfully);
            Assert.Equal(OperationStatus.Succeeded, first.Status);
            Assert.Equal(OperationStatus.Succeeded, waiting.Status);
            Assert.Equal(OperationStatus.Succeeded, unrelated.Status);
            Assert.Equal(0, AbstractOperation.QueueLength());
        }
        finally
        {
            if (
                firstRun?.IsCompleted is false
                || waitingRun?.IsCompleted is false
                || unrelatedRun?.IsCompleted is false
            )
            {
                first.Cancel();
                waiting.Cancel();
                unrelated.Cancel();
            }
            releaseFirst.TrySetResult();
            try
            {
                await Task.WhenAll(
                    new[] { firstRun, waitingRun, unrelatedRun }.OfType<Task>()
                ).WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally
            {
                AbstractOperation.MAX_OPERATIONS = previousMax;
                AbstractOperation.OperationQueue.Clear();
            }
        }
    }

    private static TestPackageManager CreateFailingEchoManager(params string[] echoed)
    {
        return new PackageManagerBuilder()
            .WithName($"FailingManager{Guid.NewGuid():N}")
            .ConfigureManager(manager =>
            {
                manager.ExecutablePath = Path.Join(Environment.SystemDirectory, "cmd.exe");
                manager.ExecutableArguments = "/c";
            })
            .ConfigureOperation(helper =>
            {
                helper.ParametersFactory = (_, _, _) => ["echo", .. echoed];
                helper.ResultFactory = (_, _, _, _) => OperationVeredict.Failure;
            })
            .Build();
    }

    private static TestPackageManager CreatePowerShellManager(
        string script,
        Func<string, bool> isWaitingLine,
        TimeSpan stallTimeout,
        Action onResult
    )
    {
        return new PackageManagerBuilder()
            .WithName($"StallingManager{Guid.NewGuid():N}")
            .ConfigureManager(manager =>
            {
                manager.ExecutablePath = Path.Join(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
                manager.ExecutableArguments = "-NoProfile -NonInteractive -Command";
            })
            .ConfigureOperation(helper =>
            {
                helper.ParametersFactory = (_, _, _) => [script];
                helper.ResultFactory = (_, _, _, _) =>
                {
                    onResult();
                    return OperationVeredict.Success;
                };
                helper.StallPolicyFactory = (package, _) =>
                    new OperationStallPolicy(stallTimeout, isWaitingLine, $"{package.Name} is waiting for you");
            })
            .Build();
    }

    [Fact]
    public async Task AProcessStuckOnAWaitingLineIsStoppedAndExplained()
    {
        if (!OperatingSystem.IsWindows())
            return;

        int results = 0;
        var manager = CreatePowerShellManager(
            "while ($true) { 'Ready to Download: 0%'; Start-Sleep -Milliseconds 100 }",
            line => line.StartsWith("Ready to Download", StringComparison.Ordinal),
            TimeSpan.FromSeconds(1),
            () => results++
        );
        InitializeLoaders();
        using var operation = new UpdatePackageOperation(
            new PackageBuilder().WithManager(manager).WithId("Contoso.Stuck").WithName("Contoso Stuck").Build(),
            new InstallOptions(),
            IgnoreParallelInstalls: true
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Failed, operation.Status);
        Assert.Equal("Contoso Stuck is waiting for you", operation.Metadata.FailureMessage);
        Assert.Equal(0, results);
    }

    [Fact]
    public async Task AProcessWhoseOutputKeepsChangingIsNotStopped()
    {
        if (!OperatingSystem.IsWindows())
            return;

        int results = 0;
        var manager = CreatePowerShellManager(
            "foreach ($i in 1..40) { 'Downloading: ' + $i + '%'; Start-Sleep -Milliseconds 100 }; 'Done'",
            line => line.StartsWith("Downloading:", StringComparison.Ordinal),
            TimeSpan.FromMilliseconds(1500),
            () => results++
        );
        InitializeLoaders();
        using var operation = new UpdatePackageOperation(
            new PackageBuilder().WithManager(manager).WithId("Contoso.Busy").WithName("Contoso Busy").Build(),
            new InstallOptions(),
            IgnoreParallelInstalls: true
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Succeeded, operation.Status);
        Assert.Equal(1, results);
    }

    [Fact]
    public async Task AProcessQuietAfterALineThatIsNotWaitingIsNotStopped()
    {
        if (!OperatingSystem.IsWindows())
            return;

        int results = 0;
        var manager = CreatePowerShellManager(
            "'Installing: 50%'; Start-Sleep -Seconds 2",
            line => line.StartsWith("Ready to Download", StringComparison.Ordinal),
            TimeSpan.FromMilliseconds(500),
            () => results++
        );
        InitializeLoaders();
        using var operation = new UpdatePackageOperation(
            new PackageBuilder().WithManager(manager).WithId("Contoso.Quiet").WithName("Contoso Quiet").Build(),
            new InstallOptions(),
            IgnoreParallelInstalls: true
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Succeeded, operation.Status);
        Assert.Equal(1, results);
    }

    [Fact]
    public async Task AFailureCausedByAFileInUseTellsTheUserToCloseTheProgramUsingIt()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var manager = CreateFailingEchoManager("ERROR:", "[WinError", "32]", "file", "busy");
        InitializeLoaders();
        using var operation = new UpdatePackageOperation(
            new PackageBuilder().WithManager(manager).WithId("botocore").WithName("botocore").Build(),
            new InstallOptions(),
            IgnoreParallelInstalls: true
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(OperationStatus.Failed, operation.Status);
        Assert.Equal(
            "A file of botocore is in use by another program. Close any program that may be using it, then try again",
            operation.Metadata.FailureMessage
        );
    }

    [Fact]
    public async Task AnMsixPackageInUseTellsTheUserToCloseTheProgramUsingIt()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var manager = CreateFailingEchoManager("Installation", "error:", "modifies", "are", "in", "use.", "(0x80073D02)");
        InitializeLoaders();
        using var operation = new UpdatePackageOperation(
            new PackageBuilder().WithManager(manager).WithId("Microsoft.WindowsNotepad_8wekyb3d8bbwe").WithName("Windows Notepad").Build(),
            new InstallOptions(),
            IgnoreParallelInstalls: true
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(OperationStatus.Failed, operation.Status);
        Assert.Equal(
            "A file of Windows Notepad is in use by another program. Close any program that may be using it, then try again",
            operation.Metadata.FailureMessage
        );
    }

    [Fact]
    public async Task AFailureWithoutAFileInUseKeepsTheGenericFailureMessage()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var manager = CreateFailingEchoManager("ERROR:", "[WinError", "5]", "denied");
        InitializeLoaders();
        using var operation = new UpdatePackageOperation(
            new PackageBuilder().WithManager(manager).WithId("botocore").WithName("botocore").Build(),
            new InstallOptions(),
            IgnoreParallelInstalls: true
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(OperationStatus.Failed, operation.Status);
        Assert.DoesNotContain("in use by another program", operation.Metadata.FailureMessage);
    }

    [Fact]
    public async Task InstallOperationSuccessfulRunSetsPackageTagAndAddsInstalledCopy()
    {
        var package = CreatePackage();
        InitializeLoaders();
        using var operation = new SimulatedInstallPackageOperation(
            package,
            new InstallOptions(),
            OperationVeredict.Success
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));
        await WaitForAsync(() => InstalledPackagesLoader.Instance.GetEquivalentPackage(package) is not null);

        Assert.Equal(PackageTag.AlreadyInstalled, package.Tag);
        Assert.NotNull(InstalledPackagesLoader.Instance.GetEquivalentPackage(package));
    }

    [Fact]
    public async Task InstallOperationCanceledByManagerClearsPackageTag()
    {
        var package = CreatePackage();
        InitializeLoaders();
        using var operation = new SimulatedInstallPackageOperation(
            package,
            new InstallOptions(),
            OperationVeredict.Canceled
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Canceled, operation.Status);
        Assert.Equal(PackageTag.Default, package.Tag);
    }

    [Fact]
    public async Task InstallOperationCanceledWhileQueuedClearsPackageTag()
    {
        var package = CreatePackage();
        InitializeLoaders();
        using var operation = new SimulatedInstallPackageOperation(
            package,
            new InstallOptions(),
            OperationVeredict.Success
        );
        operation.Enqueued += (_, _) => operation.Cancel();

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Canceled, operation.Status);
        Assert.Equal(PackageTag.Default, package.Tag);
    }

    [Fact]
    public async Task InstallOperationSuccessfulRunPrefersAuthoritativeInstalledVersion()
    {
        TestPackageManager? manager = null;
        Package? installedPackage = null;
        manager = new PackageManagerBuilder()
            .WithInstalledPackages(_ => [Assert.IsType<Package>(installedPackage)])
            .Build();
        var searchResult = new PackageBuilder()
            .WithManager(manager)
            .WithId("dotnetsay")
            .WithVersion("3.0.3")
            .Build();
        installedPackage = new PackageBuilder()
            .WithManager(manager)
            .WithId("dotnetsay")
            .WithVersion("2.1.4")
            .Build();
        InitializeLoaders();
        using var operation = new SimulatedInstallPackageOperation(
            searchResult,
            new InstallOptions { Version = "2.1.4" },
            OperationVeredict.Success
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));
        await WaitForAsync(() =>
            InstalledPackagesLoader.Instance.GetEquivalentPackages(searchResult)
                .Any(package => package.VersionString == "2.1.4")
        );

        Assert.DoesNotContain(
            InstalledPackagesLoader.Instance.GetEquivalentPackages(searchResult),
            package => package.VersionString == "3.0.3"
        );
    }

    private static async Task<IReadOnlyList<IPackage>> InstallAndListEquivalents(
        string? requestedScope,
        string?[] listedScopes,
        string? installOptionScope = null
    )
    {
        TestPackageManager? manager = null;
        manager = new PackageManagerBuilder()
            .WithInstalledPackages(_ => listedScopes
                .Select(scope => new PackageBuilder()
                    .WithManager(manager!)
                    .WithId("dotnetsay")
                    .WithVersion("2.1.4")
                    .WithOptions(new OverridenInstallationOptions(scope))
                    .Build())
                .ToArray())
            .Build();
        var searchResult = new PackageBuilder()
            .WithManager(manager)
            .WithId("dotnetsay")
            .WithVersion("3.0.3")
            .WithOptions(new OverridenInstallationOptions(requestedScope))
            .Build();
        InitializeLoaders();
        using var operation = new SimulatedInstallPackageOperation(
            searchResult,
            new InstallOptions { Version = "2.1.4", InstallationScope = installOptionScope ?? "" },
            OperationVeredict.Success
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));
        await WaitForAsync(() => InstalledPackagesLoader.Instance.GetEquivalentPackages(searchResult).Count > 0);
        return InstalledPackagesLoader.Instance.GetEquivalentPackages(searchResult);
    }

    [Fact]
    public async Task InstallSnapshotDoesNotAdoptACopyFromADifferentCanonicalSource()
    {
        TestPackageManager? manager = null;
        ManagerSource? listedFrom = null;
        manager = new PackageManagerBuilder()
            .ConfigureCapabilities(capabilities =>
            {
                capabilities.SupportsCustomSources = false;
                capabilities.InstalledPackagesKeepTheirSource = true;
                return capabilities;
            })
            .WithInstalledPackages(_ => [new PackageBuilder()
                .WithManager(manager!)
                .WithId("dotnetsay")
                .WithVersion("2.1.4")
                .WithSource(listedFrom!)
                .Build()])
            .Build();
        listedFrom = new ManagerSource(manager, "registry:a", new Uri("https://a.example.test/"));
        var requestedFrom = new ManagerSource(manager, "registry\\b", new Uri("https://b.example.test/"));
        Assert.Equal(listedFrom.AsString_DisplayName, requestedFrom.AsString_DisplayName);
        Assert.True(manager.Capabilities.InstalledPackagesKeepTheirSource);
        var searchResult = new PackageBuilder()
            .WithManager(manager)
            .WithId("dotnetsay")
            .WithVersion("3.0.3")
            .WithSource(requestedFrom)
            .Build();
        InitializeLoaders();
        using var operation = new SimulatedInstallPackageOperation(
            searchResult,
            new InstallOptions { Version = "2.1.4" },
            OperationVeredict.Success
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));
        await WaitForAsync(() => InstalledPackagesLoader.Instance.Count() > 0);

        Assert.Equal("registry\\b", Assert.Single(InstalledPackagesLoader.Instance.Packages).Source.Name);
    }

    [Fact]
    public async Task InstallSnapshotChoosesTheTargetedScopeNotAnotherCopy()
    {
        var installed = await InstallAndListEquivalents(
            PackageScope.Machine, [PackageScope.User, PackageScope.Machine]);

        Assert.Equal(PackageScope.Machine, Assert.Single(installed).ReportedScope);
    }

    [Fact]
    public async Task InstallSnapshotUsesTheScopeRequestedInTheInstallOptions()
    {
        var installed = await InstallAndListEquivalents(
            null, [PackageScope.User, PackageScope.Machine], installOptionScope: PackageScope.Machine);

        Assert.Equal(PackageScope.Machine, Assert.Single(installed).ReportedScope);
    }

    [Fact]
    public async Task InstallSnapshotDoesNotAdoptACopyFromADifferentScope()
    {
        var installed = await InstallAndListEquivalents(PackageScope.Machine, [PackageScope.User]);

        var entry = Assert.Single(installed);
        Assert.Equal(PackageScope.Machine, entry.ReportedScope);
        Assert.Equal("2.1.4", entry.VersionString);
    }

    [Fact]
    public async Task InstallSnapshotWithUnknownTargetScopeDoesNotGuessBetweenScopes()
    {
        var installed = await InstallAndListEquivalents(null, [PackageScope.User, PackageScope.Machine]);

        Assert.Null(Assert.Single(installed).ReportedScope);
    }

    [Fact]
    public async Task InstallSnapshotWithUnknownTargetScopeKeepsTheUniqueCopy()
    {
        var installed = await InstallAndListEquivalents(null, [PackageScope.User]);

        Assert.Equal(PackageScope.User, Assert.Single(installed).ReportedScope);
    }

    [Fact]
    public async Task InstallSnapshotKeepsTheListedRowWhenTheManagerScopeLabelIsAPlaceholder()
    {
        TestPackageManager? manager = null;
        manager = new PackageManagerBuilder()
            .ConfigureCapabilities(capabilities =>
            {
                capabilities.ReportsReliableInstalledScope = false;
                return capabilities;
            })
            .WithInstalledPackages(_ => [new PackageBuilder()
                .WithManager(manager!)
                .WithId("dotnetsay")
                .WithVersion("2.1.4")
                .WithOptions(new OverridenInstallationOptions(PackageScope.Machine))
                .Build()])
            .Build();
        var searchResult = new PackageBuilder()
            .WithManager(manager)
            .WithId("dotnetsay")
            .WithVersion("3.0.3")
            .WithOptions(new OverridenInstallationOptions(PackageScope.User))
            .Build();
        InitializeLoaders();
        using var operation = new SimulatedInstallPackageOperation(
            searchResult,
            new InstallOptions { Version = "2.1.4" },
            OperationVeredict.Success
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));
        await WaitForAsync(() => InstalledPackagesLoader.Instance.GetEquivalentPackages(searchResult).Count > 0);

        // The listed row is what the manager reported, not a synthetic row carrying the requested scope
        Assert.Equal(PackageScope.Machine, Assert.Single(InstalledPackagesLoader.Instance.GetEquivalentPackages(searchResult)).ReportedScope);
    }

    [Fact]
    public async Task UpdateOperationSuccessfulRunPrefersAuthoritativeInstalledVersion()
    {
        TestPackageManager? manager = null;
        Package? installedPackage = null;
        manager = new PackageManagerBuilder()
            .WithInstalledPackages(_ => [Assert.IsType<Package>(installedPackage)])
            .Build();
        var upgradablePackage = new PackageBuilder()
            .WithManager(manager)
            .WithId("dotnetsay")
            .WithVersion("2.1.4")
            .WithNewVersion("3.0.0")
            .Build();
        installedPackage = new PackageBuilder()
            .WithManager(manager)
            .WithId("dotnetsay")
            .WithVersion("3.0.3")
            .Build();
        InitializeLoaders();
        await InstalledPackagesLoader.Instance.AddForeign(upgradablePackage);
        using var operation = new SimulatedUpdatePackageOperation(
            upgradablePackage,
            new InstallOptions(),
            OperationVeredict.Success
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));
        await WaitForAsync(() =>
            InstalledPackagesLoader.Instance.GetEquivalentPackages(upgradablePackage)
                .Any(package => package.VersionString == "3.0.3")
        );

        Assert.DoesNotContain(
            InstalledPackagesLoader.Instance.GetEquivalentPackages(upgradablePackage),
            package => package.VersionString == "3.0.0"
        );
    }

    [Fact]
    public async Task UpdateOperationSuccessfulRunPrefersRequestedVersionWhenSnapshotLags()
    {
        TestPackageManager? manager = null;
        Package? installedPackage = null;
        manager = new PackageManagerBuilder()
            .WithInstalledPackages(_ => [Assert.IsType<Package>(installedPackage)])
            .Build();
        var installedBeforeUpdate = new PackageBuilder()
            .WithManager(manager)
            .WithId("dotnetsay")
            .WithVersion("2.1.4")
            .Build();
        installedPackage = new PackageBuilder()
            .WithManager(manager)
            .WithId("dotnetsay")
            .WithVersion("2.1.4")
            .Build();
        InitializeLoaders();
        await InstalledPackagesLoader.Instance.AddForeign(installedBeforeUpdate);
        using var operation = new SimulatedUpdatePackageOperation(
            installedBeforeUpdate,
            new InstallOptions { Version = "3.0.3", VersionIsExplicit = true },
            OperationVeredict.Success
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));
        await WaitForAsync(() =>
            InstalledPackagesLoader.Instance.GetEquivalentPackages(installedBeforeUpdate)
                .Any(package => package.VersionString == "3.0.3")
        );

        Assert.DoesNotContain(
            InstalledPackagesLoader.Instance.GetEquivalentPackages(installedBeforeUpdate),
            package => package.VersionString == "2.1.4"
        );
    }

    [Fact]
    public async Task UpdateOperationSuccessfulRunIgnoresAnInstallOnlyPinnedVersion()
    {
        TestPackageManager? manager = null;
        Package? installedPackage = null;
        manager = new PackageManagerBuilder()
            .ConfigureCapabilities(capabilities =>
            {
                capabilities.SupportsCustomVersionsOnUpdate = false;
                return capabilities;
            })
            .WithInstalledPackages(_ => [Assert.IsType<Package>(installedPackage)])
            .Build();
        var installedBeforeUpdate = new PackageBuilder()
            .WithManager(manager)
            .WithId("jq")
            .WithVersion("1.7.1")
            .WithNewVersion("1.8.2")
            .Build();
        installedPackage = new PackageBuilder()
            .WithManager(manager)
            .WithId("jq")
            .WithVersion("1.8.2")
            .Build();
        InitializeLoaders();
        await InstalledPackagesLoader.Instance.AddForeign(installedBeforeUpdate);
        using var operation = new SimulatedUpdatePackageOperation(
            installedBeforeUpdate,
            new InstallOptions { Version = "1.7.1" },
            OperationVeredict.Success
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));
        await WaitForAsync(() =>
            InstalledPackagesLoader.Instance.GetEquivalentPackages(installedBeforeUpdate)
                .Any(package => package.VersionString == "1.8.2")
        );

        Assert.DoesNotContain(
            InstalledPackagesLoader.Instance.GetEquivalentPackages(installedBeforeUpdate),
            package => package.VersionString == "1.7.1"
        );
    }

    [Fact]
    public async Task OutputSnapshotsDoNotThrowWhileLinesAreAppended()
    {
        using var operation = new LoggingStubOperation();
        const int lines = 20_000;

        var writer = Task.Run(() =>
        {
            for (int i = 0; i < lines; i++)
                operation.EmitLine($"line {i}", AbstractOperation.LineType.Information);
        });

        var reader = Task.Run(() =>
        {
            while (!writer.IsCompleted)
            {
                foreach (var _ in operation.GetOutput()) { }
                foreach (var _ in operation.RawOutputForTests()) { }
            }
        });

        await Task.WhenAll(writer, reader);

        Assert.Equal(lines, operation.GetOutput().Count);
    }

    [Fact]
    public void UsernameRedactionAppliesToDisplayOutputButNeverToResultParsingOutput()
    {
        // Regression: result parsing must see raw output; only display (GetOutput) may redact.
        var username = Environment.UserName;
        if (string.IsNullOrEmpty(username))
            return;

        using var operation = new LoggingStubOperation();
        var rawLine = $"Error: the operation was canceled by C:\\Users\\{username}\\app";
        operation.EmitLine(rawLine, AbstractOperation.LineType.Information);

        bool previous = Logger.RedactUsername;
        Logger.RedactUsername = true;
        try
        {
            var parsingOutput = operation.RawOutputForTests();
            var displayOutput = operation.GetOutput();

            Assert.Contains(parsingOutput, l => l.Item1 == rawLine);
            Assert.DoesNotContain(displayOutput, l => l.Item1.Contains(username));
            Assert.Contains(displayOutput, l => l.Item1.Contains("****"));
        }
        finally
        {
            Logger.RedactUsername = previous;
        }
    }

    [Fact]
    public async Task CancelWaitsForTheActiveOperationToCompleteCleanup()
    {
        int previousMax = AbstractOperation.MAX_OPERATIONS;
        bool previousHold = AbstractOperation.HoldNewOperations;
        using var operation = new CancellationAwareStubOperation();
        Task? mainThread = null;
        try
        {
            mainThread = operation.MainThread();
            await operation.PerformStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

            operation.Cancel();
            await operation.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.False(mainThread.IsCompleted);
            operation.AllowCleanupToComplete.TrySetResult(true);
            await mainThread.WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Equal(OperationStatus.Canceled, operation.Status);
        }
        finally
        {
            await ReleaseStubOperationsAsync(previousMax, previousHold, [mainThread], operation);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeldOperationsDoNotStartUntilTheHoldIsReleased(bool queueEnabled)
    {
        int previousMax = AbstractOperation.MAX_OPERATIONS;
        bool previousHold = AbstractOperation.HoldNewOperations;
        using var operation = new CancellationAwareStubOperation(queueEnabled);
        Task? mainThread = null;
        try
        {
            AbstractOperation.HoldNewOperations = true;
            try
            {
                mainThread = operation.MainThread();
                await Task.Delay(300);

                Assert.False(operation.PerformStarted.Task.IsCompleted);
                Assert.Equal(OperationStatus.InQueue, operation.Status);
            }
            finally
            {
                AbstractOperation.HoldNewOperations = false;
            }

            await operation.PerformStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            operation.Cancel();
            await operation.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(30));
            operation.AllowCleanupToComplete.TrySetResult(true);
            await mainThread.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            await ReleaseStubOperationsAsync(previousMax, previousHold, [mainThread], operation);
        }
    }

    [Fact]
    public async Task TheHoldIsRefusedWhileAnOperationIsExecuting()
    {
        int previousMax = AbstractOperation.MAX_OPERATIONS;
        bool previousHold = AbstractOperation.HoldNewOperations;
        using var operation = new CancellationAwareStubOperation();
        Task? mainThread = null;
        try
        {
            mainThread = operation.MainThread();
            await operation.PerformStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.False(AbstractOperation.TryHoldNewOperations());

            operation.Cancel();
            await operation.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(30));
            operation.AllowCleanupToComplete.TrySetResult(true);
            await mainThread.WaitAsync(TimeSpan.FromSeconds(60));

            Assert.True(AbstractOperation.TryHoldNewOperations());
            AbstractOperation.HoldNewOperations = false;
        }
        finally
        {
            await ReleaseStubOperationsAsync(previousMax, previousHold, [mainThread], operation);
        }
    }

    [Fact]
    public void EndingTheLastAdmittedWorkReportsTheEngineIdle()
    {
        int raised = 0;
        EventHandler<EventArgs> handler = (_, _) => raised++;
        AbstractOperation.BecameIdle += handler;
        try
        {
            Assert.True(AbstractOperation.TryBeginWork());
            Assert.True(AbstractOperation.TryBeginWork());
            Assert.False(AbstractOperation.IsIdle());

            AbstractOperation.EndWork();
            Assert.Equal(0, raised);
            Assert.False(AbstractOperation.IsIdle());

            AbstractOperation.EndWork();
            Assert.Equal(1, raised);
            Assert.True(AbstractOperation.IsIdle());
        }
        finally
        {
            AbstractOperation.BecameIdle -= handler;
        }
    }

    [Fact]
    public void AdmittedWorkAndTheHoldExcludeEachOther()
    {
        Assert.True(AbstractOperation.TryBeginWork());
        try
        {
            Assert.False(AbstractOperation.TryHoldNewOperations());
        }
        finally
        {
            AbstractOperation.EndWork();
        }

        Assert.True(AbstractOperation.TryHoldNewOperations());
        try
        {
            Assert.False(AbstractOperation.TryBeginWork());
        }
        finally
        {
            AbstractOperation.HoldNewOperations = false;
        }
    }

    [Fact]
    public async Task ARetryWaitsWhileNewOperationsAreHeld()
    {
        int previousMax = AbstractOperation.MAX_OPERATIONS;
        bool previousHold = AbstractOperation.HoldNewOperations;
        using var operation = new RetryAwareStubOperation();
        Task? firstRun = null;
        try
        {
            firstRun = operation.MainThread();
            await operation.FirstRunStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

            operation.Cancel();
            await operation.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(30));
            operation.Retry(AbstractOperation.RetryMode.Retry);

            AbstractOperation.HoldNewOperations = true;
            try
            {
                operation.AllowCleanupToComplete.TrySetResult(true);
                await firstRun.WaitAsync(TimeSpan.FromSeconds(60));
                await Task.Delay(300);

                Assert.False(operation.SecondRunStarted.Task.IsCompleted);
            }
            finally
            {
                AbstractOperation.HoldNewOperations = false;
            }

            await operation.SecondRunStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await WaitForAsync(() => operation.Status is OperationStatus.Succeeded);
        }
        finally
        {
            await ReleaseStubOperationsAsync(previousMax, previousHold, [firstRun], operation);
        }
    }

    [Fact]
    public async Task NoWorkIsAdmittedOnceTheHoldIsTaken()
    {
        int overlaps = 0;
        using var stop = new CancellationTokenSource();
        Task[] workers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                if (!AbstractOperation.TryBeginWork())
                    continue;
                Thread.SpinWait(200);
                if (AbstractOperation.HoldNewOperations)
                    Interlocked.Increment(ref overlaps);
                AbstractOperation.EndWork();
            }
        })).ToArray();

        try
        {
            for (int i = 0; i < 2000; i++)
            {
                if (!AbstractOperation.TryHoldNewOperations())
                    continue;
                Thread.SpinWait(200);
                AbstractOperation.HoldNewOperations = false;
            }
        }
        finally
        {
            stop.Cancel();
            await Task.WhenAll(workers);
            AbstractOperation.HoldNewOperations = false;
        }

        Assert.Equal(0, overlaps);
    }

    [Fact]
    public async Task CancelingAHeldOperationEndsItWithoutRunning()
    {
        int previousMax = AbstractOperation.MAX_OPERATIONS;
        bool previousHold = AbstractOperation.HoldNewOperations;
        using var operation = new CancellationAwareStubOperation(queueEnabled: true);
        Task? mainThread = null;
        try
        {
            AbstractOperation.HoldNewOperations = true;
            try
            {
                mainThread = operation.MainThread();
                await Task.Delay(300);

                operation.Cancel();
                await mainThread.WaitAsync(TimeSpan.FromSeconds(30));

                Assert.False(operation.PerformStarted.Task.IsCompleted);
                Assert.Equal(OperationStatus.Canceled, operation.Status);
                Assert.Equal(0, AbstractOperation.QueueLength());
            }
            finally
            {
                AbstractOperation.HoldNewOperations = false;
            }
        }
        finally
        {
            await ReleaseStubOperationsAsync(previousMax, previousHold, [mainThread], operation);
        }
    }

    [Fact]
    public async Task RetryWaitsForCanceledRunCleanupBeforeStartingAgain()
    {
        int previousMax = AbstractOperation.MAX_OPERATIONS;
        bool previousHold = AbstractOperation.HoldNewOperations;
        using var operation = new RetryAwareStubOperation();
        Task? firstRun = null;
        try
        {
            firstRun = operation.MainThread();
            await operation.FirstRunStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

            operation.Cancel();
            await operation.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(30));
            operation.Retry(AbstractOperation.RetryMode.Retry);

            await Task.Delay(50);
            Assert.Equal(1, operation.RunCount);
            Assert.False(firstRun.IsCompleted);

            operation.AllowCleanupToComplete.TrySetResult(true);
            await firstRun.WaitAsync(TimeSpan.FromSeconds(60));
            await operation.SecondRunStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await WaitForAsync(() => operation.Status is OperationStatus.Succeeded);

            Assert.Equal(2, operation.RunCount);
            Assert.Equal(1, operation.MaxConcurrentRuns);
        }
        finally
        {
            await ReleaseStubOperationsAsync(previousMax, previousHold, [firstRun], operation);
        }
    }

    [Fact]
    public async Task ConcurrentMainThreadCallsShareTheActiveRun()
    {
        int previousMax = AbstractOperation.MAX_OPERATIONS;
        bool previousHold = AbstractOperation.HoldNewOperations;
        using var operation = new CancellationAwareStubOperation();
        Task? firstCall = null;
        try
        {
            firstCall = operation.MainThread();
            Task secondCall = operation.MainThread();

            Assert.Same(firstCall, secondCall);
            await operation.PerformStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            operation.Cancel();
            await operation.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(30));
            operation.AllowCleanupToComplete.TrySetResult(true);
            await firstCall.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            await ReleaseStubOperationsAsync(previousMax, previousHold, [firstCall], operation);
        }
    }

    [Fact]
    public async Task RetryRequestedFromRetriedRunCompletionSchedulesAnotherRun()
    {
        using var operation = new RepeatedRetryStubOperation();
        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));
        operation.OperationFailed += (_, _) =>
        {
            if (operation.RunCount == 2)
                operation.Retry(AbstractOperation.RetryMode.Retry);
        };

        operation.Retry(AbstractOperation.RetryMode.Retry);

        await operation.ThirdRunStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await WaitForAsync(() => operation.Status is OperationStatus.Failed);
        Assert.Equal(3, operation.RunCount);
    }

    [Fact]
    public async Task DisposePreventsADeferredRetryFromStarting()
    {
        int previousMax = AbstractOperation.MAX_OPERATIONS;
        bool previousHold = AbstractOperation.HoldNewOperations;
        var operation = new RetryAwareStubOperation();
        Task? firstRun = null;
        try
        {
            firstRun = operation.MainThread();
            await operation.FirstRunStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            operation.Cancel();
            await operation.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(30));
            operation.Retry(AbstractOperation.RetryMode.Retry);

            operation.Dispose();
            operation.AllowCleanupToComplete.TrySetResult(true);
            await firstRun.WaitAsync(TimeSpan.FromSeconds(60));
            await Task.Delay(50);

            Assert.Equal(1, operation.RunCount);
            Assert.Throws<ObjectDisposedException>(() =>
            {
                _ = operation.MainThread();
            });
        }
        finally
        {
            await ReleaseStubOperationsAsync(previousMax, previousHold, [firstRun], operation);
            operation.Dispose();
        }
    }

    [Fact]
    public async Task DisposeFromTerminalEventPreservesCompletedStatus()
    {
        var operation = new RepeatedRetryStubOperation();
        operation.OperationFailed += (_, _) => operation.Dispose();

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Failed, operation.Status);
    }

    [Fact]
    public async Task DisposeFromStartupFailurePreservesFailedStatus()
    {
        var operation = new InvalidMetadataStubOperation();
        operation.OperationFailed += (_, _) => operation.Dispose();

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Failed, operation.Status);
    }

    [Fact]
    public async Task RetryOptionFailureDoesNotPreventALaterRetry()
    {
        using var operation = new ThrowingRetryStubOperation();
        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        operation.Retry("InvalidRetryMode");
        operation.Retry(AbstractOperation.RetryMode.Retry);

        await operation.SecondRunStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, operation.RunCount);
    }

    [Fact]
    public async Task CancellationFromEnqueuedDoesNotRemainOnAFullQueue()
    {
        int previousMax = AbstractOperation.MAX_OPERATIONS;
        bool previousHold = AbstractOperation.HoldNewOperations;
        using var firstOperation = new CancellationAwareStubOperation(queueEnabled: true);
        using var canceledOperation = new CancellationAwareStubOperation(queueEnabled: true);
        Task? firstRun = null;
        Task? canceledRun = null;
        try
        {
            AbstractOperation.OperationQueue.Clear();
            AbstractOperation.MAX_OPERATIONS = 1;

            firstRun = firstOperation.MainThread();
            await firstOperation.PerformStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            canceledOperation.Enqueued += (_, _) => canceledOperation.Cancel();

            canceledRun = canceledOperation.MainThread();
            await canceledRun.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(OperationStatus.Canceled, canceledOperation.Status);
            Assert.DoesNotContain(canceledOperation, AbstractOperation.OperationQueue);

            firstOperation.Cancel();
            await firstOperation.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(30));
            firstOperation.AllowCleanupToComplete.TrySetResult(true);
            await firstRun.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            await ReleaseStubOperationsAsync(
                previousMax,
                previousHold,
                [firstRun, canceledRun],
                firstOperation,
                canceledOperation
            );
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task UserRequestedOperationsQueueAheadOfBackgroundOnes(int parallelOperations)
    {
        var running = new List<CancellationAwareStubOperation>();
        var runningTasks = new List<Task>();
        for (int i = 0; i < parallelOperations; i++)
            running.Add(new CancellationAwareStubOperation(queueEnabled: true) { IsBackgroundOperation = true });

        using var firstBackground = new CancellationAwareStubOperation(queueEnabled: true)
        {
            IsBackgroundOperation = true,
        };
        using var secondBackground = new CancellationAwareStubOperation(queueEnabled: true)
        {
            IsBackgroundOperation = true,
        };
        using var userRequested = new CancellationAwareStubOperation(queueEnabled: true);

        AbstractOperation.OperationQueue.Clear();
        int previousMax = AbstractOperation.MAX_OPERATIONS;
        bool previousHold = AbstractOperation.HoldNewOperations;
        AbstractOperation.MAX_OPERATIONS = parallelOperations;

        try
        {
            foreach (var blocker in running)
            {
                runningTasks.Add(blocker.MainThread());
                await blocker.PerformStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }

            _ = firstBackground.MainThread();
            await WaitUntilQueued(firstBackground);
            _ = secondBackground.MainThread();
            await WaitUntilQueued(secondBackground);
            _ = userRequested.MainThread();
            await WaitUntilQueued(userRequested);

            var expected = new List<AbstractOperation>(running)
            {
                userRequested,
                firstBackground,
                secondBackground,
            };
            Assert.Equal(expected, AbstractOperation.OperationQueue);

            firstBackground.Cancel();
            secondBackground.Cancel();
            userRequested.Cancel();

            foreach (var blocker in running)
            {
                blocker.Cancel();
                await blocker.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(30));
                blocker.AllowCleanupToComplete.TrySetResult(true);
            }

            await Task.WhenAll(runningTasks).WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            await ReleaseStubOperationsAsync(
                previousMax,
                previousHold,
                runningTasks.ToArray(),
                [.. running, firstBackground, secondBackground, userRequested]
            );
            foreach (var blocker in running)
                blocker.Dispose();
        }
    }

    [Fact]
    public async Task AUserRequestedOperationDoesNotOvertakeEarlierUserRequestedOnes()
    {
        using var running = new CancellationAwareStubOperation(queueEnabled: true)
        {
            IsBackgroundOperation = true,
        };
        using var firstUser = new CancellationAwareStubOperation(queueEnabled: true);
        using var secondUser = new CancellationAwareStubOperation(queueEnabled: true);
        using var promotedBackground = new CancellationAwareStubOperation(queueEnabled: true)
        {
            IsBackgroundOperation = true,
        };
        using var lateUser = new CancellationAwareStubOperation(queueEnabled: true);

        AbstractOperation.OperationQueue.Clear();
        int previousMax = AbstractOperation.MAX_OPERATIONS;
        bool previousHold = AbstractOperation.HoldNewOperations;
        AbstractOperation.MAX_OPERATIONS = 1;
        Task? runningTask = null;

        try
        {
            runningTask = running.MainThread();
            await running.PerformStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

            _ = firstUser.MainThread();
            await WaitUntilQueued(firstUser);
            _ = secondUser.MainThread();
            await WaitUntilQueued(secondUser);
            _ = promotedBackground.MainThread();
            await WaitUntilQueued(promotedBackground);

            promotedBackground.RunNext();

            _ = lateUser.MainThread();
            await WaitUntilQueued(lateUser);

            Assert.Equal(
                new AbstractOperation[]
                {
                    running,
                    promotedBackground,
                    firstUser,
                    secondUser,
                    lateUser,
                },
                AbstractOperation.OperationQueue
            );

            firstUser.Cancel();
            secondUser.Cancel();
            promotedBackground.Cancel();
            lateUser.Cancel();

            running.Cancel();
            await running.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(30));
            running.AllowCleanupToComplete.TrySetResult(true);
            await runningTask.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            await ReleaseStubOperationsAsync(
                previousMax,
                previousHold,
                [runningTask],
                running,
                firstUser,
                secondUser,
                promotedBackground,
                lateUser
            );
        }
    }

    [Fact]
    public void ReorderingAnOperationThatLeftTheQueueDoesNotPutItBack()
    {
        using var runNext = new CancellationAwareStubOperation(queueEnabled: true);
        using var backOfQueue = new CancellationAwareStubOperation(queueEnabled: true);

        AbstractOperation.OperationQueue.Clear();

        try
        {
            Assert.Equal(OperationStatus.InQueue, runNext.Status);
            Assert.Equal(OperationStatus.InQueue, backOfQueue.Status);

            runNext.RunNext();
            backOfQueue.BackOfTheQueue();

            Assert.Empty(AbstractOperation.OperationQueue);
        }
        finally
        {
            AbstractOperation.OperationQueue.Clear();
        }
    }

    [Fact]
    public void RetryingABackgroundOperationMakesItUserRequested()
    {
        using var operation = new CancellationAwareStubOperation(queueEnabled: true)
        {
            IsBackgroundOperation = true,
        };

        operation.Retry(AbstractOperation.RetryMode.Retry);

        Assert.False(operation.IsBackgroundOperation);
    }

    [Fact]
    public async Task APromotedBackgroundOperationKeepsItsSlotWhenNoUserOperationIsQueued()
    {
        using var running = new CancellationAwareStubOperation(queueEnabled: true)
        {
            IsBackgroundOperation = true,
        };
        using var untouchedBackground = new CancellationAwareStubOperation(queueEnabled: true)
        {
            IsBackgroundOperation = true,
        };
        using var promotedBackground = new CancellationAwareStubOperation(queueEnabled: true)
        {
            IsBackgroundOperation = true,
        };
        using var lateUser = new CancellationAwareStubOperation(queueEnabled: true);

        AbstractOperation.OperationQueue.Clear();
        int previousMax = AbstractOperation.MAX_OPERATIONS;
        bool previousHold = AbstractOperation.HoldNewOperations;
        AbstractOperation.MAX_OPERATIONS = 1;
        Task? runningTask = null;

        try
        {
            runningTask = running.MainThread();
            await running.PerformStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

            _ = untouchedBackground.MainThread();
            await WaitUntilQueued(untouchedBackground);
            _ = promotedBackground.MainThread();
            await WaitUntilQueued(promotedBackground);

            promotedBackground.RunNext();

            _ = lateUser.MainThread();
            await WaitUntilQueued(lateUser);

            Assert.Equal(
                new AbstractOperation[]
                {
                    running,
                    promotedBackground,
                    lateUser,
                    untouchedBackground,
                },
                AbstractOperation.OperationQueue
            );

            untouchedBackground.Cancel();
            promotedBackground.Cancel();
            lateUser.Cancel();

            running.Cancel();
            await running.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(30));
            running.AllowCleanupToComplete.TrySetResult(true);
            await runningTask.WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            await ReleaseStubOperationsAsync(
                previousMax,
                previousHold,
                [runningTask],
                running,
                untouchedBackground,
                promotedBackground,
                lateUser
            );
        }
    }

    private static async Task ReleaseStubOperationsAsync(
        int previousMax,
        bool previousHold,
        Task?[] runs,
        params AbstractOperation[] operations
    )
    {
        foreach (var operation in operations)
        {
            operation.Cancel();
            if (operation is CancellationAwareStubOperation cancellationAware)
                cancellationAware.AllowCleanupToComplete.TrySetResult(true);
            else if (operation is RetryAwareStubOperation retryAware)
                retryAware.AllowCleanupToComplete.TrySetResult(true);
        }

        AbstractOperation.HoldNewOperations = previousHold;
        await Task.WhenAny(Task.WhenAll(runs.OfType<Task>()), Task.Delay(TimeSpan.FromSeconds(30)));
        AbstractOperation.OperationQueue.Clear();
        AbstractOperation.MAX_OPERATIONS = previousMax;
    }

    private static async Task WaitUntilQueued(AbstractOperation operation)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!AbstractOperation.OperationQueue.Contains(operation))
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The operation never reached the queue");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task BrokerOperationFailsWithoutLocalFallbackWhenProbeFails()
    {
        var transport = new FakeBrokerTransport(healthy: false);

        await AssertBrokerUnavailableFailure(transport);
    }

    [Theory]
    [InlineData(BrokerUnreachableCause.NotListening, "The Devolutions Agent package broker is not running")]
    [InlineData(BrokerUnreachableCause.ConnectionClosed, "Devolutions Agent refused this copy of UniGetUI")]
    [InlineData(BrokerUnreachableCause.Unknown, "Agent broker unavailable")]
    public async Task BrokerOperationExplainsWhyTheBrokerIsUnreachable(BrokerUnreachableCause cause, string expectedTitle)
    {
        var transport = new FakeBrokerTransport(healthy: false);
        PackageOperation.BrokerUnreachableDiagnosis = _ => Task.FromResult(cause);
        try
        {
            await AssertBrokerUnavailableFailure(transport, expectedTitle);
        }
        finally
        {
            PackageOperation.BrokerUnreachableDiagnosis = null;
        }
    }

    [Fact]
    public async Task BrokerOperationFailsWithoutLocalFallbackWhenBrokerDropsAfterProbe()
    {
        var transport = new FakeBrokerTransport(healthy: true);

        await AssertBrokerUnavailableFailure(transport);

        // The availability probe succeeded; the outage happened on the actual request.
        Assert.Contains("/v1/health", transport.RequestedPaths);
        Assert.Contains(transport.RequestedPaths, path => path != "/v1/health");
    }

    private static async Task<(OperationVeredict Veredict, string? Title, string? Message)> RunBrokeredOperationCapturingFailure(
        ScriptedBrokerTransport transport,
        string? packageId = null)
    {
        AbstractOperation? created = null;
        var result = await RunBrokeredOperationWithOutput(
            transport,
            onOperationCreated: operation => created = operation,
            packageId: packageId,
            // Elevated: one that needs no elevation would run here for anyone.
            elevated: true);
        return (result.Veredict, created?.Metadata.FailureTitle, created?.Metadata.FailureMessage);
    }

    [Fact]
    public async Task BrokerPolicyDenialExplainsTheReasonAndRule()
    {
        var transport = new ScriptedBrokerTransport
        {
            Denial = new BrokerApiDecisionInfo
            {
                Decision = BrokerApiDecision.Deny,
                RuleId = "deny-old-versions",
                Reason = "Versions before 2.0 are not allowed",
            },
        };

        var (veredict, title, message) = await RunBrokeredOperationCapturingFailure(transport);

        Assert.Equal(OperationVeredict.Failure, veredict);
        Assert.Equal(CoreTools.Translate("Operation denied by policy"), title);
        Assert.Contains("deny-old-versions", message);
        Assert.Contains("Versions before 2.0 are not allowed", message);
    }

    [Theory]
    [InlineData(401, BrokerApiErrorCode.Unauthorized)]
    [InlineData(403, BrokerApiErrorCode.Forbidden)]
    public async Task BrokerRefusingTheCapabilitiesRequestIsReportedAsAnAuthorizationFailure(
        int statusCode,
        BrokerApiErrorCode code)
    {
        bool originalSetting = Settings.Get(Settings.K.UseAgentBroker);
        BrokerFailureDescription? notified = null;
        EventHandler<BrokerFailureDescription> onBrokerUnavailable = (_, failure) => notified = failure;
        PackageOperation.BrokerUnavailable += onBrokerUnavailable;
        try
        {
            var transport = new ScriptedBrokerTransport
            {
                CapabilitiesError = (statusCode, code),
            };

            var (veredict, title, message) = await RunBrokeredOperationCapturingFailure(transport);

            Assert.Equal(OperationVeredict.Failure, veredict);
            Assert.Equal(CoreTools.Translate("UniGetUI is not authorized to use the Devolutions Agent"), title);
            Assert.Contains("signed", message);
            Assert.Equal(title, notified?.Title);
            Assert.Equal(message, notified?.Message);
            Assert.DoesNotContain("/v1/package-operations/execute", transport.RequestedPaths);
        }
        finally
        {
            PackageOperation.BrokerUnavailable -= onBrokerUnavailable;
            Settings.Set(Settings.K.UseAgentBroker, originalSetting);
        }
    }

    [Fact]
    public async Task BrokerPausedWithoutPolicyIsExplained()
    {
        var transport = new ScriptedBrokerTransport
        {
            CapabilitiesError = (503, BrokerApiErrorCode.BrokerPaused),
        };

        var (veredict, title, _) = await RunBrokeredOperationCapturingFailure(transport);

        Assert.Equal(OperationVeredict.Failure, veredict);
        Assert.Equal(CoreTools.Translate("Package operations are paused"), title);
    }

    private sealed record LocalFallbackRunResult(
        OperationVeredict Veredict,
        bool RanLocally,
        bool RanThroughAgent,
        IReadOnlyList<(string, LineType)> Output,
        string? FailureTitle,
        BrokerFailureDescription? NotifiedUnavailable);

    /// <summary>
    /// Runs a brokered install whose manager performs local operations in process (so a local
    /// run never starts a process or an elevation prompt), with the given answer to whether
    /// the current user could approve an elevation prompt.
    /// </summary>
    private static async Task<LocalFallbackRunResult> RunBrokeredOperationAllowingLocalFallback(
        IBrokerTransport transport,
        bool userCanApproveElevation,
        bool prohibitElevation = false,
        bool elevated = false,
        InstallOptions? options = null,
        Action<IPackage>? onParameters = null,
        Func<IPackage, OperationVeredict>? localVeredict = null,
        int attempts = 1,
        Func<IPackage, LocalCommandShape?>? describe = null,
        Func<UniGetUI.PackageEngine.ManagerClasses.Manager.ManagerCapabilities, UniGetUI.PackageEngine.ManagerClasses.Manager.ManagerCapabilities>? capabilities = null,
        Func<TestPackageManager, IReadOnlyList<IManagerSource>>? sources = null,
        Func<bool>? elevationAvailability = null,
        Func<IPackage, bool>? fallsBack = null)
    {
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        bool originalProhibitElevation = Settings.Get(Settings.K.ProhibitElevation);
        bool ranLocally = false;
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.ExecutableArguments = "--test";
                m.SetOperationHelper(new ControlledManagedOperationHelper(m, (_, _) =>
                {
                    ranLocally = true;
                    return Task.CompletedTask;
                }, onParameters, localVeredict, describe, fallsBack: fallsBack));
            })
            .ConfigureCapabilities(capabilities ?? (c => c))
            .WithSources(sources ?? (m => [m.DefaultSource]))
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        BrokerFailureDescription? notified = null;
        EventHandler<BrokerFailureDescription> onBrokerUnavailable = (_, failure) => notified = failure;
        PackageOperation.BrokerUnavailable += onBrokerUnavailable;
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.BrokerUnreachableDiagnosis = _ => Task.FromResult(BrokerUnreachableCause.Unknown);
        PackageOperation.LocalElevationAvailability = elevationAvailability ?? (() => userCanApproveElevation);
        Settings.Set(Settings.K.UseAgentBroker, true);
        Settings.Set(Settings.K.ProhibitElevation, prohibitElevation);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(
                package, options ?? new InstallOptions { RunAsAdministrator = elevated });
            var veredict = await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10));
            // An automatic retry, as the run loop would start it, keeping the run's route.
            for (int attempt = 1; attempt < attempts && veredict is OperationVeredict.AutoRetry; attempt++)
                veredict = await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10));
            return new LocalFallbackRunResult(
                veredict,
                ranLocally,
                operation.RanThroughAgent,
                operation.GetOutput(),
                operation.Metadata.FailureTitle,
                notified);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            Settings.Set(Settings.K.ProhibitElevation, originalProhibitElevation);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.BrokerUnreachableDiagnosis = null;
            PackageOperation.LocalElevationAvailability = null;
            PackageOperation.BrokerUnavailable -= onBrokerUnavailable;
        }
    }

    private static BrokerApiDecisionInfo DefaultDenial() => new()
    {
        Decision = BrokerApiDecision.Deny,
        RuleId = "<default>",
        Reason = "No enabled rule matched; using defaultDecision 'Deny'.",
    };

    [Fact]
    public async Task RequestNoRuleCoversRunsLocallyForAUserWhoCanApproveElevation()
    {
        var transport = new ScriptedBrokerTransport { Denial = DefaultDenial() };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport, userCanApproveElevation: true, elevated: true);

        Assert.Equal(OperationVeredict.Success, result.Veredict);
        Assert.True(result.RanLocally);
        Assert.False(result.RanThroughAgent);
        Assert.Contains(result.Output, line =>
            line.Item1.Contains("No rule of the Devolutions Agent policy covers this operation", StringComparison.Ordinal)
            && line.Item2 == LineType.Information);
        Assert.Null(result.NotifiedUnavailable);
    }

    [Fact]
    public async Task RequestNoRuleCoversStaysDeniedForAStandardUser()
    {
        var transport = new ScriptedBrokerTransport { Denial = DefaultDenial() };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport, userCanApproveElevation: false, elevated: true);

        Assert.Equal(OperationVeredict.Failure, result.Veredict);
        Assert.False(result.RanLocally);
        Assert.Equal(CoreTools.Translate("Operation denied by policy"), result.FailureTitle);
    }

    [Fact]
    public async Task RequestNoRuleCoversRunsHereUnelevatedWhenElevationIsProhibited()
    {
        // With elevation prohibited, nothing is requested elevated, so nothing needs a prompt.
        var transport = new ScriptedBrokerTransport { Denial = DefaultDenial() };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport, userCanApproveElevation: true, prohibitElevation: true, elevated: true);

        Assert.Equal(OperationVeredict.Success, result.Veredict);
        Assert.True(result.RanLocally);
    }

    [Fact]
    public async Task ARequestThatNeedsNoElevationRunsHereForAStandardUserWhenNoRuleCoversIt()
    {
        var transport = new ScriptedBrokerTransport { Denial = DefaultDenial() };

        var result = await RunBrokeredOperationAllowingLocalFallback(transport, userCanApproveElevation: false);

        Assert.Equal(OperationVeredict.Success, result.Veredict);
        Assert.True(result.RanLocally);
        Assert.DoesNotContain("/v1/package-operations/execute", transport.RequestedPaths);
    }

    // The Agent refuses pre/post commands on an elevated request whatever its policy says.
    private static InstallOptions ElevatedWithPreInstallCommand() => new()
    {
        RunAsAdministrator = true,
        PreInstallCommand = "echo before",
    };

    // The Agent cannot name the arm32 architecture, so no rule can match on it either.
    private static InstallOptions ElevatedArm32() => new()
    {
        RunAsAdministrator = true,
        Architecture = Architecture.arm32,
    };

    private static BrokerApiDecisionInfo RuleDenial(string ruleId) => new()
    {
        Decision = BrokerApiDecision.Deny,
        RuleId = ruleId,
        Reason = $"Denied by {ruleId}",
    };

    [Fact]
    public async Task ARequestTheAgentCannotTakeRunsHereForAUserWhoCanApproveElevation()
    {
        var transport = new ScriptedBrokerTransport();

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport, userCanApproveElevation: true, options: ElevatedArm32());

        Assert.Equal(OperationVeredict.Success, result.Veredict);
        Assert.True(result.RanLocally);
        Assert.Contains("/v1/package-operations/evaluate", transport.RequestedPaths);
        Assert.DoesNotContain("/v1/package-operations/execute", transport.RequestedPaths);
        Assert.Contains(result.Output, line =>
            line.Item1.Contains("Devolutions Agent cannot run this operation with its current options", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARequestWithOptionsRulesMatchOnThatTheAgentRefusesStaysWithTheAgent()
    {
        // Leaving the commands out of the request asked about could miss a rule that refuses
        // operations with pre/post commands, so the policy is not asked about it at all.
        var transport = new ScriptedBrokerTransport { Denial = DefaultDenial() };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport, userCanApproveElevation: true, options: ElevatedWithPreInstallCommand());

        Assert.Equal(OperationVeredict.Failure, result.Veredict);
        Assert.False(result.RanLocally);
        Assert.Empty(transport.EvaluatedRequests);
    }

    [Fact]
    public async Task ARequestTheAgentCannotTakeStaysRefusedWhenARuleDeniesThePackage()
    {
        var transport = new ScriptedBrokerTransport
        {
            Denial = new BrokerApiDecisionInfo
            {
                Decision = BrokerApiDecision.Deny,
                RuleId = "block-contoso",
                Reason = "Contoso packages are blocked",
            },
        };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport, userCanApproveElevation: true, options: ElevatedArm32());

        Assert.Equal(OperationVeredict.Failure, result.Veredict);
        Assert.False(result.RanLocally);
    }

    [Fact]
    public async Task ARunThatWouldBeElevatedHereIsAskedAboutWithItsOwnPrivileges()
    {
        // No rule covers the request the Agent would get (standard), but one refuses the
        // elevated command that building it here produces.
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Client?.RequestedElevation is BrokerApiElevation.Elevated
                ? RuleDenial("no-elevated-contoso")
                : DefaultDenial(),
        };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport,
            userCanApproveElevation: true,
            onParameters: package =>
            {
                if (OperationRoute.ThroughAgent is false)
                    package.OverridenOptions.RunAsAdministrator = true;
            });

        Assert.Equal(OperationVeredict.Failure, result.Veredict);
        Assert.False(result.RanLocally);
        Assert.Contains(transport.EvaluatedRequests,
            request => request.Client?.RequestedElevation is BrokerApiElevation.Elevated);
    }

    [Fact]
    public async Task ElevationLearnedWhileThePolicyIsAskedIsAskedAboutBeforeTheCommandRuns()
    {
        // Another operation on the package learns elevation while the policy is asked about the
        // standard command: the elevated command prepared next is asked about too, and refused.
        IPackage? seen = null;
        int phase = 0;
        bool elevationLearned = false;
        var transport = new ScriptedBrokerTransport
        {
            Decide = request =>
            {
                if (request.Client?.RequestedElevation is BrokerApiElevation.Elevated)
                    return RuleDenial("no-elevated-contoso");
                phase++;
                // The check made as the attempt starts, once the route is local.
                if (OperationRoute.ThroughAgent is false && seen is not null && !elevationLearned)
                {
                    seen.OverridenOptions.RunAsAdministrator = true;
                    elevationLearned = true;
                }
                return DefaultDenial();
            },
        };

        // A standard process: an elevated one runs every command elevated, so learning
        // elevation changes nothing there (as on a CI runner).
        PackageOperation.ProcessElevationForTests = () => false;
        LocalFallbackRunResult result;
        try
        {
            result = await RunBrokeredOperationAllowingLocalFallback(
                transport,
                userCanApproveElevation: true,
                onParameters: package => seen = package,
                // Each check differs from the last, so the attempt's own check asks the policy.
                describe: _ => new LocalCommandShape { Version = $"1.0.{phase}" });
        }
        finally
        {
            PackageOperation.ProcessElevationForTests = null;
        }

        Assert.True(elevationLearned);
        Assert.Equal(OperationVeredict.Failure, result.Veredict);
        Assert.False(result.RanLocally);
        Assert.Contains(transport.EvaluatedRequests,
            request => request.Client?.RequestedElevation is BrokerApiElevation.Elevated);
    }

    [Fact]
    public async Task AnAttemptWaitingForItsManagerIsCheckedWithTheEnvironmentOfItsTurn()
    {
        // An operation before it changes what the command selects (a Cargo root moved to a
        // shared folder through the environment its turn refreshes): the attempt is checked as
        // it runs then, not as it would have run when it started waiting.
        const string managerName = "Chocolatey";
        int described = 0;
        bool changed = false;
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Package.Version == "2.0.0" ? RuleDenial("no-shared-root") : DefaultDenial(),
        };
        SemaphoreSlim gate = PackageOperation.ManagerGateForTests(managerName);
        Assert.True(await gate.WaitAsync(TimeSpan.FromSeconds(10)));
        bool released = false;
        try
        {
            Task<LocalFallbackRunResult> running = RunBrokeredOperationAllowingLocalFallback(
                transport,
                userCanApproveElevation: true,
                describe: _ =>
                {
                    Interlocked.Increment(ref described);
                    return new LocalCommandShape { Version = Volatile.Read(ref changed) ? "2.0.0" : "1.0.0" };
                },
                capabilities: c => c with { SerializesOperations = true });
            await WaitForConditionAsync(() => Volatile.Read(ref described) > 0);
            await Task.Delay(500);
            Volatile.Write(ref changed, true);
            gate.Release();
            released = true;
            LocalFallbackRunResult result = await running;

            Assert.Equal(OperationVeredict.Failure, result.Veredict);
            Assert.False(result.RanLocally);
            Assert.Contains(transport.EvaluatedRequests, request => request.Package.Version == "2.0.0");
        }
        finally
        {
            if (!released)
                gate.Release();
        }
    }

    [Fact]
    public async Task OverridesChangedWhileThePolicyIsAskedAreAskedAboutBeforeTheCommandRuns()
    {
        // Another operation on the package makes it retry with the installed entry's identifier
        // while the policy is asked about the catalog one: the command prepared next selects
        // something else, so it is asked about too, and refused.
        IPackage? seen = null;
        int phase = 0;
        bool changed = false;
        int committedBuilds = 0;
        var transport = new ScriptedBrokerTransport
        {
            Decide = request =>
            {
                if (changed)
                    return RuleDenial("no-local-identifier");
                phase++;
                if (OperationRoute.ThroughAgent is false && seen is not null)
                {
                    seen.OverridenOptions.WinGet_UseLocalIdentifier = true;
                    changed = true;
                }
                return DefaultDenial();
            },
        };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport,
            userCanApproveElevation: true,
            onParameters: package =>
            {
                seen = package;
                if (!OperationRoute.Probing)
                    committedBuilds++;
            },
            describe: package => new LocalCommandShape
            {
                Version = $"1.0.{phase}",
                PackageId = package.OverridenOptions.WinGet_UseLocalIdentifier ? "Local.Contoso.Test" : null,
            });

        Assert.True(changed);
        Assert.Equal(OperationVeredict.Failure, result.Veredict);
        Assert.False(result.RanLocally);
        // The command that differed from what was asked about was only compared, never kept.
        Assert.Equal(0, committedBuilds);
    }

    [Fact]
    public async Task TheInstallLocationTheLocalCommandPassesIsAskedAbout()
    {
        // A rule naming the folder an uninstall's command passes (.NET Tool's tool path, Cargo's
        // root) applies to running it here, although the Agent's own request names none.
        const string location = "C:\\Tools\\Contoso";
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Options?.CustomInstallLocation == location
                ? RuleDenial("no-contoso-tools")
                : DefaultDenial(),
        };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport,
            userCanApproveElevation: true,
            describe: _ => new LocalCommandShape { InstallLocation = location });

        Assert.Contains(transport.EvaluatedRequests, request => request.Options?.CustomInstallLocation == location);
        Assert.False(result.RanLocally);
    }

    [Fact]
    public async Task ARequestChangedWhileTheRouteIsDecidedIsRefusedBeforeThePreOperations()
    {
        // What the command selects changes while the policy is asked about running it here: the
        // run is refused before its kill actions and pre-command, not only at its first attempt.
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        bool changed = false;
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.SetOperationHelper(new ControlledManagedOperationHelper(
                    m,
                    (_, _) => Task.CompletedTask,
                    describe: _ => new LocalCommandShape { Version = changed ? "7.0.0" : "6.0.0" }));
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        var transport = new ScriptedBrokerTransport
        {
            Decide = request =>
            {
                if (request.Package?.Version == "7.0.0")
                    return RuleDenial("no-contoso-7");
                if (request.Package?.Version == "6.0.0")
                    changed = true;
                return DefaultDenial();
            },
        };
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.BrokerUnreachableDiagnosis = _ => Task.FromResult(BrokerUnreachableCause.Unknown);
        PackageOperation.LocalElevationAvailability = () => true;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions());

            string? refusal = await operation.InvokeRefusalBeforeStartForTests().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(changed);
            Assert.False(operation.RanThroughAgent);
            Assert.NotNull(refusal);
            Assert.Contains(transport.EvaluatedRequests, request => request.Package?.Version == "7.0.0");
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.BrokerUnreachableDiagnosis = null;
            PackageOperation.LocalElevationAvailability = null;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APersistedVariableChangedBeforeTheRunIsReadBeforeThePreOperations(bool whileThePolicyIsAsked)
    {
        // What the command selects comes from a persisted variable (SCOOP) changed since UniGetUI
        // last read it: the policy is asked about its new value before the kill actions and
        // pre-command, whether it changed before the route was decided or meanwhile.
        if (!OperatingSystem.IsWindows())
            return;
        string name = $"UNIGETUI_TEST_{Guid.NewGuid():N}";
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        void ChangeVariable() => Environment.SetEnvironmentVariable(name, "7.0.0", EnvironmentVariableTarget.User);
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.SetOperationHelper(new ControlledManagedOperationHelper(
                    m,
                    (_, _) => Task.CompletedTask,
                    describe: _ => new LocalCommandShape { Version = Environment.GetEnvironmentVariable(name) ?? "6.0.0" }));
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        var transport = new ScriptedBrokerTransport
        {
            Decide = request =>
            {
                if (request.Package?.Version == "7.0.0")
                    return RuleDenial("no-contoso-7");
                if (whileThePolicyIsAsked && request.Package?.Version == "6.0.0")
                    ChangeVariable();
                return DefaultDenial();
            },
        };
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.BrokerUnreachableDiagnosis = _ => Task.FromResult(BrokerUnreachableCause.Unknown);
        PackageOperation.LocalElevationAvailability = () => true;
        Settings.Set(Settings.K.UseAgentBroker, true);
        PersistedEnvironment.TEST_ResetBaseline();
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions());
            if (!whileThePolicyIsAsked)
                ChangeVariable();

            string? refusal = await operation.InvokeRefusalBeforeStartForTests().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Contains(transport.EvaluatedRequests, request => request.Package?.Version == "7.0.0");
            // Known when the route is decided, the rule keeps the Agent's route, which leaves the
            // actions to it; found out later, it refuses the run.
            Assert.Equal(whileThePolicyIsAsked, refusal is not null);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null, EnvironmentVariableTarget.User);
            Environment.SetEnvironmentVariable(name, null, EnvironmentVariableTarget.Process);
            PersistedEnvironment.TEST_ResetBaseline();
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.BrokerUnreachableDiagnosis = null;
            PackageOperation.LocalElevationAvailability = null;
        }
    }

    [Fact]
    public async Task OverridesChangedRightAfterTheProbeAreNotTakenForWhatThePolicyAllowed()
    {
        // Another operation switches the package to its installed entry's identifier between the
        // probe of the attempt and its policy check, which finds the probe's request already
        // allowed: the command prepared next selects something else, so it is asked about too.
        IPackage? seen = null;
        bool changed = false;
        int availabilityAsked = 0;
        bool askedAfterChange = false;
        var transport = new ScriptedBrokerTransport
        {
            Decide = request =>
            {
                if (changed)
                {
                    askedAfterChange = true;
                    return RuleDenial("no-local-identifier");
                }
                return DefaultDenial();
            },
        };

        PackageOperation.ProcessElevationForTests = () => false;
        LocalFallbackRunResult result;
        try
        {
            result = await RunBrokeredOperationAllowingLocalFallback(
                transport,
                userCanApproveElevation: true,
                elevated: true,
                describe: package =>
                {
                    seen = package;
                    return new LocalCommandShape
                    {
                        PackageId = package.OverridenOptions.WinGet_UseLocalIdentifier ? "Local.Contoso.Test" : null,
                    };
                },
                // Asked when the route is decided, then between the attempt's probe and its policy check.
                elevationAvailability: () =>
                {
                    availabilityAsked++;
                    if (availabilityAsked == 2 && seen is not null && OperationRoute.ThroughAgent is false)
                    {
                        seen.OverridenOptions.WinGet_UseLocalIdentifier = true;
                        changed = true;
                    }
                    return true;
                });
        }
        finally
        {
            PackageOperation.ProcessElevationForTests = null;
        }

        Assert.True(changed);
        Assert.True(askedAfterChange);
        Assert.Equal(OperationVeredict.Failure, result.Veredict);
        Assert.False(result.RanLocally);
    }

    [Fact]
    public async Task AManagedInstallerFallingBackToItsCommandIsPreparedAsThePolicyWasAsked()
    {
        // The managed installer leaves the operation to its process command, and another
        // operation on the package switches it to its installed entry's identifier while the
        // policy is asked about that command: what would run is asked about too, and refused.
        IPackage? seen = null;
        int phase = 0;
        bool fellBack = false;
        bool changed = false;
        bool askedAfterChange = false;
        var transport = new ScriptedBrokerTransport
        {
            Decide = request =>
            {
                if (changed)
                {
                    askedAfterChange = true;
                    return RuleDenial("no-local-identifier");
                }
                phase++;
                if (fellBack && OperationRoute.ThroughAgent is false && seen is not null)
                {
                    seen.OverridenOptions.WinGet_UseLocalIdentifier = true;
                    changed = true;
                }
                return DefaultDenial();
            },
        };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport,
            userCanApproveElevation: true,
            onParameters: package => seen = package,
            // Each check differs from the last, so the fallback's own check asks the policy.
            describe: package => new LocalCommandShape
            {
                Version = $"1.0.{phase}",
                PackageId = package.OverridenOptions.WinGet_UseLocalIdentifier ? "Local.Contoso.Test" : null,
            },
            fallsBack: _ => fellBack = true);

        Assert.True(changed);
        Assert.True(askedAfterChange);
        Assert.Equal(OperationVeredict.Failure, result.Veredict);
        Assert.False(result.RanLocally);
    }

    [Fact]
    public async Task AnUnpinnedRunIsAskedAboutWithAnUnknownVersionBeforeItRunsHere()
    {
        // No rule covers the listed version, but one refuses a version it cannot check, such
        // as a newer release the manager would pick here.
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Package.Version is null
                ? RuleDenial("listed-versions-only")
                : DefaultDenial(),
        };

        var result = await RunBrokeredOperationAllowingLocalFallback(transport, userCanApproveElevation: true);

        Assert.Equal(OperationVeredict.Failure, result.Veredict);
        Assert.False(result.RanLocally);
        Assert.Contains(transport.EvaluatedRequests, request => request.Package.Version is not null);
        Assert.Contains(transport.EvaluatedRequests, request => request.Package.Version is null);
    }

    [Fact]
    public async Task APinnedRunIsAskedAboutWithItsVersion()
    {
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Package.Version is null
                ? RuleDenial("listed-versions-only")
                : DefaultDenial(),
        };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport, userCanApproveElevation: true, options: new InstallOptions { Version = "1.0.0" });

        Assert.Equal(OperationVeredict.Success, result.Veredict);
        Assert.True(result.RanLocally);
        Assert.DoesNotContain(transport.EvaluatedRequests, request => request.Package.Version is null);
    }

    [Fact]
    public async Task AnAttemptThatNowNeedsElevationIsAskedAboutAgain()
    {
        // Run as from an unelevated UniGetUI, also on an elevated test host.
        PackageOperation.ProcessElevationForTests = () => false;
        try
        {
            var transport = new ScriptedBrokerTransport
            {
                Decide = request => request.Client?.RequestedElevation is BrokerApiElevation.Elevated
                    ? RuleDenial("no-elevated-contoso")
                    : DefaultDenial(),
            };
            int localAttempts = 0;

            // The first attempt runs here unelevated, then retries elevated, as Chocolatey does
            // after access was denied.
            var result = await RunBrokeredOperationAllowingLocalFallback(
                transport,
                userCanApproveElevation: true,
                localVeredict: package =>
                {
                    localAttempts++;
                    package.OverridenOptions.RunAsAdministrator = true;
                    return OperationVeredict.AutoRetry;
                },
                attempts: 2);

            Assert.Equal(OperationVeredict.Failure, result.Veredict);
            Assert.Equal(1, localAttempts);
            Assert.Equal(CoreTools.Translate("Operation denied by policy"), result.FailureTitle);
        }
        finally
        {
            PackageOperation.ProcessElevationForTests = null;
        }
    }

    [Fact]
    public async Task AnUninstallPreviousStepThatNeedsElevationFailsForAStandardUser()
    {
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        bool originalProhibitElevation = Settings.Get(Settings.K.ProhibitElevation);
        int localRuns = 0;
        var transport = new ScriptedBrokerTransport();
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.SetOperationHelper(new ControlledManagedOperationHelper(m, (_, _) =>
                {
                    localRuns++;
                    return Task.CompletedTask;
                }));
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.LocalElevationAvailability = () => false;
        Settings.Set(Settings.K.UseAgentBroker, true);
        Settings.Set(Settings.K.ProhibitElevation, false);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(
                package, new InstallOptions { RunAsAdministrator = true })
            {
                KeepsLocalRoute = true,
            };
            var veredict = await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(OperationVeredict.Failure, veredict);
            Assert.Equal(0, localRuns);
            Assert.Empty(transport.RequestedPaths);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            Settings.Set(Settings.K.ProhibitElevation, originalProhibitElevation);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.LocalElevationAvailability = null;
        }
    }

    [Fact]
    public async Task AVersionTheManagerIgnoresIsAskedAboutAsUnknown()
    {
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Package.Version is null
                ? RuleDenial("listed-versions-only")
                : DefaultDenial(),
        };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport,
            userCanApproveElevation: true,
            options: new InstallOptions { Version = "1.0.0" },
            capabilities: c =>
            {
                c.SupportsCustomVersions = false;
                return c;
            });

        Assert.Equal(OperationVeredict.Failure, result.Veredict);
        Assert.False(result.RanLocally);
        Assert.Contains(transport.EvaluatedRequests, request => request.Package.Version is null);
    }

    [Fact]
    public async Task ARetryThatChangesTheScopeIsAskedAboutAgain()
    {
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Options?.Scope is null
                ? DefaultDenial()
                : RuleDenial("no-machine-scope"),
        };
        int localAttempts = 0;

        // The first attempt runs here, then retries for all users, as Pip and Scoop retries
        // change the scope.
        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport,
            userCanApproveElevation: true,
            localVeredict: package =>
            {
                localAttempts++;
                package.OverridenOptions.Scope = PackageScope.Global;
                return OperationVeredict.AutoRetry;
            },
            attempts: 2);

        Assert.Equal(OperationVeredict.Failure, result.Veredict);
        Assert.Equal(1, localAttempts);
        Assert.Equal(CoreTools.Translate("Operation denied by policy"), result.FailureTitle);
    }

    [Fact]
    public async Task ACommandThatMayUseAnySourceIsAskedAboutEachOfThem()
    {
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Source.Name == "internal" ? RuleDenial("no-internal-feed") : DefaultDenial(),
        };

        // The command does not name a source, as choco install does not: it may take the package
        // from the internal feed, which a rule denies.
        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport,
            userCanApproveElevation: true,
            describe: _ => new LocalCommandShape { AnySourceOf = _ => [new("community", null), new("internal", null)] });

        Assert.False(result.RanLocally);
        Assert.Contains(transport.EvaluatedRequests, request => request.Source.Name == "internal");
        Assert.Equal(CoreTools.Translate("Operation denied by policy"), result.FailureTitle);
    }

    [Fact]
    public async Task ACommandThatMayUseAnySourceRunsHereWhenNoneIsDenied()
    {
        var transport = new ScriptedBrokerTransport { Denial = DefaultDenial() };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport,
            userCanApproveElevation: true,
            describe: _ => new LocalCommandShape { AnySourceOf = _ => [new("community", null), new("internal", null)] });

        Assert.True(result.RanLocally);
        Assert.Contains(transport.EvaluatedRequests, request => request.Source.Name == "community");
        Assert.Contains(transport.EvaluatedRequests, request => request.Source.Name == "internal");
    }

    [Fact]
    public async Task ASourceAddedBeforeARetryIsAskedAboutBeforeItRuns()
    {
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Source.Name == "internal" ? RuleDenial("no-internal-feed") : DefaultDenial(),
        };
        bool internalFeedAdded = false;
        int localAttempts = 0;

        // The first attempt may only use the community feed; the internal one, which a rule
        // denies, is configured before the retry.
        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport,
            userCanApproveElevation: true,
            localVeredict: _ =>
            {
                localAttempts++;
                internalFeedAdded = true;
                return OperationVeredict.AutoRetry;
            },
            attempts: 2,
            describe: _ => new LocalCommandShape
            {
                AnySourceOf = _ => internalFeedAdded
                    ? [new("community", null), new("internal", null)]
                    : [new("community", null)],
            });

        Assert.Equal(OperationVeredict.Failure, result.Veredict);
        Assert.Equal(1, localAttempts);
        Assert.Equal(CoreTools.Translate("Operation denied by policy"), result.FailureTitle);
    }

    [Fact]
    public async Task SourcesAreNotListedWhenTheAgentTakesTheOperation()
    {
        var transport = new ScriptedBrokerTransport();
        int listings = 0;

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport,
            userCanApproveElevation: true,
            describe: _ => new LocalCommandShape
            {
                AnySourceOf = _ =>
                {
                    listings++;
                    return [new("community", null)];
                },
            });

        Assert.True(result.RanThroughAgent);
        Assert.Equal(0, listings);
    }

    [Fact]
    public async Task SourcesThatCannotBeRunKeepTheAgentsRoute()
    {
        // choco.exe missing: the listing throws something other than InvalidOperationException.
        var transport = new ScriptedBrokerTransport { Denial = DefaultDenial() };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport,
            userCanApproveElevation: true,
            describe: _ => new LocalCommandShape
            {
                AnySourceOf = _ => throw new System.ComponentModel.Win32Exception(2),
            });

        Assert.False(result.RanLocally);
    }

    [Fact]
    public async Task SourcesThatTakeTooLongToListKeepTheAgentsRoute()
    {
        var transport = new ScriptedBrokerTransport { Denial = DefaultDenial() };
        TimeSpan original = PackageOperation.SourceListingTimeout;
        PackageOperation.SourceListingTimeout = TimeSpan.FromMilliseconds(100);
        using var release = new ManualResetEventSlim();
        CancellationToken listingToken = default;
        try
        {
            var result = await RunBrokeredOperationAllowingLocalFallback(
                transport,
                userCanApproveElevation: true,
                describe: _ => new LocalCommandShape
                {
                    AnySourceOf = token =>
                    {
                        listingToken = token;
                        release.Wait(TimeSpan.FromSeconds(5));
                        return [new("community", null)];
                    },
                });

            Assert.False(result.RanLocally);
            // The listing, and the process it runs, is told to stop rather than left running.
            Assert.True(listingToken.IsCancellationRequested);
        }
        finally
        {
            release.Set();
            PackageOperation.SourceListingTimeout = original;
        }
    }

    [Fact]
    public async Task ALocalCheckThatTimesOutAfterADefaultDenialKeepsTheAgentsRoute()
    {
        // The Agent's request is denied by default; asking about the local command's other
        // sources then times out, so not every rule that could deny it was asked.
        int evaluations = 0;
        var transport = new ScriptedBrokerTransport
        {
            Decide = _ => ++evaluations > 1
                ? throw new BrokerClientException(BrokerClientErrorKind.Timeout, "Simulated broker timeout", "/v1/package-operations/evaluate")
                : DefaultDenial(),
        };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport,
            userCanApproveElevation: true,
            describe: _ => new LocalCommandShape { AnySourceOf = _ => [new("internal", null)] });

        Assert.False(result.RanLocally);
        Assert.True(evaluations > 1);
    }

    [Fact]
    public async Task ARequestTheAgentCannotTakeDoesNotRunHereWhenTheAgentIsAway()
    {
        // The policy can only be asked about such a request: with no Agent, it is not asked.
        var transport = new ScriptedBrokerTransport { Unreachable = true };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport, userCanApproveElevation: true, options: ElevatedArm32());

        Assert.False(result.RanLocally);
    }

    [Fact]
    public async Task APlainRequestStillRunsHereWhenTheAgentIsAway()
    {
        var transport = new ScriptedBrokerTransport { Unreachable = true };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport, userCanApproveElevation: true, elevated: true);

        Assert.True(result.RanLocally);
    }

    [Fact]
    public async Task TheProbeGivesBackWhatItChangedWhenBuildingTheCommandThrows()
    {
        var transport = new ScriptedBrokerTransport { Denial = DefaultDenial() };
        IPackage? seen = null;
        bool probing = false;

        await Record.ExceptionAsync(() => RunBrokeredOperationAllowingLocalFallback(
            transport,
            userCanApproveElevation: true,
            onParameters: package =>
            {
                seen = package;
                probing = true;
                package.OverridenOptions.RunAsAdministrator = true;
            },
            describe: _ => probing ? throw new NotSupportedException("Simulated failure") : null));

        Assert.NotNull(seen);
        Assert.Null(seen!.OverridenOptions.RunAsAdministrator);
    }

    [Fact]
    public async Task AnUninstallRetryDoesNotRemoveThePackageWhenItsReplacementCannotRunHere()
    {
        // The uninstall's retry learns what makes the install that follows uncheckable (an
        // argument the Agent refuses): it must not run, rather than leave the package removed.
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        int performed = 0;
        int verdicts = 0;
        bool learned = false;
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.SetOperationHelper(new ControlledManagedOperationHelper(
                    m,
                    (_, _) =>
                    {
                        performed++;
                        return Task.CompletedTask;
                    },
                    veredict: _ =>
                    {
                        if (++verdicts > 1)
                            return OperationVeredict.Success;
                        learned = true;
                        return OperationVeredict.AutoRetry;
                    },
                    describeFor: (_, operation) => learned && operation is OperationType.Install
                        ? new LocalCommandShape { AddedArguments = ["--force"] }
                        : null));
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Tool").Build();
        InitializeLoaders();
        PackageOperation.BrokerTransportFactory = () => new ScriptedBrokerTransport { Denial = DefaultDenial() };
        PackageOperation.BrokerUnreachableDiagnosis = _ => Task.FromResult(BrokerUnreachableCause.Unknown);
        PackageOperation.LocalElevationAvailability = () => true;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var uninstall = new UninstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);
            using var install = new InstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true, req: uninstall);

            await install.MainThread().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(1, performed);
            Assert.NotEqual(OperationStatus.Succeeded, uninstall.Status);
            Assert.Contains(uninstall.GetOutput(), line => line.Item1.Contains("installation that would replace", StringComparison.Ordinal));
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.BrokerUnreachableDiagnosis = null;
            PackageOperation.LocalElevationAvailability = null;
        }
    }

    [Fact]
    public async Task ACommandThatPassesNoScopeIsAskedAboutAtEveryScope()
    {
        // Update-Module acts on whichever copy it finds: a rule against machine-wide changes applies.
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Options?.Scope == BrokerApiScope.Machine
                ? RuleDenial("no-machine-wide-changes")
                : DefaultDenial(),
        };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport,
            userCanApproveElevation: true,
            describe: _ => new LocalCommandShape { PassesNoScope = true });

        Assert.False(result.RanLocally);
        Assert.Contains(transport.EvaluatedRequests, request => request.Options?.Scope == BrokerApiScope.User);
    }

    [Fact]
    public async Task ACommandThatPassesNoArchitectureIsAskedAboutEveryArchitecture()
    {
        // WinGet picks the installer when no architecture is passed: a rule against x64 applies.
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Package?.Architecture == BrokerApiArchitecture.X64
                ? RuleDenial("no-x64")
                : DefaultDenial(),
        };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport,
            userCanApproveElevation: true,
            describe: _ => new LocalCommandShape { PassesNoArchitecture = true });

        Assert.False(result.RanLocally);
        Assert.Contains(transport.EvaluatedRequests, request => request.Package?.Architecture == BrokerApiArchitecture.X86);
    }

    [Fact]
    public async Task ASavedArchitectureTheCommandDoesNotPassIsAskedAboutAsTheManagersPick()
    {
        // Chocolatey passes nothing for a saved x64 and picks the x64 or x86 installer itself:
        // a rule against x86 applies, and the saved value is not what runs. It has no arm64
        // installer, so a rule against arm64 is not asked about.
        static ScriptedBrokerTransport Denying(BrokerApiArchitecture denied) => new()
        {
            Decide = request => request.Package?.Architecture == denied ? RuleDenial("denied") : DefaultDenial(),
        };
        static LocalCommandShape Describe(IPackage _) => new()
        {
            PassesNoArchitecture = true,
            ArchitecturesItMayPick = [Architecture.x86, Architecture.x64],
        };
        var x86 = Denying(BrokerApiArchitecture.X86);
        var arm64 = Denying(BrokerApiArchitecture.Arm64);

        var deniedX86 = await RunBrokeredOperationAllowingLocalFallback(
            x86, userCanApproveElevation: true, options: new InstallOptions { Architecture = Architecture.x64 }, describe: Describe);
        var deniedArm64 = await RunBrokeredOperationAllowingLocalFallback(
            arm64, userCanApproveElevation: true, options: new InstallOptions { Architecture = Architecture.x64 }, describe: Describe);

        Assert.False(deniedX86.RanLocally);
        Assert.Contains(x86.EvaluatedRequests, request => request.Package?.Architecture is null);
        Assert.True(deniedArm64.RanLocally);
    }

    [Fact]
    public async Task OnlyARunThePolicyWasAskedAboutIsHeldToIt()
    {
        // Held, PowerShell names the repository the policy was asked about; with the Agent away
        // nothing was asked, and the module may come from any repository, as without the Agent.
        bool held = true;
        var away = await RunBrokeredOperationAllowingLocalFallback(
            new ScriptedBrokerTransport { Unreachable = true },
            userCanApproveElevation: true,
            onParameters: _ => held = UniGetUI.PackageEngine.Structs.OperationRoute.HeldToAgentPolicy);

        Assert.True(away.RanLocally);
        Assert.False(held);

        var asked = await RunBrokeredOperationAllowingLocalFallback(
            new ScriptedBrokerTransport { Denial = DefaultDenial() },
            userCanApproveElevation: true,
            onParameters: _ => held = UniGetUI.PackageEngine.Structs.OperationRoute.HeldToAgentPolicy);

        Assert.True(asked.RanLocally);
        Assert.True(held);
    }

    [Fact]
    public async Task AStepRunWhileTheAgentIsAwayMayRetryWithNewPrivileges()
    {
        // Nothing was allowed while the Agent was away, so a retry asking for elevation (Chocolatey
        // after access was denied) changes nothing the policy decided, and runs for a user who can
        // approve it.
        PackageOperation.ProcessElevationForTests = () => false;
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        bool originalProhibitElevation = Settings.Get(Settings.K.ProhibitElevation);
        int localRuns = 0;
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.SetOperationHelper(new ControlledManagedOperationHelper(
                    m,
                    (_, _) =>
                    {
                        localRuns++;
                        return Task.CompletedTask;
                    },
                    veredict: package =>
                    {
                        if (localRuns > 1)
                            return OperationVeredict.Success;
                        package.OverridenOptions.RunAsAdministrator = true;
                        return OperationVeredict.AutoRetry;
                    }));
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => new ScriptedBrokerTransport { Unreachable = true };
        PackageOperation.BrokerUnreachableDiagnosis = _ => Task.FromResult(BrokerUnreachableCause.Unknown);
        PackageOperation.LocalElevationAvailability = () => true;
        Settings.Set(Settings.K.UseAgentBroker, true);
        Settings.Set(Settings.K.ProhibitElevation, false);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions())
            {
                KeepsLocalRoute = true,
            };

            Assert.Equal(
                OperationVeredict.AutoRetry,
                await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(
                OperationVeredict.Success,
                await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(2, localRuns);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            Settings.Set(Settings.K.ProhibitElevation, originalProhibitElevation);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.BrokerUnreachableDiagnosis = null;
            PackageOperation.LocalElevationAvailability = null;
            PackageOperation.ProcessElevationForTests = null;
        }
    }

    [Fact]
    public async Task AnUninstallThroughTheAgentIsNotRetriedOnceTheInstallReplacingItCannotRun()
    {
        // The install runs here (no rule covers it); its uninstall prerequisite goes through the
        // Agent, and that uninstall's retry learns what makes the install uncheckable (an argument
        // the Agent refuses). The retry must not remove the package the install cannot replace.
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Operation == BrokerApiOperation.Install ? DefaultDenial() : null,
        };
        // Each uninstall sent to the Agent ends, with exit code 0, for the helper to read.
        transport.StatusScript.Enqueue(BrokerApiOperationStatus.Completed);
        transport.StatusScript.Enqueue(BrokerApiOperationStatus.Completed);
        LearnsOnRetryHelper? helper = null;
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                helper = new LearnsOnRetryHelper(m);
                m.SetOperationHelper(helper);
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Tool").Build();
        InitializeLoaders();
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.BrokerUnreachableDiagnosis = _ => Task.FromResult(BrokerUnreachableCause.Unknown);
        PackageOperation.LocalElevationAvailability = () => true;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var uninstall = new UninstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);
            using var install = new InstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true, req: uninstall);

            await install.MainThread().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.True(helper!.Learned);
            Assert.Equal(1, transport.RequestedPaths.Count(path => path == "/v1/package-operations/execute"));
            Assert.NotEqual(OperationStatus.Succeeded, uninstall.Status);
            Assert.Contains(uninstall.GetOutput(), line => line.Item1.Contains("installation that would replace", StringComparison.Ordinal));
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.BrokerUnreachableDiagnosis = null;
            PackageOperation.LocalElevationAvailability = null;
        }
    }

    [Fact]
    public async Task AnUninstallThroughTheAgentChecksItsReplacementAsTheLocalRouteBuildsIt()
    {
        // The install runs here; its uninstall prerequisite goes through the Agent and learns, on
        // its retry, what makes the install need elevation on the local route only (as WinGet's
        // portable links do). Checked from the uninstall's run, the install must still be built
        // as the local route builds it: this account cannot approve that elevation.
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Operation == BrokerApiOperation.Install ? DefaultDenial() : null,
        };
        transport.StatusScript.Enqueue(BrokerApiOperationStatus.Completed);
        transport.StatusScript.Enqueue(BrokerApiOperationStatus.Completed);
        ElevatesHereAfterRetryHelper? helper = null;
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                helper = new ElevatesHereAfterRetryHelper(m);
                m.SetOperationHelper(helper);
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Tool").Build();
        InitializeLoaders();
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.BrokerUnreachableDiagnosis = _ => Task.FromResult(BrokerUnreachableCause.Unknown);
        PackageOperation.LocalElevationAvailability = () => false;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var uninstall = new UninstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);
            using var install = new InstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true, req: uninstall);

            await install.MainThread().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.True(helper!.Learned);
            Assert.Equal(1, transport.RequestedPaths.Count(path => path == "/v1/package-operations/execute"));
            Assert.NotEqual(OperationStatus.Succeeded, uninstall.Status);
            Assert.Contains(uninstall.GetOutput(), line => line.Item1.Contains("installation that would replace", StringComparison.Ordinal));
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.BrokerUnreachableDiagnosis = null;
            PackageOperation.LocalElevationAvailability = null;
        }
    }

    /// <summary>Asks for a retry once, after which its install command, built for the local route, needs elevation.</summary>
    private sealed class ElevatesHereAfterRetryHelper(TestPackageManager manager) : BasePkgOperationHelper(manager)
    {
        private int _results;

        public bool Learned { get; private set; }

        protected override IReadOnlyList<string> _getOperationParameters(
            IPackage package, InstallOptions options, OperationType operation)
        {
            if (Learned && operation is OperationType.Install && OperationRoute.ThroughAgent is false)
                package.OverridenOptions.RunAsAdministrator = true;
            return [];
        }

        protected override OperationVeredict _getOperationResult(
            IPackage package, OperationType operation, IReadOnlyList<string> processOutput, int returnCode)
        {
            if (++_results > 1)
                return OperationVeredict.Success;
            Learned = true;
            return OperationVeredict.AutoRetry;
        }
    }

    /// <summary>Asks for a retry once, after which its install command adds an argument the Agent refuses.</summary>
    private sealed class LearnsOnRetryHelper(TestPackageManager manager) : BasePkgOperationHelper(manager)
    {
        private int _results;

        public bool Learned { get; private set; }

        protected override IReadOnlyList<string> _getOperationParameters(
            IPackage package, InstallOptions options, OperationType operation) => [];

        protected override OperationVeredict _getOperationResult(
            IPackage package, OperationType operation, IReadOnlyList<string> processOutput, int returnCode)
        {
            if (++_results > 1)
                return OperationVeredict.Success;
            Learned = true;
            return OperationVeredict.AutoRetry;
        }

        public override LocalCommandShape? DescribeLocalCommand(
            IPackage package, InstallOptions options, OperationType operation) =>
            Learned && operation is OperationType.Install
                ? new LocalCommandShape { AddedArguments = ["--force"] }
                : null;
    }

    [Fact]
    public async Task SourcesThatCannotBeListedKeepTheAgentsRoute()
    {
        var transport = new ScriptedBrokerTransport { Denial = DefaultDenial() };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport,
            userCanApproveElevation: true,
            describe: _ => throw new InvalidOperationException("choco source list exited with code 1"));

        Assert.False(result.RanLocally);
    }

    [Fact]
    public async Task ARetryWithNewPrivilegesDoesNotRunWhenTheAgentCannotBeAsked()
    {
        // Run as from an unelevated UniGetUI, also on an elevated test host.
        PackageOperation.ProcessElevationForTests = () => false;
        try
        {
            var transport = new ScriptedBrokerTransport { Denial = DefaultDenial() };
            int localAttempts = 0;

            // The first attempt was allowed; its retry asks for elevation (Chocolatey's retry after
            // access was denied) when the Agent no longer answers.
            var result = await RunBrokeredOperationAllowingLocalFallback(
                transport,
                userCanApproveElevation: true,
                localVeredict: package =>
                {
                    localAttempts++;
                    package.OverridenOptions.RunAsAdministrator = true;
                    transport.EvaluateException = new BrokerClientException(
                        BrokerClientErrorKind.Timeout,
                        "Simulated broker timeout",
                        "/v1/package-operations/evaluate");
                    return OperationVeredict.AutoRetry;
                },
                attempts: 2);

            Assert.Equal(OperationVeredict.Failure, result.Veredict);
            Assert.Equal(1, localAttempts);
            Assert.Equal(CoreTools.Translate("The policy could not be checked"), result.FailureTitle);
        }
        finally
        {
            PackageOperation.ProcessElevationForTests = null;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACommandIntoAFolderNotKnownToBeTheUsersIsAskedAboutAtEveryScope(bool elevated)
    {
        // A tool path or global prefix outside the user's profile may be every user's, elevated
        // or not: a rule against machine scope must be asked about too.
        PackageOperation.ProcessElevationForTests = () => false;
        try
        {
            var transport = new ScriptedBrokerTransport { Denial = DefaultDenial() };

            var result = await RunBrokeredOperationAllowingLocalFallback(
                transport,
                userCanApproveElevation: true,
                elevated: elevated,
                describe: _ => new LocalCommandShape { PassesNoScope = true });

            Assert.True(result.RanLocally);
            Assert.Contains(transport.EvaluatedRequests, request => request.Options?.Scope is Devolutions.Now.Policy.Api.Scope.Machine);
            Assert.Contains(transport.EvaluatedRequests, request => request.Options?.Scope is Devolutions.Now.Policy.Api.Scope.User);
        }
        finally
        {
            PackageOperation.ProcessElevationForTests = null;
        }
    }

    [Fact]
    public async Task ARefusedAttemptKeepsNothingOfTheCommandItWouldHaveRun()
    {
        // Helpers keep what an attempt needs afterwards (WinGet's installer trust) only when they
        // build a command outside a probe; another operation on the package may be waiting for it.
        PackageOperation.ProcessElevationForTests = () => false;
        try
        {
            var transport = new ScriptedBrokerTransport { Denial = DefaultDenial() };
            int localAttempts = 0;
            List<(int Attempt, bool Probing)> builds = [];

            // The retry selects another version, which the policy is asked about while the Agent
            // no longer answers: it is refused after its command was built to see what it runs.
            var result = await RunBrokeredOperationAllowingLocalFallback(
                transport,
                userCanApproveElevation: true,
                onParameters: _ => builds.Add((localAttempts, OperationRoute.Probing)),
                localVeredict: _ =>
                {
                    localAttempts++;
                    transport.EvaluateException = new BrokerClientException(
                        BrokerClientErrorKind.Timeout,
                        "Simulated broker timeout",
                        "/v1/package-operations/evaluate");
                    return OperationVeredict.AutoRetry;
                },
                attempts: 2,
                describe: _ => new LocalCommandShape { Version = $"1.0.{localAttempts}" });

            Assert.Equal(OperationVeredict.Failure, result.Veredict);
            Assert.Equal(1, localAttempts);
            // The attempt that ran built its command for real; the refused retry only probed.
            Assert.Contains(builds, build => build.Attempt == 0 && !build.Probing);
            Assert.Contains(builds, build => build.Attempt == 1);
            Assert.All(builds.Where(build => build.Attempt == 1), build => Assert.True(build.Probing));
        }
        finally
        {
            PackageOperation.ProcessElevationForTests = null;
        }
    }

    [Fact]
    public async Task ARetryTheAgentCannotCheckIsNotReportedAsAPolicyDenial()
    {
        // Run as from an unelevated UniGetUI, also on an elevated test host.
        PackageOperation.ProcessElevationForTests = () => false;
        try
        {
            var transport = new ScriptedBrokerTransport { Denial = DefaultDenial() };
            int localAttempts = 0;

            // Elevated, the pre-install command makes a request the Agent refuses whatever its policy.
            var result = await RunBrokeredOperationAllowingLocalFallback(
                transport,
                userCanApproveElevation: true,
                options: new InstallOptions { PreInstallCommand = "echo before" },
                localVeredict: package =>
                {
                    localAttempts++;
                    package.OverridenOptions.RunAsAdministrator = true;
                    return OperationVeredict.AutoRetry;
                },
                attempts: 2);

            Assert.Equal(OperationVeredict.Failure, result.Veredict);
            Assert.Equal(1, localAttempts);
            Assert.Equal(CoreTools.Translate("The policy could not be checked"), result.FailureTitle);
        }
        finally
        {
            PackageOperation.ProcessElevationForTests = null;
        }
    }

    [Fact]
    public async Task ARetryThatAddsAnArgumentTheAgentRefusesDoesNotRun()
    {
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Options?.CustomParameters?.Contains("-AllowClobber") is true
                ? RuleDenial("no-clobber")
                : DefaultDenial(),
        };
        bool clobber = false;
        int localAttempts = 0;

        // The retry adds an argument of its own, as PowerShell's -AllowClobber retry does.
        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport,
            userCanApproveElevation: true,
            localVeredict: _ =>
            {
                localAttempts++;
                clobber = true;
                return OperationVeredict.AutoRetry;
            },
            attempts: 2,
            describe: _ => clobber ? new LocalCommandShape { AddedArguments = ["-AllowClobber"] } : null);

        // The Agent takes no arguments for this manager, so the policy cannot be asked about the
        // retry: it does not run, and is not reported as a denial.
        Assert.Equal(OperationVeredict.Failure, result.Veredict);
        Assert.Equal(1, localAttempts);
        Assert.Equal(CoreTools.Translate("The policy could not be checked"), result.FailureTitle);
        Assert.DoesNotContain(transport.EvaluatedRequests,
            request => request.Options?.CustomParameters?.Contains("-AllowClobber") is true);
    }

    [Fact]
    public async Task TheLocalCommandsSelectorIsWhatThePolicyIsAskedAbout()
    {
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Package.Id == "ARP\\Machine\\X64\\Contoso"
                ? RuleDenial("no-local-entries")
                : DefaultDenial(),
        };

        // The command selects the installed entry rather than the catalog package, as WinGet's
        // local-identifier retry does.
        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport,
            userCanApproveElevation: true,
            describe: _ => new LocalCommandShape
            {
                PackageId = "ARP\\Machine\\X64\\Contoso",
                DropsArchitectureAndScope = true,
            });

        Assert.Equal(OperationVeredict.Failure, result.Veredict);
        Assert.False(result.RanLocally);
        Assert.Contains(transport.EvaluatedRequests,
            request => request.Package.Id == "ARP\\Machine\\X64\\Contoso" && request.Package.Architecture is null);
    }

    [Fact]
    public async Task AnUninstallPrerequisiteRunHereKeepsWhatItLearned()
    {
        // An uninstall that retries with another scope, as Scoop's --global retry does: the
        // install that follows, run here, installs where the package was.
        var manager = new PackageManagerBuilder()
            .ConfigureManager(m => m.SetOperationHelper(new ControlledManagedOperationHelper(m, (package, _) =>
            {
                package.OverridenOptions.Scope = PackageScope.User;
                return Task.CompletedTask;
            })))
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Tool").Build();
        InitializeLoaders();
        using var uninstall = new UninstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);
        using var install = new InstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true, req: uninstall);

        await uninstall.MainThread().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(OperationStatus.Succeeded, uninstall.Status);
        Assert.Equal(PackageScope.User, package.OverridenOptions.Scope);
    }

    [Fact]
    public async Task AnUninstallPrerequisiteGivesBackWhatItLearnedToAnInstallForTheAgent()
    {
        // The install was checked with the Agent as it stood before the uninstall: it runs so.
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m => m.SetOperationHelper(new ControlledManagedOperationHelper(m, (package, _) =>
            {
                package.OverridenOptions.Scope = PackageScope.User;
                return Task.CompletedTask;
            })))
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Tool").Build();
        InitializeLoaders();
        PackageOperation.BrokerTransportFactory = () => new ScriptedBrokerTransport { Denial = DefaultDenial() };
        PackageOperation.BrokerUnreachableDiagnosis = _ => Task.FromResult(BrokerUnreachableCause.Unknown);
        PackageOperation.LocalElevationAvailability = () => true;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var uninstall = new UninstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true)
            {
                KeepsLocalRoute = true,
            };
            using var install = new InstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true, req: uninstall);

            await uninstall.MainThread().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(OperationStatus.Succeeded, uninstall.Status);
            Assert.Null(package.OverridenOptions.Scope);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.BrokerUnreachableDiagnosis = null;
            PackageOperation.LocalElevationAvailability = null;
        }
    }

    [Fact]
    public async Task ElevationAddedWhileBuildingTheCommandIsCheckedBeforeTheRunGoesHere()
    {
        var transport = new ScriptedBrokerTransport { Denial = DefaultDenial() };

        // Building the command makes it elevated (Chocolatey with an unwritable folder), and an
        // elevated request with a pre-command is one the Agent cannot check: the run must not go
        // here, where its pre-command would run before the first attempt is refused.
        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport,
            userCanApproveElevation: true,
            options: new InstallOptions { PreInstallCommand = "echo before" },
            onParameters: package => package.OverridenOptions.RunAsAdministrator = true);

        Assert.False(result.RanLocally);
        Assert.Equal(CoreTools.Translate("Operation denied by policy"), result.FailureTitle);
    }

    [Fact]
    public void AnUninstallPreviousStepIsNotRetriedWithoutItsVersion()
    {
        var manager = new PackageManagerBuilder()
            .ConfigureManager(m => m.SetOperationHelper(new RetriesWithoutVersionHelper(m)))
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Tool").WithVersion("1.0").Build();

        using var cleanup = new VeredictProbingUninstallOperation(package) { KeepsLocalRoute = true };
        Assert.Equal(OperationVeredict.Failure, cleanup.InvokeProcessVeredictForTests());
        Assert.NotEqual(false, package.OverridenOptions.WinGet_SpecifyVersion);

        // An uninstall the user asked for keeps the retry.
        using var requested = new VeredictProbingUninstallOperation(package);
        Assert.Equal(OperationVeredict.AutoRetry, requested.InvokeProcessVeredictForTests());
    }

    private sealed class RetriesWithoutVersionHelper(TestPackageManager manager) : BasePkgOperationHelper(manager)
    {
        protected override IReadOnlyList<string> _getOperationParameters(
            IPackage package, InstallOptions options, OperationType operation) => [];

        // As WinGet does when no manifest matches the installed version.
        protected override OperationVeredict _getOperationResult(
            IPackage package, OperationType operation, IReadOnlyList<string> processOutput, int returnCode)
        {
            if (package.OverridenOptions.WinGet_SpecifyVersion is false)
                return OperationVeredict.Failure;
            package.OverridenOptions.WinGet_SpecifyVersion = false;
            return OperationVeredict.AutoRetry;
        }
    }

    private sealed class VeredictProbingUninstallOperation(IPackage package)
        : UninstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true)
    {
        public OperationVeredict InvokeProcessVeredictForTests() =>
            GetProcessVeredict(1, []).GetAwaiter().GetResult();
    }

    [Fact]
    public async Task ABrokerThatTimesOutBeforeAnythingIsSubmittedLetsTheRunGoHere()
    {
        var transport = new ScriptedBrokerTransport
        {
            EvaluateException = new BrokerClientException(
                BrokerClientErrorKind.Timeout,
                "Simulated broker timeout",
                "/v1/package-operations/evaluate"),
        };

        var result = await RunBrokeredOperationAllowingLocalFallback(transport, userCanApproveElevation: true);

        Assert.Equal(OperationVeredict.Success, result.Veredict);
        Assert.True(result.RanLocally);
        Assert.DoesNotContain("/v1/package-operations/execute", transport.RequestedPaths);
    }

    [Fact]
    public async Task AnUninstallPreviousStepARuleDeniesDoesNotRun()
    {
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        int localRuns = 0;
        var transport = new ScriptedBrokerTransport { Denial = RuleDenial("no-uninstalls") };
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.SetOperationHelper(new ControlledManagedOperationHelper(m, (_, _) =>
                {
                    localRuns++;
                    return Task.CompletedTask;
                }));
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.LocalElevationAvailability = () => true;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions())
            {
                KeepsLocalRoute = true,
            };

            // Refused before its kill actions and pre-command, which run before the first attempt.
            string? refusal = await operation.InvokeRefusalBeforeStartForTests().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(refusal);
            Assert.Equal(CoreTools.Translate("Operation denied by policy"), operation.Metadata.FailureTitle);

            // And every attempt is held to it too.
            var veredict = await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(OperationVeredict.Failure, veredict);
            Assert.Equal(0, localRuns);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.LocalElevationAvailability = null;
        }
    }

    [Fact]
    public async Task AReinstallTheAgentRefusesStopsBeforeItsUninstall()
    {
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        var transport = new ScriptedBrokerTransport { Denial = RuleDenial("no-contoso-installs") };
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.LocalElevationAvailability = () => true;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var uninstall = new UninstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);
            using var install = new BrokerProbingInstallPackageOperation(package, new InstallOptions(), uninstall);

            string? refusal = await install.InvokeRefusalBeforeStartForTests().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.NotNull(refusal);
            Assert.Contains("was not uninstalled", refusal, StringComparison.Ordinal);
            Assert.NotEqual(OperationStatus.Succeeded, uninstall.Status);
            Assert.DoesNotContain("/v1/package-operations/execute", transport.RequestedPaths);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.LocalElevationAvailability = null;
        }
    }

    [Theory]
    [InlineData("rule", true)]
    [InlineData("default", false)]
    [InlineData("allow", false)]
    public async Task OnlyAnExplicitRuleCountsAsDenyingAnElevatedUpdate(string decision, bool denied)
    {
        var transport = new ScriptedBrokerTransport
        {
            Denial = decision switch
            {
                "rule" => RuleDenial("no-contoso"),
                "default" => DefaultDenial(),
                _ => null,
            },
        };
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        try
        {
            bool result = await PackageOperation.AgentPolicyDeniesElevatedUpdateAsync(
                package, new InstallOptions { RunAsAdministrator = true }, CancellationToken.None);

            Assert.Equal(denied, result);
            var request = Assert.Single(transport.EvaluatedRequests);
            Assert.Equal(BrokerApiElevation.Elevated, request.Client?.RequestedElevation);
            Assert.DoesNotContain("/v1/package-operations/execute", transport.RequestedPaths);
        }
        finally
        {
            PackageOperation.BrokerTransportFactory = null;
        }
    }

    [Fact]
    public async Task OverridesAreReadUnderTheLockProbesHold()
    {
        // A probe clears the learned elevation for a moment, under the package's lock, and gives
        // it back: a read in between must not see it cleared.
        var package = new PackageBuilder().WithId("Contoso.Locked").Build();
        package.OverridenOptions.RunAsAdministrator = true;
        using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions());
        Lock overridesLock = PackageOperation.OverridesLockForTests(package);
        Task<bool> reading;
        lock (overridesLock)
        {
            package.OverridenOptions.RunAsAdministrator = false;
            reading = Task.Run(() => operation.ReadOverrides(overrides => overrides.RunAsAdministrator is true));
            Assert.False(reading.Wait(TimeSpan.FromMilliseconds(300)));
            package.OverridenOptions.RunAsAdministrator = true;
        }
        Assert.True(await reading.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task TheNextUpdateIsAskedAboutWithoutWhatTheLastRunsRetryLeft()
    {
        // The last run retried without scope and architecture (WinGet's not-applicable retry); the
        // next update sends the saved scope again, and a rule denying that scope applies to it.
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Options?.Scope == BrokerApiScope.Machine ? RuleDenial("no-machine-wide") : null,
        };
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        package.OverridenOptions.WinGet_DropArchAndScope = true;
        PackageOperation.BrokerTransportFactory = () => transport;
        try
        {
            Assert.True(await PackageOperation.AgentPolicyDeniesElevatedUpdateAsync(
                package,
                new InstallOptions { RunAsAdministrator = true, InstallationScope = PackageScope.Machine },
                CancellationToken.None));
            // Asking changed nothing on the package.
            Assert.True(package.OverridenOptions.WinGet_DropArchAndScope);
        }
        finally
        {
            PackageOperation.BrokerTransportFactory = null;
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task AnUpdateThatStartsUnelevatedIsAskedAboutBothItsRequests(bool runsAsAdministrator, bool denied)
    {
        // Chocolatey starts unelevated and retries elevated: a rule denying the first request
        // refuses the update before its retry.
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Client?.RequestedElevation is BrokerApiElevation.Elevated
                ? null
                : RuleDenial("no-standard-contoso"),
        };
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        try
        {
            Assert.Equal(denied, await PackageOperation.AgentPolicyDeniesElevatedUpdateAsync(
                package, new InstallOptions { RunAsAdministrator = runsAsAdministrator }, CancellationToken.None));
        }
        finally
        {
            PackageOperation.BrokerTransportFactory = null;
        }
    }

    [Fact]
    public async Task AnUpdateTheManagerElevatesForTheAgentIsAskedAboutElevatedOnly()
    {
        // WinGet elevates a machine-scope installer on the Agent's route too: its update never
        // sends the unelevated request a rule denies, so that rule does not refuse it.
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Client?.RequestedElevation is BrokerApiElevation.Elevated
                ? null
                : RuleDenial("no-standard-contoso"),
        };
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.SetOperationHelper(new ElevatesForTheAgentHelper(m));
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        try
        {
            Assert.False(await PackageOperation.AgentPolicyDeniesElevatedUpdateAsync(
                package, new InstallOptions(), CancellationToken.None));
            var request = Assert.Single(transport.EvaluatedRequests);
            Assert.Equal(BrokerApiElevation.Elevated, request.Client?.RequestedElevation);
            // Asking changed nothing on the package.
            Assert.Null(package.OverridenOptions.RunAsAdministrator);
        }
        finally
        {
            PackageOperation.BrokerTransportFactory = null;
        }
    }

    [Fact]
    public async Task TheNextUpdateIsAskedAboutWithWhatTheManagerChangesInItsOptions()
    {
        // WinGet updates a package named for 32-bit as x86 whatever the saved architecture: a
        // rule denying x86 applies to its next update.
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Package?.Architecture == BrokerApiArchitecture.X86
                ? RuleDenial("no-x86")
                : null,
        };
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.SetOperationHelper(new UpdatesAsX86Helper(m));
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        var saved = new InstallOptions { RunAsAdministrator = true, Architecture = "x64" };
        PackageOperation.BrokerTransportFactory = () => transport;
        try
        {
            Assert.True(await PackageOperation.AgentPolicyDeniesElevatedUpdateAsync(package, saved, CancellationToken.None));
            // The saved options are left as they were.
            Assert.Equal("x64", saved.Architecture);
        }
        finally
        {
            PackageOperation.BrokerTransportFactory = null;
        }
    }

    private sealed class UpdatesAsX86Helper(TestPackageManager manager) : BasePkgOperationHelper(manager)
    {
        public override void ApplyOperationOverrides(IPackage package, InstallOptions options, OperationType operation)
        {
            if (operation is OperationType.Update)
                options.Architecture = "x86";
        }

        protected override IReadOnlyList<string> _getOperationParameters(
            IPackage package, InstallOptions options, OperationType operation) => [];

        protected override OperationVeredict _getOperationResult(
            IPackage package, OperationType operation, IReadOnlyList<string> processOutput, int returnCode) =>
            OperationVeredict.Success;
    }

    private sealed class ElevatesForTheAgentHelper(TestPackageManager manager) : BasePkgOperationHelper(manager)
    {
        public override void ApplyElevationRequirements(IPackage package, InstallOptions options, OperationType operation)
        {
            if (OperationRoute.ThroughAgent is true)
                package.OverridenOptions.RunAsAdministrator = true;
        }

        protected override IReadOnlyList<string> _getOperationParameters(
            IPackage package, InstallOptions options, OperationType operation) => [];

        protected override OperationVeredict _getOperationResult(
            IPackage package, OperationType operation, IReadOnlyList<string> processOutput, int returnCode) =>
            OperationVeredict.Success;
    }

    [Fact]
    public async Task TheNextUpdateIsAskedAboutWithAnUnknownVersion()
    {
        // A rule denying only later versions must not be judged by the version just installed.
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Package?.Version is "2.0.0" ? null : RuleDenial("no-3.x"),
        };
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Test")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        try
        {
            Assert.True(await PackageOperation.AgentPolicyDeniesElevatedUpdateAsync(
                package, new InstallOptions(), CancellationToken.None));
            Assert.All(transport.EvaluatedRequests, request => Assert.Null(request.Package?.Version));
        }
        finally
        {
            PackageOperation.BrokerTransportFactory = null;
        }
    }

    [Fact]
    public async Task AnElevationLearnedHereDoesNotSkipTheUnelevatedRequest()
    {
        // A Chocolatey update run here learned to elevate, but its saved options do not ask for
        // it: the next update through the Agent starts unelevated, which a rule denies.
        var transport = new ScriptedBrokerTransport
        {
            Decide = request => request.Client?.RequestedElevation is BrokerApiElevation.Elevated
                ? null
                : RuleDenial("no-standard-contoso"),
        };
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        package.OverridenOptions.RunAsAdministrator = true;
        PackageOperation.BrokerTransportFactory = () => transport;
        try
        {
            Assert.True(await PackageOperation.AgentPolicyDeniesElevatedUpdateAsync(
                package, new InstallOptions(), CancellationToken.None));
            Assert.Contains(transport.EvaluatedRequests,
                request => request.Client?.RequestedElevation is BrokerApiElevation.Standard);
        }
        finally
        {
            PackageOperation.BrokerTransportFactory = null;
        }
    }

    [Fact]
    public async Task ARequestTheAgentCannotTakeStaysRefusedForAStandardUser()
    {
        var transport = new ScriptedBrokerTransport();

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport, userCanApproveElevation: false, options: ElevatedArm32());

        Assert.Equal(OperationVeredict.Failure, result.Veredict);
        Assert.False(result.RanLocally);
        Assert.DoesNotContain("/v1/package-operations/execute", transport.RequestedPaths);
    }

    [Fact]
    public async Task RequestARuleDeniesNeverRunsLocally()
    {
        var transport = new ScriptedBrokerTransport
        {
            Denial = new BrokerApiDecisionInfo
            {
                Decision = BrokerApiDecision.Deny,
                RuleId = "block-contoso",
                Reason = "Contoso packages are blocked",
            },
        };

        var result = await RunBrokeredOperationAllowingLocalFallback(transport, userCanApproveElevation: true);

        Assert.Equal(OperationVeredict.Failure, result.Veredict);
        Assert.False(result.RanLocally);
        Assert.Equal(CoreTools.Translate("Operation denied by policy"), result.FailureTitle);
    }

    [Fact]
    public async Task RequestTheBrokerRefusesBeforeAnyRuleNeverRunsLocally()
    {
        var transport = new ScriptedBrokerTransport
        {
            Denial = new BrokerApiDecisionInfo
            {
                Decision = BrokerApiDecision.Deny,
                RuleId = "<validation-failure>",
                Reason = "The package broker does not uninstall the Devolutions Agent.",
            },
        };

        var result = await RunBrokeredOperationAllowingLocalFallback(transport, userCanApproveElevation: true);

        Assert.Equal(OperationVeredict.Failure, result.Veredict);
        Assert.False(result.RanLocally);
    }

    [Fact]
    public async Task UnreachableBrokerRunsLocallyForAUserWhoCanApproveElevation()
    {
        var transport = new FakeBrokerTransport(healthy: false);

        var result = await RunBrokeredOperationAllowingLocalFallback(transport, userCanApproveElevation: true);

        Assert.Equal(OperationVeredict.Success, result.Veredict);
        Assert.True(result.RanLocally);
        Assert.Null(result.NotifiedUnavailable);
        Assert.DoesNotContain(transport.RequestedPaths, path => path == "/v1/package-operations/execute");
    }

    [Fact]
    public async Task BrokerDroppingAfterTheRequestWasSentNeverRunsLocally()
    {
        // The request may already be running on the broker: running it again here could
        // install the package twice.
        var transport = new ScriptedBrokerTransport { DropConnectionOnExecute = true };

        var result = await RunBrokeredOperationAllowingLocalFallback(transport, userCanApproveElevation: true);

        Assert.Equal(OperationVeredict.Failure, result.Veredict);
        Assert.False(result.RanLocally);
        Assert.NotNull(result.NotifiedUnavailable);
    }

    [Fact]
    public async Task BrokerRefusingThisClientRunsLocallyForAUserWhoCanApproveElevation()
    {
        var transport = new ScriptedBrokerTransport
        {
            CapabilitiesError = (403, BrokerApiErrorCode.Forbidden),
        };

        var result = await RunBrokeredOperationAllowingLocalFallback(transport, userCanApproveElevation: true);

        Assert.Equal(OperationVeredict.Success, result.Veredict);
        Assert.True(result.RanLocally);
        Assert.Null(result.NotifiedUnavailable);
        Assert.DoesNotContain("/v1/package-operations/execute", transport.RequestedPaths);
    }

    [Fact]
    public async Task AnEvaluationTheAgentRefusesIsLeftToTheAgentToReport()
    {
        // A 403 from the evaluation can be a policy refusal, not a refused client.
        var transport = new ScriptedBrokerTransport
        {
            EvaluateError = (403, BrokerApiErrorCode.Forbidden),
        };
        transport.StatusScript.Enqueue(BrokerApiOperationStatus.Completed);

        var result = await RunBrokeredOperationAllowingLocalFallback(transport, userCanApproveElevation: true);

        Assert.False(result.RanLocally);
        Assert.Contains("/v1/package-operations/execute", transport.RequestedPaths);
    }

    [Fact]
    public async Task AnUninstallPreviousStepRunsHereWithoutAskingTheAgentToRunIt()
    {
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        int localRuns = 0;
        var transport = new ScriptedBrokerTransport();
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.SetOperationHelper(new ControlledManagedOperationHelper(m, (_, _) =>
                {
                    localRuns++;
                    return Task.CompletedTask;
                }));
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.LocalElevationAvailability = () => true;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions())
            {
                KeepsLocalRoute = true,
            };
            await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(1, localRuns);
            Assert.False(operation.RanThroughAgent);
            Assert.Contains("/v1/package-operations/evaluate", transport.RequestedPaths);
            Assert.DoesNotContain("/v1/package-operations/execute", transport.RequestedPaths);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.LocalElevationAvailability = null;
        }
    }

    [Fact]
    public async Task ARunThatGoesHereSeesItsOwnRouteAndForgetsWhatItLearnedHere()
    {
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        bool? routeSeenByTheManager = null;
        var transport = new FakeBrokerTransport(healthy: false);
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.SetOperationHelper(new ControlledManagedOperationHelper(m, (package, _) =>
                {
                    routeSeenByTheManager = OperationRoute.ThroughAgent;
                    // Something only the local path needs, such as elevation after access denied.
                    package.OverridenOptions.RunAsAdministrator = true;
                    // What the run established about the package, which its success handler records.
                    package.OverridenOptions.Scope = PackageScope.Machine;
                    return Task.CompletedTask;
                }));
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.BrokerUnreachableDiagnosis = _ => Task.FromResult(BrokerUnreachableCause.Unknown);
        PackageOperation.LocalElevationAvailability = () => true;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            InitializeLoaders();
            using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions());
            await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(OperationStatus.Succeeded, operation.Status);
            Assert.False(routeSeenByTheManager);
            Assert.Null(OperationRoute.ThroughAgent);
            Assert.Null(package.OverridenOptions.RunAsAdministrator);
            Assert.Equal(PackageScope.Machine, package.OverridenOptions.Scope);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.BrokerUnreachableDiagnosis = null;
            PackageOperation.LocalElevationAvailability = null;
        }
    }

    [Fact]
    public async Task AnAgentOperationThatMayStillRunKeepsItsManagerBusyUntilItEnds()
    {
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        int originalPollInterval = PackageOperation.BrokerStatusPollIntervalMs;
        TimeSpan originalOperationTimeout = PackageOperation.BrokerOperationTimeout;
        TimeSpan originalUnresolvedWait = PackageOperation.BrokerUnresolvedOperationWait;
        string managerName = "Chocolatey";
        var transport = new ScriptedBrokerTransport { StatusAfterCancel = BrokerApiOperationStatus.Running };
        var manager = new PackageManagerBuilder()
            .WithName(managerName)
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
            .ConfigureCapabilities(capabilities => capabilities with { SerializesOperations = true })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.LocalElevationAvailability = () => false;
        PackageOperation.BrokerStatusPollIntervalMs = 5;
        PackageOperation.BrokerOperationTimeout = TimeSpan.FromMilliseconds(200);
        PackageOperation.BrokerUnresolvedOperationWait = TimeSpan.FromSeconds(30);
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions());
            OperationVeredict veredict =
                await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(OperationVeredict.Failure, veredict);
            Assert.True(PackageOperation.ManagerIsBusyForTests(managerName));

            transport.StatusAfterCancel = BrokerApiOperationStatus.Completed;
            await WaitForConditionAsync(() => !PackageOperation.ManagerIsBusyForTests(managerName));
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.LocalElevationAvailability = null;
            PackageOperation.BrokerStatusPollIntervalMs = originalPollInterval;
            PackageOperation.BrokerOperationTimeout = originalOperationTimeout;
            PackageOperation.BrokerUnresolvedOperationWait = originalUnresolvedWait;
        }
    }

    [Fact]
    public async Task AnAgentThatCannotBeReachedDoesNotEndTheWaitForAnOperationItMayStillRun()
    {
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        int originalPollInterval = PackageOperation.BrokerStatusPollIntervalMs;
        TimeSpan originalOperationTimeout = PackageOperation.BrokerOperationTimeout;
        TimeSpan originalUnresolvedWait = PackageOperation.BrokerUnresolvedOperationWait;
        string managerName = "Chocolatey";
        var transport = new ScriptedBrokerTransport { StatusAfterCancel = BrokerApiOperationStatus.Running };
        var manager = new PackageManagerBuilder()
            .WithName(managerName)
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
            .ConfigureCapabilities(capabilities => capabilities with { SerializesOperations = true })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.LocalElevationAvailability = () => false;
        PackageOperation.BrokerStatusPollIntervalMs = 5;
        PackageOperation.BrokerOperationTimeout = TimeSpan.FromMilliseconds(200);
        PackageOperation.BrokerUnresolvedOperationWait = TimeSpan.FromSeconds(30);
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions());
            await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(PackageOperation.ManagerIsBusyForTests(managerName));

            // A broker that cannot be reached may still be running the operation.
            transport.FailStatusQueries = true;
            int queries = transport.StatusQueryCount;
            await WaitForConditionAsync(() => transport.StatusQueryCount > queries + 3);
            Assert.True(PackageOperation.ManagerIsBusyForTests(managerName));

            transport.FailStatusQueries = false;
            transport.StatusAfterCancel = BrokerApiOperationStatus.Completed;
            await WaitForConditionAsync(() => !PackageOperation.ManagerIsBusyForTests(managerName));
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.LocalElevationAvailability = null;
            PackageOperation.BrokerStatusPollIntervalMs = originalPollInterval;
            PackageOperation.BrokerOperationTimeout = originalOperationTimeout;
            PackageOperation.BrokerUnresolvedOperationWait = originalUnresolvedWait;
        }
    }

    [Fact]
    public async Task AnAgentRequestWhoseAnswerWasLostKeepsItsManagerBusyForTheBoundedWait()
    {
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        TimeSpan originalUnresolvedWait = PackageOperation.BrokerUnresolvedOperationWait;
        string managerName = "Chocolatey";
        var transport = new ScriptedBrokerTransport { DropConnectionOnExecute = true };
        var manager = new PackageManagerBuilder()
            .WithName(managerName)
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
            .ConfigureCapabilities(capabilities => capabilities with { SerializesOperations = true })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.BrokerUnreachableDiagnosis = _ => Task.FromResult(BrokerUnreachableCause.Unknown);
        PackageOperation.LocalElevationAvailability = () => false;
        PackageOperation.BrokerUnresolvedOperationWait = TimeSpan.FromMilliseconds(500);
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(
                package, new InstallOptions { RunAsAdministrator = true });
            OperationVeredict veredict =
                await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(OperationVeredict.Failure, veredict);
            // There is no operation id to ask about: only the bounded wait ends it.
            Assert.True(PackageOperation.ManagerIsBusyForTests(managerName));
            await WaitForConditionAsync(() => !PackageOperation.ManagerIsBusyForTests(managerName));
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.BrokerUnreachableDiagnosis = null;
            PackageOperation.LocalElevationAvailability = null;
            PackageOperation.BrokerUnresolvedOperationWait = originalUnresolvedWait;
        }
    }

    [Fact]
    public async Task ARetryHereThatNowNeedsElevationFailsForAUserWhoCannotApproveIt()
    {
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        int localRuns = 0;
        var transport = new ScriptedBrokerTransport { Denial = DefaultDenial() };
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.SetOperationHelper(new ControlledManagedOperationHelper(m, (package, _) =>
                {
                    localRuns++;
                    // What Chocolatey learns when access is denied, before it retries.
                    package.OverridenOptions.RunAsAdministrator = true;
                    return Task.CompletedTask;
                }));
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.LocalElevationAvailability = () => false;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions());
            OperationVeredict first =
                await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(OperationVeredict.Success, first);
            Assert.Equal(1, localRuns);

            // The automatic retry keeps the run's route, and now needs elevation.
            OperationVeredict retry =
                await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(OperationVeredict.Failure, retry);
            Assert.Equal(1, localRuns);
            Assert.Equal(CoreTools.Translate("The operation needs administrator privileges"), operation.Metadata.FailureTitle);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.LocalElevationAvailability = null;
        }
    }

    [Fact]
    public async Task ARequestThatNeedsElevationOnlyWhenBuiltHereStaysWithTheAgentForAStandardUser()
    {
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        int localRuns = 0;
        var transport = new ScriptedBrokerTransport { Denial = DefaultDenial() };
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.SetOperationHelper(new ControlledManagedOperationHelper(
                    m,
                    (_, _) =>
                    {
                        localRuns++;
                        return Task.CompletedTask;
                    },
                    // Like WinGet's portable links: elevated only when built for the local route.
                    package =>
                    {
                        if (OperationRoute.ThroughAgent is false)
                            package.OverridenOptions.RunAsAdministrator = true;
                    }));
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.LocalElevationAvailability = () => false;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions());
            OperationVeredict veredict =
                await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(OperationVeredict.Failure, veredict);
            Assert.Equal(0, localRuns);
            Assert.Contains("/v1/package-operations/execute", transport.RequestedPaths);
            // The probe of the local command leaves the Agent's request as it was.
            Assert.Null(package.OverridenOptions.RunAsAdministrator);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.LocalElevationAvailability = null;
        }
    }

    [Fact]
    public async Task ProgramsChosenToCloseAreClosedByTheAgentWhenTheRetryGoesThroughIt()
    {
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        string folder = Path.Join(Path.GetTempPath(), "UniGetUI-locking-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
            .ConfigureDetails(helper => helper.InstallLocationFactory = _ => folder)
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Test")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        LockingProcessFinder.FindOverride = _ =>
        [
            new LockingProcess(101, 0, "Contoso", "Contoso.exe", LockingProcessKind.Window),
        ];
        PackageOperation.BrokerTransportFactory = () => new ScriptedBrokerTransport();
        PackageOperation.LocalElevationAvailability = () => true;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var operation = new BrokerProbingUpdatePackageOperation(package, new InstallOptions());
            // A run here failed on files these programs hold; the user chose to close them, and
            // the Agent, back since, takes the retry.
            operation.GetProcessVeredictForTests(1, []);
            Assert.NotEmpty(operation.LockingProcesses);
            operation.ApplyRetryActionForTests(AbstractOperation.RetryMode.Retry_CloseLockingApps);

            await operation.InvokeRefusalBeforeStartForTests();

            Assert.Contains("Contoso.exe", operation.Options.KillBeforeOperation);

            // The next retry starts over.
            operation.ApplyRetryActionForTests(AbstractOperation.RetryMode.Retry);
            Assert.DoesNotContain("Contoso.exe", operation.Options.KillBeforeOperation);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.LocalElevationAvailability = null;
            LockingProcessFinder.FindOverride = null;
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task ACargoRetryClosingProgramsDoesNotRunHereMerelyBecauseTheAgentIsAway()
    {
        // The Agent refuses Cargo requests with kill actions, which this retry adds once its route
        // is decided: the request is checked with them, so it runs here only once the policy was
        // asked, never while the Agent is away.
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        string folder = Path.Join(Path.GetTempPath(), "UniGetUI-locking-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var manager = new PackageManagerBuilder()
            .WithName("Cargo")
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\cargo.exe")
            .ConfigureDetails(helper => helper.InstallLocationFactory = _ => folder)
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("ripgrep")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        LockingProcessFinder.FindOverride = _ =>
        [
            new LockingProcess(101, 0, "Contoso", "Contoso.exe", LockingProcessKind.Window),
        ];
        PackageOperation.BrokerTransportFactory = () => new ScriptedBrokerTransport { Unreachable = true };
        PackageOperation.LocalElevationAvailability = () => true;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var operation = new BrokerProbingUpdatePackageOperation(package, new InstallOptions());
            operation.GetProcessVeredictForTests(1, []);
            Assert.NotEmpty(operation.LockingProcesses);
            operation.ApplyRetryActionForTests(AbstractOperation.RetryMode.Retry_CloseLockingApps);

            await operation.InvokeRefusalBeforeStartForTests();

            // The Agent's route was kept: the programs are handed to it to close.
            Assert.Contains("Contoso.exe", operation.Options.KillBeforeOperation);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.LocalElevationAvailability = null;
            LockingProcessFinder.FindOverride = null;
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task ARunningAppIsClosedWhereTheRetryRuns()
    {
        // The retry was chosen while delegation was off; it is turned on before the retry starts,
        // so the Agent runs it: the app is closed by the Agent, never here first.
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Test")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        PackageOperation.RunningCloseProcessNamesForTests = _ => ["UniGetUITestNoSuchApp"];
        PackageOperation.BrokerTransportFactory = () => new ScriptedBrokerTransport { Unreachable = true };
        Settings.Set(Settings.K.UseAgentBroker, false);
        try
        {
            using var operation = new BrokerProbingUpdatePackageOperation(package, new InstallOptions());
            operation.ApplyRetryActionForTests(AbstractOperation.RetryMode.Retry_CloseRunningApp);
            Settings.Set(Settings.K.UseAgentBroker, true);

            await operation.InvokeRefusalBeforeStartForTests();

            Assert.Contains("UniGetUITestNoSuchApp", operation.Options.KillBeforeOperation);
            Assert.DoesNotContain(
                operation.AttemptPreOperationsForTests(),
                pre => pre.Operation is KillProcessOperation);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.RunningCloseProcessNamesForTests = null;
        }
    }

    [Fact]
    public async Task ARunningAppIsClosedHereForARetryThatRunsHere()
    {
        // The retry was chosen while delegation was on; it is turned off before the retry starts,
        // so the retry runs here and closes the app itself.
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Test")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        PackageOperation.RunningCloseProcessNamesForTests = _ => ["UniGetUITestNoSuchApp"];
        Settings.Set(Settings.K.UseAgentBroker, false);
        try
        {
            using var operation = new BrokerProbingUpdatePackageOperation(package, new InstallOptions());
            Settings.Set(Settings.K.UseAgentBroker, true);
            operation.ApplyRetryActionForTests(AbstractOperation.RetryMode.Retry_CloseRunningApp);
            Settings.Set(Settings.K.UseAgentBroker, false);

            await operation.InvokeRefusalBeforeStartForTests();

            Assert.DoesNotContain("UniGetUITestNoSuchApp", operation.Options.KillBeforeOperation);
            Assert.Contains(
                operation.AttemptPreOperationsForTests(),
                pre => pre.Operation is KillProcessOperation);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.RunningCloseProcessNamesForTests = null;
        }
    }

    [Fact]
    public void AnArm32RetryThatClosesAnAppIsNotAskedAboutWithoutIt()
    {
        // The Agent cannot name arm32, so the policy is asked about the request without it; the
        // apps a retry closes stay in that request, and Cargo's refuses any, so the retry keeps
        // the Agent's route instead of running here as if arm32 were all it could not take.
        var manager = new PackageManagerBuilder()
            .WithName("Cargo")
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\cargo.exe")
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("contoso-tool")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        PackageOperation.RunningCloseProcessNamesForTests = _ => ["UniGetUITestNoSuchApp"];
        try
        {
            using var operation = new BrokerProbingUpdatePackageOperation(
                package, new InstallOptions { Architecture = Architecture.arm32 });
            Assert.NotNull(operation.BuildBareBrokerRequest());

            operation.ApplyRetryActionForTests(AbstractOperation.RetryMode.Retry_CloseRunningApp);

            Assert.Null(operation.BuildBareBrokerRequest());
        }
        finally
        {
            PackageOperation.RunningCloseProcessNamesForTests = null;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnArm32RetryNamesTheProgramsItClosesToThePolicy(bool oneHasNoExecutable)
    {
        string folder = Path.Join(Path.GetTempPath(), "UniGetUI-locking-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
            .ConfigureDetails(helper => helper.InstallLocationFactory = _ => folder)
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Test")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        LockingProcessFinder.FindOverride = _ => oneHasNoExecutable
            ?
            [
                new LockingProcess(101, 0, "Contoso", "Contoso.exe", LockingProcessKind.Window),
                new LockingProcess(102, 0, "Contoso Console", "", LockingProcessKind.Console),
            ]
            : [new LockingProcess(101, 0, "Contoso", "Contoso.exe", LockingProcessKind.Window)];
        try
        {
            using var operation = new BrokerProbingUpdatePackageOperation(
                package, new InstallOptions { Architecture = Architecture.arm32 });
            operation.GetProcessVeredictForTests(1, []);
            operation.ApplyRetryActionForTests(AbstractOperation.RetryMode.Retry_CloseLockingApps);

            var bare = operation.BuildBareBrokerRequest();

            if (oneHasNoExecutable)
            {
                // A program closed by its process id cannot be named to a rule.
                Assert.Null(bare);
            }
            else
            {
                Assert.NotNull(bare);
                Assert.Contains("Contoso.exe", bare.Options!.KillBeforeOperation!);
            }
        }
        finally
        {
            LockingProcessFinder.FindOverride = null;
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task AProgramWhoseExecutableIsUnknownIsNotClosedOnThePolicysWord()
    {
        // A rule names a program by its executable: closing one by its process id instead cannot
        // be asked about, so the retry keeps the Agent's route. The Agent cannot close it either,
        // so the retry is refused rather than run with the program still open.
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        string folder = Path.Join(Path.GetTempPath(), "UniGetUI-locking-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
            .ConfigureDetails(helper => helper.InstallLocationFactory = _ => folder)
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Test")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        LockingProcessFinder.FindOverride = _ =>
        [
            new LockingProcess(101, 0, "Contoso", "Contoso.exe", LockingProcessKind.Window),
            new LockingProcess(102, 0, "Contoso Console", "", LockingProcessKind.Console),
        ];
        var transport = new ScriptedBrokerTransport { Denial = DefaultDenial() };
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.LocalElevationAvailability = () => true;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var operation = new BrokerProbingUpdatePackageOperation(package, new InstallOptions());
            operation.GetProcessVeredictForTests(1, []);
            operation.ApplyRetryActionForTests(AbstractOperation.RetryMode.Retry_CloseLockingApps);

            string? refusal = await operation.InvokeRefusalBeforeStartForTests();

            Assert.DoesNotContain(transport.EvaluatedRequests, request =>
                request.Options?.KillBeforeOperation?.Contains("Contoso Console") == true);
            Assert.NotNull(refusal);
            Assert.Contains("Contoso Console", refusal);
            Assert.Equal(refusal, operation.Metadata.FailureMessage);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.LocalElevationAvailability = null;
            LockingProcessFinder.FindOverride = null;
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task ARetryClosingAProgramWithNoExecutableDoesNotRunHereWhileTheAgentIsAway()
    {
        // The Agent cannot close a program it cannot name, so the request is not one it can take:
        // it runs here only once the policy is asked, which it cannot be while the Agent is away.
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        string folder = Path.Join(Path.GetTempPath(), "UniGetUI-locking-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
            .ConfigureDetails(helper => helper.InstallLocationFactory = _ => folder)
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Test")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        LockingProcessFinder.FindOverride = _ =>
        [
            new LockingProcess(102, 0, "Contoso Console", "", LockingProcessKind.Console),
        ];
        PackageOperation.BrokerTransportFactory = () => new ScriptedBrokerTransport { Unreachable = true };
        PackageOperation.LocalElevationAvailability = () => true;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var operation = new BrokerProbingUpdatePackageOperation(package, new InstallOptions());
            operation.GetProcessVeredictForTests(1, []);
            operation.ApplyRetryActionForTests(AbstractOperation.RetryMode.Retry_CloseLockingApps);

            string? refusal = await operation.InvokeRefusalBeforeStartForTests();

            Assert.NotNull(refusal);
            Assert.Contains("Contoso Console", refusal);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.LocalElevationAvailability = null;
            LockingProcessFinder.FindOverride = null;
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task AnUpdateBuiltForTheLocalRouteLeavesUninstallPreviousToTheAgent()
    {
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        var transport = new ScriptedBrokerTransport();
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Test")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.LocalElevationAvailability = () => true;
        Settings.Set(Settings.K.UseAgentBroker, false);
        try
        {
            InitializeLoaders();
            await InstalledPackagesLoader.Instance.AddForeign(
                new PackageBuilder().WithManager(manager).WithId("Contoso.Test").WithVersion("0.9.0").Build());
            using var operation = new BrokerProbingUpdatePackageOperation(
                package, new InstallOptions { UninstallPreviousVersionsOnUpdate = true });
            var uninstall = Assert.Single(
                GetInnerOperations(operation, "PostOperations"),
                inner => inner.Operation is UninstallPackageOperation);
            Assert.True(operation.RunsFixedPostOperationForTests(uninstall));

            // Delegation turned on after the update was queued: the Agent runs it.
            Settings.Set(Settings.K.UseAgentBroker, true);
            await operation.InvokeRefusalBeforeStartForTests();

            Assert.False(operation.RunsFixedPostOperationForTests(uninstall));
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.LocalElevationAvailability = null;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUpdateBuiltForTheLocalRouteLeavesItsActionsToTheAgent(bool delegatedSince)
    {
        // The Agent's request carries the kill actions and pre/post commands, so that its policy
        // is asked before any of them runs: run here too, they would run before a denial, and
        // twice when it allows the update. A prerequisite still runs.
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        var transport = new ScriptedBrokerTransport();
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Test")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.LocalElevationAvailability = () => true;
        Settings.Set(Settings.K.UseAgentBroker, false);
        try
        {
            using var prerequisite = new PrePostOperation("echo prerequisite");
            using var operation = new BrokerProbingUpdatePackageOperation(
                package,
                new InstallOptions
                {
                    KillBeforeOperation = ["contoso.exe"],
                    PreUpdateCommand = "echo before",
                    PostUpdateCommand = "echo after",
                },
                prerequisite);
            var pre = GetInnerOperations(operation, "PreOperations");
            var kill = Assert.Single(pre, inner => inner.Operation is KillProcessOperation);
            var command = Assert.Single(pre, inner => inner.Operation is PrePostOperation && !ReferenceEquals(inner.Operation, prerequisite));
            var required = Assert.Single(pre, inner => ReferenceEquals(inner.Operation, prerequisite));
            var post = Assert.Single(GetInnerOperations(operation, "PostOperations"), inner => inner.Operation is PrePostOperation);

            Settings.Set(Settings.K.UseAgentBroker, delegatedSince);
            await operation.InvokeRefusalBeforeStartForTests();

            Assert.Equal(!delegatedSince, operation.RunsFixedPreOperationForTests(kill));
            Assert.Equal(!delegatedSince, operation.RunsFixedPreOperationForTests(command));
            Assert.Equal(!delegatedSince, operation.RunsFixedPostOperationForTests(post));
            Assert.True(operation.RunsFixedPreOperationForTests(required));
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.LocalElevationAvailability = null;
        }
    }

    [Fact]
    public async Task BrokerWithoutAValidPolicyRunsLocallyForAUserWhoCanApproveElevation()
    {
        var transport = new ScriptedBrokerTransport
        {
            CapabilitiesError = (503, BrokerApiErrorCode.BrokerPaused),
        };

        var result = await RunBrokeredOperationAllowingLocalFallback(transport, userCanApproveElevation: true);

        Assert.Equal(OperationVeredict.Success, result.Veredict);
        Assert.True(result.RanLocally);
    }

    [Fact]
    public async Task BrokerWithoutAValidPolicyStaysAFailureForAStandardUser()
    {
        var transport = new ScriptedBrokerTransport
        {
            CapabilitiesError = (503, BrokerApiErrorCode.BrokerPaused),
        };

        var result = await RunBrokeredOperationAllowingLocalFallback(
            transport, userCanApproveElevation: false, elevated: true);

        Assert.Equal(OperationVeredict.Failure, result.Veredict);
        Assert.False(result.RanLocally);
        Assert.Equal(CoreTools.Translate("Package operations are paused"), result.FailureTitle);
    }

    [Fact]
    public async Task TheHistoryOfAnAgentRunRecordsTheScopeItsRequestNamed()
    {
        // The Agent acted at the scope its request named, which may not be the one the local
        // command would have passed: a revert acts on that copy.
        var transport = new ScriptedBrokerTransport
        {
            StatusAfterCancel = BrokerApiOperationStatus.Completed,
            CompletedExitCode = 0,
        };
        PackageOperation? ran = null;

        var result = await RunBrokeredOperationWithOutput(transport, onOperationCreated: operation =>
        {
            ran = (PackageOperation)operation;
            ran.Options.InstallationScope = PackageScope.Machine;
        });

        Assert.Equal(OperationVeredict.Success, result.Veredict);
        Assert.True(ran!.RanThroughAgent);
        Assert.Null(ran.Package.OverridenOptions.Scope);
        Assert.Equal(PackageScope.Machine,
            UniGetUI.PackageEngine.Operations.History.OperationHistoryRecord.FromOperation(
                ran, UniGetUI.PackageEngine.Operations.History.OperationHistoryRecord.StatusSucceeded).PackageScope);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAnAttemptTheAgentAcceptedIsPreparedForItsResult(bool accepted)
    {
        var transport = new ScriptedBrokerTransport
        {
            StatusAfterCancel = BrokerApiOperationStatus.Completed,
            CompletedExitCode = 0,
        };
        if (!accepted)
            transport.Decide = _ => RuleDenial("deny-all");
        int prepared = 0;

        var result = await RunBrokeredOperationWithOutput(
            transport,
            configureOperationHelper: helper => helper.AgentAttemptAction = (_, _, _) => prepared++);

        Assert.Equal(accepted ? OperationVeredict.Success : OperationVeredict.Failure, result.Veredict);
        Assert.Equal(accepted ? 1 : 0, prepared);
    }

    [Fact]
    public async Task ElevationSetAfterTheCheckIsCheckedAgainEvenWithoutAPolicy()
    {
        // The Agent is away, so no policy was asked; another operation's retry sets elevation on
        // the package after this attempt was checked. A standard account cannot approve it.
        PackageOperation.ProcessElevationForTests = () => false;
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        bool originalProhibitElevation = Settings.Get(Settings.K.ProhibitElevation);
        int localRuns = 0;
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.SetOperationHelper(new ControlledManagedOperationHelper(
                    m,
                    (_, _) =>
                    {
                        localRuns++;
                        return Task.CompletedTask;
                    },
                    veredict: _ => OperationVeredict.Success));
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => new ScriptedBrokerTransport { Unreachable = true };
        PackageOperation.BrokerUnreachableDiagnosis = _ => Task.FromResult(BrokerUnreachableCause.Unknown);
        PackageOperation.LocalElevationAvailability = () => false;
        PackageOperation.BeforeLocalAttemptPreparedForTests = target => target.OverridenOptions.RunAsAdministrator = true;
        Settings.Set(Settings.K.UseAgentBroker, true);
        Settings.Set(Settings.K.ProhibitElevation, false);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions())
            {
                KeepsLocalRoute = true,
            };

            Assert.Equal(
                OperationVeredict.Failure,
                await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(0, localRuns);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            Settings.Set(Settings.K.ProhibitElevation, originalProhibitElevation);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.BrokerUnreachableDiagnosis = null;
            PackageOperation.LocalElevationAvailability = null;
            PackageOperation.ProcessElevationForTests = null;
            PackageOperation.BeforeLocalAttemptPreparedForTests = null;
        }
    }

    [Fact]
    public async Task ACommandRebuiltForAReloadedExecutableIsCheckedAgain()
    {
        // The executable was missing and is found again just before the attempt runs; another
        // operation's retry set elevation on the package meanwhile. A standard account cannot
        // approve it, so the rebuilt command does not run.
        PackageOperation.ProcessElevationForTests = () => false;
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        bool originalProhibitElevation = Settings.Get(Settings.K.ProhibitElevation);
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => new ScriptedBrokerTransport { Unreachable = true };
        PackageOperation.BrokerUnreachableDiagnosis = _ => Task.FromResult(BrokerUnreachableCause.Unknown);
        PackageOperation.LocalElevationAvailability = () => false;
        PackageOperation.ReloadMissingExecutableForTests = target =>
        {
            target.OverridenOptions.RunAsAdministrator = true;
            return true;
        };
        Settings.Set(Settings.K.UseAgentBroker, true);
        Settings.Set(Settings.K.ProhibitElevation, false);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions())
            {
                KeepsLocalRoute = true,
            };

            Assert.Equal(
                OperationVeredict.Failure,
                await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Contains(operation.GetOutput(), line => line.Item1.Contains(
                "This attempt needs administrator privileges, which this account cannot approve here.",
                StringComparison.Ordinal));
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            Settings.Set(Settings.K.ProhibitElevation, originalProhibitElevation);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.BrokerUnreachableDiagnosis = null;
            PackageOperation.LocalElevationAvailability = null;
            PackageOperation.ProcessElevationForTests = null;
            PackageOperation.ReloadMissingExecutableForTests = null;
        }
    }

    [Fact]
    public async Task BrokerAllowedRequestDoesNotRunLocally()
    {
        var transport = new ScriptedBrokerTransport();

        var result = await RunBrokeredOperationAllowingLocalFallback(transport, userCanApproveElevation: true);

        Assert.False(result.RanLocally);
        Assert.True(result.RanThroughAgent);
        Assert.Contains("/v1/package-operations/execute", transport.RequestedPaths);
    }

    /// <summary>
    /// Builds an Agent-eligible install with kill, pre and post actions, decides its route as
    /// a run does before its pre-operations, and returns the actions the run would add.
    /// </summary>
    private static async Task<(IReadOnlyList<AbstractOperation.InnerOperation> Pre, IReadOnlyList<AbstractOperation.InnerOperation> Post, List<string> Paths, AbstractOperation.BadgeCollection? Badges)>
        ResolveRouteOfAnOperationWithActions(
            ScriptedBrokerTransport transport, bool userCanApproveElevation, bool elevated = false, bool withActions = true)
    {
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.LocalElevationAvailability = () => userCanApproveElevation;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            var manager = new PackageManagerBuilder()
                .WithName("Chocolatey")
                .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
                .Build();
            var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
            var options = withActions
                ? new InstallOptions
                {
                    PreInstallCommand = "echo before",
                    PostInstallCommand = "echo after",
                    KillBeforeOperation = ["contoso"],
                    RunAsAdministrator = elevated,
                }
                : new InstallOptions { RunAsAdministrator = elevated };
            using var operation = new BrokerProbingInstallPackageOperation(package, options);
            AbstractOperation.BadgeCollection? badges = null;
            operation.BadgesChanged += (_, collection) => badges = collection;
            Assert.Null(await operation.InvokeRefusalBeforeStartForTests());
            return (operation.AttemptPreOperationsForTests(), operation.RunPostOperationsForTests(), transport.RequestedPaths, badges);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.LocalElevationAvailability = null;
        }
    }

    [Fact]
    public async Task RunningLocallyWhatWasBuiltForTheAgentRunsItsOwnActions()
    {
        var (pre, post, paths, badges) = await ResolveRouteOfAnOperationWithActions(
            new ScriptedBrokerTransport { Denial = DefaultDenial() }, userCanApproveElevation: true);

        Assert.False(badges?.ThroughAgent ?? false);
        Assert.Contains("/v1/package-operations/evaluate", paths);
        Assert.DoesNotContain("/v1/package-operations/execute", paths);
        Assert.Equal(
            [typeof(KillProcessOperation), typeof(PrePostOperation)],
            pre.Select(op => op.Operation.GetType()));
        Assert.Equal([typeof(PrePostOperation)], post.Select(op => op.Operation.GetType()));
    }

    [Fact]
    public async Task AnElevatedRunThatGoesHereShowsTheAdministratorPromptOnceItsRouteIsDecided()
    {
        // Without pre/post commands, which the Agent refuses on an elevated request.
        var (_, _, _, badges) = await ResolveRouteOfAnOperationWithActions(
            new ScriptedBrokerTransport { Denial = DefaultDenial() },
            userCanApproveElevation: true,
            elevated: true,
            withActions: false);

        Assert.NotNull(badges);
        Assert.True(badges.AsAdministrator);
        Assert.False(badges.ThroughAgent);
    }

    [Fact]
    public async Task RunningThroughTheAgentLeavesItsActionsToTheAgent()
    {
        var (pre, post, _, badges) = await ResolveRouteOfAnOperationWithActions(
            new ScriptedBrokerTransport(), userCanApproveElevation: true);

        // Known before anything runs: the card shows the Agent instead of a UAC prompt.
        Assert.True(badges?.ThroughAgent);
        Assert.Empty(pre);
        Assert.Empty(post);
    }

    [Fact]
    public async Task AStandardUserIsNotRoutedLocallyAndTheAgentIsNotAskedTwice()
    {
        var (pre, post, paths, _) = await ResolveRouteOfAnOperationWithActions(
            new ScriptedBrokerTransport { Denial = DefaultDenial() }, userCanApproveElevation: false, elevated: true);

        Assert.Empty(pre);
        Assert.Empty(post);
        Assert.DoesNotContain("/v1/package-operations/evaluate", paths);
    }

    [Fact]
    public async Task AutomaticRetriesKeepTheRouteOfTheirRun()
    {
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        int localRuns = 0;
        var transport = new FakeBrokerTransport(healthy: false);
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.SetOperationHelper(new ControlledManagedOperationHelper(m, (_, _) =>
                {
                    localRuns++;
                    return Task.CompletedTask;
                }));
            })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.BrokerUnreachableDiagnosis = _ => Task.FromResult(BrokerUnreachableCause.Unknown);
        PackageOperation.LocalElevationAvailability = () => true;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions());
            await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10));
            int requestsAfterFirstAttempt = transport.RequestedPaths.Count;
            await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(2, localRuns);
            Assert.Equal(requestsAfterFirstAttempt, transport.RequestedPaths.Count);
            Assert.False(operation.RanThroughAgent);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.BrokerUnreachableDiagnosis = null;
            PackageOperation.LocalElevationAvailability = null;
        }
    }

    [Fact]
    public async Task ARunRefusedBeforeItStartsDoesNotKeepThePreviousRunsAgentRoute()
    {
        bool originalUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        bool originalProhibitElevation = Settings.Get(Settings.K.ProhibitElevation);
        var transport = new ScriptedBrokerTransport();
        transport.StatusScript.Enqueue(BrokerApiOperationStatus.Completed);
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m => m.ExecutablePath = "C:\\test-tools\\choco.exe")
            .ConfigureCapabilities(capabilities => capabilities with { ElevatesItself = true })
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.LocalElevationAvailability = () => false;
        Settings.Set(Settings.K.UseAgentBroker, true);
        Settings.Set(Settings.K.ProhibitElevation, false);
        try
        {
            InitializeLoaders();
            using var operation = new BrokerProbingInstallPackageOperation(package, new InstallOptions());
            await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(operation.RanThroughAgent);

            // The next run is refused before it reaches the Agent.
            Settings.Set(Settings.K.ProhibitElevation, true);
            await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(OperationStatus.Failed, operation.Status);
            Assert.False(operation.RanThroughAgent);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalUseBroker);
            Settings.Set(Settings.K.ProhibitElevation, originalProhibitElevation);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.LocalElevationAvailability = null;
        }
    }

    [Fact]
    public async Task BrokerRequestThatTheBrokerWouldRejectIsNotSent()
    {
        var transport = new ScriptedBrokerTransport();

        var (veredict, title, message) = await RunBrokeredOperationCapturingFailure(transport, packageId: "git;7zip");

        Assert.Equal(OperationVeredict.Failure, veredict);
        Assert.Equal(CoreTools.Translate("The package broker cannot accept this request"), title);
        Assert.Contains("git;7zip", message);
        Assert.DoesNotContain("/v1/package-operations/execute", transport.RequestedPaths);
    }

    [Fact]
    public async Task BrokeredInstallSendsTheResolvedPackageVersion()
    {
        var transport = new ScriptedBrokerTransport();

        await RunBrokeredOperation(transport);

        Assert.NotNull(transport.LastExecuteRequestBody);
        var request = BrokerSerializer.Deserialize<BrokerApiPackageRequest>(transport.LastExecuteRequestBody!);
        Assert.Equal("1.0.0", request!.Package.Version);
    }

    /// <summary>
    /// Runs an install operation against a broker whose transport simulates an outage and
    /// asserts the policy-enforcement contract: the operation fails with the
    /// broker-unavailable metadata, raises <see cref="PackageOperation.BrokerUnavailable"/>,
    /// and never falls back to local process execution.
    /// </summary>
    private static async Task AssertBrokerUnavailableFailure(
        FakeBrokerTransport transport,
        string expectedTitle = "Agent broker unavailable")
    {
        bool originalSetting = Settings.Get(Settings.K.UseAgentBroker);
        bool localExecutionPrepared = false;
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.ExecutableArguments = "--test";
            })
            .ConfigureOperation(helper =>
                helper.ParametersFactory = (package, _, operation) =>
                {
                    localExecutionPrepared = true;
                    return [operation.ToString().ToLowerInvariant(), package.Id];
                })
            .Build();
        var package = new PackageBuilder().WithManager(manager).Build();
        string? notifiedMessage = null;
        string? notifiedTitle = null;
        EventHandler<BrokerFailureDescription> onBrokerUnavailable = (_, failure) =>
        {
            notifiedTitle = failure.Title;
            notifiedMessage = failure.Message;
        };
        PackageOperation.BrokerUnavailable += onBrokerUnavailable;
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.LocalElevationAvailability = () => false;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(
                package, new InstallOptions { RunAsAdministrator = true });
            var veredict = await operation.InvokePerformOperationForTests();

            Assert.Equal(OperationVeredict.Failure, veredict);
            Assert.Equal(
                CoreTools.Translate(expectedTitle),
                operation.Metadata.FailureTitle);
            Assert.False(string.IsNullOrWhiteSpace(operation.Metadata.FailureMessage));
            Assert.Equal(operation.Metadata.FailureTitle, notifiedTitle);
            Assert.Equal(operation.Metadata.FailureMessage, notifiedMessage);
            Assert.False(localExecutionPrepared);
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalSetting);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.LocalElevationAvailability = null;
            PackageOperation.BrokerUnavailable -= onBrokerUnavailable;
        }
    }

    private sealed record BrokeredRunResult(
        OperationVeredict Veredict,
        IReadOnlyList<(string, LineType)> Output);

    /// <summary>
    /// Runs an install operation against a scripted broker transport with the UseAgentBroker
    /// setting enabled, fast status polling, and short cancel timeouts. The caller scripts the
    /// transport behavior and can trigger operation cancellation from transport callbacks.
    /// </summary>
    private static async Task<OperationVeredict> RunBrokeredOperation(
        ScriptedBrokerTransport transport,
        Action<CancellationTokenSource>? configureCancellation = null,
        TimeSpan? operationTimeout = null)
    {
        var result = await RunBrokeredOperationWithOutput(
            transport, configureCancellation, operationTimeout: operationTimeout);
        return result.Veredict;
    }

    /// <summary>
    /// Like <see cref="RunBrokeredOperation"/>, but also returns the operation's output
    /// log and allows customizing the manager's operation helper (e.g. to inspect the
    /// process output passed to the result parser) and hooking the created operation.
    /// </summary>
    private static async Task<BrokeredRunResult> RunBrokeredOperationWithOutput(
        ScriptedBrokerTransport transport,
        Action<CancellationTokenSource>? configureCancellation = null,
        Action<TestPackageOperationHelper>? configureOperationHelper = null,
        Action<AbstractOperation>? onOperationCreated = null,
        TimeSpan? operationTimeout = null,
        string? packageId = null,
        bool elevated = false)
    {
        bool originalSetting = Settings.Get(Settings.K.UseAgentBroker);
        int originalPollInterval = PackageOperation.BrokerStatusPollIntervalMs;
        TimeSpan originalCancelRequestTimeout = PackageOperation.BrokerCancelRequestTimeout;
        TimeSpan originalCancelConfirmTimeout = PackageOperation.BrokerCancelConfirmTimeout;
        TimeSpan originalOperationTimeout = PackageOperation.BrokerOperationTimeout;
        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureManager(m =>
            {
                m.ExecutablePath = "C:\\test-tools\\choco.exe";
                m.ExecutableArguments = "--test";
            })
            .ConfigureOperation(helper => configureOperationHelper?.Invoke(helper))
            .Build();
        var package = new PackageBuilder().WithManager(manager).WithId(packageId ?? "Contoso.Test").Build();
        PackageOperation.BrokerTransportFactory = () => transport;
        PackageOperation.LocalElevationAvailability = () => false;
        PackageOperation.BrokerStatusPollIntervalMs = 5;
        PackageOperation.BrokerCancelRequestTimeout = TimeSpan.FromSeconds(2);
        PackageOperation.BrokerCancelConfirmTimeout = TimeSpan.FromSeconds(2);
        if (operationTimeout is not null)
            PackageOperation.BrokerOperationTimeout = operationTimeout.Value;
        Settings.Set(Settings.K.UseAgentBroker, true);
        try
        {
            using var operation = new BrokerProbingInstallPackageOperation(
                package, new InstallOptions { RunAsAdministrator = elevated });
            if (configureCancellation is not null)
            {
                // Attach a cancellation source the same way MainThread() would, so the
                // operation's CancellationToken plumbing is exercised end-to-end.
                var cancellationSource = new CancellationTokenSource();
                operation.SetRunCancellationSourceForTests(cancellationSource);
                configureCancellation(cancellationSource);
            }

            onOperationCreated?.Invoke(operation);

            var veredict = await operation.InvokePerformOperationForTests().WaitAsync(TimeSpan.FromSeconds(10));
            return new BrokeredRunResult(veredict, operation.GetOutput());
        }
        finally
        {
            Settings.Set(Settings.K.UseAgentBroker, originalSetting);
            PackageOperation.BrokerTransportFactory = null;
            PackageOperation.LocalElevationAvailability = null;
            PackageOperation.BrokerStatusPollIntervalMs = originalPollInterval;
            PackageOperation.BrokerCancelRequestTimeout = originalCancelRequestTimeout;
            PackageOperation.BrokerCancelConfirmTimeout = originalCancelConfirmTimeout;
            PackageOperation.BrokerOperationTimeout = originalOperationTimeout;
        }
    }

    [Fact]
    public async Task CancelingBrokeredOperationRequestsRemoteCancelAndYieldsCanceledVeredict()
    {
        var transport = new ScriptedBrokerTransport();
        transport.StatusScript.Enqueue(BrokerApiOperationStatus.Running);
        transport.StatusScript.Enqueue(BrokerApiOperationStatus.Running);
        transport.StatusAfterCancel = BrokerApiOperationStatus.Canceled;

        var veredict = await RunBrokeredOperation(
            transport,
            cancellation => transport.OnStatusQueried = () =>
            {
                if (transport.StatusQueryCount >= 2)
                    cancellation.Cancel();
            });

        Assert.Equal(OperationVeredict.Canceled, veredict);
        Assert.Equal(1, transport.CancelRequestCount);
        Assert.Contains("/v1/package-operations/cancel", transport.RequestedPaths);
    }

    [Fact]
    public async Task CanceledBrokeredOperationHonorsCompletedTerminalStatusWhenProcessWinsTheRace()
    {
        var transport = new ScriptedBrokerTransport();
        transport.StatusScript.Enqueue(BrokerApiOperationStatus.Running);
        // The remote process finishes before the broker-side cancel takes effect.
        transport.StatusAfterCancel = BrokerApiOperationStatus.Completed;
        transport.CompletedExitCode = 0;

        var veredict = await RunBrokeredOperation(
            transport,
            cancellation => transport.OnStatusQueried = () => cancellation.Cancel());

        Assert.Equal(OperationVeredict.Success, veredict);
        Assert.Equal(1, transport.CancelRequestCount);
    }

    [Fact]
    public async Task FailedBrokerCancelRequestStillYieldsCanceledVeredict()
    {
        var transport = new ScriptedBrokerTransport
        {
            FailCancelRequests = true,
        };
        transport.StatusScript.Enqueue(BrokerApiOperationStatus.Running);
        // The broker keeps reporting a non-terminal status, so the bounded
        // confirmation wait times out and the cancellation is honored anyway.
        transport.StatusAfterCancel = BrokerApiOperationStatus.Canceling;

        var veredict = await RunBrokeredOperation(
            transport,
            cancellation => transport.OnStatusQueried = () => cancellation.Cancel());

        Assert.Equal(OperationVeredict.Canceled, veredict);
        Assert.Equal(1, transport.CancelRequestCount);
    }

    [Fact]
    public async Task BrokeredOperationThatNeverReachesTerminalStatusFailsAfterTimeout()
    {
        var transport = new ScriptedBrokerTransport
        {
            // The broker keeps reporting Running forever.
            StatusAfterCancel = BrokerApiOperationStatus.Running,
        };

        var veredict = await RunBrokeredOperation(
            transport,
            operationTimeout: TimeSpan.FromMilliseconds(200));

        Assert.Equal(OperationVeredict.Failure, veredict);
        Assert.Equal(0, transport.CancelRequestCount);
    }

    [Fact]
    public async Task BrokeredOperationConsultsElevationRequirementsAndRequestsElevated()
    {
        var transport = new ScriptedBrokerTransport
        {
            StatusAfterCancel = BrokerApiOperationStatus.Completed,
            CompletedExitCode = 0,
        };

        var result = await RunBrokeredOperationWithOutput(
            transport,
            configureOperationHelper: helper => helper.ElevationRequirementsAction =
                (package, _, _) => package.OverridenOptions.RunAsAdministrator = true);

        Assert.Equal(OperationVeredict.Success, result.Veredict);
        Assert.Equal(
            BrokerApiElevation.Elevated,
            DeserializeExecuteRequest(transport).Client?.RequestedElevation);
        Assert.Contains(result.Output, line => line.Item1.Contains("Elevation: Elevated"));
    }

    [Fact]
    public async Task BrokeredOperationAppliesTheManagerOperationOverrides()
    {
        var transport = new ScriptedBrokerTransport
        {
            StatusAfterCancel = BrokerApiOperationStatus.Completed,
            CompletedExitCode = 0,
        };

        var result = await RunBrokeredOperationWithOutput(
            transport,
            configureOperationHelper: helper => helper.OperationOverridesAction =
                (_, options, _) => options.Architecture = Architecture.x64);

        Assert.Equal(OperationVeredict.Success, result.Veredict);
        Assert.Equal(
            BrokerApiArchitecture.X64,
            DeserializeExecuteRequest(transport).Package.Architecture);
    }

    [Fact]
    public async Task BrokeredOperationRequestsStandardElevationByDefault()
    {
        var transport = new ScriptedBrokerTransport
        {
            StatusAfterCancel = BrokerApiOperationStatus.Completed,
            CompletedExitCode = 0,
        };

        var result = await RunBrokeredOperationWithOutput(transport);

        Assert.Equal(OperationVeredict.Success, result.Veredict);
        Assert.Equal(
            BrokerApiElevation.Standard,
            DeserializeExecuteRequest(transport).Client?.RequestedElevation);
        Assert.Contains(result.Output, line => line.Item1.Contains("Elevation: Standard"));
    }

    [Fact]
    public async Task AManagerThatElevatesItselfIsRefusedWhenElevationIsProhibited()
    {
        bool originalProhibitElevation = Settings.Get(Settings.K.ProhibitElevation);
        Settings.Set(Settings.K.ProhibitElevation, true);
        try
        {
            bool launched = false;
            var manager = new PackageManagerBuilder()
                .WithName($"SelfElevatingManager{Guid.NewGuid():N}")
                .ConfigureCapabilities(capabilities => capabilities with { ElevatesItself = true })
                .ConfigureOperation(helper => helper.ParametersFactory = (_, _, _) =>
                {
                    launched = true;
                    return ["install"];
                })
                .Build();
            var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Tool").Build();
            InitializeLoaders();
            using var operation = new InstallPackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);

            await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Equal(OperationStatus.Failed, operation.Status);
            Assert.False(launched);
            Assert.Contains(
                operation.GetOutput(),
                line => line.Item1.Contains("elevation is prohibited", StringComparison.Ordinal));
        }
        finally
        {
            Settings.Set(Settings.K.ProhibitElevation, originalProhibitElevation);
        }
    }

    [Fact]
    public async Task ProhibitElevationSettingForcesStandardBrokerElevation()
    {
        bool originalProhibitElevation = Settings.Get(Settings.K.ProhibitElevation);
        Settings.Set(Settings.K.ProhibitElevation, true);
        try
        {
            var transport = new ScriptedBrokerTransport
            {
                StatusAfterCancel = BrokerApiOperationStatus.Completed,
                CompletedExitCode = 0,
            };

            var result = await RunBrokeredOperationWithOutput(
                transport,
                configureOperationHelper: helper => helper.ElevationRequirementsAction =
                    (package, _, _) => package.OverridenOptions.RunAsAdministrator = true);

            Assert.Equal(OperationVeredict.Success, result.Veredict);
            Assert.Equal(
                BrokerApiElevation.Standard,
                DeserializeExecuteRequest(transport).Client?.RequestedElevation);
        }
        finally
        {
            Settings.Set(Settings.K.ProhibitElevation, originalProhibitElevation);
        }
    }

    private static BrokerApiPackageRequest DeserializeExecuteRequest(ScriptedBrokerTransport transport)
    {
        Assert.NotNull(transport.LastExecuteRequestBody);
        var request = BrokerSerializer.Deserialize<BrokerApiPackageRequest>(transport.LastExecuteRequestBody);
        Assert.NotNull(request);
        return request;
    }

    [Fact]
    public async Task StreamedEventChannelOutputReachesOperationOutputAndResultParser()
    {
        var transport = new ScriptedBrokerTransport
        {
            StatusAfterCancel = BrokerApiOperationStatus.Completed,
            CompletedExitCode = 0,
        };
        await using var server = new EventChannelPipeServer(async pipe =>
        {
            await pipe.WriteHello();
            await pipe.WriteStdout("hello from broker\n");
            await pipe.WriteStderr("an error line\n");
            // Lines split across frames must be reassembled before being emitted.
            await pipe.WriteStdout("par");
            await pipe.WriteStdout("tial\n");
            // A CR progress line superseded by new text must not be re-emitted when a
            // later bare LF arrives.
            await pipe.WriteStdout("42%\rdone\n\n");
            await pipe.WriteStdout("trailing");
            await pipe.WriteStdoutOverflow(42);
            await pipe.WriteFinish();
        });
        transport.EventChannelPipeName = server.PipeName;

        IReadOnlyList<string>? parsedOutput = null;
        var result = await RunBrokeredOperationWithOutput(
            transport,
            configureOperationHelper: helper =>
            {
                var defaultFactory = helper.ResultFactory;
                helper.ResultFactory = (package, operation, processOutput, returnCode) =>
                {
                    parsedOutput = processOutput;
                    return defaultFactory(package, operation, processOutput, returnCode);
                };
            });

        Assert.Equal(OperationVeredict.Success, result.Veredict);
        Assert.Contains(("hello from broker", LineType.Information), result.Output);
        Assert.Contains(("an error line", LineType.StandardError), result.Output);
        Assert.Contains(("partial", LineType.Information), result.Output);
        Assert.Contains(("done", LineType.Information), result.Output);
        // The superseded "42%" progress text was never promoted to a regular line.
        Assert.DoesNotContain(("42%", LineType.Information), result.Output);
        // The trailing partial line is flushed when the stream finishes.
        Assert.Contains(("trailing", LineType.Information), result.Output);
        Assert.Contains(result.Output, line =>
            line.Item1.Contains("42 bytes") && line.Item2 is LineType.Information);
        // FINISH triggered exactly one final status query; no polling loop ran.
        Assert.Equal(1, transport.StatusQueryCount);
        // The streamed output was fed back to the manager's result parser...
        Assert.NotNull(parsedOutput);
        Assert.Contains("hello from broker", parsedOutput);
        Assert.Contains("an error line", parsedOutput);
        Assert.Contains("partial", parsedOutput);
        // ...but internal informational lines were not: the parser sees only raw
        // process output.
        Assert.DoesNotContain(parsedOutput, line => line.Contains("42 bytes"));
        Assert.DoesNotContain(parsedOutput, line => line.Contains("Devolutions Agent broker"));
    }

    [Fact]
    public async Task StatusUpdatedFrameTriggersStatusQueryAndFinishTriggersFinalStatus()
    {
        var transport = new ScriptedBrokerTransport
        {
            StatusAfterCancel = BrokerApiOperationStatus.Completed,
            CompletedExitCode = 0,
        };
        transport.StatusScript.Enqueue(BrokerApiOperationStatus.Running);
        await using var server = new EventChannelPipeServer(async pipe =>
        {
            await pipe.WriteHello();
            await pipe.WriteStatusUpdated();
            await pipe.WriteFinish();
        });
        transport.EventChannelPipeName = server.PipeName;

        var result = await RunBrokeredOperationWithOutput(transport);

        Assert.Equal(OperationVeredict.Success, result.Veredict);
        // One query for the STATUS_UPDATED hint, one final query after FINISH.
        Assert.Equal(2, transport.StatusQueryCount);
    }

    [Fact]
    public async Task MissingEventChannelFallsBackToStatusPolling()
    {
        var transport = new ScriptedBrokerTransport
        {
            StatusAfterCancel = BrokerApiOperationStatus.Completed,
            CompletedExitCode = 0,
        };
        transport.StatusScript.Enqueue(BrokerApiOperationStatus.Running);
        transport.StatusScript.Enqueue(BrokerApiOperationStatus.Running);

        var veredict = await RunBrokeredOperation(transport);

        Assert.Equal(OperationVeredict.Success, veredict);
        // The polling loop drained the Running statuses before the terminal one.
        Assert.Equal(3, transport.StatusQueryCount);
    }

    [Fact]
    public async Task EventChannelDecodeErrorFallsBackToStatusPolling()
    {
        var transport = new ScriptedBrokerTransport
        {
            StatusAfterCancel = BrokerApiOperationStatus.Completed,
            CompletedExitCode = 0,
        };
        transport.StatusScript.Enqueue(BrokerApiOperationStatus.Running);
        await using var server = new EventChannelPipeServer(async pipe =>
        {
            // Advertise an unsupported protocol major version: a fatal decode error.
            await pipe.WriteHello(major: 2);
        });
        transport.EventChannelPipeName = server.PipeName;

        var result = await RunBrokeredOperationWithOutput(transport);

        Assert.Equal(OperationVeredict.Success, result.Veredict);
        Assert.True(transport.StatusQueryCount >= 2);
        Assert.Contains(result.Output, line => line.Item1.Contains("streaming was interrupted"));
    }

    [Fact]
    public async Task CancelDuringEventChannelStreamingYieldsCanceledVeredict()
    {
        var transport = new ScriptedBrokerTransport();
        var cancelRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.OnCancelRequested = () => cancelRequested.TrySetResult();
        await using var server = new EventChannelPipeServer(async pipe =>
        {
            await pipe.WriteHello();
            await pipe.WriteStdout("streamed-line\n");
            // Hold the channel open until the broker-side cancel request arrives, then
            // emit the output tail and finish, as a real broker would.
            await cancelRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await pipe.WriteStderr("shutting down\n");
            await pipe.WriteStatusUpdated();
            await pipe.WriteFinish();
        });
        transport.EventChannelPipeName = server.PipeName;

        CancellationTokenSource? cancellationSource = null;
        var result = await RunBrokeredOperationWithOutput(
            transport,
            configureCancellation: cancellation => cancellationSource = cancellation,
            onOperationCreated: operation => operation.LogLineAdded += (_, line) =>
            {
                if (line.Item1 == "streamed-line")
                    cancellationSource!.Cancel();
            });

        Assert.Equal(OperationVeredict.Canceled, result.Veredict);
        Assert.Equal(1, transport.CancelRequestCount);
        Assert.Contains("/v1/package-operations/cancel", transport.RequestedPaths);
        Assert.Contains(("streamed-line", LineType.Information), result.Output);
        // Output that arrived while the cancellation was being confirmed is preserved.
        Assert.Contains(("shutting down", LineType.StandardError), result.Output);
    }

    private static IReadOnlyList<AbstractOperation.InnerOperation> GetInnerOperations(
        AbstractOperation operation,
        string fieldName
    )
    {
        var field = typeof(AbstractOperation).GetField(
            fieldName,
            BindingFlags.Instance | BindingFlags.NonPublic
        );

        return Assert.IsAssignableFrom<IReadOnlyList<AbstractOperation.InnerOperation>>(
            field?.GetValue(operation)
        );
    }

    private static IPackage CreatePackage()
    {
        var manager = CreateManager();
        return new PackageBuilder().WithManager(manager).Build();
    }

    private static IPackageManager CreateManager()
    {
        return new PackageManagerBuilder()
            .ConfigureManager(manager =>
            {
                manager.ExecutablePath = "C:\\test-tools\\manager.exe";
                manager.ExecutableArguments = "--test";
            })
            .ConfigureOperation(helper =>
                helper.ParametersFactory = (package, _, operation) =>
                [
                    operation.ToString().ToLowerInvariant(),
                    package.Id,
                ])
            .Build();
    }

    private static void InitializeLoaders()
    {
        _ = new DiscoverablePackagesLoader([]);
        _ = new UpgradablePackagesLoader([]);
        _ = new InstalledPackagesLoader([]);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (condition())
                return;

            await Task.Delay(25);
        }
    }

    private sealed class BrokerProbingInstallPackageOperation : InstallPackageOperation
    {
        public BrokerProbingInstallPackageOperation(
            IPackage package, InstallOptions options, AbstractOperation? prerequisite = null)
            : base(package, options, IgnoreParallelInstalls: true, req: prerequisite) { }

        public Task<OperationVeredict> InvokePerformOperationForTests() => PerformOperation();

        public Task<string?> InvokeRefusalBeforeStartForTests() => RefusalBeforeStartAsync();

        public void PrepareProcessStartInfoForTests() => PrepareProcessStartInfo();

        public IReadOnlyList<InnerOperation> AttemptPreOperationsForTests() => GetAttemptPreOperations();

        public IReadOnlyList<InnerOperation> RunPostOperationsForTests() => GetRunPostOperations();
    }

    private sealed class BrokerProbingUpdatePackageOperation(IPackage package, InstallOptions options, AbstractOperation? req = null)
        : UpdatePackageOperation(package, options, IgnoreParallelInstalls: true, req)
    {
        public Task<string?> InvokeRefusalBeforeStartForTests() => RefusalBeforeStartAsync();

        public bool RunsFixedPostOperationForTests(InnerOperation postOperation) =>
            RunsFixedPostOperation(postOperation);

        public bool RunsFixedPreOperationForTests(InnerOperation preOperation) =>
            RunsFixedPreOperation(preOperation);

        public void ApplyRetryActionForTests(string retryMode) => ApplyRetryAction(retryMode);

        public IReadOnlyList<InnerOperation> AttemptPreOperationsForTests() => GetAttemptPreOperations();

        public OperationVeredict GetProcessVeredictForTests(int returnCode, List<string> output)
            => GetProcessVeredict(returnCode, output).GetAwaiter().GetResult();
    }

    private sealed class FakeBrokerTransport(bool healthy) : IBrokerTransport
    {
        public List<string> RequestedPaths { get; } = [];

        public BrokerTransportKind Kind => BrokerTransportKind.HttpNamedPipe;

        public Task<BrokerTransportResponse> Send(
            BrokerTransportRequest request,
            CancellationToken cancellationToken = default
        )
        {
            RequestedPaths.Add(request.Path);
            if (healthy && request.Path == "/v1/health")
            {
                return Task.FromResult(new BrokerTransportResponse { StatusCode = 200, Body = "{}" });
            }

            throw new BrokerClientException(
                BrokerClientErrorKind.BrokerUnavailable,
                "Simulated broker outage",
                request.Path);
        }

        public void Dispose() { }
    }

    /// <summary>
    /// A scriptable broker transport implementing the full happy-path endpoint surface
    /// (health, capabilities, execute, get-status, cancel) with responses built from the
    /// real Api types via <see cref="BrokerSerializer"/>. Status responses are drained from
    /// <see cref="StatusScript"/>; once a cancel request has been received (or the script
    /// is empty), <see cref="StatusAfterCancel"/> is reported instead.
    /// </summary>
    private sealed class ScriptedBrokerTransport : IBrokerTransport
    {
        private const string OperationId = "test-operation-1";

        public List<string> RequestedPaths { get; } = [];
        public Queue<BrokerApiOperationStatus> StatusScript { get; } = new();
        public BrokerApiOperationStatus StatusAfterCancel { get; set; } = BrokerApiOperationStatus.Canceled;
        public int CompletedExitCode { get; set; }
        public bool FailCancelRequests { get; set; }
        public int StatusQueryCount { get; private set; }
        public int CancelRequestCount { get; private set; }
        public Action? OnStatusQueried { get; set; }
        public Action? OnCancelRequested { get; set; }

        /// <summary>
        /// When set, the execution response advertises a LocalPipe event channel with
        /// this pipe name, and the client is expected to stream operation events from it.
        /// </summary>
        public string? EventChannelPipeName { get; set; }

        /// <summary>
        /// Body of the last /v1/package-operations/execute request, for asserting on
        /// the wire-level request (e.g. the requested elevation).
        /// </summary>
        public string? LastExecuteRequestBody { get; private set; }

        /// <summary>When set, the capabilities endpoint answers with this structured error.</summary>
        public (int StatusCode, BrokerApiErrorCode Code)? CapabilitiesError { get; set; }

        /// <summary>When set, the execute endpoint reports this policy decision without an operation.</summary>
        public BrokerApiDecisionInfo? Denial { get; set; }

        /// <summary>
        /// When set, decides each evaluate and execute request instead of <see cref="Denial"/>:
        /// null allows it.
        /// </summary>
        public Func<BrokerApiPackageRequest, BrokerApiDecisionInfo?>? Decide { get; set; }

        /// <summary>Every request sent to the evaluate endpoint, in order.</summary>
        public List<BrokerApiPackageRequest> EvaluatedRequests { get; } = [];

        private BrokerApiDecisionInfo? _currentDenial;

        public (int StatusCode, BrokerApiErrorCode Code)? EvaluateError { get; set; }

        /// <summary>When set, every request fails as if the broker could not be reached.</summary>
        public bool Unreachable { get; set; }

        /// <summary>When set, the evaluate endpoint throws this instead of answering.</summary>
        public Exception? EvaluateException { get; set; }

        /// <summary>When set, the connection drops while the execute request is being sent.</summary>
        public bool DropConnectionOnExecute { get; set; }

        /// <summary>When set, status queries fail as if the broker could not be reached.</summary>
        public bool FailStatusQueries { get; set; }

        private bool cancelReceived;

        public BrokerTransportKind Kind => BrokerTransportKind.HttpNamedPipe;

        public Task<BrokerTransportResponse> Send(
            BrokerTransportRequest request,
            CancellationToken cancellationToken = default
        )
        {
            RequestedPaths.Add(request.Path);
            if (Unreachable)
                throw new BrokerClientException(BrokerClientErrorKind.BrokerUnavailable, "Simulated broker outage", request.Path);
            if (request.Path == "/v1/package-operations/execute")
            {
                LastExecuteRequestBody = request.Body;
            }

            _currentDenial = Denial;
            if (request.Path is "/v1/package-operations/execute" or "/v1/package-operations/evaluate"
                && request.Body is { } body
                && BrokerSerializer.Deserialize<BrokerApiPackageRequest>(body) is { } packageRequest)
            {
                if (request.Path == "/v1/package-operations/evaluate")
                    EvaluatedRequests.Add(packageRequest);
                if (Decide is not null)
                    _currentDenial = Decide(packageRequest);
            }

            return request.Path switch
            {
                "/v1/health" => Json(BrokerSerializer.Serialize(BuildHealthResponse())),
                "/v1/capabilities" when CapabilitiesError is { } error => Task.FromResult(
                    new BrokerTransportResponse
                    {
                        StatusCode = error.StatusCode,
                        Body = BrokerSerializer.Serialize(new BrokerApiErrorResponse
                        {
                            Code = error.Code,
                            Message = "capabilities refused",
                        }),
                    }),
                "/v1/capabilities" => Json(BrokerSerializer.Serialize(BuildCapabilities())),
                "/v1/package-operations/execute" when DropConnectionOnExecute => throw new BrokerClientException(
                    BrokerClientErrorKind.BrokerUnavailable,
                    "Simulated broker outage",
                    request.Path),
                "/v1/package-operations/execute" => Json(BrokerSerializer.Serialize(BuildExecutionResponse())),
                "/v1/package-operations/evaluate" when EvaluateException is { } evaluateException => throw evaluateException,
                "/v1/package-operations/evaluate" when EvaluateError is { } evaluateError => Task.FromResult(
                    new BrokerTransportResponse
                    {
                        StatusCode = evaluateError.StatusCode,
                        Body = BrokerSerializer.Serialize(new BrokerApiErrorResponse
                        {
                            Code = evaluateError.Code,
                            Message = "evaluation refused",
                        }),
                    }),
                "/v1/package-operations/evaluate" => Json(BrokerSerializer.Serialize(new BrokerApiEvaluationResponse
                {
                    ResponseKind = BrokerApiConstants.EvaluationResponseKind,
                    ResponseVersion = BrokerApiConstants.Version,
                    Decision = _currentDenial ?? new BrokerApiDecisionInfo { Decision = BrokerApiDecision.Allow },
                    WouldExecute = _currentDenial is null,
                })),
                "/v1/package-operations/get-status" => HandleStatusQuery(),
                "/v1/package-operations/cancel" => HandleCancelRequest(),
                _ => throw new BrokerClientException(
                    BrokerClientErrorKind.InvalidRequest,
                    $"Unexpected request path: {request.Path}",
                    request.Path),
            };
        }

        public void Dispose() { }

        private static Task<BrokerTransportResponse> Json(string body) =>
            Task.FromResult(new BrokerTransportResponse { StatusCode = 200, Body = body });

        private Task<BrokerTransportResponse> HandleStatusQuery()
        {
            StatusQueryCount++;
            OnStatusQueried?.Invoke();
            if (FailStatusQueries)
            {
                throw new BrokerClientException(
                    BrokerClientErrorKind.BrokerUnavailable,
                    "Simulated broker outage",
                    "/v1/package-operations/get-status");
            }

            BrokerApiOperationStatus status =
                cancelReceived || StatusScript.Count == 0
                    ? StatusAfterCancel
                    : StatusScript.Dequeue();

            return Json(BrokerSerializer.Serialize(new BrokerApiStatusResponse
            {
                ResponseKind = BrokerApiConstants.StatusResponseKind,
                ResponseVersion = BrokerApiConstants.Version,
                OperationId = OperationId,
                Status = status,
                ExitCode = status is BrokerApiOperationStatus.Completed ? CompletedExitCode : null,
            }));
        }

        private Task<BrokerTransportResponse> HandleCancelRequest()
        {
            CancelRequestCount++;
            if (FailCancelRequests)
            {
                throw new BrokerClientException(
                    BrokerClientErrorKind.BrokerError,
                    "Simulated cancel failure",
                    "/v1/package-operations/cancel");
            }

            cancelReceived = true;
            OnCancelRequested?.Invoke();
            return Json(BrokerSerializer.Serialize(new BrokerApiCancelResponse
            {
                ResponseKind = BrokerApiConstants.CancelResponseKind,
                ResponseVersion = BrokerApiConstants.Version,
                OperationId = OperationId,
                Status = BrokerApiOperationStatus.Canceling,
            }));
        }

        private static BrokerApiHealthResponse BuildHealthResponse() => new()
        {
            ResponseKind = BrokerApiConstants.HealthResponseKind,
            ResponseVersion = BrokerApiConstants.Version,
            Server = new BrokerApiServerContext
            {
                ServerVersion = "0.0.0-tests",
                Transport = BrokerTransportKind.HttpNamedPipe,
            },
            Status = BrokerApiHealthStatus.Ready,
        };

        private static BrokerApiCapabilitiesResponse BuildCapabilities() => new()
        {
            ResponseKind = BrokerApiConstants.CapabilitiesResponseKind,
            ResponseVersion = BrokerApiConstants.Version,
            MaxRequestBodyBytes = 1_000_000,
            Transports = [BrokerTransportKind.HttpNamedPipe],
            Managers =
            [
                new BrokerApiManagerCapability
                {
                    Manager = BrokerApiManagerName.Chocolatey,
                    Operations = [BrokerApiOperation.Install, BrokerApiOperation.Update, BrokerApiOperation.Uninstall],
                    Architectures = [BrokerApiArchitecture.X86, BrokerApiArchitecture.X64],
                    Scopes = [Devolutions.Now.Policy.Api.Scope.User, Devolutions.Now.Policy.Api.Scope.Machine],
                    SupportsCustomParameters = true,
                    SupportsCustomInstallLocation = true,
                    SupportsCaptureOutput = true,
                },
            ],
        };

        private BrokerApiExecutionResponse BuildExecutionResponse()
        {
            if (_currentDenial is { } denial)
            {
                return new()
                {
                    ResponseKind = BrokerApiConstants.ExecutionResponseKind,
                    ResponseVersion = BrokerApiConstants.Version,
                    Decision = denial,
                };
            }

            return new()
            {
                ResponseKind = BrokerApiConstants.ExecutionResponseKind,
                ResponseVersion = BrokerApiConstants.Version,
                Decision = new BrokerApiDecisionInfo { Decision = BrokerApiDecision.Allow },
                Operation = new BrokerApiOperationSubmission
                {
                    OperationId = OperationId,
                    Status = BrokerApiOperationStatus.Starting,
                    SubmittedAt = DateTimeOffset.UtcNow,
                    EventChannel = EventChannelPipeName is null
                        ? null
                        : new BrokerApiEventChannel
                        {
                            Kind = BrokerApiEventChannelKind.LocalPipe,
                            Path = EventChannelPipeName,
                        },
                },
            };
        }
    }

    /// <summary>
    /// Test-side server for the NOW_BROKER per-operation event channel: hosts a named
    /// pipe that <c>BrokerClient.OpenEventChannel</c> connects to, and writes protocol
    /// frames scripted by the test. Frame layout (little-endian):
    /// <c>u32 body_size (excludes 6-byte header) | u16 kind | body</c>.
    /// </summary>
    private sealed class EventChannelPipeServer : IAsyncDisposable
    {
        private const ushort HelloKind = 0x0000;
        private const ushort StatusUpdatedKind = 0x0001;
        private const ushort FinishKind = 0x0002;
        private const ushort StdoutKind = 0x0003;
        private const ushort StderrKind = 0x0004;
        private const ushort StdoutOverflowKind = 0x0005;

        public string PipeName { get; } = $"unigetui-test-events-{Guid.NewGuid():N}";

        private readonly NamedPipeServerStream _pipe;
        private readonly Task _serverTask;

        public EventChannelPipeServer(Func<EventChannelPipeServer, Task> script)
        {
            _pipe = new NamedPipeServerStream(
                PipeName,
                PipeDirection.Out,
                maxNumberOfServerInstances: 1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
            _serverTask = Run(script);
        }

        private async Task Run(Func<EventChannelPipeServer, Task> script)
        {
            await _pipe.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                await script(this);
            }
            catch (IOException)
            {
                // The client may dispose the channel early (e.g. after a decode error).
            }
        }

        public Task WriteHello(ushort major = 1, ushort minor = 0)
        {
            byte[] body = new byte[4];
            BinaryPrimitives.WriteUInt16LittleEndian(body, major);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(2), minor);
            return WriteFrame(HelloKind, body);
        }

        public Task WriteStatusUpdated() => WriteFrame(StatusUpdatedKind, []);

        public Task WriteFinish() => WriteFrame(FinishKind, []);

        public Task WriteStdout(string text) => WriteFrame(StdoutKind, Encoding.UTF8.GetBytes(text));

        public Task WriteStderr(string text) => WriteFrame(StderrKind, Encoding.UTF8.GetBytes(text));

        public Task WriteStdoutOverflow(uint bytesSkipped)
        {
            byte[] body = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(body, bytesSkipped);
            return WriteFrame(StdoutOverflowKind, body);
        }

        private async Task WriteFrame(ushort kind, byte[] body)
        {
            byte[] header = new byte[6];
            BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)body.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), kind);
            await _pipe.WriteAsync(header);
            await _pipe.WriteAsync(body);
            await _pipe.FlushAsync();
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _serverTask.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                // Dispose below unblocks a stuck script.
            }

            await _pipe.DisposeAsync();
        }
    }

    private sealed class InspectableUpdatePackageOperation : UpdatePackageOperation
    {
        public InspectableUpdatePackageOperation(IPackage package, InstallOptions options)
            : base(package, options, IgnoreParallelInstalls: true) { }

        public ProcessStartInfo PrepareProcessStartInfoForTests()
        {
            process.StartInfo.UseShellExecute = false;
            PrepareProcessStartInfo();
            return process.StartInfo;
        }

        public IReadOnlyList<InnerOperation> AttemptPreOperationsForTests() =>
            GetAttemptPreOperations();

        public void ApplyRetryActionForTests(string retryMode) => ApplyRetryAction(retryMode);

        public OperationVeredict GetProcessVeredictForTests(int returnCode, List<string> output) =>
            GetProcessVeredict(returnCode, output).GetAwaiter().GetResult();
    }

    private class InspectableInstallPackageOperation : InstallPackageOperation
    {
        public InspectableInstallPackageOperation(
            IPackage package,
            InstallOptions options,
            bool ignoreParallelInstalls = true,
            AbstractOperation? req = null
        )
            : base(package, options, ignoreParallelInstalls, req) { }

        public void OnRunStartingForTests() => OnRunStarting();

        public ProcessStartInfo PrepareProcessStartInfoForTests()
        {
            InitializeProcessStartInfoDefaults();
            PrepareProcessStartInfo();
            return process.StartInfo;
        }

        private void InitializeProcessStartInfoDefaults()
        {
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardInput = true;
            process.StartInfo.RedirectStandardError = true;
            process.StartInfo.CreateNoWindow = true;
            process.StartInfo.StandardOutputEncoding = System.Text.Encoding.UTF8;
            process.StartInfo.StandardErrorEncoding = System.Text.Encoding.UTF8;
            process.StartInfo.StandardInputEncoding = System.Text.Encoding.UTF8;
            process.StartInfo.WorkingDirectory = Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile
            );
            process.StartInfo.FileName = "lol";
            process.StartInfo.Arguments = "lol";
        }
    }

    private sealed class SimulatedInstallPackageOperation : InspectableInstallPackageOperation
    {
        private readonly OperationVeredict _veredict;

        public SimulatedInstallPackageOperation(
            IPackage package,
            InstallOptions options,
            OperationVeredict veredict
        )
            : base(package, options)
        {
            _veredict = veredict;
        }

        protected override Task<OperationVeredict> PerformOperation()
        {
            return Task.FromResult(_veredict);
        }
    }

    private sealed class SimulatedUpdatePackageOperation : UpdatePackageOperation
    {
        private readonly OperationVeredict _veredict;

        public SimulatedUpdatePackageOperation(
            IPackage package,
            InstallOptions options,
            OperationVeredict veredict
        )
            : base(package, options)
        {
            _veredict = veredict;
        }

        protected override Task<OperationVeredict> PerformOperation()
        {
            return Task.FromResult(_veredict);
        }
    }

    [Fact]
    public async Task UnmetPreconditionIsReportedWithoutTheInternalErrorStackTrace()
    {
        using var operation = new ThrowingStubOperation(
            new OperationPreconditionException("Run UniGetUI as a regular user and try again.")
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Failed, operation.Status);
        var lines = operation.GetOutput().Select(line => line.Item1).ToList();
        Assert.Contains("Run UniGetUI as a regular user and try again.", lines);
        Assert.DoesNotContain("An internal error occurred:", lines);
        Assert.DoesNotContain(lines, line => line.Contains("OperationPreconditionException"));
    }

    [Fact]
    public async Task AnUnexpectedExceptionStillReportsItsStackTrace()
    {
        using var operation = new ThrowingStubOperation(
            new InvalidOperationException("some unexpected failure")
        );

        await operation.MainThread().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(OperationStatus.Failed, operation.Status);
        var lines = operation.GetOutput().Select(line => line.Item1).ToList();
        Assert.Contains(lines, line => line.Contains("InvalidOperationException"));
        Assert.Contains(lines, line => line.TrimStart().StartsWith("at ", StringComparison.Ordinal));
    }

    private sealed class ThrowingStubOperation : AbstractOperation
    {
        private readonly Exception _exception;

        public ThrowingStubOperation(Exception exception)
            : base(queue_enabled: false)
        {
            _exception = exception;
            Metadata.Status = "Throwing stub status";
            Metadata.Title = "Throwing stub title";
            Metadata.OperationInformation = "Throwing stub info";
            Metadata.SuccessTitle = "Throwing stub success";
            Metadata.SuccessMessage = "Throwing stub success";
            Metadata.FailureTitle = "Throwing stub failure";
            Metadata.FailureMessage = "Throwing stub failure";
        }

        protected override void ApplyRetryAction(string retryMode) { }

        protected override Task<OperationVeredict> PerformOperation() => throw _exception;

        public override Task<Uri> GetOperationIcon() => Task.FromResult(new Uri("about:blank"));
    }

    private sealed class CancellationAwareStubOperation : AbstractOperation
    {
        public TaskCompletionSource<bool> PerformStarted { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        public TaskCompletionSource<bool> CancellationObserved { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        public TaskCompletionSource<bool> AllowCleanupToComplete { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public CancellationAwareStubOperation(bool queueEnabled = false)
            : base(queue_enabled: queueEnabled)
        {
            Metadata.Status = "Cancelable stub status";
            Metadata.Title = "Cancelable stub title";
            Metadata.OperationInformation = "Cancelable stub info";
            Metadata.SuccessTitle = "Cancelable stub success";
            Metadata.SuccessMessage = "Cancelable stub success";
            Metadata.FailureTitle = "Cancelable stub failure";
            Metadata.FailureMessage = "Cancelable stub failure";
        }

        protected override void ApplyRetryAction(string retryMode) { }

        protected override async Task<OperationVeredict> PerformOperation()
        {
            PerformStarted.TrySetResult(true);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken);
            }
            catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
            {
                CancellationObserved.TrySetResult(true);
                await AllowCleanupToComplete.Task;
                return OperationVeredict.Canceled;
            }

            return OperationVeredict.Success;
        }

        public override Task<Uri> GetOperationIcon() => Task.FromResult(new Uri("about:blank"));
    }

    private sealed class RetryAwareStubOperation : AbstractOperation
    {
        private int _concurrentRuns;
        private int _maxConcurrentRuns;
        private int _runCount;

        public TaskCompletionSource<bool> FirstRunStarted { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        public TaskCompletionSource<bool> CancellationObserved { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        public TaskCompletionSource<bool> AllowCleanupToComplete { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        public TaskCompletionSource<bool> SecondRunStarted { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public int RunCount => Volatile.Read(ref _runCount);
        public int MaxConcurrentRuns => Volatile.Read(ref _maxConcurrentRuns);

        public RetryAwareStubOperation()
            : base(queue_enabled: false)
        {
            Metadata.Status = "Retryable stub status";
            Metadata.Title = "Retryable stub title";
            Metadata.OperationInformation = "Retryable stub info";
            Metadata.SuccessTitle = "Retryable stub success";
            Metadata.SuccessMessage = "Retryable stub success";
            Metadata.FailureTitle = "Retryable stub failure";
            Metadata.FailureMessage = "Retryable stub failure";
        }

        protected override void ApplyRetryAction(string retryMode) { }

        protected override async Task<OperationVeredict> PerformOperation()
        {
            int concurrentRuns = Interlocked.Increment(ref _concurrentRuns);
            UpdateMaximum(ref _maxConcurrentRuns, concurrentRuns);
            int run = Interlocked.Increment(ref _runCount);
            try
            {
                if (run == 1)
                {
                    FirstRunStarted.TrySetResult(true);
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken);
                    }
                    catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
                    {
                        CancellationObserved.TrySetResult(true);
                        await AllowCleanupToComplete.Task;
                        return OperationVeredict.Canceled;
                    }
                }

                SecondRunStarted.TrySetResult(true);
                return OperationVeredict.Success;
            }
            finally
            {
                Interlocked.Decrement(ref _concurrentRuns);
            }
        }

        private static void UpdateMaximum(ref int target, int value)
        {
            int current;
            do
            {
                current = Volatile.Read(ref target);
                if (current >= value)
                    return;
            } while (Interlocked.CompareExchange(ref target, value, current) != current);
        }

        public override Task<Uri> GetOperationIcon() => Task.FromResult(new Uri("about:blank"));
    }

    private sealed class RepeatedRetryStubOperation : AbstractOperation
    {
        private int _runCount;

        public int RunCount => Volatile.Read(ref _runCount);
        public TaskCompletionSource<bool> ThirdRunStarted { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public RepeatedRetryStubOperation()
            : base(queue_enabled: false)
        {
            Metadata.Status = "Repeated retry stub status";
            Metadata.Title = "Repeated retry stub title";
            Metadata.OperationInformation = "Repeated retry stub info";
            Metadata.SuccessTitle = "Repeated retry stub success";
            Metadata.SuccessMessage = "Repeated retry stub success";
            Metadata.FailureTitle = "Repeated retry stub failure";
            Metadata.FailureMessage = "Repeated retry stub failure";
        }

        protected override void ApplyRetryAction(string retryMode) { }

        protected override Task<OperationVeredict> PerformOperation()
        {
            if (Interlocked.Increment(ref _runCount) == 3)
                ThirdRunStarted.TrySetResult(true);
            return Task.FromResult(OperationVeredict.Failure);
        }

        public override Task<Uri> GetOperationIcon() => Task.FromResult(new Uri("about:blank"));
    }

    private sealed class InvalidMetadataStubOperation : AbstractOperation
    {
        public InvalidMetadataStubOperation()
            : base(queue_enabled: false) { }

        protected override void ApplyRetryAction(string retryMode) { }

        protected override Task<OperationVeredict> PerformOperation()
            => Task.FromResult(OperationVeredict.Success);

        public override Task<Uri> GetOperationIcon() => Task.FromResult(new Uri("about:blank"));
    }

    private sealed class ThrowingRetryStubOperation : AbstractOperation
    {
        private int _runCount;

        public int RunCount => Volatile.Read(ref _runCount);
        public TaskCompletionSource<bool> SecondRunStarted { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public ThrowingRetryStubOperation()
            : base(queue_enabled: false)
        {
            Metadata.Status = "Throwing retry stub status";
            Metadata.Title = "Throwing retry stub title";
            Metadata.OperationInformation = "Throwing retry stub info";
            Metadata.SuccessTitle = "Throwing retry stub success";
            Metadata.SuccessMessage = "Throwing retry stub success";
            Metadata.FailureTitle = "Throwing retry stub failure";
            Metadata.FailureMessage = "Throwing retry stub failure";
        }

        protected override void ApplyRetryAction(string retryMode)
        {
            if (retryMode == "InvalidRetryMode")
                throw new InvalidOperationException("Invalid retry mode");
        }

        protected override Task<OperationVeredict> PerformOperation()
        {
            if (Interlocked.Increment(ref _runCount) == 2)
                SecondRunStarted.TrySetResult(true);
            return Task.FromResult(OperationVeredict.Failure);
        }

        public override Task<Uri> GetOperationIcon() => Task.FromResult(new Uri("about:blank"));
    }

    private sealed class LoggingStubOperation : AbstractOperation
    {
        public LoggingStubOperation()
            : base(queue_enabled: false) { }

        public void EmitLine(string line, LineType type) => Line(line, type);

        public IReadOnlyList<(string, LineType)> RawOutputForTests() => GetRawOutput();

        protected override void ApplyRetryAction(string retryMode) { }

        protected override Task<OperationVeredict> PerformOperation()
            => Task.FromResult(OperationVeredict.Success);

        public override Task<Uri> GetOperationIcon() => Task.FromResult(new Uri("about:blank"));
    }

    private sealed class StubOperation : AbstractOperation
    {
        public StubOperation()
            : base(queue_enabled: false)
        {
            Metadata.Status = "Stub status";
            Metadata.Title = "Stub title";
            Metadata.OperationInformation = "Stub info";
            Metadata.SuccessTitle = "Stub success";
            Metadata.SuccessMessage = "Stub success";
            Metadata.FailureTitle = "Stub failure";
            Metadata.FailureMessage = "Stub failure";
        }

        protected override void ApplyRetryAction(string retryMode) { }

        protected override Task<OperationVeredict> PerformOperation()
        {
            return Task.FromResult(OperationVeredict.Success);
        }

        public override Task<Uri> GetOperationIcon()
        {
            return Task.FromResult(new Uri("about:blank"));
        }
    }
}
