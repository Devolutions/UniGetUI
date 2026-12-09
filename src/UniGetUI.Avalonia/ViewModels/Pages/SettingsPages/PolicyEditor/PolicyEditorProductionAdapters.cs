using System.Text.Json;
using Devolutions.Now.Policy.Api;
using UniGetUI.Core.Logging;
using UniGetUI.PackageEngine.AgentBroker.PolicyManagement;
using UniGetUI.PackageEngine.AgentBroker.PolicyWriteElevation;

namespace UniGetUI.Avalonia.ViewModels.Pages.SettingsPages.PolicyEditor;

/// <summary>
/// Production bridge from the editor-facing <see cref="IPolicyValidationClient"/> seam to
/// <see cref="IBrokerPolicyManagementService.ValidateAsync"/>. Every <see cref="BrokerPolicyValidationStatus"/>
/// outcome that is not "the Agent produced a validation result" is mapped onto the narrower
/// <see cref="PolicyEditorValidationOutcome"/> contract via an <see cref="ErrorCode"/>, so
/// <see cref="PolicyEditorSessionViewModel"/> always has something to report instead of a silently
/// empty findings list.
/// </summary>
public sealed class BrokerPolicyEditorValidationClient : IPolicyValidationClient
{
    private readonly IBrokerPolicyManagementService _service;

    public BrokerPolicyEditorValidationClient()
        : this(new BrokerPolicyManagementService())
    {
    }

    public BrokerPolicyEditorValidationClient(IBrokerPolicyManagementService service)
    {
        _service = service;
    }

    public async Task<PolicyEditorValidationOutcome> ValidateAsync(JsonElement draft, CancellationToken cancellationToken)
    {
        BrokerPolicyValidationOutcome outcome = await _service.ValidateAsync(draft, cancellationToken).ConfigureAwait(false);
        return outcome.Status switch
        {
            BrokerPolicyValidationStatus.Completed when outcome.Validation is not null =>
                BuildCompletedOutcome(outcome),
            BrokerPolicyValidationStatus.MalformedDraft =>
                new PolicyEditorValidationOutcome(null, ErrorCode.MalformedDraft),
            BrokerPolicyValidationStatus.RequestTooLarge =>
                new PolicyEditorValidationOutcome(null, ErrorCode.PayloadTooLarge),
            BrokerPolicyValidationStatus.AccessDenied =>
                new PolicyEditorValidationOutcome(null, ErrorCode.Forbidden),
            BrokerPolicyValidationStatus.Unsupported =>
                new PolicyEditorValidationOutcome(null, ErrorCode.UnsupportedEndpoint),
            BrokerPolicyValidationStatus.Busy =>
                new PolicyEditorValidationOutcome(null, ErrorCode.BrokerBusy),
            BrokerPolicyValidationStatus.ServerNotVerified =>
                new PolicyEditorValidationOutcome(
                    null,
                    DiagnosticCode: nameof(Devolutions.Now.Policy.Client.BrokerClientErrorKind.ServerVerificationFailed)),
            _ => new PolicyEditorValidationOutcome(null, ErrorCode.InternalError),
        };
    }

    private static PolicyEditorValidationOutcome BuildCompletedOutcome(
        BrokerPolicyValidationOutcome outcome)
    {
        if (outcome.Validation is null || outcome.Diagnostics is null)
            return new PolicyEditorValidationOutcome(outcome.Validation);

        IReadOnlyList<PolicyValidationFinding> findings =
        [
            .. outcome.Diagnostics.Findings.Select(PolicyValidationFinding.FromSanitized),
        ];
        int omitted = Math.Max(
            0,
            outcome.Validation.Findings.Count - outcome.Diagnostics.Findings.Count);
        if (outcome.Diagnostics.FindingsTruncated && omitted == 0)
        {
            omitted = 1;
        }

        return new PolicyEditorValidationOutcome(
            outcome.Validation,
            BoundedFindings: findings,
            OmittedFindingCount: omitted);
    }
}

/// <summary>
/// Production bridge from the editor-facing <see cref="IPolicyWriteClient"/> seam to
/// <see cref="IPolicyWriteElevator.ReplacePolicyAsync"/> (the Windows elevated-helper write path).
/// Maps the editor's shared <see cref="PolicyReplacementOperation"/>/<see cref="PolicyConflictHandling"/>
/// onto the AgentBroker package's own (structurally identical, but distinct) elevation enums, and maps
/// every <see cref="PolicyElevationOutcome"/> onto a <see cref="PolicyWriteFailureKind"/> so the session
/// view model can present a specific, translated failure reason instead of a generic error.
/// </summary>
public sealed class WindowsPolicyEditorWriteClient : IPolicyWriteClient
{
    private static readonly TimeSpan DefaultCommittedRefreshTimeout = TimeSpan.FromSeconds(3);

    private readonly IPolicyWriteElevator _elevator;
    private readonly IBrokerPolicyManagementService _managementService;
    private readonly TimeSpan _committedRefreshTimeout;

    public WindowsPolicyEditorWriteClient()
        : this(CreateDefaultElevator(), new BrokerPolicyManagementService())
    {
    }

    public WindowsPolicyEditorWriteClient(
        IPolicyWriteElevator elevator,
        IBrokerPolicyManagementService? managementService = null,
        TimeSpan? committedRefreshTimeout = null)
    {
        _elevator = elevator;
        _managementService = managementService ?? new BrokerPolicyManagementService();
        _committedRefreshTimeout = committedRefreshTimeout ?? DefaultCommittedRefreshTimeout;
    }

    private static IPolicyWriteElevator CreateDefaultElevator()
    {
#if WINDOWS
        return new WindowsPolicyWriteElevator();
#else
        return new UnsupportedPolicyWriteElevator();
#endif
    }

    public async Task<PolicyWriteOutcome> WriteAsync(PolicyEditorWriteRequest request, CancellationToken cancellationToken)
    {
        var elevationRequest = new PolicyElevationWriteRequest(
            request.Draft,
            request.ExpectedStoreToken,
            request.ValidationReceipt)
        {
            Operation = MapOperation(request.Operation),
            ConflictHandling = MapConflictHandling(request.ConflictHandling),
        };

        PolicyElevationResult result;
        try
        {
            result = await _elevator.ReplacePolicyAsync(elevationRequest, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }

        if (result.Outcome is PolicyElevationOutcome.Cancelled)
        {
            if (cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException(cancellationToken);

            Logger.Warn(
                "[PolicyEditor] The elevation path reported cancellation without caller cancellation.");
            return PolicyWriteOutcome.Failure(PolicyWriteFailureKind.ProtocolFailed);
        }

        if (result.Succeeded && result.CommittedStoreToken is not null)
        {
            BrokerPolicyManagementResult refreshed;
            using (var refreshCancellation = new CancellationTokenSource())
            {
                try
                {
                    refreshed = await _managementService
                        .GetManagementAsync(refreshCancellation.Token)
                        .WaitAsync(_committedRefreshTimeout, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    refreshCancellation.Cancel();
                    Logger.Warn(
                        "[PolicyEditor] The Agent committed the policy, but the authoritative management refresh timed out.");
                    return PolicyWriteOutcome.Failure(
                        PolicyWriteFailureKind.WriteResultUnknown,
                        diagnosticCode: PolicyWriteDiagnosticCodes.PostCommitRefreshTimeout);
                }
            }

            if (refreshed is
                {
                    Status: BrokerPolicyManagementStatus.Retrieved,
                    Snapshot:
                    {
                        State: PolicyManagementState.Active,
                        Policy: not null,
                    } snapshot,
                })
            {
                var response = new PolicyReplacementResponse
                {
                    Policy = snapshot.Policy,
                    Management = snapshot,
                };
                return PolicyWriteOutcome.Success(
                    response,
                    savedThenSuperseded: !string.Equals(
                        result.CommittedStoreToken,
                        snapshot.StoreToken,
                        StringComparison.Ordinal));
            }

            Logger.Warn(
                "[PolicyEditor] The Agent committed the policy, but management state could not be refreshed.");
            return PolicyWriteOutcome.Failure(
                PolicyWriteFailureKind.WriteResultUnknown,
                diagnosticCode: PolicyWriteDiagnosticCodes.PostCommitRefreshUnavailable);
        }

        Logger.Warn(
            "[PolicyEditor] Elevated policy write did not succeed: "
            + $"outcome={result.Outcome}; operation={request.Operation}; stage=helper-response; "
            + $"helperExit={result.HelperExitCode?.ToString() ?? "none"}; "
            + $"brokerStatus={result.BrokerStatusCode?.ToString() ?? "none"}; "
            + $"brokerError={result.BrokerErrorCode ?? "none"}");

        ErrorCode? errorCode = TryParseErrorCode(result.BrokerErrorCode);
        ErrorResponse? error = errorCode is null
            ? null
            : new ErrorResponse { Code = errorCode.Value };
        PolicyEditorRetryDecision? conflict = BuildConflictDecision(request, result, errorCode);
        return PolicyWriteOutcome.Failure(
            MapFailureKind(result.Outcome),
            error,
            conflict,
            result.BrokerErrorCode);
    }

    private static PolicyWriteFailureKind MapFailureKind(PolicyElevationOutcome outcome) => outcome switch
    {
        PolicyElevationOutcome.Replaced => PolicyWriteFailureKind.None,
        PolicyElevationOutcome.UserDeclinedElevation => PolicyWriteFailureKind.UacCanceled,
        PolicyElevationOutcome.UnsupportedPlatform
            or PolicyElevationOutcome.HelperUnavailable
            or PolicyElevationOutcome.LaunchFailed => PolicyWriteFailureKind.LaunchFailed,
        PolicyElevationOutcome.HelperUntrusted
            or PolicyElevationOutcome.PeerAuthenticationFailed => PolicyWriteFailureKind.AuthenticationFailed,
        PolicyElevationOutcome.PayloadTooLarge
            or PolicyElevationOutcome.MalformedResponse
            or PolicyElevationOutcome.TimedOut
            or PolicyElevationOutcome.ConnectionClosed => PolicyWriteFailureKind.ProtocolFailed,
        PolicyElevationOutcome.HelperCrashed => PolicyWriteFailureKind.HelperFailed,
        PolicyElevationOutcome.BrokerRejected
            or PolicyElevationOutcome.BrokerUnavailable
            or PolicyElevationOutcome.BrokerInvalidResponse => PolicyWriteFailureKind.BrokerRejected,
        PolicyElevationOutcome.WriteResultUnknown => PolicyWriteFailureKind.WriteResultUnknown,
        PolicyElevationOutcome.Cancelled => PolicyWriteFailureKind.ProtocolFailed,
        _ => PolicyWriteFailureKind.HelperFailed,
    };

    private static ErrorCode? TryParseErrorCode(string? value) =>
        Enum.TryParse(value, ignoreCase: false, out ErrorCode parsed)
        && Enum.IsDefined(parsed)
            ? parsed
            : null;

    private static PolicyEditorRetryDecision? BuildConflictDecision(
        PolicyEditorWriteRequest request,
        PolicyElevationResult result,
        ErrorCode? errorCode)
    {
        if (errorCode != ErrorCode.StalePolicyStoreToken
            || result.ConflictStoreToken is null
            || result.ConflictState is null)
        {
            return null;
        }

        PolicyManagementState state = result.ConflictState.Value switch
        {
            PolicyElevationManagementState.Active => PolicyManagementState.Active,
            PolicyElevationManagementState.Missing => PolicyManagementState.Missing,
            PolicyElevationManagementState.Invalid => PolicyManagementState.Invalid,
            _ => throw new InvalidDataException("The helper returned an invalid conflict state."),
        };
        string draftId = request.Draft.GetProperty("Metadata").GetProperty("Id").GetString()
            ?? throw new InvalidDataException("The validated draft did not carry an identity.");
        if (state == PolicyManagementState.Invalid)
            return null;

        return PolicyEditorRetryResolver.Resolve(
            draftId,
            state,
            result.ConflictStoreToken,
            result.ConflictPolicyId);
    }

    private static PolicyElevationOperation MapOperation(PolicyReplacementOperation operation) => operation switch
    {
        PolicyReplacementOperation.Update => PolicyElevationOperation.Update,
        PolicyReplacementOperation.ReplaceIdentity => PolicyElevationOperation.ReplaceIdentity,
        PolicyReplacementOperation.Create => PolicyElevationOperation.Create,
        _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
    };

    private static PolicyElevationConflictHandling MapConflictHandling(PolicyConflictHandling handling) => handling switch
    {
        PolicyConflictHandling.Reject => PolicyElevationConflictHandling.Reject,
        PolicyConflictHandling.ConfirmOverwrite => PolicyElevationConflictHandling.ConfirmOverwrite,
        _ => throw new ArgumentOutOfRangeException(nameof(handling), handling, null),
    };
}
