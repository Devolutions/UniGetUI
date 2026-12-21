using UniGetUI.Core.Tools;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.RemoteHosts;
using UniGetUI.PackageOperations;

namespace UniGetUI.PackageEngine.Operations;

public sealed class RemotePackageOperation : AbstractOperation
{
    public IPackage Package { get; }
    public RemoteHost Host { get; }
    public OperationType Role { get; }

    private readonly RemoteSshClient _client;
    private readonly RemoteHostSession? _session;

    public RemotePackageOperation(
        IPackage package,
        RemoteHost host,
        OperationType role,
        RemoteSshClient? client = null,
        RemoteHostSession? session = null
    )
        : base(queue_enabled: true)
    {
        Package = package;
        Host = host;
        Role = role;
        _client = client ?? RemoteSshClient.ForHost(host);
        _session = session;

        string hostName = host.DisplayName;
        string verb = role switch
        {
            OperationType.Update => CoreTools.Translate("Update"),
            OperationType.Uninstall => CoreTools.Translate("Uninstall"),
            OperationType.Install => CoreTools.Translate("Install"),
            _ => CoreTools.Translate("Operation"),
        };

        Metadata.Title = $"{verb} {package.Name} ({hostName})";
        Metadata.Status = CoreTools.Translate("{0} on {1}", package.Name, hostName);
        Metadata.SuccessTitle = CoreTools.Translate("{0} succeeded", verb);
        Metadata.SuccessMessage = CoreTools.Translate(
            "{package} completed on {host}",
            new Dictionary<string, object?>
            {
                { "package", package.Name },
                { "host", hostName },
            }
        );
        Metadata.FailureTitle = CoreTools.Translate("{0} failed", verb);
        Metadata.FailureMessage = CoreTools.Translate(
            "{package} could not be processed on {host}",
            new Dictionary<string, object?>
            {
                { "package", package.Name },
                { "host", hostName },
            }
        );
        Metadata.OperationInformation =
            $"Remote {role} for {package.Id} via {package.Manager.Id} on {host.Destination}";
    }

    public override Task<Uri> GetOperationIcon() => Task.FromResult(Package.GetIconUrl());

    protected override void ApplyRetryAction(string retryMode) { }

    protected override async Task<OperationVeredict> PerformOperation()
    {
        Package.SetTag(PackageTag.BeingProcessed);
        Line(
            Host.Kind == RemoteHostKind.Wsl
                ? CoreTools.Translate("Connecting to {0}…", Host.DisplayName)
                : CoreTools.Translate("Connecting to {0} over SSH…", Host.Destination),
            LineType.Information
        );

        object lineLock = new();
        void EmitProgress(string line)
        {
            lock (lineLock)
                Line(line, LineType.Information);
        }

        try
        {
            RemoteControlResponse response = Role switch
            {
                OperationType.Update => await _client.UpdateAsync(
                    Host,
                    Package.Manager.Id,
                    Package.Id,
                    EmitProgress,
                    CancellationToken,
                    Package.Source.Name,
                    Package.NormalizedReportedScope,
                    Package.VersionString
                ),
                OperationType.Uninstall => await _client.UninstallAsync(
                    Host,
                    Package.Manager.Id,
                    Package.Id,
                    EmitProgress,
                    CancellationToken,
                    Package.Source.Name,
                    Package.NormalizedReportedScope,
                    Package.VersionString
                ),
                _ => throw new InvalidOperationException($"Remote {Role} is not supported."),
            };

            if (_session is not null)
            {
                if (RemoteHostService.Instance.IsCurrentSession(_session))
                    _session.Apply(response);
            }
            else if (RemoteHostService.Instance.TryGetHost(Host.Id, out RemoteHost liveHost)
                && liveHost.Destination == Host.Destination
                && liveHost.Kind == Host.Kind)
            {
                RemoteHostService.Instance.GetSession(liveHost).Apply(response);
            }

            if (!response.Ok && !string.IsNullOrWhiteSpace(response.Message))
                Line(response.Message, LineType.Error);

            Package.SetTag(response.Ok ? PackageTag.Default : PackageTag.Failed);
            return response.Ok ? OperationVeredict.Success : OperationVeredict.Failure;
        }
        catch (OperationCanceledException)
        {
            Package.SetTag(PackageTag.Default);
            return OperationVeredict.Canceled;
        }
        catch (Exception ex)
        {
            Package.SetTag(PackageTag.Failed);
            Line(ex.Message, LineType.Error);
            return OperationVeredict.Failure;
        }
    }
}
