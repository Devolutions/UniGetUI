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

/// <param name="Wrote">
/// Whether this change saved the policy itself: an applied change may find the policy already
/// saying what was asked, someone else's write included, and then wrote nothing of its own.
/// </param>
public sealed record ElevatedUpdatesChangeOutcome(
    ElevatedUpdatesChangeStatus Status,
    string? Message = null,
    PolicyManagementSnapshot? Management = null,
    bool PolicyStillDecidesRequests = false,
    bool Wrote = false)
{
    /// <summary>
    /// Whether the policy the change left still has a rule with the managed rule's id, such as one
    /// an administrator edited, which turning the setting off keeps; null when that policy is unknown.
    /// </summary>
    public bool? LeftRuleWithManagedId => Management switch
    {
        null => null,
        { Policy: { } policy } => ElevatedUpdatesRule.HasRuleWithManagedId(PolicyEditorMapper.ToDraft(policy)),
        { State: PolicyManagementState.Missing } => false,
        _ => null,
    };
}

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
        // A write saved and then superseded still committed: its rule, if the policy read again
        // keeps it unchanged, is this change's own, and is reported as written. So is one found
        // after a write whose result is unknown, which may have committed, or may still commit.
        bool committed = false;
        bool uncertain = false;
        for (int attempt = 0; ; attempt++)
        {
            BrokerPolicyManagementResult management = await _management
                .GetManagementAsync(cancellationToken)
                .ConfigureAwait(false);
            // After a write that committed or may have, a policy that cannot be read hides that
            // the change may already be in effect: say so, so it is checked before trying again.
            if (management is not { Status: BrokerPolicyManagementStatus.Retrieved, Snapshot: { } snapshot })
                return Failed(committed || uncertain
                    ? UnconfirmedWriteMessage()
                    : ElevatedUpdatesSetting.DescribeUnreadablePolicy());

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
                    return Failed(ElevatedUpdatesSetting.DescribeInvalidPolicy());
            }

            // Checked on every read, the one after a conflict included: the policy may have
            // changed in a way that keeps the change from doing what was asked.
            ElevatedUpdatesInspection inspection = ElevatedUpdatesRule.Inspect(current);
            if (allowed && ElevatedUpdatesSetting.DescribeWhyThePolicyPreventsTurningOn(inspection) is { } reason)
                return Failed(reason);
            if (!allowed && (inspection.AuditMode
                || inspection.State is ElevatedUpdatesPolicyState.AllowedByOtherRule or ElevatedUpdatesPolicyState.AllowedByDefault))
                return Failed(ElevatedUpdatesSetting.DescribeWhyThePolicyKeepsThemOn(inspection));

            // Turning on writes the managed rule only when nothing allows the updates yet. Turning
            // off removes it whenever it is there, even while a Deny rule hides it: removing that
            // rule later would otherwise bring the updates back.
            bool needsWrite = allowed
                ? inspection.State == ElevatedUpdatesPolicyState.NotAllowed
                : current is not null && ElevatedUpdatesRule.HasManagedRule(current);
            if (!needsWrite)
            {
                return new(
                    ElevatedUpdatesChangeStatus.Applied,
                    Management: snapshot,
                    PolicyStillDecidesRequests: current is not null && ElevatedUpdatesRule.StillDecidesRequests(current),
                    Wrote: allowed && (committed || uncertain) && current is not null && ElevatedUpdatesRule.HasManagedRule(current));
            }

            // Asked only now: a policy that already says what was asked needs no write access.
            if (snapshot.WriteCapability != PolicyWriteCapability.Writable)
            {
                return Failed(CoreTools.Translate("Devolutions Agent does not allow changes to its package policy on this computer."));
            }

            // Each write starts its own elevated helper, which asks for approval again: the policy
            // read after a conflict, or after a write whose result is unknown, is only checked for
            // the change, never written a second time.
            if (attempt >= 1)
            {
                // A write whose result is unknown may still commit after this read, so it is not
                // reported as someone else's change.
                return Failed(uncertain
                    ? UnconfirmedWriteMessage()
                    : CoreTools.Translate("Someone else changed the package policy while UniGetUI was updating it. Try again."));
            }

            PolicyEditorDraftDocument updated = allowed
                ? ElevatedUpdatesRule.WithRule(current ?? ElevatedUpdatesRule.CreatePolicy())
                : ElevatedUpdatesRule.WithoutRule(current!);

            (ElevatedUpdatesChangeOutcome? outcome, bool saved, bool unknown) = await WriteAsync(updated, operation, snapshot.StoreToken, cancellationToken)
                .ConfigureAwait(false);
            committed |= saved;
            uncertain |= unknown;
            if (outcome is not null)
                return outcome;
        }
    }

    private static string UnconfirmedWriteMessage() =>
        CoreTools.Translate("UniGetUI could not confirm whether Devolutions Agent saved the policy change, which may still take effect. Check the package policy before trying again.");

    /// <summary>
    /// Validates and writes <paramref name="draft"/>. The outcome is null when the policy changed
    /// meanwhile; Saved says whether the write committed even so (saved, then superseded), and
    /// Unknown whether it may have, or may still.
    /// </summary>
    private async Task<(ElevatedUpdatesChangeOutcome? Outcome, bool Saved, bool Unknown)> WriteAsync(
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
            string detail = DescribeRejectedDraft(validation);
            Logger.Warn($"[ElevatedUpdates] The Agent did not accept the policy draft: {detail}");
            return (Failed(CoreTools.Translate("Devolutions Agent did not accept the policy change: {0}", detail)), false, false);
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
            return (null, true, false);

        if (write.Response is { } response)
        {
            PolicyEditorDraftDocument? saved = response.Management.Policy is { } policy
                ? PolicyEditorMapper.ToDraft(policy)
                : null;
            return (new(
                ElevatedUpdatesChangeStatus.Applied,
                Management: response.Management,
                PolicyStillDecidesRequests: saved is not null && ElevatedUpdatesRule.StillDecidesRequests(saved),
                Wrote: true), true, false);
        }

        if (write.FailureKind == PolicyWriteFailureKind.UacCanceled)
            return (new(ElevatedUpdatesChangeStatus.Canceled), false, false);

        if (write.Error?.Code == ErrorCode.StalePolicyStoreToken)
            return (null, false, false);

        // The result is unknown, or the Agent committed the policy and only the refresh after it
        // failed: read it once more, without writing again, so the caller sees what is in effect
        // (and can take its rule back). Only the refresh diagnostics are known to have committed.
        if (write.FailureKind == PolicyWriteFailureKind.WriteResultUnknown)
        {
            Logger.Warn($"[ElevatedUpdates] The policy write's result is unknown ({write.DiagnosticCode}): reading the policy again");
            bool committed = write.DiagnosticCode is PolicyWriteDiagnosticCodes.PostCommitRefreshTimeout
                or PolicyWriteDiagnosticCodes.PostCommitRefreshUnavailable;
            return (null, committed, !committed);
        }

        Logger.Warn($"[ElevatedUpdates] The policy write failed: {write.FailureKind}, {write.Error?.Code}, {write.DiagnosticCode}");
        return (Failed(PolicyEditorDialogViewModel.DescribeWriteFailure(write.FailureKind, write.Error?.Code, write.DiagnosticCode)), false, false);
    }

    /// <summary>
    /// Why the Agent did not accept a draft, from the bounded, sanitized findings the validation
    /// adapter produces; the Agent's raw text is never shown or logged as it came.
    /// </summary>
    internal static string DescribeRejectedDraft(PolicyEditorValidationOutcome validation)
    {
        if (validation.BoundedFindings?.FirstOrDefault(finding => finding.Severity == PolicyValidationSeverity.Error)
            is { } bounded)
            return bounded.Message;

        if (validation.Validation?.Findings.FirstOrDefault(finding => finding.Severity == PolicyFindingSeverity.Error)
            is { } raw)
        {
            string sanitized = PolicyFindingPresentation.SanitizeAgentText(raw.Message, MaxDetailLength);
            if (!string.IsNullOrWhiteSpace(sanitized))
                return sanitized;
        }

        return validation.ErrorCode switch
        {
            ErrorCode.PayloadTooLarge => CoreTools.Translate("The policy is too large for Devolutions Agent."),
            ErrorCode.Forbidden or ErrorCode.Unauthorized or ErrorCode.Unauthenticated =>
                CoreTools.Translate("Devolutions Agent refused to check the policy for this copy of UniGetUI."),
            ErrorCode.UnsupportedEndpoint =>
                CoreTools.Translate("Update Devolutions Agent to manage its package policy from UniGetUI."),
            _ => CoreTools.Translate("Devolutions Agent could not check the policy."),
        };
    }

    private const int MaxDetailLength = 500;

    private static ElevatedUpdatesChangeOutcome Failed(string message) =>
        new(ElevatedUpdatesChangeStatus.Failed, message);
}
