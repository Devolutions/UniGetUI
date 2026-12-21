using UniGetUI.Core.Logging;
using UniGetUI.PackageEngine.Interfaces;

namespace UniGetUI.PackageEngine.RemoteHosts;

public sealed class RemoteHostSession
{
    public RemoteHost Host { get; }
    public bool IsLoading { get; private set; }
    public string? Error { get; private set; }
    public string? HostDescription { get; private set; }
    public bool? CanElevate { get; private set; }
    public string? SystemPackageManager { get; private set; }
    public RemoteBackendKind Backend { get; private set; }
    public RemoteHostOsKind OsKind { get; private set; }
    public IReadOnlyList<IPackage> Installed { get; private set; } = [];
    public IReadOnlyList<IPackage> Updates { get; private set; } = [];
    public IReadOnlyList<IPackage> Discover { get; private set; } = [];

    public event EventHandler? SessionUpdated;

    /// <summary>
    /// A refresh that takes longer than this is stopped and reported, so a host that stops
    /// answering cannot leave the host loading until UniGetUI restarts. Refreshing repository
    /// metadata on a slow mirror is the slowest step, so this is generous.
    /// </summary>
    public static readonly TimeSpan InventoryTimeout = TimeSpan.FromMinutes(10);

    private readonly RemoteSshClient _client;
    private readonly object _refreshLock = new();
    private Task? _inFlightRefresh;
    private long _snapshotVersion;

    public RemoteHostSession(RemoteHost host, RemoteSshClient? client = null)
    {
        Host = host;
        _client = client ?? RemoteSshClient.ForHost(host);
    }

    public bool CanMutate(IPackage package)
    {
        if (package.Manager is RemotePackageManager remote && remote.IsSystemPackageManager)
            return CanElevate == true;
        return true;
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        Task shared;
        lock (_refreshLock)
        {
            if (_inFlightRefresh is null || _inFlightRefresh.IsCompleted)
                _inFlightRefresh = RunRefreshCoreAsync();
            shared = _inFlightRefresh;
        }

        return shared.WaitAsync(cancellationToken);
    }

    private async Task RunRefreshCoreAsync()
    {
        long startedVersion = Interlocked.Read(ref _snapshotVersion);
        IsLoading = true;
        Error = null;
        using var timeout = new CancellationTokenSource(InventoryTimeout);
        try
        {
            RemoteControlResponse response;
            try
            {
                response = await _client.InventoryAsync(Host, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                throw new RemoteSshException(RemoteSshErrorKind.TimedOut, Host.Destination);
            }

            if (Interlocked.Read(ref _snapshotVersion) == startedVersion)
                Apply(response);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            Logger.Error($"Remote inventory failed for {Host.Destination}");
            Logger.Error(ex);
            if (Interlocked.Read(ref _snapshotVersion) == startedVersion)
            {
                Installed = [];
                Updates = [];
                SessionUpdated?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task<string> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        RemoteControlResponse response = await _client.ProbeAsync(Host, cancellationToken)
            .ConfigureAwait(false);
        bool replacePackages = response.BackendKind != RemoteBackendKind.Agent || response.Packages.Count > 0;
        Apply(response, replacePackages);
        if (!response.Ok)
        {
            throw new RemoteSshException(
                RemoteSshErrorKind.RemoteCommandFailed,
                Host.Destination,
                response.Message ?? (response.Errors.Count > 0 ? string.Join('\n', response.Errors) : null)
            );
        }

        return response.HostDescription ?? Host.DisplayName;
    }

    public async Task SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        IsLoading = true;
        Error = null;
        try
        {
            RemoteControlResponse response = await _client.SearchAsync(Host, query, cancellationToken)
                .ConfigureAwait(false);
            if (!response.Ok)
            {
                Error = response.Message ?? "Remote search failed.";
                Discover = [];
                return;
            }

            Discover = response.Packages
                .Select(dto => RemoteInventoryPackageFactory.Create(dto, Host.Id))
                .ToList();
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            Discover = [];
            Logger.Error($"Remote search failed for {Host.Destination}");
            Logger.Error(ex);
        }
        finally
        {
            IsLoading = false;
        }
    }

    public void Apply(RemoteControlResponse response, bool replacePackages = true)
    {
        bool hasMetadata = response.Packages.Count > 0
            || !string.IsNullOrEmpty(response.Os)
            || !string.IsNullOrEmpty(response.HostDescription);

        if (hasMetadata)
        {
            Backend = response.BackendKind;
            HostDescription = response.HostDescription;
            CanElevate = response.CanElevate;
            if (!string.IsNullOrEmpty(response.SystemPackageManager) || replacePackages)
                SystemPackageManager = response.SystemPackageManager;
            OsKind = response.Os?.ToLowerInvariant() switch
            {
                "linux" => RemoteHostOsKind.Linux,
                "darwin" or "macos" => RemoteHostOsKind.MacOs,
                "windows" => RemoteHostOsKind.Windows,
                _ => Backend == RemoteBackendKind.LinuxAgentless ? RemoteHostOsKind.Linux : RemoteHostOsKind.Unknown,
            };

            if (replacePackages)
            {
                List<IPackage> installed = [];
                List<IPackage> updates = [];
                foreach (RemoteInventoryPackageDto dto in response.Packages)
                {
                    IPackage package = RemoteInventoryPackageFactory.Create(dto, Host.Id);
                    installed.Add(package);
                    if (package.IsUpgradable)
                        updates.Add(package);
                }

                Installed = installed;
                Updates = updates;
                Interlocked.Increment(ref _snapshotVersion);
            }
        }

        if (!response.Ok)
        {
            Error = !string.IsNullOrWhiteSpace(response.Message)
                ? response.Message
                : response.Errors.Count > 0
                    ? string.Join('\n', response.Errors)
                    : $"The command failed on {Host.Destination}.";
        }
        else if (response.Errors.Count > 0)
        {
            Error = string.Join('\n', response.Errors);
        }
        else
        {
            Error = null;
        }

        SessionUpdated?.Invoke(this, EventArgs.Empty);
    }
}
