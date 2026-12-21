namespace UniGetUI.PackageEngine.RemoteHosts;

public interface IRemotePosixTransport
{
    bool SupportsRootElevation => false;

    /// <summary>Runs a one-line command that any login shell can parse, such as <c>uname -s</c>.</summary>
    Task<RemoteProcessResult> RunAsync(
        RemoteHost host,
        string posixCommand,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Runs a POSIX sh script. Transports that hand commands to the remote login shell must
    /// not let that shell parse the script, since fish, csh and nushell are not POSIX shells.
    /// </summary>
    Task<RemoteProcessResult> RunScriptAsync(
        RemoteHost host,
        string posixScript,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default
    ) => RunAsync(host, posixScript, onProgress, cancellationToken);

    Task<RemoteProcessResult> RunAsRootAsync(
        RemoteHost host,
        string posixCommand,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default
    ) => RunAsync(host, posixCommand, onProgress, cancellationToken);
}
