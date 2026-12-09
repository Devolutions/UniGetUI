using Avalonia.Controls;
using Avalonia.Interactivity;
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
            _ = viewModel.RefreshAsync();
    }
}
