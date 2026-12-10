using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;

namespace UniGetUI.Core.Tools;

public static partial class ElevatorTokenSwitchFallback
{
    public const string LauncherCommand = "--elevated-environment-launch";
    public const string PipedFlag = "--piped";
    public const string WaitFlag = "--wait";
    public const string RedactedEnvironment = "<environment>";

    internal const int MaxCommandLineLength = 30000;
    private const string TokenSwitchDenialMarker = "Setting token failed";
    private const int ElevatorErrorExitCode = 999;
    private const char SetPrefix = 'S';
    private const char UnsetPrefix = 'U';
    private const char ReplacePrefix = 'R';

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

    public static bool ApplyPipedMode(ProcessStartInfo startInfo)
    {
        if (!RunsWindowsElevator(startInfo) || !IsDenied)
            return false;

        WrapInEnvironmentLauncher(startInfo);

        if (startInfo.ArgumentList.Count > 0)
        {
            startInfo.ArgumentList.Insert(0, WaitFlag);
            startInfo.ArgumentList.Insert(0, PipedFlag);
        }
        else
        {
            startInfo.Arguments = $"{PipedFlag} {WaitFlag} {startInfo.Arguments}";
        }
        return true;
    }

    public static IEnumerable<string> DescribeArguments(IEnumerable<string> arguments)
    {
        bool redactNext = false;
        foreach (string argument in arguments)
        {
            yield return redactNext ? RedactedEnvironment : argument;
            redactNext = argument == LauncherCommand;
        }
    }

    public static string DescribeArguments(string arguments)
    {
        string marker = LauncherCommand + " ";
        int start = arguments.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            return arguments;

        start += marker.Length;
        int end = arguments.IndexOf(' ', start);
        return arguments[..start] + RedactedEnvironment + (end < 0 ? "" : arguments[end..]);
    }

    private static bool WrapInEnvironmentLauncher(ProcessStartInfo startInfo)
    {
        string? launcher = LauncherPath;
        if (string.IsNullOrEmpty(launcher) || !File.Exists(launcher))
        {
            Logger.Warn("No environment launcher is available, the elevated process will not receive UniGetUI's environment");
            return false;
        }

        if (startInfo.ArgumentList.Count is 0 && CoreData.ElevatorArgumentVector.Count > 0)
        {
            Logger.Warn("The elevator command line cannot be wrapped, the elevated process will not receive UniGetUI's environment");
            return false;
        }

        int fixedLength = launcher.Length + LauncherCommand.Length + startInfo.Arguments.Length
            + startInfo.ArgumentList.Sum(argument => argument.Length + 3);

        string encoded = EncodeDelta(ComputeDelta(startInfo.Environment, null), replace: true);
        if (fixedLength + encoded.Length > MaxCommandLineLength)
        {
            Logger.Warn("UniGetUI's environment is too large to pass whole, only its changes will reach the elevated process");
            encoded = EncodeDelta(ComputeDelta(startInfo.Environment, FreshUserEnvironment()));
        }

        int length = fixedLength + encoded.Length;
        if (length > MaxCommandLineLength)
        {
            Logger.Warn(
                $"UniGetUI's environment does not fit on the elevated command line ({length} characters), "
                    + "the elevated process will not receive it"
            );
            return false;
        }

        if (startInfo.ArgumentList.Count > 0)
        {
            int target = CoreData.ElevatorArgumentVector.Count;
            startInfo.ArgumentList.Insert(target, encoded);
            startInfo.ArgumentList.Insert(target, LauncherCommand);
            startInfo.ArgumentList.Insert(target, launcher);
        }
        else
        {
            startInfo.Arguments = $"\"{launcher}\" {LauncherCommand} {encoded} {startInfo.Arguments}";
        }

        return true;
    }

    internal static List<(string Name, string? Value)> ComputeDelta(
        IDictionary<string, string?> desired,
        IReadOnlyDictionary<string, string>? baseline
    )
    {
        List<(string, string?)> delta = [];
        if (baseline is null)
        {
            foreach (var (name, value) in desired)
                if (value is not null)
                    delta.Add((name, value));
            return delta;
        }

        foreach (var (name, value) in desired)
        {
            if (value is null)
            {
                if (baseline.ContainsKey(name))
                    delta.Add((name, null));
            }
            else if (!baseline.TryGetValue(name, out string? current) || current != value)
            {
                delta.Add((name, value));
            }
        }

        foreach (string name in baseline.Keys)
            if (!desired.ContainsKey(name))
                delta.Add((name, null));

        return delta;
    }

    internal static string EncodeDelta(IEnumerable<(string Name, string? Value)> delta, bool replace = false)
    {
        StringBuilder block = new();
        if (replace)
            block.Append(ReplacePrefix).Append(':').Append('\0');
        foreach (var (name, value) in delta)
        {
            if (name.Length is 0 || name.Contains('=') || name.Contains('\0') || value?.Contains('\0') is true)
                continue;
            block.Append(value is null ? UnsetPrefix : SetPrefix).Append(':').Append(name);
            if (value is not null)
                block.Append('=').Append(value);
            block.Append('\0');
        }

        if (block.Length is 0)
            block.Append(UnsetPrefix).Append(':').Append('\0');

        return Convert.ToBase64String(Encoding.UTF8.GetBytes(block.ToString()));
    }

    internal static List<(string Name, string? Value)> DecodeDelta(string encoded) => DecodeDelta(encoded, out _);

    internal static List<(string Name, string? Value)> DecodeDelta(string encoded, out bool replace)
    {
        string block = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        List<(string, string?)> delta = [];
        replace = false;
        foreach (string entry in block.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry.Length < 2 || entry[1] != ':')
                throw new FormatException("Malformed environment entry");

            string rest = entry[2..];
            if (entry[0] == ReplacePrefix && rest.Length is 0)
            {
                replace = true;
            }
            else if (entry[0] == UnsetPrefix)
            {
                if (rest.Length > 0)
                    delta.Add((rest, null));
            }
            else if (entry[0] == SetPrefix)
            {
                int separator = rest.IndexOf('=');
                if (separator <= 0)
                    throw new FormatException("Malformed environment entry");
                delta.Add((rest[..separator], rest[(separator + 1)..]));
            }
            else
            {
                throw new FormatException("Malformed environment entry");
            }
        }

        return delta;
    }

    private static Dictionary<string, string>? FreshUserEnvironment()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent(
                TokenAccessLevels.Query | TokenAccessLevels.Duplicate | TokenAccessLevels.Impersonate
            );
            if (!CreateEnvironmentBlock(out nint block, identity.Token, false))
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            try
            {
                return ParseEnvironmentBlock(block);
            }
            finally
            {
                DestroyEnvironmentBlock(block);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("Could not read the default user environment, the whole environment will be passed on");
            Logger.Warn(ex);
            return null;
        }
    }

    private static Dictionary<string, string> ParseEnvironmentBlock(nint block)
    {
        Dictionary<string, string> environment = new(StringComparer.OrdinalIgnoreCase);
        nint cursor = block;
        while (true)
        {
            string? entry = Marshal.PtrToStringUni(cursor);
            if (string.IsNullOrEmpty(entry))
                break;

            cursor += (entry.Length + 1) * sizeof(char);
            int separator = entry.IndexOf('=', 1);
            if (entry[0] == '=' || separator <= 0)
                continue;
            environment[entry[..separator]] = entry[(separator + 1)..];
        }

        return environment;
    }

    public static int RunEnvironmentLauncher(IReadOnlyList<string> arguments) =>
        RunEnvironmentLauncher(arguments, Console.OpenStandardInput, killOnClose: true);

    internal static int RunEnvironmentLauncher(
        IReadOnlyList<string> arguments,
        Func<Stream> standardInput,
        bool killOnClose
    )
    {
        if (!OperatingSystem.IsWindows() || arguments.Count < 2)
        {
            Console.Error.WriteLine("Usage: " + LauncherCommand + " <environment> <executable> [arguments...]");
            return 1;
        }

        List<(string Name, string? Value)> delta;
        bool replace;
        try
        {
            delta = DecodeDelta(arguments[0], out replace);
        }
        catch (FormatException)
        {
            Console.Error.WriteLine("The environment passed to the launcher is malformed");
            return 1;
        }

        ProcessStartInfo startInfo = new(arguments[1])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
        };
        foreach (string argument in arguments.Skip(2))
            startInfo.ArgumentList.Add(argument);
        if (replace)
            startInfo.Environment.Clear();
        foreach (var (name, value) in delta)
        {
            if (value is null)
                startInfo.Environment.Remove(name);
            else
                startInfo.Environment[name] = value;
        }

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
                Console.Error.WriteLine($"Could not start {arguments[1]}: {ex.Message}");
                return ex is Win32Exception win32 ? win32.NativeErrorCode : 1;
            }

            using (process)
            {
                Thread input = new(() => ForwardStandardInput(process, standardInput)) { IsBackground = true };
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

    private static void ForwardStandardInput(Process process, Func<Stream> standardInput)
    {
        try
        {
            using Stream source = standardInput();
            source.CopyTo(process.StandardInput.BaseStream);
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (IOException) { }
            catch (InvalidOperationException) { }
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

    [LibraryImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateEnvironmentBlock(
        out nint environment,
        nint token,
        [MarshalAs(UnmanagedType.Bool)] bool inherit
    );

    [LibraryImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyEnvironmentBlock(nint environment);
}
