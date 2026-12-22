using Avalonia.Automation;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Devolutions.Now.Policy.Api;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages.PolicyEditor;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.AgentBroker;
using UniGetUI.PackageEngine.AgentBroker.PolicyManagement;

namespace UniGetUI.Avalonia.ViewModels.Pages.SettingsPages.AgentSettings;

/// <summary>
/// The Devolutions Agent section of the administrator settings: what the Agent is doing, the
/// "update installed apps without administrator prompts" setting, and whether operations are
/// delegated to it at all.
/// </summary>
public partial class DevolutionsAgentSectionViewModel : ViewModelBase
{
    private readonly ElevatedUpdatesSetting _setting;
    private readonly Func<bool> _getDelegation;
    private readonly Func<bool> _getElevationProhibited;
    private readonly Action<bool> _setDelegation;
    private readonly Action<string?, AutomationLiveSetting> _announce;
    private bool _applyingFromStatus;
    private bool _changing;
    // Whether updates without prompts were on when the status was last read.
    private bool _confirmedElevatedUpdates;
    private long _refreshGeneration;

    public event EventHandler? OpenPolicyRequested;

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _statusTitle = CoreTools.Translate("Checking Devolutions Agent...");
    [ObservableProperty] private string _statusDetail = "";

    [ObservableProperty] private bool _elevatedUpdatesEnabled;
    [ObservableProperty] private bool _canChangeElevatedUpdates;
    [ObservableProperty] private bool _canRemoveHiddenRule;
    [ObservableProperty] private bool _isApplying;
    [ObservableProperty] private string _elevatedUpdatesNote = "";
    [ObservableProperty] private bool _hasElevatedUpdatesNote;
    [ObservableProperty] private string _elevatedUpdatesError = "";
    [ObservableProperty] private bool _hasElevatedUpdatesError;

    [ObservableProperty] private bool _delegationEnabled;

    public DevolutionsAgentSectionViewModel()
        : this(
            new ElevatedUpdatesSetting(),
            () => Settings.Get(Settings.K.UseAgentBroker),
            AgentDelegation.Set,
            AccessibilityAnnouncementService.Announce)
    {
    }

    public DevolutionsAgentSectionViewModel(
        ElevatedUpdatesSetting setting,
        Func<bool> getDelegation,
        Action<bool> setDelegation,
        Action<string?, AutomationLiveSetting>? announce = null,
        Func<bool>? getElevationProhibited = null)
    {
        _setting = setting;
        _getDelegation = getDelegation;
        _getElevationProhibited = getElevationProhibited ?? (() => Settings.Get(Settings.K.ProhibitElevation));
        _setDelegation = setDelegation;
        _announce = announce ?? ((_, _) => { });
        _applyingFromStatus = true;
        _delegationEnabled = getDelegation();
        _applyingFromStatus = false;
    }

    /// <summary>
    /// Refreshes at the user's request and announces the result, since it may change only the
    /// detail under a title that stays the same.
    /// </summary>
    [RelayCommand]
    internal async Task RefreshAndAnnounceAsync()
    {
        await RefreshAsync();
        string message = string.IsNullOrEmpty(StatusDetail) ? StatusTitle : $"{StatusTitle}. {StatusDetail}";
        _announce(message, AutomationLiveSetting.Polite);
    }

    public async Task RefreshAsync()
    {
        long generation = Interlocked.Increment(ref _refreshGeneration);
        IsLoading = true;
        try
        {
            ElevatedUpdatesStatus status = await _setting.ReadAsync(CancellationToken.None);
            if (generation == Interlocked.Read(ref _refreshGeneration))
                Apply(status);
        }
        catch (Exception ex)
        {
            Logger.Warn("[ElevatedUpdates] Could not read the Devolutions Agent status");
            Logger.Warn(ex);
            if (generation == Interlocked.Read(ref _refreshGeneration))
            {
                StatusTitle = CoreTools.Translate("Devolutions Agent could not report its package policy");
                StatusDetail = SanitizeMessage(ex);
                CanChangeElevatedUpdates = false;
                CanRemoveHiddenRule = false;
                // A switch the user just flipped would otherwise keep showing what they asked for,
                // which a change that failed did not do: show what was last confirmed instead, and
                // delegation as it is stored. The note described a status that no longer holds.
                _applyingFromStatus = true;
                try
                {
                    // What is stored here still turns it off: delegation off, or elevation prohibited.
                    bool delegation = _getDelegation();
                    ElevatedUpdatesEnabled = _confirmedElevatedUpdates && delegation && !_getElevationProhibited();
                    DelegationEnabled = delegation;
                }
                finally
                {
                    _applyingFromStatus = false;
                }
                ElevatedUpdatesNote = "";
                HasElevatedUpdatesNote = false;
                // A change the tip started has ended by now, or is still under way: the spinner
                // and the delegation switch follow that, as when the status could be read.
                UpdateApplying();
            }
        }
        finally
        {
            if (generation == Interlocked.Read(ref _refreshGeneration))
                IsLoading = false;
        }
    }

    [RelayCommand]
    private void OpenPolicy() => OpenPolicyRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Removes the rule UniGetUI manages while a Deny rule hides it, so that the updates do not
    /// come back once that Deny rule is gone. The switch is already off.
    /// </summary>
    [RelayCommand]
    internal Task RemoveHiddenRuleAsync() => ChangeElevatedUpdatesAsync(false, removingHiddenRule: true);

    partial void OnElevatedUpdatesEnabledChanged(bool value)
    {
        if (_applyingFromStatus) return;
        _ = ChangeElevatedUpdatesAsync(value);
    }

    partial void OnDelegationEnabledChanged(bool value)
    {
        if (_applyingFromStatus) return;
        // A change of the setting under way (from the tip) sets delegation itself when it ends:
        // show what is in effect instead of racing it.
        if (ElevatedUpdatesSetting.IsChanging)
        {
            _ = RefreshAsync();
            return;
        }

        _setDelegation(value);
        _announce(
            CoreTools.Translate("{0} is now {1}",
                CoreTools.Translate("Delegate package operations to the Devolutions Agent broker"),
                value ? CoreTools.Translate("Enabled") : CoreTools.Translate("Disabled")),
            AutomationLiveSetting.Polite);
        _ = RefreshAsync();
    }

    /// <summary>
    /// Called once the setting changed anywhere, such as from the tip: a change that applied is
    /// what the switch keeps should the Agent not answer the read that follows.
    /// </summary>
    public Task OnSettingChangedAsync(bool? appliedValue)
    {
        if (appliedValue is { } value)
            _confirmedElevatedUpdates = value;
        return RefreshAsync();
    }

    /// <summary>
    /// Called when the setting starts changing anywhere, such as from the tip: both switches stay
    /// disabled until the change ends and the section reads it again.
    /// </summary>
    public void OnChangeStarted()
    {
        UpdateApplying();
        if (IsApplying)
        {
            CanChangeElevatedUpdates = false;
            CanRemoveHiddenRule = false;
        }
    }

    private void UpdateApplying() => IsApplying = _changing || ElevatedUpdatesSetting.IsChanging;

    private async Task ChangeElevatedUpdatesAsync(bool enable, bool removingHiddenRule = false)
    {
        _changing = true;
        bool applied = false;
        bool? ruleLeft = null;
        UpdateApplying();
        CanChangeElevatedUpdates = false;
        CanRemoveHiddenRule = false;
        ElevatedUpdatesError = "";
        HasElevatedUpdatesError = false;
        try
        {
            ElevatedUpdatesChangeOutcome outcome = enable
                ? await _setting.TurnOnAsync(CancellationToken.None)
                : await _setting.TurnOffAsync(CancellationToken.None);
            if (outcome is { Status: ElevatedUpdatesChangeStatus.Failed, Message: { } message })
            {
                ElevatedUpdatesError = message;
                HasElevatedUpdatesError = true;
            }
            else if (outcome.Status == ElevatedUpdatesChangeStatus.Applied)
            {
                applied = true;
                ruleLeft = outcome.LeftRuleWithManagedId;
                // What the switch keeps while the Agent does not answer: the read that follows may
                // not reach it, and would otherwise put back what this change replaced.
                _confirmedElevatedUpdates = enable;
            }
        }
        catch (Exception ex)
        {
            Logger.Error("[ElevatedUpdates] Could not change the elevated updates setting");
            Logger.Error(ex);
            ElevatedUpdatesError = CoreTools.Translate("The package policy could not be changed: {0}", SanitizeMessage(ex));
            HasElevatedUpdatesError = true;
        }
        finally
        {
            _changing = false;
            UpdateApplying();
        }

        // Show what is actually in effect now, which also undoes the switch when nothing changed.
        await RefreshAsync();

        // The switch may have flipped back: say why, or say where it ended up.
        if (HasElevatedUpdatesError)
        {
            _announce(ElevatedUpdatesError, AutomationLiveSetting.Assertive);
        }
        // Only a removal that applied and left no rule with that id: one whose prompt was
        // dismissed left the rule in place, and one an administrator edited since is kept.
        else if (removingHiddenRule && applied && ruleLeft == false)
        {
            _announce(
                CoreTools.Translate("The policy rule {0} was removed.", ElevatedUpdatesRule.RuleId),
                AutomationLiveSetting.Polite);
        }
        else if (removingHiddenRule && applied && ruleLeft == true)
        {
            _announce(
                CoreTools.Translate("The policy rule {0} was changed by someone else, so UniGetUI left it in the policy.", ElevatedUpdatesRule.RuleId),
                AutomationLiveSetting.Polite);
        }
        else
        {
            _announce(
                CoreTools.Translate("{0} is now {1}",
                    CoreTools.Translate("Update installed apps without administrator prompts"),
                    ElevatedUpdatesEnabled ? CoreTools.Translate("Enabled") : CoreTools.Translate("Disabled")),
                AutomationLiveSetting.Polite);
        }
    }

    private void Apply(ElevatedUpdatesStatus status)
    {
        (StatusTitle, StatusDetail) = DescribeStatus(status);

        // An Agent that does not answer says nothing about its policy: the rule is still there,
        // and applies again once it is back, so the switch keeps what was last confirmed (the
        // status title says the Agent is not running), unless delegation was turned off or
        // elevation prohibited here, which turn it off whatever the policy says.
        if (status.AgentAvailable)
            _confirmedElevatedUpdates = status.IsOn;
        _applyingFromStatus = true;
        try
        {
            ElevatedUpdatesEnabled = _confirmedElevatedUpdates && status.DelegationEnabled && !status.ElevationProhibited;
            DelegationEnabled = status.DelegationEnabled;
        }
        finally
        {
            _applyingFromStatus = false;
        }

        UpdateApplying();
        CanChangeElevatedUpdates = !IsApplying && (status.CanTurnOn || status.CanTurnOff);
        CanRemoveHiddenRule = !IsApplying && status.CanRemoveHiddenRule;
        ElevatedUpdatesNote = DescribeNote(status);
        HasElevatedUpdatesNote = ElevatedUpdatesNote.Length > 0;
    }

    // What the Agent answered may end up in an exception's message.
    private static string SanitizeMessage(Exception ex) =>
        PolicyFindingPresentation.SanitizeAgentText(ex.Message, BrokerPolicyManagementLimits.MaxSanitizedTextLength);

    internal static (string Title, string Detail) DescribeStatus(ElevatedUpdatesStatus status)
    {
        if (status.Snapshot is { } snapshot)
        {
            string title = CoreTools.Translate("Devolutions Agent is running");
            return snapshot.State switch
            {
                PolicyManagementState.Active when snapshot.Policy is { } policy => (
                    title,
                    policy.Rules.Count == 1
                        ? CoreTools.Translate("Package policy: {0}, with 1 rule", policy.Metadata.Id)
                        : CoreTools.Translate("Package policy: {0}, with {1} rules", policy.Metadata.Id, policy.Rules.Count)),
                PolicyManagementState.Missing => (
                    title,
                    CoreTools.Translate("It has no package policy yet.")),
                _ => (
                    title,
                    CoreTools.Translate("Its package policy is invalid. Open the policy to see why.")),
            };
        }

        return status.Management.Status switch
        {
            BrokerPolicyManagementStatus.AgentUnavailable => (
                CoreTools.Translate("Devolutions Agent is not running"),
                CoreTools.Translate("Install or start Devolutions Agent to update apps without administrator prompts.")),
            // The Agent may be running with its package broker disabled, or be a version without one.
            BrokerPolicyManagementStatus.BrokerNotRunning =>
                ToTuple(BrokerFailureDescriber.DescribeBrokerNotRunning()),
            BrokerPolicyManagementStatus.ClientRejected =>
                ToTuple(BrokerFailureDescriber.DescribeClientRejected()),
            BrokerPolicyManagementStatus.ClientNotAuthorized =>
                ToTuple(BrokerFailureDescriber.DescribeClientNotAuthorized()),
            BrokerPolicyManagementStatus.Unsupported => (
                CoreTools.Translate("Devolutions Agent is out of date"),
                CoreTools.Translate("Update Devolutions Agent to manage its package policy from UniGetUI.")),
            BrokerPolicyManagementStatus.UnsupportedPlatform => (
                CoreTools.Translate("Devolutions Agent is available on Windows only"),
                ""),
            BrokerPolicyManagementStatus.AccessDenied => (
                CoreTools.Translate("Access to policy management was denied"),
                CoreTools.Translate("Devolutions Agent did not authorize UniGetUI to manage the package policy.")),
            BrokerPolicyManagementStatus.InvalidResponse => (
                CoreTools.Translate("The policy management response is invalid"),
                CoreTools.Translate("Devolutions Agent returned a malformed or incompatible policy management response.")),
            BrokerPolicyManagementStatus.UnsafePolicyPath => (
                CoreTools.Translate("The configured policy path is unsafe"),
                CoreTools.Translate("Devolutions Agent refused to manage the configured policy path because it is considered unsafe (for example, a path traversal or reparse point).")),
            BrokerPolicyManagementStatus.UnsupportedPolicyFormat => (
                CoreTools.Translate("The policy file format is unsupported"),
                CoreTools.Translate("Devolutions Agent reported that the configured policy file format is not supported for management.")),
            BrokerPolicyManagementStatus.UnsupportedPolicyFilesystem => (
                CoreTools.Translate("The policy file system is unsupported"),
                CoreTools.Translate("Devolutions Agent reported that the file system hosting the configured policy path is not supported for management.")),
            BrokerPolicyManagementStatus.PolicyUnavailable => (
                CoreTools.Translate("The policy management state is unavailable"),
                CoreTools.Translate("Devolutions Agent supports policy management but could not provide the current state. Review the Agent configuration and try again.")),
            // The Agent's own text: bounded, and without control characters.
            _ => (
                CoreTools.Translate("Devolutions Agent could not report its package policy"),
                PolicyFindingPresentation.SanitizeAgentText(
                    status.Management.ErrorMessage,
                    BrokerPolicyManagementLimits.MaxSanitizedTextLength)),
        };

        static (string, string) ToTuple(BrokerFailureDescription description) =>
            (description.Title, description.Message);
    }

    internal static string DescribeNote(ElevatedUpdatesStatus status)
    {
        if (!status.AgentAvailable)
            return "";

        if (status.ElevationProhibited)
            return ElevatedUpdatesSetting.DescribeElevationProhibited();

        // What keeps the switch from being turned on, or what it lets through, comes first: it
        // matters more than which rule allows the updates.
        if (ElevatedUpdatesSetting.DescribeWhyThePolicyPreventsTurningOn(status.Inspection) is { } reason
            && !status.IsOn)
        {
            return status.CanRemoveHiddenRule
                ? reason + " " + CoreTools.Translate(
                    "The policy rule {0} that UniGetUI added is still in the policy, and allows these updates again once they are no longer denied. Remove it to keep them off.",
                    ElevatedUpdatesRule.RuleId)
                : reason;
        }

        if (status.IsOn && status.Inspection.AuditMode)
        {
            return CoreTools.Translate(
                "The package policy is in audit mode, so Devolutions Agent also runs operations the policy denies.");
        }

        // Turning it on also starts delegating operations, which hides some WinGet updates and
        // makes global Scoop updates fail.
        string delegationNote = status.TurningOnStartsDelegation
            ? " " + ElevatedUpdatesSetting.DescribeWhatDelegationChanges()
            : "";
        switch (status.Inspection.State)
        {
            case ElevatedUpdatesPolicyState.AllowedByOtherRule:
                return status.DelegationEnabled
                    ? ElevatedUpdatesSetting.DescribeWhyThePolicyKeepsThemOn(status.Inspection)
                    : CoreTools.Translate("The policy rule {0} already allows these updates.", status.Inspection.CoveringRuleId ?? "") + delegationNote;
            case ElevatedUpdatesPolicyState.AllowedByDefault:
                return status.DelegationEnabled
                    ? ElevatedUpdatesSetting.DescribeWhyThePolicyKeepsThemOn(status.Inspection)
                    : CoreTools.Translate("The policy already allows every operation that no rule denies.") + delegationNote;
        }

        // Explain only a switch that cannot be changed, or what turning it on also changes.
        if (status.TurningOnStartsDelegation)
            return ElevatedUpdatesSetting.DescribeWhatDelegationChanges();
        if (status.CanTurnOn || status.CanTurnOff)
            return "";

        if (status.Snapshot is { State: PolicyManagementState.Invalid })
            return CoreTools.Translate("Correct the package policy before changing this setting.");

        if (status.Snapshot is { WriteCapability: not PolicyWriteCapability.Writable } readOnly)
        {
            return readOnly.ReadOnlyReason is { } readOnlyReason
                ? AgentPolicyInspectorViewModel.GetAgentReadOnlyReason(readOnlyReason)
                : CoreTools.Translate("Devolutions Agent does not allow changes to its package policy on this computer.");
        }

        return AgentPolicyInspectorViewModel.GetElevationEligibilityReason(status.WriteEligibility.Status);
    }
}
