using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using UniGetUI.Core.Logging;

namespace UniGetUI.PackageEngine.Operations.LockedFiles;

[SupportedOSPlatform("windows")]
internal static unsafe partial class RestartManager
{
    private const int ErrorMoreData = 234;
    private const int SessionKeyLength = 33;
    private const int RegistrationBatchSize = 256;

    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public int ProcessId;
        public uint StartTimeLow;
        public uint StartTimeHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RmProcessInfo
    {
        public RmUniqueProcess Process;
        public fixed char AppName[256];
        public fixed char ServiceShortName[64];
        public int ApplicationType;
        public uint AppStatus;
        public uint TsSessionId;
        public int Restartable;
    }

    [LibraryImport("rstrtmgr.dll")]
    private static partial int RmStartSession(out uint sessionHandle, int sessionFlags, char* sessionKey);

    [LibraryImport("rstrtmgr.dll")]
    private static partial int RmEndSession(uint sessionHandle);

    [LibraryImport("rstrtmgr.dll")]
    private static partial int RmRegisterResources(
        uint sessionHandle,
        uint fileCount,
        nint* fileNames,
        uint applicationCount,
        RmUniqueProcess* applications,
        uint serviceCount,
        nint* serviceNames
    );

    [LibraryImport("rstrtmgr.dll")]
    private static partial int RmGetList(
        uint sessionHandle,
        out uint processInfoNeeded,
        ref uint processInfoCount,
        RmProcessInfo* affectedApps,
        out uint rebootReasons
    );

    [LibraryImport("rstrtmgr.dll")]
    private static partial int RmShutdown(uint sessionHandle, uint actionFlags, nint statusCallback);

    public static IReadOnlyList<LockingProcess> FindProcessesUsing(IReadOnlyList<string> files)
    {
        uint session = StartSession();
        try
        {
            for (int start = 0; start < files.Count; start += RegistrationBatchSize)
                RegisterFiles(session, files, start, Math.Min(RegistrationBatchSize, files.Count - start));
            return GetList(session);
        }
        finally
        {
            RmEndSession(session);
        }
    }

    public static void Shutdown(IReadOnlyList<LockingProcess> processes)
    {
        if (processes.Count == 0)
            return;

        var applications = processes
            .Select(process => new RmUniqueProcess
            {
                ProcessId = process.ProcessId,
                StartTimeLow = unchecked((uint)process.StartTime),
                StartTimeHigh = unchecked((uint)(process.StartTime >>> 32)),
            })
            .ToArray();

        uint session = StartSession();
        try
        {
            fixed (RmUniqueProcess* applicationsPointer = applications)
            {
                ThrowOnError(
                    RmRegisterResources(session, 0, null, (uint)applications.Length, applicationsPointer, 0, null),
                    "RmRegisterResources"
                );
            }

            int result = RmShutdown(session, 0, 0);
            if (result != 0)
                Logger.Warn($"Restart Manager could not close every program that was asked to close (error {result})");
        }
        finally
        {
            RmEndSession(session);
        }
    }

    private static uint StartSession()
    {
        char* sessionKey = stackalloc char[SessionKeyLength];
        ThrowOnError(RmStartSession(out uint session, 0, sessionKey), "RmStartSession");
        return session;
    }

    private static void RegisterFiles(uint session, IReadOnlyList<string> files, int start, int count)
    {
        var names = new nint[count];
        try
        {
            for (int i = 0; i < count; i++)
                names[i] = Marshal.StringToHGlobalUni(files[start + i]);

            fixed (nint* namesPointer = names)
            {
                ThrowOnError(
                    RmRegisterResources(session, (uint)count, namesPointer, 0, null, 0, null),
                    "RmRegisterResources"
                );
            }
        }
        finally
        {
            foreach (var name in names)
            {
                if (name != 0)
                    Marshal.FreeHGlobal(name);
            }
        }
    }

    private static IReadOnlyList<LockingProcess> GetList(uint session)
    {
        var buffer = Array.Empty<RmProcessInfo>();
        for (int attempt = 0; attempt < 5; attempt++)
        {
            uint count = (uint)buffer.Length;
            fixed (RmProcessInfo* bufferPointer = buffer)
            {
                int result = RmGetList(session, out uint needed, ref count, bufferPointer, out _);
                if (result == 0)
                    return ReadProcesses(bufferPointer, (int)count);
                if (result != ErrorMoreData)
                    ThrowOnError(result, "RmGetList");
                buffer = new RmProcessInfo[needed + 4];
            }
        }

        throw new InvalidOperationException("The list of programs using the files kept changing");
    }

    private static IReadOnlyList<LockingProcess> ReadProcesses(RmProcessInfo* infos, int count)
    {
        var processes = new List<LockingProcess>(count);
        int currentSession = Process.GetCurrentProcess().SessionId;
        for (int i = 0; i < count; i++)
        {
            RmProcessInfo* info = infos + i;
            int processId = info->Process.ProcessId;
            long startTime = ((long)info->Process.StartTimeHigh << 32) | info->Process.StartTimeLow;
            processes.Add(new LockingProcess(
                processId,
                startTime,
                new string(info->AppName).Trim(),
                ReadExecutableName(processId),
                KindFor(info->ApplicationType)
            )
            {
                InAnotherSession = info->TsSessionId != (uint)currentSession,
            });
        }
        return processes;
    }

    private static string ReadExecutableName(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.ProcessName + ".exe";
        }
        catch
        {
            return "";
        }
    }

    private static LockingProcessKind KindFor(int applicationType) => applicationType switch
    {
        1 or 2 => LockingProcessKind.Window,
        3 => LockingProcessKind.Service,
        4 => LockingProcessKind.Explorer,
        5 => LockingProcessKind.Console,
        1000 => LockingProcessKind.Critical,
        _ => LockingProcessKind.Unknown,
    };

    private static void ThrowOnError(int result, string function)
    {
        if (result != 0)
            throw new Win32Exception(result, $"{function} failed with error {result}");
    }
}
