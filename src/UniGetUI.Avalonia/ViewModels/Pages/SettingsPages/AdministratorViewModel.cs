using Avalonia.Automation;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Avalonia.ViewModels;
using UniGetUI.Avalonia.Views.Pages.SettingsPages;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.SettingsEngine.SecureSettings;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.AgentBroker.PolicyManagement;

namespace UniGetUI.Avalonia.ViewModels.Pages.SettingsPages;

public partial class AdministratorViewModel : ViewModelBase, IDisposable
{
    private readonly IAutoElevateUpdatesPolicyService _autoElevateUpdatesPolicyService;
    private readonly Func<bool> _isWindows;
    private readonly Action<string?, AutomationLiveSetting> _announce;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private CancellationTokenSource? _loadCancellation;
    private AutoElevateUpdatesPolicyInspection? _lastInspection;
    private int _isDisposed;

    public event EventHandler? RestartRequired;
    public event EventHandler<Type>? NavigationRequested;

    // ── Warning banner strings ────────────────────────────────────────────
    public string WarningTitle { get; } = CoreTools.Translate("Warning") + "!";

    public string WarningBody1 { get; } =
        CoreTools.Translate("The following settings may pose a security risk, hence they are disabled by default.")
        + " "
        + CoreTools.Translate("Enable the settings below if and only if you fully understand what they do, and the implications they may have.");

    public string WarningBody2 { get; } =
        CoreTools.Translate("The settings will list, in their descriptions, the potential security issues they may have.");

    public string AutoElevateUpdatesDescription { get; } = CoreTools.FormatAsTwoLines(
        CoreTools.Translate(
            "When enabled, updates of already-installed packages run with administrator rights through Devolutions Agent without repeated UAC prompts, while installing new packages still prompts for UAC. Turning this on or off updates the Agent policy once via UAC."));

    public bool IsWindows { get; }

    // ── Observable state ─────────────────────────────────────────────────
    /// <summary>True when elevation is NOT prohibited — controls enabled-state of the cache-admin-rights cards.</summary>
    [ObservableProperty] private bool _isElevationEnabled;

    /// <summary>Mirrors AllowCLIArguments toggle — controls IsEnabled of AllowImportingCLIArguments.</summary>
    [ObservableProperty] private bool _isCLIArgumentsEnabled;

    /// <summary>Mirrors AllowPrePostOpCommand toggle — controls IsEnabled of AllowImportingPrePostInstallCommands.</summary>
    [ObservableProperty] private bool _isPrePostCommandsEnabled;

    /// <summary>Mirrors UseAgentBroker toggle — when true, all operations already route to the broker.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAutoElevateUpdatesToggleEnabled))]
    private bool _isUseAgentBrokerEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutoElevateUpdatesStateLabel))]
    [NotifyPropertyChangedFor(nameof(AutoElevateUpdatesTitleOpacity))]
    private bool _autoElevateUpdatesEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAutoElevateUpdatesToggleEnabled))]
    [NotifyPropertyChangedFor(nameof(AutoElevateUpdatesStateLabel))]
    private bool _isAutoElevateUpdatesBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAutoElevateUpdatesToggleEnabled))]
    private bool _isAutoElevateUpdatesAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAutoElevateUpdatesStatus))]
    private string _autoElevateUpdatesStatusText = "";

    [ObservableProperty] private bool _isAutoElevateUpdatesError;

    public bool HasAutoElevateUpdatesStatus => !string.IsNullOrEmpty(AutoElevateUpdatesStatusText);

    public bool IsAutoElevateUpdatesToggleEnabled =>
        IsWindows
        && !IsAutoElevateUpdatesBusy
        && !IsUseAgentBrokerEnabled
        && IsAutoElevateUpdatesAvailable;

    public string AutoElevateUpdatesStateLabel =>
        IsAutoElevateUpdatesBusy
            ? CoreTools.Translate("Updating...")
            : AutoElevateUpdatesEnabled
                ? CoreTools.Translate("Enabled")
                : CoreTools.Translate("Disabled");

    public double AutoElevateUpdatesTitleOpacity => AutoElevateUpdatesEnabled ? 1.0 : 0.7;

    public AdministratorViewModel()
        : this(
            new AutoElevateUpdatesPolicyService(),
            OperatingSystem.IsWindows,
            AccessibilityAnnouncementService.Announce)
    {
    }

    internal AdministratorViewModel(
        IAutoElevateUpdatesPolicyService autoElevateUpdatesPolicyService,
        Func<bool>? isWindows = null,
        Action<string?, AutomationLiveSetting>? announce = null)
    {
        _autoElevateUpdatesPolicyService =
            autoElevateUpdatesPolicyService ?? throw new ArgumentNullException(nameof(autoElevateUpdatesPolicyService));
        _isWindows = isWindows ?? OperatingSystem.IsWindows;
        _announce = announce ?? AccessibilityAnnouncementService.Announce;
        IsWindows = _isWindows();

        _isElevationEnabled = !Settings.Get(Settings.K.ProhibitElevation);
        _isCLIArgumentsEnabled = SecureSettings.Get(SecureSettings.K.AllowCLIArguments);
        _isPrePostCommandsEnabled = SecureSettings.Get(SecureSettings.K.AllowPrePostOpCommand);
        _isUseAgentBrokerEnabled = Settings.Get(Settings.K.UseAgentBroker);
        _autoElevateUpdatesEnabled = Settings.Get(Settings.K.UseAgentBrokerForUpdates);
        _isAutoElevateUpdatesAvailable = IsWindows && !_isUseAgentBrokerEnabled;

        if (_isUseAgentBrokerEnabled && IsWindows)
        {
            _autoElevateUpdatesStatusText = CoreTools.Translate(
                "All package operations are already delegated to the Devolutions Agent broker above.");
        }
    }

    // ── Auto-elevate updates policy sync & toggle ────────────────────────

    public async Task LoadAutoElevateUpdatesStateAsync(CancellationToken cancellationToken = default)
    {
        if (!IsWindows || Volatile.Read(ref _isDisposed) != 0)
            return;

        var linked = CancellationTokenSource.CreateLinkedTokenSource(
            _lifetimeCancellation.Token,
            cancellationToken);
        CancellationTokenSource? previous = Interlocked.Exchange(ref _loadCancellation, linked);
        try
        {
            previous?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            IsUseAgentBrokerEnabled = Settings.Get(Settings.K.UseAgentBroker);
            bool localEnabled = Settings.Get(Settings.K.UseAgentBrokerForUpdates);

            if (IsUseAgentBrokerEnabled)
            {
                AutoElevateUpdatesEnabled = localEnabled;
                IsAutoElevateUpdatesAvailable = false;
                IsAutoElevateUpdatesError = false;
                AutoElevateUpdatesStatusText = CoreTools.Translate(
                    "All package operations are already delegated to the Devolutions Agent broker above.");
                return;
            }

            AutoElevateUpdatesPolicyInspection inspection = await _autoElevateUpdatesPolicyService
                .InspectAsync(linked.Token);
            if (linked.IsCancellationRequested || Volatile.Read(ref _isDisposed) != 0)
                return;

            _lastInspection = inspection;
            ApplyInspectionState(inspection, Settings.Get(Settings.K.UseAgentBrokerForUpdates));
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.Warn($"[AdministratorViewModel] Failed to inspect auto-elevate updates policy: {ex}");
            if (Volatile.Read(ref _isDisposed) != 0)
                return;

            IsAutoElevateUpdatesAvailable = false;
            IsAutoElevateUpdatesError = true;
            AutoElevateUpdatesStatusText = CoreTools.Translate(
                "Could not check Devolutions Agent policy status.");
        }
        finally
        {
            Interlocked.CompareExchange(ref _loadCancellation, null, linked);
            linked.Dispose();
        }
    }

    public async Task SetAutoElevateUpdatesAsync(
        bool desiredValue,
        CancellationToken cancellationToken = default)
    {
        if (!IsWindows || Volatile.Read(ref _isDisposed) != 0 || IsAutoElevateUpdatesBusy)
            return;

        IsUseAgentBrokerEnabled = Settings.Get(Settings.K.UseAgentBroker);
        if (IsUseAgentBrokerEnabled)
        {
            RevertAutoElevateUpdatesToggle(Settings.Get(Settings.K.UseAgentBrokerForUpdates));
            IsAutoElevateUpdatesError = false;
            AutoElevateUpdatesStatusText = CoreTools.Translate(
                "All package operations are already delegated to the Devolutions Agent broker above.");
            return;
        }

        bool previousValue = AutoElevateUpdatesEnabled;

        // If the policy is externally managed (read-only) or this build cannot write policies,
        // allow local-only toggling whenever the active policy already allows elevated updates.
        if (_lastInspection is { CanWritePolicy: false, HasElevatedUpdateRules: true } readOnlyWithRules)
        {
            Settings.Set(Settings.K.UseAgentBrokerForUpdates, desiredValue);
            AutoElevateUpdatesEnabled = desiredValue;
            ApplyInspectionState(readOnlyWithRules, desiredValue);
            _announce(
                CoreTools.Translate(
                    desiredValue
                        ? "Automatic update elevation enabled for UniGetUI."
                        : "Automatic update elevation disabled for UniGetUI."),
                AutomationLiveSetting.Polite);
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            _lifetimeCancellation.Token,
            cancellationToken);

        IsAutoElevateUpdatesBusy = true;
        IsAutoElevateUpdatesError = false;
        AutoElevateUpdatesStatusText = CoreTools.Translate("Updating Devolutions Agent policy...");

        try
        {
            AutoElevateUpdatesPolicyWriteResult result = desiredValue
                ? await _autoElevateUpdatesPolicyService.EnableAsync(linked.Token)
                : await _autoElevateUpdatesPolicyService.DisableAsync(linked.Token);

            if (Volatile.Read(ref _isDisposed) != 0)
                return;

            if (result.Succeeded)
            {
                Settings.Set(Settings.K.UseAgentBrokerForUpdates, desiredValue);
                AutoElevateUpdatesEnabled = desiredValue;
                IsAutoElevateUpdatesAvailable = true;
                IsAutoElevateUpdatesError = false;
                _lastInspection = new AutoElevateUpdatesPolicyInspection(
                    desiredValue
                        ? AutoElevateUpdatesPolicyState.EnabledInPolicy
                        : AutoElevateUpdatesPolicyState.DisabledInPolicy,
                    CanWritePolicy: true,
                    HasElevatedUpdateRules: desiredValue);
                AutoElevateUpdatesStatusText = desiredValue
                    ? CoreTools.Translate("Automatic update elevation is enabled in the Devolutions Agent policy.")
                    : CoreTools.Translate("Automatic update elevation rules were removed from the Devolutions Agent policy.");
                _announce(AutoElevateUpdatesStatusText, AutomationLiveSetting.Polite);
                return;
            }

            if (result.Status is AutoElevateUpdatesPolicyWriteStatus.ReadOnlyPolicy
                && result.HasElevatedUpdateRules)
            {
                Settings.Set(Settings.K.UseAgentBrokerForUpdates, desiredValue);
                AutoElevateUpdatesEnabled = desiredValue;
                _lastInspection = new AutoElevateUpdatesPolicyInspection(
                    AutoElevateUpdatesPolicyState.ReadOnlyPolicy,
                    CanWritePolicy: false,
                    HasElevatedUpdateRules: true,
                    ReadOnlyReason: result.ReadOnlyReason);
                ApplyInspectionState(_lastInspection, desiredValue);
                _announce(AutoElevateUpdatesStatusText, AutomationLiveSetting.Polite);
                return;
            }

            RevertAutoElevateUpdatesToggle(previousValue);
            ApplyWriteFailure(result);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            if (Volatile.Read(ref _isDisposed) == 0)
            {
                RevertAutoElevateUpdatesToggle(previousValue);
                IsAutoElevateUpdatesError = true;
                AutoElevateUpdatesStatusText = CoreTools.Translate(
                    "Administrator approval was canceled. No changes were saved.");
                _announce(AutoElevateUpdatesStatusText, AutomationLiveSetting.Assertive);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"[AdministratorViewModel] Failed to update auto-elevate updates policy: {ex}");
            if (Volatile.Read(ref _isDisposed) == 0)
            {
                RevertAutoElevateUpdatesToggle(previousValue);
                IsAutoElevateUpdatesError = true;
                AutoElevateUpdatesStatusText = CoreTools.Translate(
                    "Could not update the Devolutions Agent policy. No changes were saved.");
                _announce(AutoElevateUpdatesStatusText, AutomationLiveSetting.Assertive);
            }
        }
        finally
        {
            if (Volatile.Read(ref _isDisposed) == 0)
            {
                IsAutoElevateUpdatesBusy = false;
            }
        }
    }

    private void RevertAutoElevateUpdatesToggle(bool previousValue)
    {
        AutoElevateUpdatesEnabled = previousValue;
        // Raise even when the backing value already matches so a two-way ToggleSwitch snaps back.
        OnPropertyChanged(nameof(AutoElevateUpdatesEnabled));
    }

    private void ApplyInspectionState(
        AutoElevateUpdatesPolicyInspection inspection,
        bool localEnabled)
    {
        if (IsUseAgentBrokerEnabled)
        {
            AutoElevateUpdatesEnabled = localEnabled;
            IsAutoElevateUpdatesAvailable = false;
            IsAutoElevateUpdatesError = false;
            AutoElevateUpdatesStatusText = CoreTools.Translate(
                "All package operations are already delegated to the Devolutions Agent broker above.");
            return;
        }

        switch (inspection.State)
        {
            case AutoElevateUpdatesPolicyState.EnabledInPolicy:
                IsAutoElevateUpdatesAvailable = true;
                AutoElevateUpdatesEnabled = localEnabled;
                IsAutoElevateUpdatesError = false;
                AutoElevateUpdatesStatusText = "";
                break;

            case AutoElevateUpdatesPolicyState.PartiallyEnabledInPolicy:
                IsAutoElevateUpdatesAvailable = true;
                AutoElevateUpdatesEnabled = localEnabled;
                IsAutoElevateUpdatesError = false;
                AutoElevateUpdatesStatusText = localEnabled
                    ? CoreTools.Translate(
                        "Some managed update-elevation rules are missing or modified in the Devolutions Agent policy. Turn this setting off and on again to restore them.")
                    : "";
                break;

            case AutoElevateUpdatesPolicyState.DisabledInPolicy:
            case AutoElevateUpdatesPolicyState.PolicyMissing:
                IsAutoElevateUpdatesAvailable = true;
                AutoElevateUpdatesEnabled = false;
                IsAutoElevateUpdatesError = false;
                AutoElevateUpdatesStatusText = localEnabled
                    ? CoreTools.Translate(
                        "Update-elevation rules are not active in the Devolutions Agent policy. Turn this setting on again to add them.")
                    : "";
                break;

            case AutoElevateUpdatesPolicyState.ReadOnlyPolicy:
                if (inspection.HasElevatedUpdateRules)
                {
                    IsAutoElevateUpdatesAvailable = true;
                    AutoElevateUpdatesEnabled = localEnabled;
                    IsAutoElevateUpdatesError = false;
                    AutoElevateUpdatesStatusText = CoreTools.Translate(
                        "The Devolutions Agent policy is managed externally and already allows elevated updates. Changing this toggle only updates UniGetUI's local routing.");
                }
                else
                {
                    IsAutoElevateUpdatesAvailable = false;
                    AutoElevateUpdatesEnabled = false;
                    IsAutoElevateUpdatesError = false;
                    AutoElevateUpdatesStatusText = CoreTools.Translate(
                        "The Devolutions Agent policy is read-only and managed externally, so UniGetUI cannot change it.");
                }
                break;

            case AutoElevateUpdatesPolicyState.WriteIneligible:
                if (inspection.HasElevatedUpdateRules)
                {
                    IsAutoElevateUpdatesAvailable = true;
                    AutoElevateUpdatesEnabled = localEnabled;
                    IsAutoElevateUpdatesError = false;
                    AutoElevateUpdatesStatusText = CoreTools.Translate(
                        "Policy changes require an installed, signed copy of UniGetUI. Because the active policy already allows elevated updates, changing this toggle only updates UniGetUI's local routing.");
                }
                else
                {
                    IsAutoElevateUpdatesAvailable = false;
                    AutoElevateUpdatesEnabled = localEnabled;
                    IsAutoElevateUpdatesError = false;
                    AutoElevateUpdatesStatusText = CoreTools.Translate(
                        "Policy changes require an installed, signed copy of UniGetUI.");
                }
                break;

            case AutoElevateUpdatesPolicyState.InvalidPolicy:
                IsAutoElevateUpdatesAvailable = false;
                AutoElevateUpdatesEnabled = localEnabled;
                IsAutoElevateUpdatesError = true;
                AutoElevateUpdatesStatusText = CoreTools.Translate(
                    "The active Devolutions Agent policy is invalid. Open the policy inspector below to review and fix it.");
                break;

            case AutoElevateUpdatesPolicyState.UnsupportedAgent:
                IsAutoElevateUpdatesAvailable = false;
                AutoElevateUpdatesEnabled = localEnabled;
                IsAutoElevateUpdatesError = false;
                AutoElevateUpdatesStatusText = CoreTools.Translate(
                    "This version of Devolutions Agent does not support policy management.");
                break;

            case AutoElevateUpdatesPolicyState.AgentUnavailable:
            default:
                IsAutoElevateUpdatesAvailable = false;
                AutoElevateUpdatesEnabled = localEnabled;
                IsAutoElevateUpdatesError = false;
                AutoElevateUpdatesStatusText = CoreTools.Translate(
                    "Devolutions Agent is not available. Start the service to manage automatic update elevation.");
                break;
        }
    }

    private void ApplyWriteFailure(AutoElevateUpdatesPolicyWriteResult result)
    {
        IsAutoElevateUpdatesError = true;
        switch (result.Status)
        {
            case AutoElevateUpdatesPolicyWriteStatus.UserCanceled:
                AutoElevateUpdatesStatusText = CoreTools.Translate(
                    "Administrator approval was canceled. No changes were saved.");
                break;

            case AutoElevateUpdatesPolicyWriteStatus.StaleConflict:
                AutoElevateUpdatesStatusText = CoreTools.Translate(
                    "The Devolutions Agent policy changed while saving. Try again.");
                break;

            case AutoElevateUpdatesPolicyWriteStatus.ReadOnlyPolicy:
                IsAutoElevateUpdatesAvailable = false;
                AutoElevateUpdatesStatusText = CoreTools.Translate(
                    "The Devolutions Agent policy is read-only and managed externally, so UniGetUI cannot change it.");
                break;

            case AutoElevateUpdatesPolicyWriteStatus.InvalidPolicy:
                IsAutoElevateUpdatesAvailable = false;
                AutoElevateUpdatesStatusText = CoreTools.Translate(
                    "The active Devolutions Agent policy is invalid. Open the policy inspector below to review and fix it.");
                break;

            case AutoElevateUpdatesPolicyWriteStatus.AgentUnavailable:
                IsAutoElevateUpdatesAvailable = false;
                AutoElevateUpdatesStatusText = CoreTools.Translate(
                    "Devolutions Agent is not available. Start the service to manage automatic update elevation.");
                break;

            case AutoElevateUpdatesPolicyWriteStatus.UnsupportedAgent:
                IsAutoElevateUpdatesAvailable = false;
                AutoElevateUpdatesStatusText = CoreTools.Translate(
                    "This version of Devolutions Agent does not support policy management.");
                break;

            case AutoElevateUpdatesPolicyWriteStatus.WriteIneligible:
                IsAutoElevateUpdatesAvailable = result.HasElevatedUpdateRules;
                AutoElevateUpdatesStatusText = CoreTools.Translate(
                    "Policy changes require an installed, signed copy of UniGetUI.");
                break;

            case AutoElevateUpdatesPolicyWriteStatus.WriteResultUnknown:
                AutoElevateUpdatesStatusText = CoreTools.Translate(
                    "The policy write result could not be confirmed. Refresh or inspect the policy before retrying.");
                break;

            case AutoElevateUpdatesPolicyWriteStatus.ValidationFailed:
                AutoElevateUpdatesStatusText = CoreTools.Translate(
                    "Devolutions Agent rejected the generated policy rules. No changes were saved.");
                break;

            default:
                AutoElevateUpdatesStatusText = CoreTools.Translate(
                    "Could not update the Devolutions Agent policy. No changes were saved.");
                break;
        }

        _announce(AutoElevateUpdatesStatusText, AutomationLiveSetting.Assertive);
    }

    // ── Commands ─────────────────────────────────────────────────────────

    [RelayCommand]
    private static void RestartCache() => _ = CoreTools.ResetUACForCurrentProcess();

    [RelayCommand]
    private void ShowRestartRequired() => RestartRequired?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void RefreshElevationState()
    {
        IsElevationEnabled = !Settings.Get(Settings.K.ProhibitElevation);
        RestartRequired?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void RefreshUseAgentBrokerState()
    {
        IsUseAgentBrokerEnabled = Settings.Get(Settings.K.UseAgentBroker);
        if (IsUseAgentBrokerEnabled)
        {
            IsAutoElevateUpdatesAvailable = false;
            IsAutoElevateUpdatesError = false;
            AutoElevateUpdatesStatusText = CoreTools.Translate(
                "All package operations are already delegated to the Devolutions Agent broker above.");
        }
        else if (_lastInspection is not null)
        {
            ApplyInspectionState(_lastInspection, Settings.Get(Settings.K.UseAgentBrokerForUpdates));
        }
        else
        {
            _ = LoadAutoElevateUpdatesStateAsync();
        }
    }

    [RelayCommand]
    private void RefreshCLIState()
    {
        IsCLIArgumentsEnabled = SecureSettings.Get(SecureSettings.K.AllowCLIArguments);
    }

    [RelayCommand]
    private void RefreshPrePostState()
    {
        IsPrePostCommandsEnabled = SecureSettings.Get(SecureSettings.K.AllowPrePostOpCommand);
    }

    [RelayCommand]
    private void NavigateToAgentPolicyInspector() =>
        NavigationRequested?.Invoke(this, typeof(AgentPolicyInspector));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
            return;

        _lifetimeCancellation.Cancel();
        _lifetimeCancellation.Dispose();
    }
}
