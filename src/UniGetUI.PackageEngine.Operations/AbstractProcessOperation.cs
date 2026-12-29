using System.Diagnostics;
using System.Text;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;

namespace UniGetUI.PackageOperations;

public abstract class AbstractProcessOperation : AbstractOperation
{
    protected Process process { get; private set; }
    private bool ProcessKilled;

    /// <summary>Exit code of the most recent process run, or null if it never completed a run.</summary>
    public int? LastReturnCode { get; private set; }

    protected OperationStallPolicy? StalledOn { get; private set; }

    private readonly Lock _stallLock = new();
    private string? _lastOutputLine;
    private long _lastOutputChange;

    protected AbstractProcessOperation(
        bool queue_enabled,
        IReadOnlyList<InnerOperation>? preOps = null,
        IReadOnlyList<InnerOperation>? postOps = null
    )
        : base(queue_enabled, preOps, postOps)
    {
        process = new();
        CancelRequested += (_, _) => StopProcess();
        OperationStarting += (_, _) =>
        {
            RefreshPersistedEnvironment();
            DisposeProcess();
            ProcessKilled = false;
            LastReturnCode = null;
            StalledOn = null;
            lock (_stallLock)
            {
                _lastOutputLine = null;
                _lastOutputChange = Environment.TickCount64;
            }
            process = new();
            process.StartInfo.UseShellExecute = false;
            process.StartInfo.RedirectStandardOutput = true;
            process.StartInfo.RedirectStandardInput = true;
            process.StartInfo.RedirectStandardError = true;
            process.StartInfo.CreateNoWindow = true;
            process.StartInfo.StandardOutputEncoding = Encoding.UTF8;
            process.StartInfo.StandardErrorEncoding = Encoding.UTF8;
            process.StartInfo.StandardInputEncoding = Encoding.UTF8;
            process.StartInfo.WorkingDirectory = Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile
            );
            process.StartInfo.FileName = "lol";
            process.StartInfo.Arguments = "lol";
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null)
                    return;
                string line = e.Data.Trim();
                var lineType = LineType.StandardError;
                if (line.Length < 6 || line.Contains("Waiting for another install..."))
                    lineType = LineType.ProgressIndicator;

                NoteOutput(line);
                Line(line, lineType);
            };
            PrepareProcessStartInfo();
        };
    }

    private bool _requiresUACCache;

    protected void RequestCachingOfUACPrompt()
    {
        _requiresUACCache = true;
    }

    /// <summary>
    /// Sets the command line as a vector of arguments so that .NET performs the quoting each
    /// argument needs, instead of concatenating them into a single string that the target has to
    /// take apart again.
    /// </summary>
    protected void SetArgumentVector(IReadOnlyList<string> arguments)
    {
        process.StartInfo.Arguments = string.Empty;
        process.StartInfo.ArgumentList.Clear();
        foreach (string argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }
    }

    /// <summary>
    /// The elevator's own arguments, as a vector. <see cref="CoreData.ElevatorArgs"/> holds at most
    /// a couple of fixed flags (for example "-A" for sudo with an askpass helper).
    /// </summary>
    protected static IReadOnlyList<string> ElevatorArgumentPrefix() => CoreData.ElevatorArgumentVector;

    protected void RefreshProcessEnvironment()
    {
        foreach (string name in RefreshPersistedEnvironment())
        {
            string? value = Environment.GetEnvironmentVariable(name);
            if (value is null)
                process.StartInfo.Environment.Remove(name);
            else
                process.StartInfo.Environment[name] = value;
        }
    }

    protected virtual void PrepareProcessEnvironment() { }

    protected void RedirectWinGetTempFolder()
    {
        AppPaths.RedirectTempToElevatedDirectory(process.StartInfo);
    }

    protected override async Task<OperationVeredict> PerformOperation()
    {
        if (process.StartInfo.UseShellExecute)
            throw new InvalidOperationException("UseShellExecute must be set to false");
        if (!process.StartInfo.RedirectStandardOutput)
            throw new InvalidOperationException("RedirectStandardOutput must be set to true");
        if (!process.StartInfo.RedirectStandardInput)
            throw new InvalidOperationException("RedirectStandardInput must be set to true");
        if (!process.StartInfo.RedirectStandardError)
            throw new InvalidOperationException("RedirectStandardError must be set to true");
        if (process.StartInfo.FileName == "lol")
            throw new InvalidOperationException("StartInfo.FileName has not been set");
        if (process.StartInfo.Arguments == "lol" && process.StartInfo.ArgumentList.Count is 0)
            throw new InvalidOperationException("StartInfo.Arguments has not been set");

        PrepareProcessEnvironment();
        PipedElevation? piped = ElevatorTokenSwitchFallback.ApplyPipedMode(process.StartInfo);

        Line("Executing process with StartInfo:", LineType.VerboseDetails);
        Line($" - FileName: \"{process.StartInfo.FileName.Trim()}\"", LineType.VerboseDetails);
        Line(
            process.StartInfo.ArgumentList.Count > 0
                ? $" - Arguments: {string.Join(" ", process.StartInfo.ArgumentList.Select(argument => $"[{argument}]"))}"
                : $" - Arguments: \"{process.StartInfo.Arguments.Trim()}\"",
            LineType.VerboseDetails
        );
        Line($"Start Time: \"{DateTime.Now}\"", LineType.VerboseDetails);

        if (string.IsNullOrWhiteSpace(process.StartInfo.FileName))
        {
            Line(
                CoreTools.Translate(
                    "This operation requires administrator privileges, but the elevation tool could not be found. The operation cannot continue."
                ),
                LineType.Error
            );
            return OperationVeredict.Failure;
        }

        if (_requiresUACCache)
        {
            _requiresUACCache = false;
            if (!await CoreTools.CacheUACForCurrentProcess(CancellationToken))
                KeepElevatorFromPromptingAgain();
        }

        CancellationToken.ThrowIfCancellationRequested();

        // When admin-rights caching is disabled (or a cache miss), the elevator is launched
        // directly here and the UAC prompt is raised at this Start() — delegate foreground
        // rights here too, not just on the cached path (#5146).
        if (process.StartInfo.FileName == CoreData.ElevatorPath)
            CoreTools.PrepareForegroundForElevation();

        process.Start();
        if (CancellationToken.IsCancellationRequested)
        {
            StopProcess();
            await WaitForProcessExitAsync().ConfigureAwait(false);
            return OperationVeredict.Canceled;
        }

        using CancellationTokenSource stallWatch = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        Task stallWatcher = GetStallPolicy() is { } stallPolicy
            ? WatchForStallAsync(process, stallPolicy, stallWatch.Token)
            : Task.CompletedTask;

        async Task StopWatchingForStallAsync()
        {
            stallWatch.Cancel();
            await stallWatcher.ConfigureAwait(false);
        }

        try
        {
            if (piped is not null)
                await piped.WriteHeaderAsync(process.StandardInput);

            if (!Settings.Get(Settings.K.DisableNewProcessLineHandler))
            {
                await process.StandardInput.WriteLineAsync("\r\n\r\n\r\n\r\n".AsMemory(), CancellationToken);
            }

            process.StandardInput.Close();
        }
        catch (IOException ex)
        {
            Logger.Warn($"The process stopped reading its input early: {ex.Message}");
            CloseInputAfterBrokenPipe();
        }
        try
        {
            process.BeginErrorReadLine();
        }
        catch (InvalidOperationException ex)
        {
            Logger.Error(ex);
        }

        StringBuilder currentLine = new();
        char[] buffer = new char[1];
        string? lastStringBeforeLF = null;
        try
        {
            while ((await process.StandardOutput.ReadAsync(buffer.AsMemory(), CancellationToken)) > 0)
            {
                char c = buffer[0];
                if (c == 10)
                {
                    if (currentLine.Length == 0)
                    {
                        if (lastStringBeforeLF is not null)
                        {
                            Line(lastStringBeforeLF, LineType.Information);
                            lastStringBeforeLF = null;
                        }
                        continue;
                    }

                    string line = currentLine.ToString();
                    NoteOutput(line);
                    Line(line, LineType.Information);
                    currentLine.Clear();
                }
                else if (c == 13)
                {
                    if (currentLine.Length == 0)
                        continue;
                    lastStringBeforeLF = currentLine.ToString();
                    NoteOutput(lastStringBeforeLF);
                    Line(lastStringBeforeLF, LineType.ProgressIndicator);
                    currentLine.Clear();
                }
                else
                {
                    currentLine.Append(c);
                }
            }
        }
        catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
        {
            await WaitForProcessExitAsync().ConfigureAwait(false);
            await StopWatchingForStallAsync().ConfigureAwait(false);
            return OperationVeredict.Canceled;
        }

        try
        {
            await process.WaitForExitAsync(CancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
        {
            await WaitForProcessExitAsync().ConfigureAwait(false);
            await StopWatchingForStallAsync().ConfigureAwait(false);
            return OperationVeredict.Canceled;
        }

        await StopWatchingForStallAsync().ConfigureAwait(false);
        LastReturnCode = process.ExitCode;
        Line($"End Time: \"{DateTime.Now}\"", LineType.VerboseDetails);
        Line(
            $"Process return value: \"{process.ExitCode}\" (0x{process.ExitCode:X})",
            LineType.VerboseDetails
        );

        if (ProcessKilled || CancellationToken.IsCancellationRequested)
            return OperationVeredict.Canceled;

        List<string> output = new();
        foreach (var line in GetRawOutput())
        {
            if (line.Item2 is LineType.VerboseDetails && line.Item1 == "-----------------------")
                output.Clear();
            if (line.Item2 is LineType.Error or LineType.StandardError or LineType.Information)
                output.Add(line.Item1);
        }

        if (
            piped is null
            && ElevatorTokenSwitchFallback.RunsWindowsElevator(process.StartInfo)
            && ElevatorTokenSwitchFallback.IsDenial(process.ExitCode, output)
        )
        {
            ElevatorTokenSwitchFallback.RecordDenial();
            Line(
                CoreTools.Translate("The elevator could not switch the process token; retrying in piped mode."),
                LineType.Information
            );
            return OperationVeredict.AutoRetry;
        }

        return await GetProcessVeredict(process.ExitCode, output);
    }

    private void CloseInputAfterBrokenPipe()
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException) { }
    }

    protected override void OnRunCompleted()
    {
        DisposeProcess();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
            DisposeProcess();
    }

    // The user just declined or failed sudo's prompt: -n makes sudo fail instead of asking again,
    // while commands the sudoers file allows without a password still run.
    private void KeepElevatorFromPromptingAgain()
    {
        if (process.StartInfo.FileName != CoreData.ElevatorPath || Path.GetFileName(CoreData.ElevatorPath) != "sudo")
            return;

        if (process.StartInfo.ArgumentList.Count > 0)
            process.StartInfo.ArgumentList.Insert(0, "-n");
        else
            process.StartInfo.Arguments = "-n " + process.StartInfo.Arguments;
        Line(" - Administrator rights were not granted, sudo will not ask again (-n)", LineType.VerboseDetails);
    }

    // A command sudo started as root can outlive a killed sudo and keep the output pipe open, so a
    // canceled run waits for the process itself rather than for the end of its output.
    private async Task WaitForProcessExitAsync()
    {
        while (!process.HasExited)
            await Task.Delay(100).ConfigureAwait(false);
    }

    /// <summary>How long an elevated command may take to stop before it is killed.</summary>
    internal static TimeSpan ElevatedStopGracePeriod = TimeSpan.FromSeconds(10);

    // sudo's command runs as root, out of this process's reach: sudo relays SIGTERM to it, but
    // not the SIGKILL of Process.Kill, which would leave the command running without its sudo.
    private bool TryTerminateElevatedProcess() =>
        !OperatingSystem.IsWindows()
        && !string.IsNullOrEmpty(CoreData.ElevatorPath)
        && process.StartInfo.FileName == CoreData.ElevatorPath
        && PosixSignals.Terminate(process.Id);

    private void StopProcess()
    {
        try
        {
            if (!process.HasExited)
            {
                if (TryTerminateElevatedProcess())
                    _ = KillAfterGracePeriodAsync(process);
                else
                    KillProcessTree(process);
                ProcessKilled = true;
            }
        }
        catch (InvalidOperationException) { }
    }

    protected virtual OperationStallPolicy? GetStallPolicy() => null;

    private void NoteOutput(string line)
    {
        lock (_stallLock)
        {
            if (line == _lastOutputLine)
                return;
            _lastOutputLine = line;
            _lastOutputChange = Environment.TickCount64;
        }
    }

    private async Task WatchForStallAsync(Process target, OperationStallPolicy policy, CancellationToken token)
    {
        TimeSpan interval = TimeSpan.FromTicks(
            Math.Clamp(policy.Timeout.Ticks / 10, TimeSpan.FromMilliseconds(50).Ticks, TimeSpan.FromSeconds(5).Ticks)
        );
        try
        {
            while (true)
            {
                await Task.Delay(interval, token).ConfigureAwait(false);
                if (target.HasExited)
                    return;

                string? waitingLine;
                lock (_stallLock)
                {
                    waitingLine = _lastOutputLine;
                    if (
                        waitingLine is null
                        || Environment.TickCount64 - _lastOutputChange < policy.Timeout.TotalMilliseconds
                        || !policy.IsWaitingLine(waitingLine)
                    )
                        continue;
                    StalledOn = policy;
                }

                Logger.Warn($"The process printed \"{waitingLine}\" for {policy.Timeout} without any other output, so it is being stopped");
                Line($"No progress for {policy.Timeout} while waiting at \"{waitingLine}\": stopping the process", LineType.VerboseDetails);
                KillProcessTree(target);
                return;
            }
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) { }
    }

    private static async Task KillAfterGracePeriodAsync(Process target)
    {
        try
        {
            using CancellationTokenSource grace = new(ElevatedStopGracePeriod);
            await target.WaitForExitAsync(grace.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Logger.Warn("An elevated process ignored SIGTERM and is being killed");
            KillProcessTree(target);
        }
        catch (InvalidOperationException) { }
    }

    // Kill reports a child it may not signal, such as sudo's root command, as an AggregateException.
    private static void KillProcessTree(Process target)
    {
        try
        {
            target.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (AggregateException ex)
        {
            Logger.Warn($"Part of a process tree could not be stopped: {ex.InnerException?.Message}");
        }
    }

    private void DisposeProcess()
    {
        try
        {
            if (!process.HasExited)
            {
                if (!TryTerminateElevatedProcess() || !process.WaitForExit(ElevatedStopGracePeriod))
                    KillProcessTree(process);
                ProcessKilled = true;
                process.WaitForExit();
            }
        }
        catch (InvalidOperationException) { }
        finally
        {
            process.Dispose();
        }
    }

    protected abstract Task<OperationVeredict> GetProcessVeredict(
        int ReturnCode,
        List<string> Output
    );
    protected abstract void PrepareProcessStartInfo();
}
