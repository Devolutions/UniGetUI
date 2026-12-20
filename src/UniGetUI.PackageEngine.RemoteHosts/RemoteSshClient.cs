using System.Text;
using System.Text.Json;

namespace UniGetUI.PackageEngine.RemoteHosts;

public sealed class RemoteSshClient
{
    public const int ProtocolVersion = RemoteControlProtocol.Version;

    private readonly IRemotePosixTransport _transport;

    public RemoteSshClient(IRemoteProcessRunner? runner = null, string? sshExecutable = null)
        : this(new SshPosixTransport(runner, sshExecutable))
    {
    }

    public RemoteSshClient(IRemotePosixTransport transport)
    {
        _transport = transport;
    }

    public static RemoteSshClient ForHost(RemoteHost host, IRemoteProcessRunner? runner = null)
    {
        if (host.Kind == RemoteHostKind.Wsl)
            return new RemoteSshClient(new WslLaunchTransport());
        return new RemoteSshClient(runner);
    }

    public static string ResolveSshExecutable()
        => OperatingSystem.IsWindows() ? "ssh.exe" : "ssh";

    public static IReadOnlyList<string> BuildBaseArguments(string destination)
    {
        return
        [
            "-T",
            "-o", "BatchMode=yes",
            "-o", "StrictHostKeyChecking=yes",
            "-o", "ConnectTimeout=10",
            "-o", "ServerAliveInterval=5",
            "-o", "ServerAliveCountMax=3",
            "--",
            destination,
        ];
    }

    public static string ShellQuote(string value)
        => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    public IReadOnlyList<string> BuildArguments(RemoteHost host, string remoteCommand)
        => [.. BuildBaseArguments(host.Destination), remoteCommand];

    public static string BuildPosixDispatchCommand(IReadOnlyList<string> agentArguments, string linuxScript)
    {
        string agentCommand = string.Join(" ", agentArguments.Select(ShellQuote));
        string normalizedScript = LinuxAgentless.NormalizeScript(linuxScript);
        return "if command -v unigetui >/dev/null 2>&1; then exec unigetui "
            + agentCommand
            + "; elif command -v UniGetUI >/dev/null 2>&1; then exec UniGetUI "
            + agentCommand
            + "; elif [ \"$(uname -s 2>/dev/null)\" = Linux ]; then /bin/sh -c "
            + ShellQuote(normalizedScript)
            + "; else echo 'UniGetUI is not installed on this host.' >&2; exit 127; fi";
    }

    public static string BuildWindowsAgentCommand(IReadOnlyList<string> agentArguments)
    {
        // Encode data option values as Base64URL ([A-Za-z0-9_-]) so neither cmd.exe nor
        // PowerShell (common Windows OpenSSH default shells) ever sees quotes or metacharacters.
        List<string> encoded = new(agentArguments.Count);
        for (int i = 0; i < agentArguments.Count; i++)
        {
            string arg = agentArguments[i];
            if (i + 1 < agentArguments.Count
                && arg is "--manager" or "--id" or "--query" or "--source" or "--scope" or "--version")
            {
                encoded.Add(arg + "-b64");
                encoded.Add(RemoteControlProtocol.EncodeBase64Url(agentArguments[++i]));
            }
            else
            {
                encoded.Add(QuoteForCmd(arg));
            }
        }

        return "unigetui " + string.Join(" ", encoded);
    }

    public static IReadOnlyList<string> AgentArguments(
        string verb,
        string? managerId = null,
        string? packageId = null,
        string? source = null,
        string? scope = null,
        string? version = null
    )
    {
        List<string> args = ["remote", "--protocol", ProtocolVersion.ToString(), verb];
        if (!string.IsNullOrEmpty(managerId))
        {
            args.Add("--manager");
            args.Add(managerId);
        }
        if (!string.IsNullOrEmpty(packageId))
        {
            args.Add("--id");
            args.Add(packageId);
        }
        if (!string.IsNullOrEmpty(source))
        {
            args.Add("--source");
            args.Add(source);
        }
        if (!string.IsNullOrEmpty(scope))
        {
            args.Add("--scope");
            args.Add(scope);
        }
        if (!string.IsNullOrEmpty(version))
        {
            args.Add("--version");
            args.Add(version);
        }
        return args;
    }

    public async Task<RemoteControlResponse> ProbeAsync(
        RemoteHost host,
        CancellationToken cancellationToken = default
    )
    {
        if (host.Kind == RemoteHostKind.Wsl)
            return await InventoryAsync(host, cancellationToken).ConfigureAwait(false);

        RemoteProcessResult uname = await RunRemoteAsync(host, "uname -s", cancellationToken).ConfigureAwait(false);
        if (uname.ExitCode == 255)
            throw MapError(host, uname);
        string osToken = uname.StdOut.Trim();
        if (uname.ExitCode == 0 && osToken.Equals("Linux", StringComparison.OrdinalIgnoreCase))
        {
            return await InventoryAsync(host, cancellationToken).ConfigureAwait(false);
        }

        if (uname.ExitCode == 0 && osToken.Equals("Darwin", StringComparison.OrdinalIgnoreCase))
        {
            return await RunAgentOrThrowAsync(host, AgentArguments("hello"), LinuxAgentless.InventoryScript, cancellationToken)
                .ConfigureAwait(false);
        }

        return await RunWindowsAgentOrThrowAsync(host, AgentArguments("hello"), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<RemoteControlResponse> InventoryAsync(
        RemoteHost host,
        CancellationToken cancellationToken = default
    )
    {
        if (host.Kind == RemoteHostKind.Wsl)
        {
            RemoteControlResponse wslResponse = await RunPosixAsync(
                host,
                AgentArguments("inventory"),
                LinuxAgentless.InventoryScript,
                cancellationToken
            ).ConfigureAwait(false);
            await EnrichWslElevationAsync(host, wslResponse, cancellationToken).ConfigureAwait(false);
            return wslResponse;
        }

        RemoteProcessResult uname = await RunRemoteAsync(host, "uname -s", cancellationToken).ConfigureAwait(false);
        if (uname.ExitCode == 255)
            throw MapError(host, uname);
        if (uname.ExitCode == 0 && uname.StdOut.Trim().Equals("Linux", StringComparison.OrdinalIgnoreCase))
        {
            return await RunPosixAsync(host, AgentArguments("inventory"), LinuxAgentless.InventoryScript, cancellationToken)
                .ConfigureAwait(false);
        }

        if (uname.ExitCode == 0 && uname.StdOut.Trim().Equals("Darwin", StringComparison.OrdinalIgnoreCase))
        {
            return await RunAgentOrThrowAsync(host, AgentArguments("inventory"), LinuxAgentless.InventoryScript, cancellationToken)
                .ConfigureAwait(false);
        }

        return await RunWindowsAgentOrThrowAsync(host, AgentArguments("inventory"), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<RemoteControlResponse> UpdateAsync(
        RemoteHost host,
        string managerId,
        string packageId,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default,
        string? source = null,
        string? scope = null,
        string? version = null
    )
    {
        return await MutateAsync(
            host,
            AgentArguments("update", managerId, packageId, source, scope, version),
            LinuxAgentless.ActionScript("update", managerId, packageId),
            requiresRootOnWsl: LinuxAgentless.RequiresRootForAction("update", managerId),
            onProgress,
            cancellationToken
        ).ConfigureAwait(false);
    }

    public async Task<RemoteControlResponse> UninstallAsync(
        RemoteHost host,
        string managerId,
        string packageId,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default,
        string? source = null,
        string? scope = null,
        string? version = null
    )
    {
        return await MutateAsync(
            host,
            AgentArguments("uninstall", managerId, packageId, source, scope, version),
            LinuxAgentless.ActionScript("uninstall", managerId, packageId),
            requiresRootOnWsl: LinuxAgentless.RequiresRootForAction("uninstall", managerId),
            onProgress,
            cancellationToken
        ).ConfigureAwait(false);
    }

    public async Task<RemoteControlResponse> UpdateAllAsync(
        RemoteHost host,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default
    )
    {
        return await MutateAsync(
            host,
            AgentArguments("update-all"),
            LinuxAgentless.UpdateAllScript,
            requiresRootOnWsl: true,
            onProgress,
            cancellationToken
        ).ConfigureAwait(false);
    }

    public async Task<RemoteControlResponse> SearchAsync(
        RemoteHost host,
        string query,
        CancellationToken cancellationToken = default
    )
    {
        IReadOnlyList<string> args = ["remote", "--protocol", ProtocolVersion.ToString(), "search", "--query", query];
        if (host.Kind == RemoteHostKind.Wsl)
        {
            return await RunAgentOrThrowAsync(host, args, "echo 'Remote search requires UniGetUI on this host.' >&2; exit 64", cancellationToken)
                .ConfigureAwait(false);
        }

        RemoteProcessResult uname = await RunRemoteAsync(host, "uname -s", cancellationToken).ConfigureAwait(false);
        if (uname.ExitCode == 255)
            throw MapError(host, uname);
        if (uname.ExitCode == 0 && (
            uname.StdOut.Trim().Equals("Linux", StringComparison.OrdinalIgnoreCase)
            || uname.StdOut.Trim().Equals("Darwin", StringComparison.OrdinalIgnoreCase)))
        {
            return await RunAgentOrThrowAsync(host, args, "echo 'Remote search requires UniGetUI on this host.' >&2; exit 64", cancellationToken)
                .ConfigureAwait(false);
        }

        return await RunWindowsAgentOrThrowAsync(host, args, cancellationToken).ConfigureAwait(false);
    }

    private async Task EnrichWslElevationAsync(
        RemoteHost host,
        RemoteControlResponse response,
        CancellationToken cancellationToken
    )
    {
        if (host.Kind != RemoteHostKind.Wsl
            || !_transport.SupportsRootElevation
            || response.CanElevate == true)
        {
            return;
        }

        try
        {
            if (response.BackendKind == RemoteBackendKind.LinuxAgentless
                && string.Equals(response.SystemPackageManager, "apt", StringComparison.OrdinalIgnoreCase))
            {
                RemoteProcessResult refreshed = await _transport.RunAsRootAsync(
                    host,
                    LinuxAgentless.NormalizeScript(LinuxAgentless.AptRootRefreshScript),
                    cancellationToken: cancellationToken
                ).ConfigureAwait(false);

                bool rootOk = refreshed.StdOut.Contains(LinuxAgentless.AptRootOkMarker, StringComparison.Ordinal);
                bool refreshFailed = refreshed.ExitCode != 0
                    || refreshed.StdOut.Contains(LinuxAgentless.AptRefreshFailMarker, StringComparison.Ordinal);

                if (rootOk)
                    response.CanElevate = true;

                if (!refreshFailed)
                {
                    LinuxAgentless.ApplyAptUpdates(response, refreshed.StdOut, refreshSucceeded: true);
                    response.Errors.RemoveAll(e => e.Contains("APT could not refresh", StringComparison.OrdinalIgnoreCase));
                }
                else if (rootOk)
                {
                    LinuxAgentless.ApplyAptUpdates(response, refreshed.StdOut, refreshSucceeded: false);
                    if (!response.Errors.Any(e => e.Contains("APT could not refresh", StringComparison.OrdinalIgnoreCase)))
                        response.Errors.Add("APT could not refresh repository metadata.");
                }
            }
            else if (response.BackendKind == RemoteBackendKind.Agent
                || !string.IsNullOrEmpty(response.SystemPackageManager))
            {
                RemoteProcessResult rootCheck = await _transport.RunAsRootAsync(
                    host,
                    "id -u",
                    cancellationToken: cancellationToken
                ).ConfigureAwait(false);

                if (rootCheck.ExitCode == 0 && rootCheck.StdOut.Trim() == "0")
                    response.CanElevate = true;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Keep default CanElevate value if WSL root elevation is unavailable.
        }
    }

    private async Task<RemoteControlResponse> MutateAsync(
        RemoteHost host,
        IReadOnlyList<string> agentArguments,
        string linuxScript,
        bool requiresRootOnWsl,
        Action<string>? onProgress,
        CancellationToken cancellationToken
    )
    {
        RemoteControlResponse response;
        if (host.Kind == RemoteHostKind.Wsl)
        {
            if (requiresRootOnWsl && _transport.SupportsRootElevation)
            {
                response = await RunPosixAsRootAsync(host, agentArguments, linuxScript, cancellationToken, onProgress)
                    .ConfigureAwait(false);
            }
            else
            {
                response = await RunPosixAsync(host, agentArguments, linuxScript, cancellationToken, onProgress)
                    .ConfigureAwait(false);
            }
        }
        else
        {
            RemoteProcessResult uname = await RunRemoteAsync(host, "uname -s", cancellationToken).ConfigureAwait(false);
            if (uname.ExitCode == 255)
                throw MapError(host, uname);
            if (uname.ExitCode == 0 && uname.StdOut.Trim().Equals("Linux", StringComparison.OrdinalIgnoreCase))
            {
                response = await RunPosixAsync(host, agentArguments, linuxScript, cancellationToken, onProgress)
                    .ConfigureAwait(false);
            }
            else if (uname.ExitCode == 0 && uname.StdOut.Trim().Equals("Darwin", StringComparison.OrdinalIgnoreCase))
            {
                response = await RunAgentOrThrowAsync(host, agentArguments, linuxScript, cancellationToken, onProgress)
                    .ConfigureAwait(false);
            }
            else
            {
                response = await RunWindowsAgentOrThrowAsync(host, agentArguments, cancellationToken, onProgress)
                    .ConfigureAwait(false);
            }
        }

        bool needsWslUserInventoryRefresh = host.Kind == RemoteHostKind.Wsl
            && response.Ok
            && (requiresRootOnWsl || response.CanElevate != true);

        if ((response.Packages.Count == 0 || needsWslUserInventoryRefresh) && response.Ok)
        {
            try
            {
                return await InventoryAsync(host, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // The package mutation itself succeeded; keep Ok = true and surface the refresh warning.
                response.Errors.Add(ex.Message);
                return response;
            }
        }

        return response;
    }

    private async Task<RemoteControlResponse> RunPosixAsync(
        RemoteHost host,
        IReadOnlyList<string> agentArguments,
        string linuxScript,
        CancellationToken cancellationToken,
        Action<string>? onProgress = null
    )
    {
        string command = BuildPosixDispatchCommand(agentArguments, linuxScript);
        RemoteProcessResult result = await RunRemoteAsync(host, command, cancellationToken, onProgress).ConfigureAwait(false);
        return DecodeOrThrow(host, result);
    }

    private async Task<RemoteControlResponse> RunPosixAsRootAsync(
        RemoteHost host,
        IReadOnlyList<string> agentArguments,
        string linuxScript,
        CancellationToken cancellationToken,
        Action<string>? onProgress = null
    )
    {
        string command = BuildPosixDispatchCommand(agentArguments, linuxScript);
        RemoteProcessResult result = await _transport.RunAsRootAsync(host, command, onProgress, cancellationToken).ConfigureAwait(false);
        return DecodeOrThrow(host, result);
    }

    private async Task<RemoteControlResponse> RunAgentOrThrowAsync(
        RemoteHost host,
        IReadOnlyList<string> agentArguments,
        string linuxScript,
        CancellationToken cancellationToken,
        Action<string>? onProgress = null
    )
    {
        string command = BuildPosixDispatchCommand(agentArguments, linuxScript);
        RemoteProcessResult result = await RunRemoteAsync(host, command, cancellationToken, onProgress).ConfigureAwait(false);
        RemoteControlResponse response = DecodeOrThrow(host, result);
        if (response.BackendKind == RemoteBackendKind.LinuxAgentless)
            throw new RemoteSshException(RemoteSshErrorKind.MissingRemoteAgent, host.Destination);
        return response;
    }

    private async Task<RemoteControlResponse> RunWindowsAgentOrThrowAsync(
        RemoteHost host,
        IReadOnlyList<string> agentArguments,
        CancellationToken cancellationToken,
        Action<string>? onProgress = null
    )
    {
        string command = BuildWindowsAgentCommand(agentArguments);
        RemoteProcessResult result = await RunRemoteAsync(host, command, cancellationToken, onProgress).ConfigureAwait(false);
        return DecodeOrThrow(host, result);
    }

    private Task<RemoteProcessResult> RunRemoteAsync(
        RemoteHost host,
        string remoteCommand,
        CancellationToken cancellationToken,
        Action<string>? onProgress = null
    )
        => _transport.RunAsync(host, remoteCommand, onProgress, cancellationToken);

    internal static RemoteControlResponse DecodeOrThrow(RemoteHost host, RemoteProcessResult result)
    {
        if (LinuxAgentless.TryParseInventory(result.StdOut, out RemoteControlResponse? linux) && linux is not null)
            return linux;

        if (result.ExitCode == 0 && result.StdOut.Contains(RemoteControlProtocol.LinuxActionOkMarker, StringComparison.Ordinal))
        {
            return new RemoteControlResponse { Ok = true, Backend = "linux-agentless" };
        }

        RemoteControlResponse? json = ExtractJsonResponse(result.StdOut);
        if (json is not null)
        {
            if (json.Protocol != ProtocolVersion)
                throw new RemoteSshException(RemoteSshErrorKind.IncompatibleProtocol, host.Destination);
            return json;
        }

        throw MapError(host, result);
    }

    internal static RemoteControlResponse? ExtractJsonResponse(string stdout)
    {
        string trimmed = stdout.Trim();
        int start = trimmed.IndexOf('{');
        int end = trimmed.LastIndexOf('}');
        if (start < 0 || end <= start)
            return null;

        try
        {
            RemoteControlResponse? parsed = RemoteHostsJson.DeserializeResponse(trimmed[start..(end + 1)]);
            if (parsed is null || parsed.Protocol <= 0)
                return null;
            return parsed;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static RemoteSshException MapError(RemoteHost host, RemoteProcessResult result)
    {
        string output = (result.StdErr + "\n" + result.StdOut).ToLowerInvariant();
        string detail = string.IsNullOrWhiteSpace(result.StdErr) ? result.StdOut.Trim() : result.StdErr.Trim();

        if (host.Kind == RemoteHostKind.Wsl)
        {
            if (output.Contains("unigetui is not installed") || output.Contains("remote search requires unigetui"))
                return new RemoteSshException(RemoteSshErrorKind.MissingRemoteAgent, host.Destination, detail);

            return new RemoteSshException(RemoteSshErrorKind.RemoteCommandFailed, host.Destination, detail);
        }

        if (output.Contains("host key verification failed")
            || output.Contains("no host key is known")
            || output.Contains("remote host identification has changed"))
        {
            return new RemoteSshException(RemoteSshErrorKind.UntrustedHost, host.Destination);
        }

        if (result.ExitCode == 255 && (output.Contains("permission denied") || output.Contains("authentication failed")))
            return new RemoteSshException(RemoteSshErrorKind.AuthenticationFailed, host.Destination);

        if (output.Contains("unigetui is not installed")
            || output.Contains("remote search requires unigetui")
            || (result.ExitCode == 127 && output.Contains("unigetui")))
        {
            return new RemoteSshException(RemoteSshErrorKind.MissingRemoteAgent, host.Destination);
        }

        return result.ExitCode == 255
            ? new RemoteSshException(RemoteSshErrorKind.ConnectionFailed, host.Destination, detail)
            : new RemoteSshException(RemoteSshErrorKind.RemoteCommandFailed, host.Destination, detail);
    }

    internal static string QuoteForCmd(string value)
    {
        if (value.IndexOfAny(['\0', '\r', '\n', '"']) >= 0)
            throw new ArgumentException("Command arguments cannot contain quotes or control characters.", nameof(value));

        if (value.Length == 0)
            return "\"\"";

        bool needsQuoting = false;
        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c) || c is '&' or '|' or '<' or '>' or '^' or '%' or '!' or '(' or ')' or ';')
            {
                needsQuoting = true;
                break;
            }
        }

        if (!needsQuoting)
            return value;

        // Escape for cmd.exe AND CommandLineToArgvW: wrap in quotes so &, |, <, >, (, ), ^ are
        // literal, double backslashes before any emitted closing '"', and break %VAR% / !VAR!
        // expansion with cmd's caret/quote rules.
        var sb = new StringBuilder(value.Length + 8);
        sb.Append('"');
        int backslashes = 0;
        foreach (char c in value)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            if (c is '%' or '!')
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes * 2);
                    backslashes = 0;
                }

                // Close quote, emit caret-escaped metacharacter outside quotes, reopen quote so
                // cmd.exe neither expands %ENV% nor treats the character as an operator.
                sb.Append('"');
                sb.Append('^');
                sb.Append(c);
                sb.Append('"');
                continue;
            }

            if (backslashes > 0)
            {
                sb.Append('\\', backslashes);
                backslashes = 0;
            }

            sb.Append(c);
        }

        if (backslashes > 0)
            sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }
}
