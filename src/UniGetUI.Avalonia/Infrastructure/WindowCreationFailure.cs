using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using UniGetUI.Core.Logging;

namespace UniGetUI.Avalonia.Infrastructure;

internal static partial class WindowCreationFailure
{
    private const int ERROR_NOT_ENOUGH_MEMORY = 8;
    private const int ERROR_OUTOFMEMORY = 14;
    private const int ERROR_NO_SYSTEM_RESOURCES = 1450;
    private const int ERROR_NOT_ENOUGH_QUOTA = 1816;
    private const string CreateWindowFrame = "Avalonia.Win32.WindowImpl.CreateWindow";

    public static bool Matches(Exception exception)
        => exception is Win32Exception
        {
            NativeErrorCode: ERROR_NOT_ENOUGH_MEMORY
                or ERROR_OUTOFMEMORY
                or ERROR_NO_SYSTEM_RESOURCES
                or ERROR_NOT_ENOUGH_QUOTA,
        } win32
           && win32.StackTrace?.Contains(CreateWindowFrame, StringComparison.Ordinal) == true;

    [SupportedOSPlatform("windows")]
    public static void Log(Exception exception)
    {
        Logger.Error($"Windows refused to create a window ({DescribeResources()}); the popup was not shown");
        Logger.Error(exception);
    }

    [SupportedOSPlatform("windows")]
    private static string DescribeResources()
    {
        try
        {
            using Process process = Process.GetCurrentProcess();
            return $"GDI objects: {GetGuiResources(process.Handle, 0)}, USER objects: {GetGuiResources(process.Handle, 1)}, handles: {process.HandleCount}";
        }
        catch (Exception ex)
        {
            return $"resource counts unavailable: {ex.Message}";
        }
    }

    [LibraryImport("user32.dll")]
    private static partial uint GetGuiResources(nint hProcess, uint uiFlags);
}
