using System.Runtime.InteropServices;

namespace UniGetUI.PackageOperations;

internal static partial class PosixSignals
{
    private const int SIGTERM = 15;

    /// <summary>Asks a process to stop with SIGTERM; false on Windows or when it cannot be signalled.</summary>
    public static bool Terminate(int processId) =>
        !OperatingSystem.IsWindows() && Kill(processId, SIGTERM) == 0;

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int Kill(int processId, int signal);
}
