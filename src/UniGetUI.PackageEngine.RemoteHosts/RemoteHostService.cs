using System.Collections.ObjectModel;
using UniGetUI.PackageEngine.Interfaces;

namespace UniGetUI.PackageEngine.RemoteHosts;

public sealed class RemoteHostPickerItem : IEquatable<RemoteHostPickerItem>
{
    public Guid? HostId { get; init; }
    public string DisplayName { get; init; } = "";
    public bool IsLocal => HostId is null;

    public override string ToString() => DisplayName;

    public bool Equals(RemoteHostPickerItem? other) => other is not null && HostId == other.HostId;
    public override bool Equals(object? obj) => Equals(obj as RemoteHostPickerItem);
    public override int GetHashCode() => HostId?.GetHashCode() ?? 0;
}

public sealed class RemoteHostService
{
    public static RemoteHostService Instance { get; } = new();

    private readonly object _stateLock = new();
    private readonly Dictionary<Guid, RemoteHostSession> _sessions = [];
    private readonly List<RemoteHost> _sshHosts = [];
    private readonly List<RemoteHost> _wslHosts = [];

    private RemoteHost? _selectedHost;

    public ObservableCollection<RemoteHost> Hosts { get; } = [];
    public RemoteHost? SelectedHost
    {
        get
        {
            lock (_stateLock)
                return _selectedHost;
        }
    }
    public RemoteHostSession? ActiveSession
    {
        get
        {
            RemoteHost? selected = SelectedHost;
            return selected is null ? null : GetSession(selected);
        }
    }

    public event EventHandler? HostsChanged;
    public event EventHandler? SelectedHostChanged;

    private RemoteHostService()
    {
        ReloadSshHostsOnly();
        if (WslDistroCatalog.ListOverride is not null)
        {
            ReplaceWslHosts(WslDistroCatalog.GetEnabledHosts());
        }
        else if (OperatingSystem.IsWindows())
        {
            _ = RefreshWslHostsAsync();
        }
    }

    public void ReloadFromStore()
    {
        ReloadSshHostsOnly();
        if (WslDistroCatalog.ListOverride is not null)
        {
            ReplaceWslHosts(WslDistroCatalog.GetEnabledHosts());
            EnsureSelectionStillExists();
            HostsChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            // Apply disabled filter immediately against cached distros, then refresh from wsl.exe off the UI thread.
            HashSet<string> disabled = WslDistroCatalog.GetDisabledNames();
            lock (_stateLock)
                _wslHosts.RemoveAll(host => disabled.Contains(host.Destination));
            EnsureSelectionStillExists();
            HostsChanged?.Invoke(this, EventArgs.Empty);
            _ = RefreshWslHostsAsync();
            return;
        }

        EnsureSelectionStillExists();
        HostsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task RefreshWslHostsAsync()
    {
        if (!OperatingSystem.IsWindows() && WslDistroCatalog.ListOverride is null)
            return;

        (bool succeeded, IReadOnlyList<RemoteHost> discovered) = await Task.Run(() =>
        {
            bool ok = WslDistroCatalog.TryGetEnabledHosts(out IReadOnlyList<RemoteHost> hosts);
            return (ok, hosts);
        }).ConfigureAwait(false);

        if (!succeeded)
            return;

        ReplaceWslHosts(discovered);
        EnsureSelectionStillExists();
        HostsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ReloadSshHostsOnly()
    {
        IReadOnlyList<RemoteHost> loaded = RemoteHostStore.Load();
        lock (_stateLock)
        {
            _sshHosts.Clear();
            _sshHosts.AddRange(loaded);
        }

        Hosts.Clear();
        foreach (RemoteHost host in loaded)
            Hosts.Add(host);
    }

    private void ReplaceWslHosts(IReadOnlyList<RemoteHost> hosts)
    {
        lock (_stateLock)
        {
            _wslHosts.Clear();
            _wslHosts.AddRange(hosts);
        }
    }

    private void EnsureSelectionStillExists()
    {
        bool changed = false;
        lock (_stateLock)
        {
            if (_selectedHost is null)
                return;

            RemoteHost? updated = _sshHosts.FirstOrDefault(item => item.Id == _selectedHost.Id)
                ?? _wslHosts.FirstOrDefault(item => item.Id == _selectedHost.Id);

            if (updated is null)
            {
                _selectedHost = null;
                changed = true;
            }
            else if (updated.Destination != _selectedHost.Destination
                || updated.Kind != _selectedHost.Kind)
            {
                _sessions.Remove(_selectedHost.Id);
                _selectedHost = updated;
                changed = true;
            }
            else if (updated.Name != _selectedHost.Name)
            {
                _selectedHost = updated;
            }
        }

        if (changed)
            SelectedHostChanged?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<RemoteHostPickerItem> GetPickerItems(string thisPcLabel)
    {
        List<RemoteHostPickerItem> items =
        [
            new() { HostId = null, DisplayName = thisPcLabel },
        ];

        lock (_stateLock)
        {
            items.AddRange(_sshHosts.Select(host => new RemoteHostPickerItem
            {
                HostId = host.Id,
                DisplayName = host.DisplayName,
            }));
            items.AddRange(_wslHosts.Select(host => new RemoteHostPickerItem
            {
                HostId = host.Id,
                DisplayName = host.DisplayName,
            }));
        }

        return items;
    }

    public void SelectHost(Guid? hostId)
    {
        bool changed = false;
        lock (_stateLock)
        {
            RemoteHost? next = null;
            if (hostId is Guid id)
            {
                next = _sshHosts.FirstOrDefault(item => item.Id == id)
                    ?? _wslHosts.FirstOrDefault(item => item.Id == id);
            }

            if (ReferenceEquals(_selectedHost, next)
                || (_selectedHost?.Id == next?.Id
                    && _selectedHost?.Destination == next?.Destination
                    && _selectedHost?.Kind == next?.Kind))
            {
                return;
            }

            _selectedHost = next;
            changed = true;
        }

        if (changed)
            SelectedHostChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool IsCurrentSession(RemoteHostSession session)
    {
        lock (_stateLock)
        {
            return _sessions.TryGetValue(session.Host.Id, out RemoteHostSession? current)
                && ReferenceEquals(current, session);
        }
    }

    public RemoteHostSession GetSession(RemoteHost host)
    {
        lock (_stateLock)
        {
            if (_sessions.TryGetValue(host.Id, out RemoteHostSession? existing)
                && existing.Host.Destination == host.Destination
                && existing.Host.Kind == host.Kind)
            {
                return existing;
            }

            var session = new RemoteHostSession(host, RemoteSshClient.ForHost(host));
            _sessions[host.Id] = session;
            return session;
        }
    }

    public RemoteHost SaveHost(RemoteHost host)
    {
        if (host.Kind == RemoteHostKind.Wsl)
            throw new RemoteHostException(RemoteHostErrorKind.InvalidDestination);

        RemoteHost saved = RemoteHostStore.AddOrUpdate(host);
        ReloadFromStore();
        return Hosts.First(item => item.Id == saved.Id);
    }

    public void RemoveHost(Guid id)
    {
        RemoteHostStore.Remove(id);
        lock (_stateLock)
            _sessions.Remove(id);
        ReloadFromStore();
    }

    public bool TryGetHost(Guid id, out RemoteHost host)
    {
        lock (_stateLock)
        {
            host = _sshHosts.FirstOrDefault(item => item.Id == id)
                ?? _wslHosts.FirstOrDefault(item => item.Id == id)!;
            return host is not null;
        }
    }

    public bool CanMutate(IPackage package)
    {
        if (package.RemoteHostId is not Guid id || !TryGetHost(id, out RemoteHost host))
            return true;
        return GetSession(host).CanMutate(package);
    }
}
