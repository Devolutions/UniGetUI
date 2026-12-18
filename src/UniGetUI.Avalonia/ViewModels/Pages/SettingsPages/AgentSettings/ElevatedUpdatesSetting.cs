using Devolutions.Now.Policy.Api;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages.PolicyEditor;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine;
using UniGetUI.PackageEngine.AgentBroker.PolicyManagement;
using UniGetUI.PackageEngine.AgentBroker.PolicyWriteElevation;

namespace UniGetUI.Avalonia.ViewModels.Pages.SettingsPages.AgentSettings;

/// <summary>What the Agent and this copy of UniGetUI allow for the elevated-updates setting.</summary>
public sealed record ElevatedUpdatesStatus(
    BrokerPolicyManagementResult Management,
    PolicyWriteElevationEligibility WriteEligibility,
    ElevatedUpdatesInspection Inspection,
    bool DelegationEnabled,
    bool ElevationProhibited = false)
{
    public PolicyManagementSnapshot? Snapshot =>
        Management.Status == BrokerPolicyManagementStatus.Retrieved ? Management.Snapshot : null;

    public bool AgentAvailable => Snapshot is not null;

    /// <summary>Whether UniGetUI can change the policy itself, through its elevated helper.</summary>
    public bool CanWritePolicy =>
        Snapshot is { WriteCapability: PolicyWriteCapability.Writable, State: PolicyManagementState.Active or PolicyManagementState.Missing }
        && WriteEligibility.IsEligible;

    public bool AllowedByPolicy =>
        Inspection.State is not (ElevatedUpdatesPolicyState.NotAllowed or ElevatedUpdatesPolicyState.BlockedByRule);

    /// <summary>
    /// The Agent runs these updates today: the policy allows them, or is in audit mode, under
    /// which the Agent also runs what its rules deny; and it is in force, since outside its
    /// validity dates the Agent refuses everything.
    /// </summary>
    public bool AllowedInEffect => (AllowedByPolicy || Inspection.AuditMode) && !Inspection.OutsideValidityWindow;

    /// <summary>
    /// Something in the policy outranks the setting: a Deny rule that denies these updates, audit
    /// mode, under which delegating lets through far more than plain updates, or validity dates
    /// that today falls outside of, under which the Agent refuses everything.
    /// </summary>
    public bool PolicyPreventsTurningOn =>
        ElevatedUpdatesSetting.DescribeWhyThePolicyPreventsTurningOn(Inspection) is not null;

    /// <summary>
    /// Updates run through the Agent, and its policy, in force today, lets elevated ones through.
    /// With elevation prohibited, UniGetUI asks the Agent for no elevated update at all: it is not
    /// on. A managed rule in a policy outside its validity dates is removed in the policy editor.
    /// </summary>
    public bool IsOn => AllowedInEffect && DelegationEnabled && !ElevationProhibited;

    public bool CanTurnOn =>
        !IsOn && !ElevationProhibited && AgentAvailable && !PolicyPreventsTurningOn && (AllowedByPolicy || CanWritePolicy);

    /// <summary>
    /// Turning it on also starts delegating every package operation to the Agent, while which
    /// WinGet updates that only a reinstall applies are not listed.
    /// </summary>
    public bool TurningOnStartsDelegation => CanTurnOn && !DelegationEnabled;

    /// <summary>
    /// Only the rule UniGetUI manages can be removed here; another rule is the administrator's.
    /// Under audit mode, removing it would not stop these updates.
    /// </summary>
    public bool CanTurnOff => IsOn && Inspection.State == ElevatedUpdatesPolicyState.AllowedByUniGetUI
        && !Inspection.AuditMode && CanWritePolicy;

    /// <summary>
    /// A Deny rule keeps the setting off, but the rule UniGetUI manages is still in the policy and
    /// would let these updates through again once that Deny rule is gone: it can be removed here.
    /// </summary>
    public bool CanRemoveHiddenRule => !IsOn && Inspection is { State: ElevatedUpdatesPolicyState.BlockedByRule, ManagedRuleHidden: true, AuditMode: false }
        && CanWritePolicy;
}

/// <summary>What a change of the setting did: once applied, whether the setting is now on.</summary>
public sealed class ElevatedUpdatesChangedEventArgs(bool? appliedValue) : EventArgs
{
    /// <summary>Whether the setting is now on, after a change that applied; null when it did not apply.</summary>
    public bool? AppliedValue { get; } = appliedValue;
}

/// <summary>
/// The "update installed apps without administrator prompts" setting. It is on when updates are
/// delegated to the Devolutions Agent (<see cref="Settings.K.UseAgentBroker"/>) and the Agent's
/// policy allows elevated updates. Turning it on adds <see cref="ElevatedUpdatesRule"/> to the
/// policy when nothing allows them yet; turning it off removes that rule only.
/// </summary>
public sealed class ElevatedUpdatesSetting
{
    private readonly IBrokerPolicyManagementService _management;
    private readonly IPolicyWriteElevationEligibility _writeEligibility;
    private readonly ElevatedUpdatesPolicyService _policy;
    private readonly Func<bool> _getDelegation;
    private readonly Action<bool> _setDelegation;
    private readonly Func<bool> _getElevationProhibited;

    public ElevatedUpdatesSetting()
        : this(
            new BrokerPolicyManagementService(),
            new PackagedPolicyWriteElevationEligibility(),
            new ElevatedUpdatesPolicyService(),
            () => Settings.Get(Settings.K.UseAgentBroker),
            AgentDelegation.Set)
    {
    }

    public ElevatedUpdatesSetting(
        IBrokerPolicyManagementService management,
        IPolicyWriteElevationEligibility writeEligibility,
        ElevatedUpdatesPolicyService policy,
        Func<bool> getDelegation,
        Action<bool> setDelegation,
        Func<bool>? getElevationProhibited = null)
    {
        _management = management;
        _writeEligibility = writeEligibility;
        _policy = policy;
        _getDelegation = getDelegation;
        _setDelegation = setDelegation;
        _getElevationProhibited = getElevationProhibited ?? (() => Settings.Get(Settings.K.ProhibitElevation));
    }

    public async Task<ElevatedUpdatesStatus> ReadAsync(CancellationToken cancellationToken)
    {
        Task<BrokerPolicyManagementResult> management = _management.GetManagementAsync(cancellationToken);
        Task<PolicyWriteElevationEligibility> eligibility = _writeEligibility.EvaluateAsync(cancellationToken);
        BrokerPolicyManagementResult result = await management.ConfigureAwait(false);
        PolicyEditorDraftDocument? policy =
            result is { Status: BrokerPolicyManagementStatus.Retrieved, Snapshot: { State: PolicyManagementState.Active, Policy: { } document } }
                ? PolicyEditorMapper.ToDraft(document)
                : null;
        return new ElevatedUpdatesStatus(
            result,
            await eligibility.ConfigureAwait(false),
            ElevatedUpdatesRule.Inspect(policy),
            _getDelegation(),
            _getElevationProhibited());
    }

    /// <summary>
    /// Raised after any instance changed the policy or delegation, so that a view showing the
    /// setting, such as the administrator page while the tip turns it on, reads it again. Says
    /// what the setting is once a change applied, which a view keeps should the Agent not answer
    /// its next read.
    /// </summary>
    public static event EventHandler<ElevatedUpdatesChangedEventArgs>? Changed;

    /// <summary>
    /// Raised when any instance starts changing the policy or delegation, so that a view showing
    /// the setting keeps its switches disabled until <see cref="Changed"/>.
    /// </summary>
    public static event EventHandler? ChangeStarted;

    // Changes, from the settings section or the tip, run one at a time.
    private static readonly SemaphoreSlim ChangeLock = new(1, 1);
    private static int _changesInProgress;

    /// <summary>Whether any instance is changing the policy or delegation.</summary>
    public static bool IsChanging => Volatile.Read(ref _changesInProgress) > 0;

    public Task<ElevatedUpdatesChangeOutcome> TurnOnAsync(CancellationToken cancellationToken) =>
        ChangeAsync(TurnOnCoreAsync, true, cancellationToken);

    public Task<ElevatedUpdatesChangeOutcome> TurnOffAsync(CancellationToken cancellationToken) =>
        ChangeAsync(TurnOffCoreAsync, false, cancellationToken);

    private async Task<ElevatedUpdatesChangeOutcome> ChangeAsync(
        Func<CancellationToken, Task<ElevatedUpdatesChangeOutcome>> change,
        bool enable,
        CancellationToken cancellationToken)
    {
        bool? applied = null;
        Interlocked.Increment(ref _changesInProgress);
        try
        {
            ChangeStarted?.Invoke(this, EventArgs.Empty);
            await ChangeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ElevatedUpdatesChangeOutcome outcome = await change(cancellationToken).ConfigureAwait(false);
                if (outcome.Status == ElevatedUpdatesChangeStatus.Applied)
                    applied = enable;
                return outcome;
            }
            finally
            {
                ChangeLock.Release();
            }
        }
        finally
        {
            Interlocked.Decrement(ref _changesInProgress);
            Changed?.Invoke(this, new ElevatedUpdatesChangedEventArgs(applied));
        }
    }

    private async Task<ElevatedUpdatesChangeOutcome> TurnOnCoreAsync(CancellationToken cancellationToken)
    {
        ElevatedUpdatesStatus status = await ReadAsync(cancellationToken).ConfigureAwait(false);
        if (status.IsOn)
            return new(ElevatedUpdatesChangeStatus.Applied);

        if (status.ElevationProhibited)
            return new(ElevatedUpdatesChangeStatus.Failed, DescribeElevationProhibited());

        if (DescribeWhyThePolicyPreventsTurningOn(status.Inspection) is { } reason)
            return new(ElevatedUpdatesChangeStatus.Failed, reason);

        // Also when another rule or the default already allows the updates: the policy is read
        // again, and checked, since it may have changed while eligibility was evaluated (to audit
        // mode, for one). Nothing is written when it still allows them.
        ElevatedUpdatesChangeOutcome outcome = await _policy.SetAllowedAsync(true, cancellationToken).ConfigureAwait(false);
        if (outcome.Status != ElevatedUpdatesChangeStatus.Applied)
            return outcome;
        // A rule someone else added meanwhile is theirs, and is never taken back.
        bool wroteRule = outcome.Wrote;

        // Elevation may have been prohibited while the policy was read or written: delegating then
        // would report it on while UniGetUI asks the Agent for no elevated update. A rule written
        // for it is taken back, since the switch cannot be turned off while elevation is prohibited.
        if (_getElevationProhibited())
            return wroteRule
                ? await TakeBackWrittenRuleAsync().ConfigureAwait(false)
                : new(ElevatedUpdatesChangeStatus.Failed, DescribeElevationProhibited());

        _setDelegation(true);
        return new(ElevatedUpdatesChangeStatus.Applied);
    }

    /// <summary>
    /// Removes the rule this change wrote, once elevation was prohibited meanwhile, and says so;
    /// or, when it cannot be removed, that the policy keeps allowing the updates.
    /// </summary>
    private async Task<ElevatedUpdatesChangeOutcome> TakeBackWrittenRuleAsync()
    {
        string? why;
        try
        {
            // Not cancelled with the change: the rule is not to stay behind.
            ElevatedUpdatesChangeOutcome undo = await _policy.SetAllowedAsync(false, CancellationToken.None).ConfigureAwait(false);
            // Taken back only when no rule with its id is left: one an administrator edited since
            // it was added is theirs, and stays.
            if (undo.Status == ElevatedUpdatesChangeStatus.Applied && undo.LeftRuleWithManagedId is false)
                return new(ElevatedUpdatesChangeStatus.Failed, DescribeElevationProhibited());
            why = undo.Status switch
            {
                ElevatedUpdatesChangeStatus.Applied => CoreTools.Translate(
                    "The policy rule {0} was changed by someone else, so UniGetUI left it in the policy.", ElevatedUpdatesRule.RuleId),
                // A dismissed prompt says nothing of its own.
                ElevatedUpdatesChangeStatus.Canceled => CoreTools.Translate("The elevation prompt was dismissed. No changes were saved."),
                _ => undo.Message,
            };
        }
        catch (Exception ex)
        {
            Logger.Warn("[ElevatedUpdates] Could not remove the rule written before elevation was prohibited");
            Logger.Warn(ex);
            why = ex.Message;
        }

        return new(ElevatedUpdatesChangeStatus.Failed,
            CoreTools.Translate(
                "UniGetUI is now set to prohibit any kind of elevation, so it did not turn this on, but the policy rule {0} it had already added could not be removed. Remove it in the policy: {1}",
                ElevatedUpdatesRule.RuleId,
                why ?? ""));
    }

    private async Task<ElevatedUpdatesChangeOutcome> TurnOffCoreAsync(CancellationToken cancellationToken)
    {
        ElevatedUpdatesStatus status = await ReadAsync(cancellationToken).ConfigureAwait(false);
        // A policy that cannot be read says nothing about what is in effect: reporting the
        // setting as off would be wrong as soon as the Agent answers again.
        if (status.Snapshot is null)
            return new(ElevatedUpdatesChangeStatus.Failed, DescribeUnreadablePolicy());
        if (status.Snapshot.State is not (PolicyManagementState.Active or PolicyManagementState.Missing))
            return new(ElevatedUpdatesChangeStatus.Failed, DescribeInvalidPolicy());

        if (status.Inspection.AuditMode
            || status.Inspection.State is ElevatedUpdatesPolicyState.AllowedByOtherRule or ElevatedUpdatesPolicyState.AllowedByDefault)
            return new(ElevatedUpdatesChangeStatus.Failed, DescribeWhyThePolicyKeepsThemOn(status.Inspection));

        // Also when nothing allows the updates any more (the managed rule was disabled or removed
        // since the page was read): a disabled rule is still removed, and delegation is still
        // stopped when the policy can no longer allow anything.
        ElevatedUpdatesChangeOutcome outcome = await _policy.SetAllowedAsync(false, cancellationToken).ConfigureAwait(false);
        // With no Allow rule left and a Deny default, the Agent would only turn every request
        // down: stop sending them. An Allow default still lets it run other operations, and an
        // administrator's Deny rule still bans what UniGetUI would otherwise run itself.
        if (outcome.Status == ElevatedUpdatesChangeStatus.Applied && !outcome.PolicyStillDecidesRequests)
            _setDelegation(false);

        return outcome;
    }

    /// <summary>Why the policy keeps the setting from being turned on, or null when it does not.</summary>
    internal static string? DescribeWhyThePolicyPreventsTurningOn(ElevatedUpdatesInspection inspection)
    {
        // First: under audit mode a Deny rule does not stop anything.
        if (inspection.AuditMode)
        {
            return CoreTools.Translate(
                "The package policy is in audit mode, so Devolutions Agent would also run operations the policy denies. Turn audit mode off in the policy before turning this on.");
        }

        if (inspection.State == ElevatedUpdatesPolicyState.BlockedByRule)
        {
            return CoreTools.Translate(
                "The policy rule {0} denies these updates. Change the policy to allow them.",
                inspection.CoveringRuleId ?? "");
        }

        if (inspection.OutsideValidityWindow)
        {
            return CoreTools.Translate(
                "The package policy is outside its validity dates, so Devolutions Agent refuses every operation. Change the dates in the policy before turning this on.");
        }

        // Turning it on would replace the edited rule, and what it allows with it. Once it allows
        // these updates on its own, it counts as another rule and needs no change.
        if (inspection.ManagedRuleEdited && inspection.State == ElevatedUpdatesPolicyState.NotAllowed)
        {
            return CoreTools.Translate(
                "The policy rule {0} was changed outside UniGetUI. Change it back or remove it in the policy before turning this on.",
                ElevatedUpdatesRule.RuleId);
        }

        return null;
    }

    internal static string DescribeElevationProhibited() =>
        CoreTools.Translate("UniGetUI is set to prohibit any kind of elevation, so it asks Devolutions Agent for no update that needs administrator rights. Allow elevation above to turn this on.");

    internal static string DescribeWhatDelegationChanges() =>
        CoreTools.Translate("Turning this on also delegates package operations to Devolutions Agent. While they are delegated, WinGet updates that can only be applied by reinstalling the app are not listed.")
        + (ScoopIsInUse() ? " " + DescribeScoopGlobalUpdatesFail() : "");

    /// <summary>
    /// A Scoop app installed for all users updates elevated, which the Agent refuses before any
    /// rule is evaluated: the policy cannot be asked about it, so it is not run here instead.
    /// </summary>
    internal static string DescribeScoopGlobalUpdatesFail() =>
        CoreTools.Translate("While they are delegated, updates of Scoop apps installed for all users fail, since Devolutions Agent does not run Scoop with administrator rights.");

    /// <summary>Whether Scoop is enabled and found, so that its limitation under delegation applies; tests replace it.</summary>
    internal static Func<bool> ScoopIsInUse { get; set; } = () =>
        PEInterface.Managers.Any(manager => manager.Name == "Scoop" && manager.IsEnabled() && manager.IsReady());

    /// <summary>
    /// Why turning the setting off would not stop these updates: audit mode, under which the
    /// Agent runs what its rules deny, the rule that allows them, or the policy's Allow default,
    /// which no rule is behind.
    /// </summary>
    internal static string DescribeWhyThePolicyKeepsThemOn(ElevatedUpdatesInspection inspection) => inspection switch
    {
        { AuditMode: true } => CoreTools.Translate("The package policy is in audit mode, so Devolutions Agent runs these updates whatever its rules say. Turn audit mode off in the policy to turn them off."),
        { State: ElevatedUpdatesPolicyState.AllowedByDefault }
            => CoreTools.Translate("The policy allows every operation that no rule denies. Change the policy to turn these updates off."),
        { CoveringRuleId: { Length: > 0 } rule }
            => CoreTools.Translate("The policy rule {0} allows these updates. Change the policy to turn them off.", rule),
        _ => CoreTools.Translate("Another rule of the package policy allows these updates. Change the policy to turn them off."),
    };

    internal static string DescribeUnreadablePolicy() =>
        CoreTools.Translate("Devolutions Agent could not report its package policy. Make sure that it is installed and running, then try again.");

    internal static string DescribeInvalidPolicy() =>
        CoreTools.Translate("The package policy of Devolutions Agent is invalid. Correct it in the policy editor first.");
}
