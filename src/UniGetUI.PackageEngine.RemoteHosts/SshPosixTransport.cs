namespace UniGetUI.PackageEngine.RemoteHosts;

public sealed class SshPosixTransport : IRemotePosixTransport
{
    /// <summary>
    /// The remote command used to run scripts. The login shell only has to parse this line,
    /// which fish, csh, nushell and every POSIX shell can; the script itself goes to sh on stdin.
    /// </summary>
    public const string ScriptShellCommand = "/bin/sh -s";

    public static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromMinutes(30);

    private readonly IRemoteProcessRunner _runner;
    private readonly string _sshExecutable;
    private readonly TimeSpan _commandTimeout;

    public SshPosixTransport(IRemoteProcessRunner? runner = null, string? sshExecutable = null, TimeSpan? commandTimeout = null)
    {
        _runner = runner ?? new SystemRemoteProcessRunner();
        _sshExecutable = sshExecutable ?? RemoteSshClient.ResolveSshExecutable();
        _commandTimeout = commandTimeout ?? DefaultCommandTimeout;
    }

    public Task<RemoteProcessResult> RunAsync(
        RemoteHost host,
        string posixCommand,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default
    ) => RunSshAsync(host, posixCommand, standardInput: null, onProgress, cancellationToken);

    public Task<RemoteProcessResult> RunScriptAsync(
        RemoteHost host,
        string posixScript,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default
    ) => RunSshAsync(
        host,
        ScriptShellCommand,
        LinuxAgentless.NormalizeScript(posixScript) + "\n",
        onProgress,
        cancellationToken
    );

    private async Task<RemoteProcessResult> RunSshAsync(
        RemoteHost host,
        string remoteCommand,
        string? standardInput,
        Action<string>? onProgress,
        CancellationToken cancellationToken
    )
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_commandTimeout);
        try
        {
            List<string> arguments = [.. RemoteSshClient.BuildBaseArguments(host.Destination), remoteCommand];
            return await _runner.RunAsync(_sshExecutable, arguments, onProgress, timeout.Token, standardInput)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RemoteSshException(RemoteSshErrorKind.TimedOut, host.Destination);
        }
        catch (RemoteOutputLimitException ex)
        {
            throw new RemoteSshException(RemoteSshErrorKind.RemoteCommandFailed, host.Destination, ex.Message);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new RemoteSshException(RemoteSshErrorKind.SshClientMissing, host.Destination);
        }
        catch (FileNotFoundException)
        {
            throw new RemoteSshException(RemoteSshErrorKind.SshClientMissing, host.Destination);
        }
    }
}
