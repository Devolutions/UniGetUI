using System.Text.Json;
using Devolutions.Now.Policy.Api;
using Devolutions.Now.Policy.Model;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages.PolicyEditor;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.AgentBroker.PolicyManagement;

namespace UniGetUI.Avalonia.ViewModels.Pages.SettingsPages.AgentSettings;

public enum ElevatedUpdatesChangeStatus
{
    /// <summary>The policy now says what was asked, whether or not it had to be written.</summary>
    Applied,

    /// <summary>The administrator prompt was dismissed; nothing changed.</summary>
    Canceled,

    /// <summary>The policy could not be changed; <see cref="ElevatedUpdatesChangeOutcome.Message"/> says why.</summary>
    Failed,
}

public sealed record ElevatedUpdatesChangeOutcome(
    ElevatedUpdatesChangeStatus Status,
    string? Message = null,
    PolicyManagementSnapshot? Management = null,
    bool PolicyHasAllowRules = false);

/// <summary>
/// Adds or removes <see cref="ElevatedUpdatesRule"/> in the active package broker policy, through
/// the same validate-then-elevated-write path as the policy editor: the Agent validates the draft
/// and issues a receipt, then the signed elevated helper replaces the policy (one UAC prompt).
/// </summary>
public sealed class ElevatedUpdatesPolicyService
{
    private readonly IBrokerPolicyManagementService _management;
    private readonly IPolicyValidationClient _validation;
    private readonly IPolicyWriteClient _write;

    public ElevatedUpdatesPolicyService()
        : this(
            new BrokerPolicyManagementService(),
            new BrokerPolicyEditorValidationClient(),
            new WindowsPolicyEditorWriteClient())
    {
    }

    public ElevatedUpdatesPolicyService(
        IBrokerPolicyManagementService management,
        IPolicyValidationClient validation,
        IPolicyWriteClient write)
    {
        _management = management;
        _validation = validation;
        _write = write;
    }

    public async Task<ElevatedUpdatesChangeOutcome> SetAllowedAsync(bool allowed, CancellationToken cancellationToken)
    {
        // A policy changed by someone else between the read and the write is read again once.
        for (int attempt = 0; ; attempt++)
        {
            BrokerPolicyManagementResult management = await _management
                .GetManagementAsync(cancellationToken)
                .ConfigureAwait(false);
            if (management is not { Status: BrokerPolicyManagementStatus.Retrieved, Snapshot: { } snapshot })
            {
                return Failed(CoreTools.Translate("Devolutions Agent could not report its package policy. Make sure that it is installed and running, then try again."));
            }

            if (snapshot.WriteCapability != PolicyWriteCapability.Writable)
            {
                return Failed(CoreTools.Translate("Devolutions Agent does not allow changes to its package policy on this computer."));
            }

            PolicyEditorDraftDocument? current;
            PolicyReplacementOperation operation;
            switch (snapshot.State)
            {
                case PolicyManagementState.Active when snapshot.Policy is not null:
                    current = PolicyEditorMapper.ToDraft(snapshot.Policy);
                    operation = PolicyReplacementOperation.Update;
                    break;
                case PolicyManagementState.Missing:
                    current = null;
                    operation = PolicyReplacementOperation.Create;
                    break;
                default:
                    return Failed(CoreTools.Translate("The package policy of Devolutions Agent is invalid. Correct it in the policy editor first."));
            }

            ElevatedUpdatesInspection inspection = ElevatedUpdatesRule.Inspect(current);
            if (allowed && ElevatedUpdatesSetting.DescribeWhyThePolicyPreventsTurningOn(inspection) is { } reason)
                return Failed(reason);

            bool isAllowedNow = inspection.State == ElevatedUpdatesPolicyState.AllowedByUniGetUI;
            if (isAllowedNow == allowed)
            {
                return new(
                    ElevatedUpdatesChangeStatus.Applied,
                    Management: snapshot,
                    PolicyHasAllowRules: current is not null && ElevatedUpdatesRule.HasEnabledAllowRule(current));
            }

            PolicyEditorDraftDocument updated = allowed
                ? ElevatedUpdatesRule.WithRule(current ?? ElevatedUpdatesRule.CreatePolicy())
                : ElevatedUpdatesRule.WithoutRule(current!);

            ElevatedUpdatesChangeOutcome? outcome = await WriteAsync(updated, operation, snapshot.StoreToken, cancellationToken)
                .ConfigureAwait(false);
            if (outcome is not null)
                return outcome;

            if (attempt >= 1)
            {
                return Failed(CoreTools.Translate("The package policy kept changing while UniGetUI tried to update it. Try again."));
            }
        }
    }

    /// <summary>Validates and writes <paramref name="draft"/>. Returns null when the policy changed meanwhile.</summary>
    private async Task<ElevatedUpdatesChangeOutcome?> WriteAsync(
        PolicyEditorDraftDocument draft,
        PolicyReplacementOperation operation,
        string storeToken,
        CancellationToken cancellationToken)
    {
        using JsonDocument submitted = JsonDocument.Parse(PolicyEditorRawSyntax.ToCanonicalRaw(draft));
        PolicyEditorValidationOutcome validation = await _validation
            .ValidateAsync(submitted.RootElement, cancellationToken)
            .ConfigureAwait(false);
        if (validation.Validation is not { IsValid: true, CanonicalDraft: { } canonical, ValidationReceipt: { Length: > 0 } receipt })
        {
            string detail = validation.Validation?.Findings
                .FirstOrDefault(finding => finding.Severity == PolicyFindingSeverity.Error)?.Message
                ?? validation.ErrorCode?.ToString()
                ?? CoreTools.Translate("Unknown error");
            Logger.Warn($"[ElevatedUpdates] The Agent did not accept the policy draft: {detail}");
            return Failed(CoreTools.Translate("Devolutions Agent did not accept the policy change: {0}", detail));
        }

        using JsonDocument canonicalDocument = JsonDocument.Parse(PolicySerializer.Serialize(canonical));
        PolicyWriteOutcome write = await _write
            .WriteAsync(
                new PolicyEditorWriteRequest(
                    operation,
                    PolicyConflictHandling.Reject,
                    storeToken,
                    canonicalDocument.RootElement.Clone(),
                    receipt),
                cancellationToken)
            .ConfigureAwait(false);

        // Another writer replaced the policy right after this one was saved: what is in effect is
        // theirs, which may not have this change. Read it again like any other conflict.
        if (write.Response is not null && write.SavedThenSuperseded)
            return null;

        if (write.Response is { } response)
        {
            PolicyEditorDraftDocument? saved = response.Management.Policy is { } policy
                ? PolicyEditorMapper.ToDraft(policy)
                : null;
            return new(
                ElevatedUpdatesChangeStatus.Applied,
                Management: response.Management,
                PolicyHasAllowRules: saved is not null && ElevatedUpdatesRule.HasEnabledAllowRule(saved));
        }

        if (write.FailureKind == PolicyWriteFailureKind.UacCanceled)
            return new(ElevatedUpdatesChangeStatus.Canceled);

        if (write.Error?.Code == ErrorCode.StalePolicyStoreToken)
            return null;

        Logger.Warn($"[ElevatedUpdates] The policy write failed: {write.FailureKind}, {write.Error?.Code}, {write.DiagnosticCode}");
        return Failed(PolicyEditorDialogViewModel.DescribeWriteFailure(write.FailureKind, write.Error?.Code, write.DiagnosticCode));
    }

    private static ElevatedUpdatesChangeOutcome Failed(string message) =>
        new(ElevatedUpdatesChangeStatus.Failed, message);
}
