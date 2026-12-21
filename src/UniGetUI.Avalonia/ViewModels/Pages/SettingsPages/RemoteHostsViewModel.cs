using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using UniGetUI.Avalonia.ViewModels;
using UniGetUI.PackageEngine.RemoteHosts;

namespace UniGetUI.Avalonia.ViewModels.Pages.SettingsPages;

public partial class WslDistroItem : ObservableObject
{
    private readonly bool _suppressEnabled;

    public string Name { get; }
    public string StatusText { get; }

    [ObservableProperty] private bool _isEnabled;

    public WslDistroItem(WslDistroInfo distro, bool enabled)
    {
        Name = distro.Name;
        string defaultMark = distro.IsDefault ? " · default" : "";
        StatusText = $"{distro.State} · WSL {distro.Version}{defaultMark}";
        _suppressEnabled = true;
        IsEnabled = enabled;
        _suppressEnabled = false;
    }

    partial void OnIsEnabledChanged(bool value)
    {
        if (_suppressEnabled)
            return;
        WslDistroCatalog.SetEnabled(Name, value);
        RemoteHostService.Instance.ReloadFromStore();
    }
}

public partial class RemoteHostsViewModel : ViewModelBase
{
    public ObservableCollection<RemoteHost> Hosts { get; } = [];
    public ObservableCollection<WslDistroItem> WslDistros { get; } = [];

    [ObservableProperty] private RemoteHost? _selectedHost;
    [ObservableProperty] private string _statusMessage = "";
    [ObservableProperty] private bool _isWslSectionVisible;
    [ObservableProperty] private bool _hasWslDistros;

    private bool _subscribed;
    private int _wslLoadGeneration;

    public RemoteHostsViewModel()
    {
        IsWslSectionVisible = OperatingSystem.IsWindows();
        ReloadSshHosts();
        _ = ReloadWslDistrosAsync();
    }

    public void Attach()
    {
        if (_subscribed)
            return;
        _subscribed = true;
        RemoteHostService.Instance.HostsChanged += OnHostsChanged;
        ReloadSshHosts();
    }

    public void Detach()
    {
        if (!_subscribed)
            return;
        _subscribed = false;
        RemoteHostService.Instance.HostsChanged -= OnHostsChanged;
    }

    private void OnHostsChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(ReloadSshHosts);
    }

    public void Reload()
    {
        ReloadSshHosts();
        _ = ReloadWslDistrosAsync();
    }

    private void ReloadSshHosts()
    {
        Hosts.Clear();
        foreach (RemoteHost host in RemoteHostService.Instance.Hosts)
            Hosts.Add(host);
    }

    private async Task ReloadWslDistrosAsync()
    {
        IsWslSectionVisible = OperatingSystem.IsWindows();
        if (!IsWslSectionVisible)
        {
            WslDistros.Clear();
            HasWslDistros = false;
            return;
        }

        int generation = Interlocked.Increment(ref _wslLoadGeneration);
        IReadOnlyList<WslDistroInfo> installed = await Task.Run(WslDistroCatalog.ListInstalled)
            .ConfigureAwait(false);
        HashSet<string> disabled = WslDistroCatalog.GetDisabledNames();

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (generation != Volatile.Read(ref _wslLoadGeneration))
                return;
            WslDistros.Clear();
            foreach (WslDistroInfo distro in installed)
                WslDistros.Add(new WslDistroItem(distro, !disabled.Contains(distro.Name)));
            HasWslDistros = WslDistros.Count > 0;
        });
    }
}
