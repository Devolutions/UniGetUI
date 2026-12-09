using System.Text.Json;
using Devolutions.Now.Policy.Api;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages.PolicyEditor;
using UniGetUI.PackageEngine.AgentBroker.PolicyManagement;
using UniGetUI.PackageEngine.AgentBroker.PolicyWriteElevation;

namespace UniGetUI.Tests.PolicyEditor;

public class PolicyEditorProductionAdaptersTests
{
    [Fact]
    public async Task WriteAsync_CommittedTokenMatchesRefresh_ReturnsAuthoritativeSuccess()
    {
        PolicyManagementSnapshot management = PolicyEditorTestFixtures.BuildActiveManagement(
            PolicyEditorTestFixtures.BuildDocument(),
            "committed-token");
        var service = new FakeManagementService(
            new(BrokerPolicyManagementStatus.Retrieved, management));
        var client = new WindowsPolicyEditorWriteClient(
            new FakeElevator(request => new(
                PolicyElevationOutcome.Replaced,
                request,
                CommittedStoreToken: "committed-token")),
            service);

        PolicyWriteOutcome outcome = await client.WriteAsync(BuildRequest(), CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.False(outcome.SavedThenSuperseded);
        Assert.Same(management.Policy, outcome.Response!.Policy);
        Assert.Same(management, outcome.Response.Management);
        Assert.Equal(1, service.ManagementCallCount);
    }

    [Fact]
    public async Task WriteAsync_CommittedTokenDiffersFromRefresh_ReportsSavedThenSuperseded()
    {
        PolicyManagementSnapshot management = PolicyEditorTestFixtures.BuildActiveManagement(
            PolicyEditorTestFixtures.BuildDocument(),
            "newer-token");
        var client = new WindowsPolicyEditorWriteClient(
            new FakeElevator(request => new(
                PolicyElevationOutcome.Replaced,
                request,
                CommittedStoreToken: "committed-token")),
            new FakeManagementService(
                new(BrokerPolicyManagementStatus.Retrieved, management)));

        PolicyWriteOutcome outcome = await client.WriteAsync(BuildRequest(), CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.True(outcome.SavedThenSuperseded);
        Assert.Equal("newer-token", outcome.Response!.Management.StoreToken);
    }

    [Fact]
    public async Task ValidateAsync_BusyBroker_ReportsBrokerBusy()
    {
        var client = new BrokerPolicyEditorValidationClient(new FakeManagementService(
            new(BrokerPolicyManagementStatus.AgentUnavailable),
            new(BrokerPolicyValidationStatus.Busy)));

        PolicyEditorValidationOutcome outcome =
            await client.ValidateAsync(JsonDocument.Parse("{}").RootElement, CancellationToken.None);

        Assert.Null(outcome.Validation);
        Assert.Equal(ErrorCode.BrokerBusy, outcome.ErrorCode);
    }

    [Fact]
    public async Task ValidateAsync_UnverifiedBroker_ReportsWhyNothingWasSent()
    {
        var client = new BrokerPolicyEditorValidationClient(new FakeManagementService(
            new(BrokerPolicyManagementStatus.AgentUnavailable),
            new(BrokerPolicyValidationStatus.ServerNotVerified)));

        PolicyEditorValidationOutcome outcome =
            await client.ValidateAsync(JsonDocument.Parse("{}").RootElement, CancellationToken.None);

        Assert.Null(outcome.Validation);
        Assert.Null(outcome.ErrorCode);
        Assert.Equal("ServerVerificationFailed", outcome.DiagnosticCode);
    }

    [Theory]
    [InlineData(BrokerPolicyManagementStatus.AgentUnavailable)]
    [InlineData(BrokerPolicyManagementStatus.InvalidResponse)]
    public async Task WriteAsync_CommittedButRefreshUnavailable_ReturnsUnknown(
        BrokerPolicyManagementStatus refreshStatus)
    {
        var client = new WindowsPolicyEditorWriteClient(
            new FakeElevator(request => new(
                PolicyElevationOutcome.Replaced,
                request,
                CommittedStoreToken: "committed-token")),
            new FakeManagementService(new(refreshStatus)));

        PolicyWriteOutcome outcome = await client.WriteAsync(BuildRequest(), CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal(PolicyWriteFailureKind.WriteResultUnknown, outcome.FailureKind);
        Assert.Equal(
            PolicyWriteDiagnosticCodes.PostCommitRefreshUnavailable,
            outcome.DiagnosticCode);
    }

    [Fact]
    public async Task WriteAsync_CommittedButRefreshHangs_TimesOutAsUnknown()
    {
        var service = new NonCancellableBlockingManagementService();
        var client = new WindowsPolicyEditorWriteClient(
            new FakeElevator(request => new(
                PolicyElevationOutcome.Replaced,
                request,
                CommittedStoreToken: "committed-token")),
            service,
            TimeSpan.FromMilliseconds(10));

        PolicyWriteOutcome outcome = await client
            .WriteAsync(BuildRequest(), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(outcome.Succeeded);
        Assert.Equal(PolicyWriteFailureKind.WriteResultUnknown, outcome.FailureKind);
        Assert.Equal(
            PolicyWriteDiagnosticCodes.PostCommitRefreshTimeout,
            outcome.DiagnosticCode);
    }

    [Theory]
    [InlineData("BrokerUnavailable")]
    [InlineData("Timeout")]
    [InlineData("EmptyResponse")]
    [InlineData("InvalidResponse")]
    public async Task WriteAsync_UnknownResultPreservesSafeBrokerDiagnostic(
        string brokerErrorCode)
    {
        var client = new WindowsPolicyEditorWriteClient(
            new FakeElevator(request => new(
                PolicyElevationOutcome.WriteResultUnknown,
                request,
                ErrorMessage: "safe helper detail",
                HelperExitCode: 0,
                BrokerStatusCode: null,
                BrokerErrorCode: brokerErrorCode)),
            new FakeManagementService(new(BrokerPolicyManagementStatus.AgentUnavailable)));

        PolicyWriteOutcome outcome = await client.WriteAsync(
            BuildRequest(),
            CancellationToken.None);

        Assert.Equal(PolicyWriteFailureKind.WriteResultUnknown, outcome.FailureKind);
        Assert.Equal(brokerErrorCode, outcome.DiagnosticCode);
    }

    [Theory]
    [InlineData(PolicyElevationManagementState.Active, "policy-id", PolicyReplacementOperation.Update)]
    [InlineData(PolicyElevationManagementState.Active, "different-id", PolicyReplacementOperation.ReplaceIdentity)]
    [InlineData(PolicyElevationManagementState.Missing, null, PolicyReplacementOperation.Create)]
    public async Task WriteAsync_StaleAcknowledgement_ReconstructsExactRetryDecision(
        PolicyElevationManagementState state,
        string? activePolicyId,
        PolicyReplacementOperation expectedOperation)
    {
        var client = new WindowsPolicyEditorWriteClient(
            new FakeElevator(request => new(
                PolicyElevationOutcome.BrokerRejected,
                request,
                BrokerErrorCode: nameof(ErrorCode.StalePolicyStoreToken),
                ConflictStoreToken: "conflict-token",
                ConflictState: state,
                ConflictPolicyId: activePolicyId)),
            new FakeManagementService(new(BrokerPolicyManagementStatus.AgentUnavailable)));

        PolicyWriteOutcome outcome = await client.WriteAsync(BuildRequest(), CancellationToken.None);

        Assert.Equal(PolicyWriteFailureKind.BrokerRejected, outcome.FailureKind);
        Assert.Equal(ErrorCode.StalePolicyStoreToken, outcome.Error!.Code);
        Assert.NotNull(outcome.ConflictDecision);
        Assert.Equal("conflict-token", outcome.ConflictDecision!.Token);
        Assert.Equal(expectedOperation, outcome.ConflictDecision.Operation);
        Assert.Equal(activePolicyId, outcome.ConflictDecision.ActivePolicyId);
    }

    [Fact]
    public async Task WriteAsync_StaleInvalidStateDoesNotCreateRepairRetry()
    {
        var client = new WindowsPolicyEditorWriteClient(
            new FakeElevator(request => new(
                PolicyElevationOutcome.BrokerRejected,
                request,
                BrokerErrorCode: nameof(ErrorCode.StalePolicyStoreToken),
                ConflictStoreToken: "conflict-token",
                ConflictState: PolicyElevationManagementState.Invalid)),
            new FakeManagementService(new(BrokerPolicyManagementStatus.AgentUnavailable)));

        PolicyWriteOutcome outcome = await client.WriteAsync(BuildRequest(), CancellationToken.None);

        Assert.Equal(PolicyWriteFailureKind.BrokerRejected, outcome.FailureKind);
        Assert.Equal(ErrorCode.StalePolicyStoreToken, outcome.Error!.Code);
        Assert.Null(outcome.ConflictDecision);
    }

    [Fact]
    public async Task WriteAsync_SharedRepairOperationCannotReachElevatedHelper()
    {
        int elevatorCalls = 0;
        var client = new WindowsPolicyEditorWriteClient(
            new FakeElevator(request =>
            {
                elevatorCalls++;
                return new PolicyElevationResult(
                    PolicyElevationOutcome.Replaced,
                    request);
            }),
            new FakeManagementService(new(BrokerPolicyManagementStatus.AgentUnavailable)));
        PolicyEditorWriteRequest request = BuildRequest() with
        {
            Operation = PolicyReplacementOperation.Repair,
        };

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => client.WriteAsync(request, CancellationToken.None));

        Assert.Equal(0, elevatorCalls);
    }

    [Fact]
    public void ElevatedWriteFailureLogContainsOnlyStructuredSafeDiagnostics()
    {
        string root = FindRepositoryRoot();
        string source = File.ReadAllText(Path.Combine(
            root,
            "src",
            "UniGetUI.Avalonia",
            "ViewModels",
            "Pages",
            "SettingsPages",
            "PolicyEditor",
            "PolicyEditorProductionAdapters.cs"));

        Assert.Contains("outcome={result.Outcome}", source);
        Assert.Contains("operation={request.Operation}", source);
        Assert.Contains("stage=helper-response", source);
        Assert.Contains("helperExit={result.HelperExitCode", source);
        Assert.Contains("brokerStatus={result.BrokerStatusCode", source);
        Assert.Contains("brokerError={result.BrokerErrorCode", source);
        Assert.DoesNotContain("draft={", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token={", source, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WriteAsync_PreDispatchCancelledWithCallerCancellation_ThrowsCallerToken()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var service = new FakeManagementService(
            new(BrokerPolicyManagementStatus.AgentUnavailable));
        var client = new WindowsPolicyEditorWriteClient(
            new FakeElevator(request => new(
                PolicyElevationOutcome.Cancelled,
                request)),
            service);

        OperationCanceledException error = await Assert.ThrowsAsync<OperationCanceledException>(
            () => client.WriteAsync(BuildRequest(), cancellation.Token));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(0, service.ManagementCallCount);
    }

    [Fact]
    public async Task WriteAsync_CancelledWithoutCallerCancellation_FailsClosedAsProtocolFailure()
    {
        var service = new FakeManagementService(
            new(BrokerPolicyManagementStatus.AgentUnavailable));
        var client = new WindowsPolicyEditorWriteClient(
            new FakeElevator(request => new(
                PolicyElevationOutcome.Cancelled,
                request)),
            service);

        PolicyWriteOutcome outcome = await client.WriteAsync(
            BuildRequest(),
            CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Equal(PolicyWriteFailureKind.ProtocolFailed, outcome.FailureKind);
        Assert.Null(outcome.Error);
        Assert.Equal(0, service.ManagementCallCount);
    }

    private static PolicyEditorWriteRequest BuildRequest()
    {
        PolicyEditorDraftDocument draft = PolicyEditorTemplates.CreateNew("policy-id", "Contoso");
        using JsonDocument document = JsonDocument.Parse(PolicyEditorRawSyntax.ToCanonicalRaw(draft));
        return new(
            PolicyReplacementOperation.Update,
            PolicyConflictHandling.Reject,
            "expected-token",
            document.RootElement.Clone(),
            "validation-receipt");
    }

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "src", "UniGetUI.Windows.slnx")))
                return directory.FullName;
        }

        throw new DirectoryNotFoundException("Repository root was not found.");
    }

    private sealed class FakeElevator(
        Func<PolicyElevationWriteRequest, PolicyElevationResult> resultFactory)
        : IPolicyWriteElevator
    {
        public Task<PolicyElevationResult> ReplacePolicyAsync(
            PolicyElevationWriteRequest request,
            CancellationToken cancellationToken)
            => Task.FromResult(resultFactory(request));
    }

    private sealed class FakeManagementService(
        BrokerPolicyManagementResult managementResult,
        BrokerPolicyValidationOutcome? validationOutcome = null)
        : IBrokerPolicyManagementService
    {
        public int ManagementCallCount { get; private set; }

        public Task<BrokerPolicyManagementResult> GetManagementAsync(CancellationToken cancellationToken)
        {
            ManagementCallCount++;
            return Task.FromResult(managementResult);
        }

        public Task<BrokerPolicyValidationOutcome> ValidateAsync(
            JsonElement draft,
            CancellationToken cancellationToken) =>
            validationOutcome is null
                ? throw new NotSupportedException()
                : Task.FromResult(validationOutcome);
    }

    private sealed class NonCancellableBlockingManagementService : IBrokerPolicyManagementService
    {
        private readonly TaskCompletionSource<BrokerPolicyManagementResult> _never =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<BrokerPolicyManagementResult> GetManagementAsync(
            CancellationToken cancellationToken)
            => _never.Task;

        public Task<BrokerPolicyValidationOutcome> ValidateAsync(
            JsonElement draft,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
