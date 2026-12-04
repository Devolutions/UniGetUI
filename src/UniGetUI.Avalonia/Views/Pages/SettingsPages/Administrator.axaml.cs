using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages;
using UniGetUI.Core.Tools;

namespace UniGetUI.Avalonia.Views.Pages.SettingsPages;

public sealed partial class Administrator : UserControl, ISettingsPage, IDisposable
{
    private AdministratorViewModel VM => (AdministratorViewModel)DataContext!;
    private bool _attached;
    private bool _syncingAutoElevateToggle;

    public bool CanGoBack => true;
    public string ShortTitle => CoreTools.Translate("Administrator rights and other dangerous settings");

    public event EventHandler? RestartRequired;
    public event EventHandler<Type>? NavigationRequested;

    public Administrator()
        : this(new AdministratorViewModel())
    {
    }

    internal Administrator(AdministratorViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
        VM.RestartRequired += OnRestartRequired;
        VM.NavigationRequested += OnNavigationRequested;
        AutoElevateUpdatesToggle.IsCheckedChanged += OnAutoElevateUpdatesToggleChanged;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        VM.PropertyChanged += OnViewModelPropertyChanged;
        SyncAutoElevateToggle();
        _ = VM.LoadAutoElevateUpdatesStateAsync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        VM.PropertyChanged -= OnViewModelPropertyChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnRestartRequired(object? sender, EventArgs e) =>
        RestartRequired?.Invoke(this, e);

    private void OnNavigationRequested(object? sender, Type e) =>
        NavigationRequested?.Invoke(this, e);

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AdministratorViewModel.AutoElevateUpdatesEnabled))
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_attached)
                    SyncAutoElevateToggle();
            });
        }
    }

    private void SyncAutoElevateToggle()
    {
        _syncingAutoElevateToggle = true;
        try
        {
            AutoElevateUpdatesToggle.SetCurrentValue(
                ToggleSwitch.IsCheckedProperty,
                VM.AutoElevateUpdatesEnabled);
        }
        finally
        {
            _syncingAutoElevateToggle = false;
        }
    }

    private async void OnAutoElevateUpdatesToggleChanged(object? sender, RoutedEventArgs e)
    {
        if (_syncingAutoElevateToggle)
            return;

        bool desiredValue = AutoElevateUpdatesToggle.IsChecked ?? false;
        await VM.SetAutoElevateUpdatesAsync(desiredValue);
        if (_attached)
            SyncAutoElevateToggle();
    }

    public void Dispose()
    {
        VM.RestartRequired -= OnRestartRequired;
        VM.NavigationRequested -= OnNavigationRequested;
        VM.PropertyChanged -= OnViewModelPropertyChanged;
        AutoElevateUpdatesToggle.IsCheckedChanged -= OnAutoElevateUpdatesToggleChanged;
        VM.Dispose();
    }
}
