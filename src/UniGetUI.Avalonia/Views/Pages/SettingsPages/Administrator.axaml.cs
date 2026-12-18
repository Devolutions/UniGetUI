using Avalonia.Controls;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages;
using UniGetUI.Core.Tools;

namespace UniGetUI.Avalonia.Views.Pages.SettingsPages;

public sealed partial class Administrator : UserControl, ISettingsPage
{
    private AdministratorViewModel VM => (AdministratorViewModel)DataContext!;

    public bool CanGoBack => true;
    public string ShortTitle => CoreTools.Translate("Administrator rights and other dangerous settings");

    public event EventHandler? RestartRequired;
    public event EventHandler<Type>? NavigationRequested;

    public Administrator()
    {
        DataContext = new AdministratorViewModel();
        InitializeComponent();
        VM.RestartRequired += (s, e) => RestartRequired?.Invoke(s, e);
        VM.NavigationRequested += (s, e) => NavigationRequested?.Invoke(s, e);
        AgentSection.OpenPolicyRequested += (_, _) => VM.NavigateToAgentPolicyInspectorCommand.Execute(null);
        // Prohibiting elevation turns the elevated-updates setting off: show it.
        VM.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AdministratorViewModel.IsElevationEnabled))
                AgentSection.Refresh();
        };
    }
}
