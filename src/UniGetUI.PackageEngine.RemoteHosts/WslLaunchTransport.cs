using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using UniGetUI.Core.Logging;

namespace UniGetUI.PackageEngine.RemoteHosts;

public sealed class WslLaunchTransport : IRemotePosixTransport
{
#if WINDOWS
    private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromMinutes(30);
    private static readonly object LaunchLock = new();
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

        string normalizedScript = NormalizePosixScript(posixCommand);
        return await Task.Run(
            () => RunBlocking(host, normalizedScript, onProgress, cancellationToken),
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

        return await RunViaWslExeAsRootAsync(
            host,
            NormalizePosixScript(posixCommand),
            onProgress,
            cancellationToken
        ).ConfigureAwait(false);
#else
        throw new RemoteSshException(RemoteSshErrorKind.WslNotAvailable, host.Destination);
#endif
    }

    internal static string NormalizePosixScript(string script)
        => script.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    internal static bool IsDistroNotFoundHResult(int hr)
        => hr == unchecked((int)0x80040302);

    internal static bool IsDistroNotFoundOutput(int exitCode, string stdout, string stderr)
    {
        if (exitCode == 0)
            return false;

        string combined = string.Concat(stdout, "\n", stderr).Replace("\0", "", StringComparison.Ordinal);
        return combined.Contains("WSL_E_DISTRO_NOT_FOUND", StringComparison.OrdinalIgnoreCase);
    }

#if WINDOWS
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static RemoteProcessResult RunBlocking(
        RemoteHost host,
        string posixScript,
        Action<string>? onProgress,
        CancellationToken cancellationToken
    )
    {
        WslApi.SecurityAttributes nonInherit = new()
        {
            nLength = Marshal.SizeOf<WslApi.SecurityAttributes>(),
            lpSecurityDescriptor = 0,
            bInheritHandle = 0,
        };

        nint stdinRead = 0, stdinWrite = 0, stdoutRead = 0, stdoutWrite = 0, stderrRead = 0, stderrWrite = 0, process = 0;
        SafeFileHandle? stdinWriteHandle = null;
        SafeFileHandle? stdoutHandle = null;
        SafeFileHandle? stderrHandle = null;
        using var pipeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var deadline = Stopwatch.StartNew();

        try
        {
            int hr;
            lock (LaunchLock)
            {
                if (!WslApi.CreatePipe(out stdinRead, out stdinWrite, in nonInherit, 0)
                    || !WslApi.SetHandleInformation(stdinRead, WslApi.HandleFlagInherit, WslApi.HandleFlagInherit))
                {
                    int win32 = Marshal.GetLastWin32Error();
                    throw new RemoteSshException(RemoteSshErrorKind.WslLaunchFailed, host.Destination, $"Could not create stdin pipe (Win32 error {win32}).");
                }

                if (!WslApi.CreatePipe(out stdoutRead, out stdoutWrite, in nonInherit, 0)
                    || !WslApi.SetHandleInformation(stdoutWrite, WslApi.HandleFlagInherit, WslApi.HandleFlagInherit))
                {
                    int win32 = Marshal.GetLastWin32Error();
                    throw new RemoteSshException(RemoteSshErrorKind.WslLaunchFailed, host.Destination, $"Could not create stdout pipe (Win32 error {win32}).");
                }

                if (!WslApi.CreatePipe(out stderrRead, out stderrWrite, in nonInherit, 0)
                    || !WslApi.SetHandleInformation(stderrWrite, WslApi.HandleFlagInherit, WslApi.HandleFlagInherit))
                {
                    int win32 = Marshal.GetLastWin32Error();
                    throw new RemoteSshException(RemoteSshErrorKind.WslLaunchFailed, host.Destination, $"Could not create stderr pipe (Win32 error {win32}).");
                }

                try
                {
                    // Pass "/bin/sh -s" and stream the script over stdin so non-POSIX login shells
                    // (fish, csh, nushell) never have to parse POSIX syntax or long command lines.
                    hr = WslApi.WslLaunch(
                        host.Destination,
                        "/bin/sh -s",
                        useCurrentWorkingDirectory: false,
                        stdinRead,
                        stdoutWrite,
                        stderrWrite,
                        out process
                    );
                }
                catch (DllNotFoundException)
                {
                    throw new RemoteSshException(RemoteSshErrorKind.WslNotAvailable, host.Destination);
                }
                catch (EntryPointNotFoundException)
                {
                    throw new RemoteSshException(RemoteSshErrorKind.WslNotAvailable, host.Destination);
                }
                finally
                {
                    CloseAndClear(ref stdinRead);
                    CloseAndClear(ref stdoutWrite);
                    CloseAndClear(ref stderrWrite);
                }
            }

            if (IsDistroNotFoundHResult(hr))
            {
                throw new RemoteSshException(RemoteSshErrorKind.WslDistroNotFound, host.Destination);
            }

            if (hr < 0 || process == 0)
            {
                throw new RemoteSshException(
                    RemoteSshErrorKind.WslLaunchFailed,
                    host.Destination,
                    $"WslLaunch failed (0x{hr:X8})."
                );
            }

            stdinWriteHandle = new SafeFileHandle(stdinWrite, ownsHandle: true);
            stdoutHandle = new SafeFileHandle(stdoutRead, ownsHandle: true);
            stderrHandle = new SafeFileHandle(stderrRead, ownsHandle: true);
            stdinWrite = 0;
            stdoutRead = 0;
            stderrRead = 0;

            object progressLock = new();
            Action<string>? safeProgress = onProgress is null
                ? null
                : line =>
                {
                    lock (progressLock)
                        onProgress(line);
                };

            SafeFileHandle stdinLocal = stdinWriteHandle;
            SafeFileHandle stdoutLocal = stdoutHandle;
            SafeFileHandle stderrLocal = stderrHandle;

            Task stdinTask = Task.Run(() => WriteUtf8Pipe(stdinLocal, posixScript, pipeCts.Token), CancellationToken.None);
            Task<string> stdoutTask = Task.Run(() => ReadUtf8Pipe(stdoutLocal, safeProgress, pipeCts.Token), CancellationToken.None);
            Task<string> stderrTask = Task.Run(() => ReadUtf8Pipe(stderrLocal, safeProgress, pipeCts.Token), CancellationToken.None);

            using (cancellationToken.Register(() =>
            {
                try { WslApi.TerminateProcess(process, 1); }
                catch { /* already exited */ }
            }))
            {
                while (true)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        pipeCts.Cancel();
                        TryTerminate(process);
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    uint wait = WslApi.WaitForSingleObject(process, 200);
                    if (wait == WslApi.WaitObject0)
                        break;

                    if (wait == WslApi.WaitFailed)
                    {
                        int win32 = Marshal.GetLastWin32Error();
                        pipeCts.Cancel();
                        TryTerminate(process);
                        throw new RemoteSshException(
                            RemoteSshErrorKind.WslLaunchFailed,
                            host.Destination,
                            $"WaitForSingleObject failed (Win32 error {win32})."
                        );
                    }

                    if (deadline.Elapsed > DefaultCommandTimeout)
                    {
                        pipeCts.Cancel();
                        TryTerminate(process);
                        throw new RemoteSshException(
                            RemoteSshErrorKind.WslLaunchFailed,
                            host.Destination,
                            "The WSL command timed out."
                        );
                    }
                }
            }

            if (!WslApi.GetExitCodeProcess(process, out uint exitCode))
                exitCode = 1;

            // Give the pipe reader/writer tasks a bounded window to drain after process exit so
            // an inherited handle elsewhere can never wedge the caller forever.
            if (!Task.WaitAll([stdinTask, stdoutTask, stderrTask], TimeSpan.FromSeconds(10)))
            {
                pipeCts.Cancel();
                stdoutHandle.Dispose();
                stderrHandle.Dispose();
                stdinWriteHandle.Dispose();
                Task.WaitAll([stdinTask, stdoutTask, stderrTask], TimeSpan.FromSeconds(2));
            }

            string stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : "";
            string stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : "";
            if (IsDistroNotFoundOutput((int)exitCode, stdout, stderr))
            {
                throw new RemoteSshException(RemoteSshErrorKind.WslDistroNotFound, host.Destination);
            }

            return new RemoteProcessResult((int)exitCode, stdout, stderr);
        }
        finally
        {
            pipeCts.Cancel();
            stdinWriteHandle?.Dispose();
            stdoutHandle?.Dispose();
            stderrHandle?.Dispose();
            CloseAndClear(ref stdinRead);
            CloseAndClear(ref stdinWrite);
            CloseAndClear(ref stdoutWrite);
            CloseAndClear(ref stderrWrite);
            CloseAndClear(ref stdoutRead);
            CloseAndClear(ref stderrRead);
            CloseAndClear(ref process);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static async Task<RemoteProcessResult> RunViaWslExeAsRootAsync(
        RemoteHost host,
        string posixScript,
        Action<string>? onProgress,
        CancellationToken cancellationToken
    )
    {
        using var process = new Process();
        process.StartInfo.FileName = ResolveWslExecutable();
        process.StartInfo.ArgumentList.Add("-d");
        process.StartInfo.ArgumentList.Add(host.Destination);
        process.StartInfo.ArgumentList.Add("-u");
        process.StartInfo.ArgumentList.Add("root");
        process.StartInfo.ArgumentList.Add("--exec");
        process.StartInfo.ArgumentList.Add("/bin/sh");
        process.StartInfo.ArgumentList.Add("-s");
        process.StartInfo.UseShellExecute = false;
        process.StartInfo.RedirectStandardInput = true;
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.RedirectStandardError = true;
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
            throw new RemoteSshException(RemoteSshErrorKind.WslNotAvailable, host.Destination, ex.Message);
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

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void WriteUtf8Pipe(SafeFileHandle handle, string script, CancellationToken cancellationToken)
    {
        try
        {
            using var stream = new FileStream(handle, FileAccess.Write, 4096, isAsync: false);
            byte[] payload = Encoding.UTF8.GetBytes(script + "\n");
            if (!cancellationToken.IsCancellationRequested)
            {
                stream.Write(payload, 0, payload.Length);
                stream.Flush();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Process exited or was cancelled before reading all of stdin.
        }
        catch (Exception ex)
        {
            Logger.Warn("Failed to write to a WSL stdin pipe");
            Logger.Warn(ex);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string ReadUtf8Pipe(
        SafeFileHandle handle,
        Action<string>? onProgress,
        CancellationToken cancellationToken
    )
    {
        var builder = new StringBuilder();
        try
        {
            using var stream = new FileStream(handle, FileAccess.Read, 4096, isAsync: false);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: false);
            while (!cancellationToken.IsCancellationRequested && reader.ReadLine() is { } line)
            {
                builder.AppendLine(line);
                onProgress?.Invoke(line);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Cancelled or closed during shutdown; return whatever was already captured.
        }
        catch (Exception ex)
        {
            Logger.Warn("Failed to read a WSL pipe");
            Logger.Warn(ex);
        }

        return builder.ToString();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void TryTerminate(nint process)
    {
        if (process == 0 || process == WslApi.InvalidHandle)
            return;
        try { WslApi.TerminateProcess(process, 1); }
        catch { /* already exited */ }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void CloseAndClear(ref nint handle)
    {
        if (handle == 0 || handle == WslApi.InvalidHandle)
        {
            handle = 0;
            return;
        }

        WslApi.CloseHandle(handle);
        handle = 0;
    }

    internal static string ResolveWslExecutable()
    {
        string systemWsl = Path.Combine(Environment.SystemDirectory, "wsl.exe");
        return File.Exists(systemWsl) ? systemWsl : "wsl.exe";
    }
#endif
}
