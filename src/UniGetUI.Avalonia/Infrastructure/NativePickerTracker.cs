using System.Runtime.InteropServices;
using Avalonia.Platform.Storage;
using UniGetUI.Core.Logging;

namespace UniGetUI.Avalonia.Infrastructure;

internal static class NativePickerTracker
{
    private const int E_UNEXPECTED = unchecked((int)0x8000FFFF);

    private static int _openPickers;

    public static bool IsOpen => Volatile.Read(ref _openPickers) > 0;

    public static Task<IReadOnlyList<IStorageFolder>> Track(Task<IReadOnlyList<IStorageFolder>> picker) =>
        Track(picker, []);

    public static Task<IReadOnlyList<IStorageFile>> Track(Task<IReadOnlyList<IStorageFile>> picker) =>
        Track(picker, []);

    public static Task<IStorageFile?> Track(Task<IStorageFile?> picker) =>
        Track(picker, null);

    public static async Task<T> Track<T>(Task<T> picker, T nothingPicked)
    {
        Interlocked.Increment(ref _openPickers);
        try
        {
            return await picker;
        }
        catch (COMException ex) when (IsFileTypeIndexFailure(ex))
        {
            Logger.Warn("The system file picker failed after it closed, so its selection was lost");
            Logger.Warn(ex);
            return nothingPicked;
        }
        finally
        {
            Interlocked.Decrement(ref _openPickers);
        }
    }

    internal static bool IsFileTypeIndexFailure(COMException ex) =>
        ex.InnerException is COMException inner
        && inner.HResult == E_UNEXPECTED
        && inner.Message.Contains("GetFileTypeIndex", StringComparison.Ordinal);
}
