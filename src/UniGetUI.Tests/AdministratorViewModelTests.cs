using Avalonia.Automation;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages;
using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.AgentBroker.PolicyManagement;
using CoreSettings = UniGetUI.Core.SettingsEngine.Settings;

namespace UniGetUI.Tests;

public sealed class AdministratorViewModelTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        Path.GetTempPath(),
        nameof(AdministratorViewModelTests),
        Guid.NewGuid().ToString("N"));

    public AdministratorViewModelTests()
    {
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        CoreSettings.ResetSettings();
    }

    public void Dispose()
    {
        CoreSettings.ResetSettings();
        CoreData.TEST_DataDirectoryOverride = null;
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ToggleOnSucceedsUpdatesSettingAndSyncsState()
    {
        var policyService = new StubAutoElevateUpdatesPolicyService
        {
            Inspection = new AutoElevateUpdatesPolicyInspection(
                AutoElevateUpdatesPolicyState.PolicyMissing,
                CanWritePolicy: true,
                HasElevatedUpdateRules: false),
            EnableResult = new AutoElevateUpdatesPolicyWriteResult(
                AutoElevateUpdatesPolicyWriteStatus.Succeeded,
                PolicyChanged: true,
                HasElevatedUpdateRules: true),
        };
        List<(string? Message, AutomationLiveSetting Live)> announcements = [];
        using var vm = new AdministratorViewModel(
            policyService,
            isWindows: () => true,
            announce: (message, live) => announcements.Add((message, live)));

        await vm.LoadAutoElevateUpdatesStateAsync();
        Assert.False(vm.AutoElevateUpdatesEnabled);
        Assert.True(vm.IsAutoElevateUpdatesToggleEnabled);

        await vm.SetAutoElevateUpdatesAsync(true);

        Assert.Equal(1, policyService.EnableCalls);
        Assert.True(vm.AutoElevateUpdatesEnabled);
        Assert.True(CoreSettings.Get(CoreSettings.K.UseAgentBrokerForUpdates));
        Assert.False(vm.IsAutoElevateUpdatesError);
        Assert.False(vm.IsAutoElevateUpdatesBusy);
        Assert.Contains(announcements, a => a.Live == AutomationLiveSetting.Polite);
    }

    [Fact]
    public async Task UacCancelRevertsToggleKeepsSettingUnchangedAndShowsError()
    {
        var policyService = new StubAutoElevateUpdatesPolicyService
        {
            Inspection = new AutoElevateUpdatesPolicyInspection(
                AutoElevateUpdatesPolicyState.DisabledInPolicy,
                CanWritePolicy: true,
                HasElevatedUpdateRules: false),
            EnableResult = new AutoElevateUpdatesPolicyWriteResult(
                AutoElevateUpdatesPolicyWriteStatus.UserCanceled),
        };
        List<(string? Message, AutomationLiveSetting Live)> announcements = [];
        using var vm = new AdministratorViewModel(
            policyService,
            isWindows: () => true,
            announce: (message, live) => announcements.Add((message, live)));

        await vm.LoadAutoElevateUpdatesStateAsync();
        int toggleNotifications = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AdministratorViewModel.AutoElevateUpdatesEnabled))
                toggleNotifications++;
        };

        await vm.SetAutoElevateUpdatesAsync(true);

        Assert.False(vm.AutoElevateUpdatesEnabled);
        Assert.False(CoreSettings.Get(CoreSettings.K.UseAgentBrokerForUpdates));
        Assert.True(vm.IsAutoElevateUpdatesError);
        Assert.True(vm.HasAutoElevateUpdatesStatus);
        Assert.Contains("canceled", vm.AutoElevateUpdatesStatusText, StringComparison.OrdinalIgnoreCase);
        Assert.True(toggleNotifications > 0);
        Assert.Contains(announcements, a => a.Live == AutomationLiveSetting.Assertive);
    }

    [Fact]
    public async Task ReadOnlyPolicyWithUpdateRulesAllowsLocalToggleWithoutPolicyWrite()
    {
        var policyService = new StubAutoElevateUpdatesPolicyService
        {
            Inspection = new AutoElevateUpdatesPolicyInspection(
                AutoElevateUpdatesPolicyState.ReadOnlyPolicy,
                CanWritePolicy: false,
                HasElevatedUpdateRules: true),
        };
        using var vm = new AdministratorViewModel(
            policyService,
            isWindows: () => true,
            announce: (_, _) => { });

        await vm.LoadAutoElevateUpdatesStateAsync();
        Assert.True(vm.IsAutoElevateUpdatesToggleEnabled);
        Assert.False(vm.IsAutoElevateUpdatesError);
        Assert.Contains("externally", vm.AutoElevateUpdatesStatusText, StringComparison.OrdinalIgnoreCase);

        await vm.SetAutoElevateUpdatesAsync(true);

        Assert.Equal(0, policyService.EnableCalls);
        Assert.Equal(0, policyService.DisableCalls);
        Assert.True(vm.AutoElevateUpdatesEnabled);
        Assert.True(CoreSettings.Get(CoreSettings.K.UseAgentBrokerForUpdates));
    }

    [Fact]
    public async Task ReadOnlyPolicyWithoutUpdateRulesDisablesToggleAndExplainsWhy()
    {
        var policyService = new StubAutoElevateUpdatesPolicyService
        {
            Inspection = new AutoElevateUpdatesPolicyInspection(
                AutoElevateUpdatesPolicyState.ReadOnlyPolicy,
                CanWritePolicy: false,
                HasElevatedUpdateRules: false),
        };
        using var vm = new AdministratorViewModel(
            policyService,
            isWindows: () => true,
            announce: (_, _) => { });

        await vm.LoadAutoElevateUpdatesStateAsync();

        Assert.False(vm.IsAutoElevateUpdatesToggleEnabled);
        Assert.False(vm.AutoElevateUpdatesEnabled);
        Assert.True(vm.HasAutoElevateUpdatesStatus);
        Assert.Contains("read-only", vm.AutoElevateUpdatesStatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AgentUnavailableDisablesToggleWithFeedback()
    {
        var policyService = new StubAutoElevateUpdatesPolicyService
        {
            Inspection = new AutoElevateUpdatesPolicyInspection(
                AutoElevateUpdatesPolicyState.AgentUnavailable,
                CanWritePolicy: false,
                HasElevatedUpdateRules: false),
        };
        using var vm = new AdministratorViewModel(
            policyService,
            isWindows: () => true,
            announce: (_, _) => { });

        await vm.LoadAutoElevateUpdatesStateAsync();

        Assert.False(vm.IsAutoElevateUpdatesToggleEnabled);
        Assert.True(vm.HasAutoElevateUpdatesStatus);
        Assert.Contains("not available", vm.AutoElevateUpdatesStatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UseAgentBrokerEnabledDisablesUpdatesOnlyToggleAndExplainsOverlap()
    {
        CoreSettings.Set(CoreSettings.K.UseAgentBroker, true);
        var policyService = new StubAutoElevateUpdatesPolicyService
        {
            Inspection = new AutoElevateUpdatesPolicyInspection(
                AutoElevateUpdatesPolicyState.EnabledInPolicy,
                CanWritePolicy: true,
                HasElevatedUpdateRules: true),
        };
        using var vm = new AdministratorViewModel(
            policyService,
            isWindows: () => true,
            announce: (_, _) => { });

        await vm.LoadAutoElevateUpdatesStateAsync();

        Assert.True(vm.IsUseAgentBrokerEnabled);
        Assert.False(vm.IsAutoElevateUpdatesToggleEnabled);
        Assert.Contains("already delegated", vm.AutoElevateUpdatesStatusText, StringComparison.OrdinalIgnoreCase);

        CoreSettings.Set(CoreSettings.K.UseAgentBroker, false);
        vm.RefreshUseAgentBrokerStateCommand.Execute(null);
        await vm.LoadAutoElevateUpdatesStateAsync();

        Assert.False(vm.IsUseAgentBrokerEnabled);
        Assert.True(vm.IsAutoElevateUpdatesToggleEnabled);
    }

    [Fact]
    public async Task LocalSettingEnabledWhenRulesRemovedExternallySyncsToggleOffWithRestoreHint()
    {
        CoreSettings.Set(CoreSettings.K.UseAgentBrokerForUpdates, true);
        var policyService = new StubAutoElevateUpdatesPolicyService
        {
            Inspection = new AutoElevateUpdatesPolicyInspection(
                AutoElevateUpdatesPolicyState.DisabledInPolicy,
                CanWritePolicy: true,
                HasElevatedUpdateRules: false),
        };
        using var vm = new AdministratorViewModel(
            policyService,
            isWindows: () => true,
            announce: (_, _) => { });

        await vm.LoadAutoElevateUpdatesStateAsync();

        Assert.False(vm.AutoElevateUpdatesEnabled);
        Assert.True(vm.IsAutoElevateUpdatesToggleEnabled);
        Assert.Contains("not active", vm.AutoElevateUpdatesStatusText, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class StubAutoElevateUpdatesPolicyService : IAutoElevateUpdatesPolicyService
    {
        public AutoElevateUpdatesPolicyInspection Inspection { get; set; } = new(
            AutoElevateUpdatesPolicyState.PolicyMissing,
            CanWritePolicy: true,
            HasElevatedUpdateRules: false);

        public AutoElevateUpdatesPolicyWriteResult EnableResult { get; set; } = new(
            AutoElevateUpdatesPolicyWriteStatus.Succeeded,
            PolicyChanged: true,
            HasElevatedUpdateRules: true);

        public AutoElevateUpdatesPolicyWriteResult DisableResult { get; set; } = new(
            AutoElevateUpdatesPolicyWriteStatus.Succeeded,
            PolicyChanged: true,
            HasElevatedUpdateRules: false);

        public int EnableCalls { get; private set; }
        public int DisableCalls { get; private set; }

        public Task<AutoElevateUpdatesPolicyInspection> InspectAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Inspection);

        public Task<AutoElevateUpdatesPolicyWriteResult> EnableAsync(CancellationToken cancellationToken)
        {
            EnableCalls++;
            return Task.FromResult(EnableResult);
        }

        public Task<AutoElevateUpdatesPolicyWriteResult> DisableAsync(CancellationToken cancellationToken)
        {
            DisableCalls++;
            return Task.FromResult(DisableResult);
        }
    }
}
