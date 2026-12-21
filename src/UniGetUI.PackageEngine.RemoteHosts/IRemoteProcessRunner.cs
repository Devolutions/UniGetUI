using System.Text;

namespace UniGetUI.PackageEngine.RemoteHosts;

public sealed record RemoteProcessResult(int ExitCode, string StdOut, string StdErr);

public interface IRemoteProcessRunner
{
    /// <param name="standardInput">Text written to the process's standard input, which is then
    /// closed; null leaves standard input unredirected.</param>
    Task<RemoteProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        Action<string>? onOutput = null,
        CancellationToken cancellationToken = default,
        string? standardInput = null
    );
}

/// <summary>Thrown when a remote command prints more than <see cref="RemoteOutputCollector.MaxChars"/>.</summary>
public sealed class RemoteOutputLimitException : Exception
{
    public RemoteOutputLimitException()
        : base($"The command printed more than {RemoteOutputCollector.MaxChars / (1024 * 1024)} MiB of output and was stopped.")
    {
    }
}

/// <summary>
/// Collects a child process's stdout and stderr lines up to a fixed total size, so a remote
/// command that prints without end cannot exhaust this process's memory.
/// </summary>
internal sealed class RemoteOutputCollector
{
    public const int MaxChars = 32 * 1024 * 1024;

    private readonly StringBuilder _stdout = new();
    private readonly StringBuilder _stderr = new();
    private readonly object _lock = new();
    private readonly Action<string>? _onOutput;
    private readonly Action _onLimitExceeded;
    private readonly int _maxChars;
    private long _total;

    public RemoteOutputCollector(Action<string>? onOutput, Action onLimitExceeded, int maxChars = MaxChars)
    {
        _onOutput = onOutput;
        _onLimitExceeded = onLimitExceeded;
        _maxChars = maxChars;
    }

    public bool LimitExceeded { get; private set; }

    public void AppendStdOut(string line) => Append(_stdout, line);

    public void AppendStdErr(string line) => Append(_stderr, line);

    public string StdOut
    {
        get { lock (_lock) return _stdout.ToString(); }
    }

    public string StdErr
    {
        get { lock (_lock) return _stderr.ToString(); }
    }

    private void Append(StringBuilder target, string line)
    {
        bool exceededNow = false;
        lock (_lock)
        {
            if (LimitExceeded)
                return;
            _total += line.Length + 1;
            if (_total > _maxChars)
            {
                LimitExceeded = true;
                exceededNow = true;
            }
            else
            {
                target.AppendLine(line);
                _onOutput?.Invoke(line);
            }
        }

        if (exceededNow)
            _onLimitExceeded();
    }
}

public sealed class SystemRemoteProcessRunner : IRemoteProcessRunner
{
    public async Task<RemoteProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        Action<string>? onOutput = null,
        CancellationToken cancellationToken = default,
        string? standardInput = null
    )
    {
        using var process = new System.Diagnostics.Process();
        process.StartInfo.FileName = fileName;
        foreach (string argument in arguments)
            process.StartInfo.ArgumentList.Add(argument);
        process.StartInfo.UseShellExecute = false;
        process.StartInfo.RedirectStandardInput = standardInput is not null;
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.RedirectStandardError = true;
        process.StartInfo.CreateNoWindow = true;
        if (standardInput is not null)
            process.StartInfo.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        var output = new RemoteOutputCollector(onOutput, () => Kill(process));
        var stdoutTcs = new TaskCompletionSource();
        var stderrTcs = new TaskCompletionSource();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
                stdoutTcs.TrySetResult();
            else
                output.AppendStdOut(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
                stderrTcs.TrySetResult();
            else
                output.AppendStdErr(e.Data);
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        await using (cancellationToken.Register(() => Kill(process)))
        {
            if (standardInput is not null)
            {
                try
                {
                    await process.StandardInput.WriteAsync(standardInput.AsMemory(), cancellationToken).ConfigureAwait(false);
                    await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // The process exited before it read all of its input.
                }
            }

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(stdoutTcs.Task, stderrTcs.Task).ConfigureAwait(false);
        }

        if (output.LimitExceeded)
            throw new RemoteOutputLimitException();

        return new RemoteProcessResult(process.ExitCode, output.StdOut, output.StdErr);
    }

    private static void Kill(System.Diagnostics.Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // The process already exited.
        }
    }
}
