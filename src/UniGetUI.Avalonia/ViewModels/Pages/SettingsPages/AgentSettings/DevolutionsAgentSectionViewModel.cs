using Avalonia.Automation;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Devolutions.Now.Policy.Api;
using UniGetUI.Avalonia.Infrastructure;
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
    private readonly Action<bool> _setDelegation;
    private readonly Action<string?, AutomationLiveSetting> _announce;
    private bool _applyingFromStatus;
    private long _refreshGeneration;

    public event EventHandler? OpenPolicyRequested;

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _statusTitle = CoreTools.Translate("Checking Devolutions Agent...");
    [ObservableProperty] private string _statusDetail = "";

    [ObservableProperty] private bool _elevatedUpdatesEnabled;
    [ObservableProperty] private bool _canChangeElevatedUpdates;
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
            value => Settings.Set(Settings.K.UseAgentBroker, value),
            AccessibilityAnnouncementService.Announce)
    {
    }

    public DevolutionsAgentSectionViewModel(
        ElevatedUpdatesSetting setting,
        Func<bool> getDelegation,
        Action<bool> setDelegation,
        Action<string?, AutomationLiveSetting>? announce = null)
    {
        _setting = setting;
        _getDelegation = getDelegation;
        _setDelegation = setDelegation;
        _announce = announce ?? ((_, _) => { });
        _applyingFromStatus = true;
        _delegationEnabled = getDelegation();
        _applyingFromStatus = false;
    }

    [RelayCommand]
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
                StatusDetail = ex.Message;
                CanChangeElevatedUpdates = false;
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

    partial void OnElevatedUpdatesEnabledChanged(bool value)
    {
        if (_applyingFromStatus) return;
        _ = ChangeElevatedUpdatesAsync(value);
    }

    partial void OnDelegationEnabledChanged(bool value)
    {
        if (_applyingFromStatus) return;
        _setDelegation(value);
        _announce(
            CoreTools.Translate("{0} is now {1}",
                CoreTools.Translate("Delegate package operations to the Devolutions Agent broker"),
                value ? CoreTools.Translate("Enabled") : CoreTools.Translate("Disabled")),
            AutomationLiveSetting.Polite);
        _ = RefreshAsync();
    }

    private async Task ChangeElevatedUpdatesAsync(bool enable)
    {
        IsApplying = true;
        CanChangeElevatedUpdates = false;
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
        }
        catch (Exception ex)
        {
            Logger.Error("[ElevatedUpdates] Could not change the elevated updates setting");
            Logger.Error(ex);
            ElevatedUpdatesError = CoreTools.Translate("The package policy could not be changed: {0}", ex.Message);
            HasElevatedUpdatesError = true;
        }
        finally
        {
            IsApplying = false;
        }

        // Show what is actually in effect now, which also undoes the switch when nothing changed.
        await RefreshAsync();

        // The switch may have flipped back: say why, or say where it ended up.
        if (HasElevatedUpdatesError)
        {
            _announce(ElevatedUpdatesError, AutomationLiveSetting.Assertive);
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

        _applyingFromStatus = true;
        try
        {
            ElevatedUpdatesEnabled = status.IsOn;
            DelegationEnabled = status.DelegationEnabled;
        }
        finally
        {
            _applyingFromStatus = false;
        }

        CanChangeElevatedUpdates = !IsApplying && (status.CanTurnOn || status.CanTurnOff);
        ElevatedUpdatesNote = DescribeNote(status);
        HasElevatedUpdatesNote = ElevatedUpdatesNote.Length > 0;
    }

    internal static (string Title, string Detail) DescribeStatus(ElevatedUpdatesStatus status)
    {
        if (status.Snapshot is { } snapshot)
        {
            string title = CoreTools.Translate("Devolutions Agent is running");
            return snapshot.State switch
            {
                PolicyManagementState.Active when snapshot.Policy is { } policy => (
                    title,
                    CoreTools.Translate("Package policy: {0}, with {1} rules", policy.Metadata.Id, policy.Rules.Count)),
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
            BrokerPolicyManagementStatus.AgentUnavailable or BrokerPolicyManagementStatus.BrokerNotRunning => (
                CoreTools.Translate("Devolutions Agent is not running"),
                CoreTools.Translate("Install or start Devolutions Agent to update apps without administrator prompts.")),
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
            _ => (
                CoreTools.Translate("Devolutions Agent could not report its package policy"),
                status.Management.ErrorMessage ?? ""),
        };

        static (string, string) ToTuple(BrokerFailureDescription description) =>
            (description.Title, description.Message);
    }

    internal static string DescribeNote(ElevatedUpdatesStatus status)
    {
        if (!status.AgentAvailable)
            return "";

        // What keeps the switch from being turned on, or what it lets through, comes first: it
        // matters more than which rule allows the updates.
        if (ElevatedUpdatesSetting.DescribeWhyThePolicyPreventsTurningOn(status.Inspection) is { } reason
            && (!status.IsOn || status.Inspection.State == ElevatedUpdatesPolicyState.BlockedByRule))
            return reason;

        if (status.IsOn && status.Inspection.AuditMode)
        {
            return CoreTools.Translate(
                "The package policy is in audit mode, so Devolutions Agent also runs operations the policy denies.");
        }

        if (status.IsOn && status.Inspection.OutsideValidityWindow)
        {
            return CoreTools.Translate(
                "The package policy is outside its validity dates, so Devolutions Agent refuses every operation until it is valid again.");
        }

        switch (status.Inspection.State)
        {
            case ElevatedUpdatesPolicyState.AllowedByOtherRule:
                return status.DelegationEnabled
                    ? CoreTools.Translate("The policy rule {0} allows these updates. Change the policy to turn them off.", status.Inspection.CoveringRuleId ?? "")
                    : CoreTools.Translate("The policy rule {0} already allows these updates.", status.Inspection.CoveringRuleId ?? "");
            case ElevatedUpdatesPolicyState.AllowedByDefault:
                return status.DelegationEnabled
                    ? CoreTools.Translate("The policy allows every operation that no rule denies. Change the policy to turn these updates off.")
                    : CoreTools.Translate("The policy already allows every operation that no rule denies.");
        }

        // Explain only a switch that cannot be changed: one that can needs no note.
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
