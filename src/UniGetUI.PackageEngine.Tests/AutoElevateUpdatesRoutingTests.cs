using Devolutions.Now.Policy.Api;
using Devolutions.Now.Policy.Client;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine.AgentBroker;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.ManagerClasses.Manager;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Structs;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;
using UniGetUI.PackageEngine.Tests.Infrastructure.Fakes;
using BrokerApiArchitecture = Devolutions.Now.Policy.Api.Architecture;
using BrokerApiConstants = Devolutions.Now.Policy.Api.BrokerApi;
using BrokerApiDecision = Devolutions.Now.Policy.Api.Decision;
using BrokerApiDecisionInfo = Devolutions.Now.Policy.Api.DecisionInfo;
using BrokerApiExecutionResponse = Devolutions.Now.Policy.Api.ExecutionResponse;
using BrokerApiHealthResponse = Devolutions.Now.Policy.Api.HealthResponse;
using BrokerApiHealthStatus = Devolutions.Now.Policy.Api.HealthStatus;
using BrokerApiManagerCapability = Devolutions.Now.Policy.Api.ManagerCapability;
using BrokerApiManagerName = Devolutions.Now.Policy.Api.ManagerName;
using BrokerApiOperation = Devolutions.Now.Policy.Api.Operation;
using BrokerApiOperationStatus = Devolutions.Now.Policy.Api.OperationStatus;
using BrokerApiOperationSubmission = Devolutions.Now.Policy.Api.OperationSubmission;
using BrokerApiServerContext = Devolutions.Now.Policy.Api.ServerContext;
using BrokerApiStatusResponse = Devolutions.Now.Policy.Api.StatusResponse;
using BrokerTransportKind = Devolutions.Now.Policy.Api.Transport;

namespace UniGetUI.PackageEngine.Tests;

[Collection(nameof(OperationOrchestrationTestCollection))]
public sealed class AutoElevateUpdatesRoutingTests
{
    [Fact]
    public async Task ElevatedUpdateRoutesToBrokerAndCallsApplyElevationRequirementsFirst()
    {
        using var scope = new BrokerSettingsScope(useAgentBroker: false, useAgentBrokerForUpdates: true);
        int applyElevationCalls = 0;
        var transport = new RecordingUpdateBrokerTransport(allowDecision: true);
        PackageOperation.BrokerTransportFactory = () => transport;

        var manager = new PackageManagerBuilder()
            .WithName("Winget")
            .ConfigureOperation(helper =>
            {
                helper.ElevationRequirementsAction = (pkg, _, _) =>
                {
                    applyElevationCalls++;
                    pkg.OverridenOptions.RunAsAdministrator = true;
                };
            })
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.App")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();

        using var operation = new InspectableUpdateOp(package, new InstallOptions());
        OperationVeredict veredict = await operation.InvokePerformOperationForTests();

        Assert.Equal(OperationVeredict.Success, veredict);
        Assert.Equal(1, applyElevationCalls);
        Assert.Contains("/v1/package-operations/execute", transport.RequestedPaths);
        Assert.True(operation.WillRunElevated);
    }

    [Fact]
    public async Task MachineScopeUpdateRoutesToBrokerElevatedEvenWithoutExplicitAdminFlag()
    {
        using var scope = new BrokerSettingsScope(useAgentBroker: false, useAgentBrokerForUpdates: true);
        var transport = new RecordingUpdateBrokerTransport(allowDecision: true);
        PackageOperation.BrokerTransportFactory = () => transport;

        var manager = new PackageManagerBuilder().WithName("PowerShell7").Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.Module")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        package.OverridenOptions = new OverridenInstallationOptions(PackageScope.Machine);

        using var operation = new InspectableUpdateOp(package, new InstallOptions());
        OperationVeredict veredict = await operation.InvokePerformOperationForTests();

        Assert.Equal(OperationVeredict.Success, veredict);
        Assert.Contains("/v1/package-operations/execute", transport.RequestedPaths);
        Assert.True(operation.WillRunElevated);
    }

    [Fact]
    public async Task PolicyDenyOnBrokeredUpdateFailsClosedWithoutLocalFallback()
    {
        using var scope = new BrokerSettingsScope(useAgentBroker: false, useAgentBrokerForUpdates: true);
        bool localExecuted = false;
        var transport = new RecordingUpdateBrokerTransport(allowDecision: false);
        PackageOperation.BrokerTransportFactory = () => transport;

        var manager = new PackageManagerBuilder()
            .WithName("Chocolatey")
            .ConfigureOperation(helper =>
            {
                helper.ParametersFactory = (_, _, _) =>
                {
                    localExecuted = true;
                    return ["upgrade", "contoso"];
                };
            })
            .Build();
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("contoso")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();

        using var operation = new InspectableUpdateOp(
            package,
            new InstallOptions { RunAsAdministrator = true });
        OperationVeredict veredict = await operation.InvokePerformOperationForTests();

        Assert.Equal(OperationVeredict.Failure, veredict);
        Assert.Contains("/v1/package-operations/execute", transport.RequestedPaths);
        Assert.False(localExecuted);
    }

    [Theory]
    [InlineData(OperationType.Install)]
    [InlineData(OperationType.Uninstall)]
    public async Task InstallAndUninstallStayOnLocalPathUnderUseAgentBrokerForUpdates(
        OperationType role)
    {
        using var scope = new BrokerSettingsScope(useAgentBroker: false, useAgentBrokerForUpdates: true);
        bool brokerContacted = false;
        bool managedLocalRan = false;
        PackageOperation.BrokerTransportFactory = () =>
        {
            brokerContacted = true;
            throw new InvalidOperationException("Broker must not be contacted for Install or Uninstall");
        };

        var manager = new LocalManagedTestManager("Winget", () => managedLocalRan = true);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.App")
            .WithVersion("1.0.0")
            .Build();
        var options = new InstallOptions { RunAsAdministrator = true };

        OperationVeredict veredict;
        if (role is OperationType.Install)
        {
            using var op = new InspectableInstallOp(package, options);
            veredict = await op.InvokePerformOperationForTests();
        }
        else
        {
            using var op = new InspectableUninstallOp(package, options);
            veredict = await op.InvokePerformOperationForTests();
        }

        Assert.Equal(OperationVeredict.Success, veredict);
        Assert.False(brokerContacted);
        Assert.True(managedLocalRan);
    }

    [Fact]
    public async Task NonElevatedUpdateStaysOnLocalPathUnderUseAgentBrokerForUpdates()
    {
        using var scope = new BrokerSettingsScope(useAgentBroker: false, useAgentBrokerForUpdates: true);
        bool brokerContacted = false;
        bool managedLocalRan = false;
        PackageOperation.BrokerTransportFactory = () =>
        {
            brokerContacted = true;
            throw new InvalidOperationException("Broker must not be contacted for non-elevated updates");
        };

        var manager = new LocalManagedTestManager("Winget", () => managedLocalRan = true);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.UserApp")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        package.OverridenOptions = new OverridenInstallationOptions(PackageScope.User);

        using var operation = new InspectableUpdateOp(package, new InstallOptions());
        OperationVeredict veredict = await operation.InvokePerformOperationForTests();

        Assert.Equal(OperationVeredict.Success, veredict);
        Assert.False(brokerContacted);
        Assert.True(managedLocalRan);
    }

    [Theory]
    [InlineData("Bun")]
    [InlineData("Cargo")]
    [InlineData("Npm")]
    [InlineData("Pip")]
    [InlineData("Scoop")]
    [InlineData("vcpkg")]
    public async Task UserOnlyManagersStayOnLocalPathUnderUseAgentBrokerForUpdates(
        string managerName)
    {
        using var scope = new BrokerSettingsScope(useAgentBroker: false, useAgentBrokerForUpdates: true);
        bool brokerContacted = false;
        bool managedLocalRan = false;
        PackageOperation.BrokerTransportFactory = () =>
        {
            brokerContacted = true;
            throw new InvalidOperationException($"Broker must not be contacted for {managerName}");
        };

        var manager = new LocalManagedTestManager(managerName, () => managedLocalRan = true);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("contoso-pkg")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();

        using var operation = new InspectableUpdateOp(
            package,
            new InstallOptions { RunAsAdministrator = true });
        OperationVeredict veredict = await operation.InvokePerformOperationForTests();

        Assert.Equal(OperationVeredict.Success, veredict);
        Assert.False(brokerContacted);
        Assert.True(managedLocalRan);
    }

    [Fact]
    public async Task ReinstallOnUpdateRunsLocallyUnderUseAgentBrokerForUpdates()
    {
        using var scope = new BrokerSettingsScope(useAgentBroker: false, useAgentBrokerForUpdates: true);
        bool brokerContacted = false;
        int localStepsRan = 0;
        PackageOperation.BrokerTransportFactory = () =>
        {
            brokerContacted = true;
            throw new InvalidOperationException("Broker must not be contacted for reinstall-on-update");
        };

        var manager = new LocalManagedTestManager("Winget", () => localStepsRan++);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("Contoso.ReinstallApp")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        var options = new InstallOptions
        {
            RunAsAdministrator = true,
            UninstallBeforeUpdate = true,
        };

        Assert.True(PackageOperation.SupportsUninstallBeforeUpdate(package));

        using var operation = new InspectableUpdateOp(package, options);
        var preOps = operation.AttemptPreOperationsForTests();
        Assert.Single(preOps);
        var uninstallStep = Assert.IsType<UninstallPackageOperation>(preOps[0].Operation);
        Assert.True(uninstallStep.IsReinstallStep);

        // Both the uninstall reinstall step and the reinstall-as-install main step stay local.
        OperationVeredict mainVeredict = await operation.InvokePerformOperationForTests();

        Assert.Equal(OperationVeredict.Success, mainVeredict);
        Assert.False(brokerContacted);
        Assert.Equal(1, localStepsRan);
    }

    [Fact]
    public async Task GlobalDotNetToolWithoutAdminFlagStaysLocalUnderUseAgentBrokerForUpdates()
    {
        using var scope = new BrokerSettingsScope(useAgentBroker: false, useAgentBrokerForUpdates: true);
        bool brokerContacted = false;
        bool managedLocalRan = false;
        PackageOperation.BrokerTransportFactory = () =>
        {
            brokerContacted = true;
            throw new InvalidOperationException("Non-elevated global dotnet tool must not route to broker");
        };

        var manager = new LocalManagedTestManager(".NET Tool", () => managedLocalRan = true);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("contoso.tool")
            .WithVersion("1.0.0")
            .WithNewVersion("2.0.0")
            .Build();
        package.OverridenOptions = new OverridenInstallationOptions(PackageScope.Global);

        using var operation = new InspectableUpdateOp(package, new InstallOptions());
        OperationVeredict veredict = await operation.InvokePerformOperationForTests();

        Assert.Equal(OperationVeredict.Success, veredict);
        Assert.False(brokerContacted);
        Assert.True(managedLocalRan);
    }

    [Fact]
    public void StrictUseAgentBrokerBehaviorRemainsUnchangedForInstallsAndUserManagers()
    {
        using var scope = new BrokerSettingsScope(useAgentBroker: true, useAgentBrokerForUpdates: false);
        var npmManager = new PackageManagerBuilder().WithName("Npm").Build();
        var package = new PackageBuilder()
            .WithManager(npmManager)
            .WithId("contoso")
            .WithVersion("1.0.0")
            .Build();

        Assert.True(BrokerRequestBuilder.IsBrokerEligible(package, new InstallOptions(), OperationType.Install));
        Assert.True(BrokerRequestBuilder.IsBrokerEligible(package, new InstallOptions(), OperationType.Uninstall));
        Assert.False(PackageOperation.SupportsUninstallBeforeUpdate(package));
    }

    private sealed class LocalManagedTestManager : PackageManager
    {
        public LocalManagedTestManager(string name, Action onRun)
        {
            Capabilities = new ManagerCapabilities
            {
                CanRunAsAdmin = true,
                CanUninstall = true,
                CanReinstallOnUpdate = true,
                SupportsCustomScopes = true,
                SupportsCustomVersions = true,
            };
            Properties = new ManagerProperties
            {
                Name = name,
                DisplayName = name,
                DefaultSource = new ManagerSource(this, "default", new Uri("https://example.invalid")),
                ExecutableFriendlyName = name.ToLowerInvariant(),
            };
            SourcesHelper = new NullSourceHelper();
            DetailsHelper = new NullPkgDetailsHelper();
            OperationHelper = new RecordingManagedOperationHelper(this, onRun);
            Status = new()
            {
                Found = true,
                ExecutablePath = "C:\\test-tools\\fake.exe",
                Version = "1.0.0",
            };
        }

        protected override IReadOnlyList<Package> FindPackages_UnSafe(string query) => [];
        protected override IReadOnlyList<Package> GetAvailableUpdates_UnSafe() => [];
        protected override IReadOnlyList<Package> GetInstalledPackages_UnSafe() => [];
        public override IReadOnlyList<string> FindCandidateExecutableFiles() => [];
        protected override void _loadManagerExecutableFile(out bool found, out string path, out string callArguments)
        {
            found = true;
            path = "C:\\test-tools\\fake.exe";
            callArguments = "";
        }
        protected override void _loadManagerVersion(out string version) => version = "1.0.0";
    }

    private sealed class RecordingManagedOperationHelper(
        IPackageManager manager,
        Action onRun)
        : BasePkgOperationHelper(manager), IManagedPackageOperationHelper
    {
        protected override IReadOnlyList<string> _getOperationParameters(
            IPackage package,
            InstallOptions options,
            OperationType operation) => [];

        protected override OperationVeredict _getOperationResult(
            IPackage package,
            OperationType operation,
            IReadOnlyList<string> processOutput,
            int returnCode) => OperationVeredict.Success;

        public Task<OperationVeredict?> TryPerformAsync(
            IPackage package,
            InstallOptions options,
            OperationType operation,
            Action<string> reportLine,
            Action<OperationProgress> reportProgress,
            CancellationToken cancellationToken)
        {
            onRun();
            return Task.FromResult<OperationVeredict?>(OperationVeredict.Success);
        }
    }

    private sealed class InspectableInstallOp(IPackage package, InstallOptions options)
        : InstallPackageOperation(package, options, IgnoreParallelInstalls: true)
    {
        public Task<OperationVeredict> InvokePerformOperationForTests() => PerformOperation();
    }

    private sealed class InspectableUpdateOp(IPackage package, InstallOptions options)
        : UpdatePackageOperation(package, options, IgnoreParallelInstalls: true)
    {
        public Task<OperationVeredict> InvokePerformOperationForTests() => PerformOperation();
        public IReadOnlyList<InnerOperation> AttemptPreOperationsForTests() => GetAttemptPreOperations();
    }

    private sealed class InspectableUninstallOp(IPackage package, InstallOptions options)
        : UninstallPackageOperation(package, options, IgnoreParallelInstalls: true)
    {
        public Task<OperationVeredict> InvokePerformOperationForTests() => PerformOperation();
    }

    private sealed class BrokerSettingsScope : IDisposable
    {
        private readonly bool _origUseBroker = Settings.Get(Settings.K.UseAgentBroker);
        private readonly bool _origUseBrokerForUpdates = Settings.Get(Settings.K.UseAgentBrokerForUpdates);
        private readonly bool _origProhibitElevation = Settings.Get(Settings.K.ProhibitElevation);
        private readonly Func<IBrokerTransport>? _origTransportFactory = PackageOperation.BrokerTransportFactory;
        private readonly int _origPollInterval = PackageOperation.BrokerStatusPollIntervalMs;

        public BrokerSettingsScope(bool useAgentBroker, bool useAgentBrokerForUpdates, bool prohibitElevation = false)
        {
            Settings.Set(Settings.K.UseAgentBroker, useAgentBroker);
            Settings.Set(Settings.K.UseAgentBrokerForUpdates, useAgentBrokerForUpdates);
            Settings.Set(Settings.K.ProhibitElevation, prohibitElevation);
            PackageOperation.BrokerStatusPollIntervalMs = 5;
        }

        public void Dispose()
        {
            PackageOperation.BrokerTransportFactory = _origTransportFactory;
            PackageOperation.BrokerStatusPollIntervalMs = _origPollInterval;
            Settings.Set(Settings.K.UseAgentBroker, _origUseBroker);
            Settings.Set(Settings.K.UseAgentBrokerForUpdates, _origUseBrokerForUpdates);
            Settings.Set(Settings.K.ProhibitElevation, _origProhibitElevation);
        }
    }

    private sealed class RecordingUpdateBrokerTransport(bool allowDecision) : IBrokerTransport
    {
        public List<string> RequestedPaths { get; } = [];
        public BrokerTransportKind Kind => BrokerTransportKind.HttpNamedPipe;

        public Task<BrokerTransportResponse> Send(
            BrokerTransportRequest request,
            CancellationToken cancellationToken)
        {
            RequestedPaths.Add(request.Path);
            var server = new BrokerApiServerContext
            {
                ServerVersion = "2026.11-test",
                Transport = BrokerTransportKind.HttpNamedPipe,
            };

            if (request.Path.Contains("/health", StringComparison.Ordinal))
            {
                return Task.FromResult(new BrokerTransportResponse
                {
                    StatusCode = 200,
                    Body = BrokerSerializer.Serialize(new BrokerApiHealthResponse
                    {
                        ResponseKind = BrokerApiConstants.HealthResponseKind,
                        ResponseVersion = BrokerApiConstants.Version,
                        Status = BrokerApiHealthStatus.Ready,
                        Server = server,
                    }),
                });
            }

            if (request.Path.Contains("/capabilities", StringComparison.Ordinal))
            {
                return Task.FromResult(new BrokerTransportResponse
                {
                    StatusCode = 200,
                    Body = BrokerSerializer.Serialize(new CapabilitiesResponse
                    {
                        ResponseKind = BrokerApiConstants.CapabilitiesResponseKind,
                        ResponseVersion = BrokerApiConstants.Version,
                        MaxRequestBodyBytes = 1_000_000,
                        Transports = [BrokerTransportKind.HttpNamedPipe],
                        Server = server,
                        Managers =
                        [
                            new BrokerApiManagerCapability
                            {
                                Manager = BrokerApiManagerName.Winget,
                                Operations = [BrokerApiOperation.Install, BrokerApiOperation.Update, BrokerApiOperation.Uninstall],
                                Scopes = [Scope.User, Scope.Machine],
                                Architectures = [BrokerApiArchitecture.X64],
                                SupportsCaptureOutput = true,
                            },
                            new BrokerApiManagerCapability
                            {
                                Manager = BrokerApiManagerName.Chocolatey,
                                Operations = [BrokerApiOperation.Install, BrokerApiOperation.Update, BrokerApiOperation.Uninstall],
                                Scopes = [Scope.Machine],
                                Architectures = [BrokerApiArchitecture.X64],
                                SupportsCaptureOutput = true,
                            },
                            new BrokerApiManagerCapability
                            {
                                Manager = BrokerApiManagerName.PowerShell7,
                                Operations = [BrokerApiOperation.Install, BrokerApiOperation.Update, BrokerApiOperation.Uninstall],
                                Scopes = [Scope.User, Scope.Machine],
                                Architectures = [BrokerApiArchitecture.X64],
                                SupportsCaptureOutput = true,
                            },
                        ],
                    }),
                });
            }

            if (request.Path.Contains("/execute", StringComparison.Ordinal))
            {
                return Task.FromResult(new BrokerTransportResponse
                {
                    StatusCode = 200,
                    Body = BrokerSerializer.Serialize(new BrokerApiExecutionResponse
                    {
                        ResponseKind = BrokerApiConstants.ExecutionResponseKind,
                        ResponseVersion = BrokerApiConstants.Version,
                        RequestId = "req-1",
                        Server = server,
                        Decision = new BrokerApiDecisionInfo
                        {
                            Decision = allowDecision ? BrokerApiDecision.Allow : BrokerApiDecision.Deny,
                            RuleId = allowDecision ? "unigetui.auto-elevate-updates.winget" : "explicit-deny",
                            Reason = allowDecision ? "Allowed by test" : "Denied by policy",
                        },
                        Operation = allowDecision
                            ? new BrokerApiOperationSubmission
                            {
                                OperationId = "op-1",
                                Status = BrokerApiOperationStatus.Starting,
                                SubmittedAt = DateTimeOffset.UtcNow,
                            }
                            : null,
                    }),
                });
            }

            if (request.Path.Contains("/get-status", StringComparison.Ordinal))
            {
                return Task.FromResult(new BrokerTransportResponse
                {
                    StatusCode = 200,
                    Body = BrokerSerializer.Serialize(new BrokerApiStatusResponse
                    {
                        ResponseKind = BrokerApiConstants.StatusResponseKind,
                        ResponseVersion = BrokerApiConstants.Version,
                        OperationId = "op-1",
                        Status = BrokerApiOperationStatus.Completed,
                        ExitCode = 0,
                        Server = server,
                    }),
                });
            }

            throw new InvalidOperationException($"Unexpected broker path: {request.Path}");
        }

        public void Dispose() { }
    }
}
