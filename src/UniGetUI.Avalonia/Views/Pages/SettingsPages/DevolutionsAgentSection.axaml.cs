using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages.AgentSettings;

namespace UniGetUI.Avalonia.Views.Pages.SettingsPages;

public sealed partial class DevolutionsAgentSection : UserControl
{
    public event EventHandler? OpenPolicyRequested;

    public DevolutionsAgentSection()
    {
        var viewModel = new DevolutionsAgentSectionViewModel();
        viewModel.OpenPolicyRequested += (sender, args) => OpenPolicyRequested?.Invoke(sender, args);
        DataContext = viewModel;
        InitializeComponent();
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        // The Agent exists on Windows only; the administrator page hides this section elsewhere.
        if (OperatingSystem.IsWindows() && DataContext is DevolutionsAgentSectionViewModel viewModel)
        {
            ElevatedUpdatesSetting.Changed += OnSettingChanged;
            ElevatedUpdatesSetting.ChangeStarted += OnSettingChangeStarted;
            _ = viewModel.RefreshAsync();
        }
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        ElevatedUpdatesSetting.Changed -= OnSettingChanged;
        ElevatedUpdatesSetting.ChangeStarted -= OnSettingChangeStarted;
        base.OnUnloaded(e);
    }

    private void OnSettingChangeStarted(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (DataContext is DevolutionsAgentSectionViewModel viewModel)
                viewModel.OnChangeStarted();
        });

    /// <summary>Reads the setting again, after something it depends on changed (elevation being prohibited).</summary>
    public void Refresh()
    {
        if (OperatingSystem.IsWindows() && DataContext is DevolutionsAgentSectionViewModel viewModel)
            _ = viewModel.RefreshAsync();
    }

    // Changed elsewhere (the tip), or by this section: either way, show what is now in effect.
    private void OnSettingChanged(object? sender, ElevatedUpdatesChangedEventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (DataContext is DevolutionsAgentSectionViewModel viewModel)
                _ = viewModel.OnSettingChangedAsync(e.AppliedValue);
        });
}
