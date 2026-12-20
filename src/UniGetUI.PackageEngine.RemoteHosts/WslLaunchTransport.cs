using System.Diagnostics;
using System.Text;

namespace UniGetUI.PackageEngine.RemoteHosts;

public sealed class WslLaunchTransport : IRemotePosixTransport
{
#if WINDOWS
    private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromMinutes(30);
#endif

    public bool SupportsRootElevation => OperatingSystem.IsWindows();

    public async Task<RemoteProcessResult> RunAsync(
        RemoteHost host,
        string posixCommand,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default
    )
    {
#if WINDOWS
        if (!OperatingSystem.IsWindows())
            throw new RemoteSshException(RemoteSshErrorKind.WslNotAvailable, host.Destination);

        return await RunViaWslExeAsync(
            host,
            NormalizePosixScript(posixCommand),
            asRoot: false,
            onProgress,
            cancellationToken
        ).ConfigureAwait(false);
#else
        throw new RemoteSshException(RemoteSshErrorKind.WslNotAvailable, host.Destination);
#endif
    }

    public async Task<RemoteProcessResult> RunAsRootAsync(
        RemoteHost host,
        string posixCommand,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default
    )
    {
#if WINDOWS
        if (!OperatingSystem.IsWindows())
            throw new RemoteSshException(RemoteSshErrorKind.WslNotAvailable, host.Destination);

        return await RunViaWslExeAsync(
            host,
            NormalizePosixScript(posixCommand),
            asRoot: true,
            onProgress,
            cancellationToken
        ).ConfigureAwait(false);
#else
        throw new RemoteSshException(RemoteSshErrorKind.WslNotAvailable, host.Destination);
#endif
    }

    internal static string NormalizePosixScript(string script)
        => script.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    internal static IReadOnlyList<string> BuildWslArguments(string distroName, bool asRoot)
    {
        if (asRoot)
        {
            return ["-d", distroName, "-u", "root", "--cd", "~", "--exec", "/bin/sh", "-s"];
        }

        // Default user keeps login PATH initialization (nvm, mise, cargo, etc.) while still
        // executing /bin/sh -s so non-POSIX login shells (fish, csh, nushell) never parse the script.
        return ["-d", distroName, "--cd", "~", "--", "/bin/sh", "-s"];
    }

    internal static bool IsDistroNotFoundOutput(int exitCode, string stdout, string stderr)
    {
        if (exitCode == 0)
            return false;

        string combined = string.Concat(stdout, "\n", stderr).Replace("\0", "", StringComparison.Ordinal);
        return combined.Contains("WSL_E_DISTRO_NOT_FOUND", StringComparison.OrdinalIgnoreCase);
    }

#if WINDOWS
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static async Task<RemoteProcessResult> RunViaWslExeAsync(
        RemoteHost host,
        string posixScript,
        bool asRoot,
        Action<string>? onProgress,
        CancellationToken cancellationToken
    )
    {
        using var process = new Process();
        process.StartInfo.FileName = ResolveWslExecutable();
        foreach (string arg in BuildWslArguments(host.Destination, asRoot))
        {
            process.StartInfo.ArgumentList.Add(arg);
        }

        process.StartInfo.UseShellExecute = false;
        process.StartInfo.RedirectStandardInput = true;
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.RedirectStandardError = true;
        // Launching wsl.exe with CreateNoWindow avoids the visible Windows Terminal console
        // window that wslapi.dll!WslLaunch spawns when called from a GUI (WinExe) process.
        process.StartInfo.CreateNoWindow = true;
        process.StartInfo.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        process.StartInfo.StandardOutputEncoding = Encoding.UTF8;
        process.StartInfo.StandardErrorEncoding = Encoding.UTF8;
        process.StartInfo.Environment["WSL_UTF8"] = "1";

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        object outputLock = new();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
                return;
            lock (outputLock)
            {
                stdout.AppendLine(e.Data);
                onProgress?.Invoke(e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
                return;
            lock (outputLock)
            {
                stderr.AppendLine(e.Data);
                onProgress?.Invoke(e.Data);
            }
        };

        try
        {
            if (!process.Start())
            {
                throw new RemoteSshException(RemoteSshErrorKind.WslLaunchFailed, host.Destination, "Could not start wsl.exe.");
            }
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            RemoteSshErrorKind kind = ex.NativeErrorCode is 2 or 3
                ? RemoteSshErrorKind.WslNotAvailable
                : RemoteSshErrorKind.WslLaunchFailed;
            throw new RemoteSshException(kind, host.Destination, ex.Message);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(DefaultCommandTimeout);

        using var registration = timeoutCts.Token.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Process already exited.
            }
        });

        try
        {
            try
            {
                await process.StandardInput.WriteAsync(posixScript.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
                await process.StandardInput.WriteAsync("\n".AsMemory(), timeoutCts.Token).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // Child exited before consuming all of stdin.
            }

            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            process.WaitForExit();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RemoteSshException(RemoteSshErrorKind.WslLaunchFailed, host.Destination, "The WSL command timed out.");
        }

        string stdoutText = stdout.ToString();
        string stderrText = stderr.ToString();
        if (IsDistroNotFoundOutput(process.ExitCode, stdoutText, stderrText))
        {
            throw new RemoteSshException(RemoteSshErrorKind.WslDistroNotFound, host.Destination);
        }

        return new RemoteProcessResult(process.ExitCode, stdoutText, stderrText);
    }

    internal static string ResolveWslExecutable()
    {
        string systemWsl = Path.Combine(Environment.SystemDirectory, "wsl.exe");
        return File.Exists(systemWsl) ? systemWsl : "wsl.exe";
    }
#endif
}
