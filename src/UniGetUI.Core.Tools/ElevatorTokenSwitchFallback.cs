using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;

namespace UniGetUI.Core.Tools;

public sealed record PipedElevation(string? StandardInputHeader)
{
    public void WriteHeader(TextWriter input)
    {
        if (StandardInputHeader is not null)
            input.WriteLine(StandardInputHeader);
    }

    public async Task WriteHeaderAsync(TextWriter input)
    {
        if (StandardInputHeader is not null)
            await input.WriteLineAsync(StandardInputHeader);
    }
}

public static partial class ElevatorTokenSwitchFallback
{
    public const string LauncherCommand = "--elevated-environment-launch";
    public const string PipedFlag = "--piped";
    public const string WaitFlag = "--wait";

    internal const int MaxEnvironmentHeaderBytes = 4 * 1024 * 1024;
    private const string TokenSwitchDenialMarker = "Setting token failed";
    private const int ElevatorErrorExitCode = 999;

    private static readonly Lock _stateLock = new();
    private static bool? _denied;

    public static string? LauncherPath { get; set; }

    internal static string CurrentWindowsBuild =>
        Environment.OSVersion.Version.Build.ToString(CultureInfo.InvariantCulture);

    public static bool IsDenied
    {
        get
        {
            lock (_stateLock)
            {
                _denied ??= OperatingSystem.IsWindows()
                    && Settings.GetValue(Settings.K.ElevatorTokenSwitchDeniedOnBuild) == CurrentWindowsBuild;
                return _denied.Value;
            }
        }
    }

    public static bool IsDenial(int exitCode, IEnumerable<string> output) =>
        exitCode == ElevatorErrorExitCode
        && output.Any(line => line.Contains(TokenSwitchDenialMarker, StringComparison.Ordinal));

    public static void RecordDenial()
    {
        lock (_stateLock)
        {
            _denied = true;
            Settings.SetValue(Settings.K.ElevatorTokenSwitchDeniedOnBuild, CurrentWindowsBuild);
        }

        Logger.Warn(
            $"The elevator could not switch the process token on Windows build {CurrentWindowsBuild}, "
                + "elevated processes will run in piped mode"
        );
    }

    internal static void ResetForTests()
    {
        lock (_stateLock)
        {
            _denied = null;
        }
    }

    public static bool RunsWindowsElevator(ProcessStartInfo startInfo) =>
        OperatingSystem.IsWindows()
        && !string.IsNullOrEmpty(CoreData.ElevatorPath)
        && startInfo.FileName == CoreData.ElevatorPath;

    public static PipedElevation? ApplyPipedMode(ProcessStartInfo startInfo)
    {
        if (!RunsWindowsElevator(startInfo) || !IsDenied)
            return null;

        string? header = WrapInEnvironmentLauncher(startInfo);

        if (startInfo.ArgumentList.Count > 0)
        {
            startInfo.ArgumentList.Insert(0, WaitFlag);
            startInfo.ArgumentList.Insert(0, PipedFlag);
        }
        else
        {
            startInfo.Arguments = $"{PipedFlag} {WaitFlag} {startInfo.Arguments}";
        }
        return new PipedElevation(header);
    }

    private static string? WrapInEnvironmentLauncher(ProcessStartInfo startInfo)
    {
        string? launcher = LauncherPath;
        if (string.IsNullOrEmpty(launcher) || !File.Exists(launcher))
        {
            Logger.Warn("No environment launcher is available, the elevated process will not receive UniGetUI's environment");
            return null;
        }

        if (startInfo.ArgumentList.Count is 0 && CoreData.ElevatorArgumentVector.Count > 0)
        {
            Logger.Warn("The elevator command line cannot be wrapped, the elevated process will not receive UniGetUI's environment");
            return null;
        }

        if (startInfo.ArgumentList.Count > 0)
        {
            int target = CoreData.ElevatorArgumentVector.Count;
            startInfo.ArgumentList.Insert(target, LauncherCommand);
            startInfo.ArgumentList.Insert(target, launcher);
        }
        else
        {
            startInfo.Arguments = $"\"{launcher}\" {LauncherCommand} {startInfo.Arguments}";
        }

        return EncodeEnvironment(startInfo.Environment);
    }

    internal static string EncodeEnvironment(IEnumerable<KeyValuePair<string, string?>> environment)
    {
        StringBuilder block = new();
        foreach (var (name, value) in environment)
        {
            if (value is null || name.Length is 0 || name.Contains('=') || name.Contains('\0') || value.Contains('\0'))
                continue;
            block.Append(name).Append('=').Append(value).Append('\0');
        }

        return Convert.ToBase64String(Encoding.UTF8.GetBytes(block.ToString()));
    }

    internal static Dictionary<string, string> DecodeEnvironment(string encoded)
    {
        string block = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        Dictionary<string, string> environment = new(StringComparer.OrdinalIgnoreCase);
        foreach (string entry in block.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = entry.IndexOf('=');
            if (separator <= 0)
                throw new FormatException("Malformed environment entry");
            environment[entry[..separator]] = entry[(separator + 1)..];
        }

        return environment;
    }

    internal static string? ReadEnvironmentHeader(Stream input)
    {
        List<byte> line = [];
        int value;
        while ((value = input.ReadByte()) >= 0 && value != '\n')
        {
            if (line.Count >= MaxEnvironmentHeaderBytes)
                return null;
            line.Add((byte)value);
        }

        if (value < 0)
            return null;
        if (line.Count > 0 && line[^1] == '\r')
            line.RemoveAt(line.Count - 1);
        return Encoding.ASCII.GetString([.. line]);
    }

    public static int RunEnvironmentLauncher(IReadOnlyList<string> arguments) =>
        RunEnvironmentLauncher(arguments, Console.OpenStandardInput(), killOnClose: true);

    internal static int RunEnvironmentLauncher(IReadOnlyList<string> arguments, Stream standardInput, bool killOnClose)
    {
        if (!OperatingSystem.IsWindows() || arguments.Count < 1)
        {
            Console.Error.WriteLine("Usage: " + LauncherCommand + " <executable> [arguments...]");
            return 1;
        }

        Dictionary<string, string> environment;
        try
        {
            environment = DecodeEnvironment(ReadEnvironmentHeader(standardInput) ?? throw new FormatException());
        }
        catch (FormatException)
        {
            Console.Error.WriteLine("The environment passed to the launcher is missing or malformed");
            return 1;
        }

        ProcessStartInfo startInfo = new(arguments[0])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
        };
        foreach (string argument in arguments.Skip(1))
            startInfo.ArgumentList.Add(argument);
        startInfo.Environment.Clear();
        foreach (var (name, value) in environment)
            startInfo.Environment[name] = value;

        using KillOnCloseJob? job = killOnClose ? KillOnCloseJob.TryAssignCurrentProcess() : null;
        try
        {
            Process process;
            try
            {
                process = Process.Start(startInfo)
                    ?? throw new InvalidOperationException("The process could not be started");
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                Console.Error.WriteLine($"Could not start {arguments[0]}: {ex.Message}");
                return ex is Win32Exception win32 ? win32.NativeErrorCode : 1;
            }

            using (process)
            {
                StreamWriter childInput = process.StandardInput;
                Thread input = new(() => ForwardStandardInput(standardInput, childInput)) { IsBackground = true };
                input.Start();
                process.WaitForExit();
                return process.ExitCode;
            }
        }
        finally
        {
            job?.KeepProcessesOnClose();
        }
    }

    private static void ForwardStandardInput(Stream source, StreamWriter destination)
    {
        try
        {
            using (source)
                source.CopyTo(destination.BaseStream);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        finally
        {
            try
            {
                destination.Close();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    private sealed partial class KillOnCloseJob : IDisposable
    {
        private const int JobObjectExtendedLimitInformation = 9;
        private const uint LimitBreakawayOk = 0x00000800;
        private const uint LimitKillOnJobClose = 0x00002000;

        private readonly nint _handle;

        private KillOnCloseJob(nint handle) => _handle = handle;

        public static KillOnCloseJob? TryAssignCurrentProcess()
        {
            nint handle = CreateJobObjectW(0, 0);
            if (handle == 0)
                return null;

            if (!SetLimits(handle, LimitKillOnJobClose | LimitBreakawayOk)
                || !AssignProcessToJobObject(handle, GetCurrentProcess()))
            {
                CloseHandle(handle);
                return null;
            }

            return new KillOnCloseJob(handle);
        }

        public void KeepProcessesOnClose() => SetLimits(_handle, LimitBreakawayOk);

        public void Dispose() => CloseHandle(_handle);

        private static bool SetLimits(nint handle, uint flags)
        {
            JobObjectExtendedLimit limits = default;
            limits.BasicLimitInformation.LimitFlags = flags;
            return SetInformationJobObject(
                handle,
                JobObjectExtendedLimitInformation,
                ref limits,
                (uint)Marshal.SizeOf<JobObjectExtendedLimit>()
            );
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimit
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimit
        {
            public JobObjectBasicLimit BasicLimitInformation;
            public IoCounters IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        [LibraryImport("kernel32.dll", SetLastError = true)]
        private static partial nint CreateJobObjectW(nint jobAttributes, nint name);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool SetInformationJobObject(
            nint job,
            int informationClass,
            ref JobObjectExtendedLimit information,
            uint length
        );

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool AssignProcessToJobObject(nint job, nint process);

        [LibraryImport("kernel32.dll")]
        private static partial nint GetCurrentProcess();

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CloseHandle(nint handle);
    }
}
