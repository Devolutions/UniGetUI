namespace UniGetUI.PackageEngine.RemoteHosts;

public interface IRemotePosixTransport
{
    bool SupportsRootElevation => false;

    Task<RemoteProcessResult> RunAsync(
        RemoteHost host,
        string posixCommand,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default
    );

    Task<RemoteProcessResult> RunAsRootAsync(
        RemoteHost host,
        string posixCommand,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default
    ) => RunAsync(host, posixCommand, onProgress, cancellationToken);
}
