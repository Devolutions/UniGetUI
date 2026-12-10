using System.Runtime.InteropServices;
using Avalonia.Platform.Storage;
using UniGetUI.Avalonia.Infrastructure;

namespace UniGetUI.Tests;

public class NativePickerTrackerTests
{
    private static COMException FileTypeIndexFailure() =>
        new("Catastrophic failure", new COMException("GetFileTypeIndex failed", unchecked((int)0x8000FFFF)));

    [Fact]
    public async Task ReportsAPickerOpenUntilItCompletes()
    {
        var picker = new TaskCompletionSource<string?>();

        Task<string?> tracked = NativePickerTracker.Track(picker.Task, null);
        Assert.True(NativePickerTracker.IsOpen);

        picker.SetResult("chosen");

        Assert.Equal("chosen", await tracked);
        Assert.False(NativePickerTracker.IsOpen);
    }

    [Fact]
    public async Task StopsReportingAPickerThatFails()
    {
        var picker = new TaskCompletionSource<string?>();

        Task<string?> tracked = NativePickerTracker.Track(picker.Task, null);
        picker.SetException(new InvalidOperationException());

        await Assert.ThrowsAsync<InvalidOperationException>(() => tracked);
        Assert.False(NativePickerTracker.IsOpen);
    }

    [Fact]
    public async Task AFolderPickerThatFailsReadingItsFileTypeReturnsNoFolders()
    {
        var picker = new TaskCompletionSource<IReadOnlyList<IStorageFolder>>();

        Task<IReadOnlyList<IStorageFolder>> tracked = NativePickerTracker.Track(picker.Task);
        picker.SetException(FileTypeIndexFailure());

        Assert.Empty(await tracked);
        Assert.False(NativePickerTracker.IsOpen);
    }

    [Fact]
    public async Task FilePickersThatFailReadingTheirFileTypeReturnNothing()
    {
        var open = new TaskCompletionSource<IReadOnlyList<IStorageFile>>();
        var save = new TaskCompletionSource<IStorageFile?>();

        Task<IReadOnlyList<IStorageFile>> trackedOpen = NativePickerTracker.Track(open.Task);
        Task<IStorageFile?> trackedSave = NativePickerTracker.Track(save.Task);
        open.SetException(FileTypeIndexFailure());
        save.SetException(FileTypeIndexFailure());

        Assert.Empty(await trackedOpen);
        Assert.Null(await trackedSave);
        Assert.False(NativePickerTracker.IsOpen);
    }

    [Fact]
    public async Task OtherPickerComFailuresStillPropagate()
    {
        var picker = new TaskCompletionSource<IReadOnlyList<IStorageFolder>>();

        Task<IReadOnlyList<IStorageFolder>> tracked = NativePickerTracker.Track(picker.Task);
        picker.SetException(new COMException("Access denied", new COMException("Show failed", unchecked((int)0x80070005))));

        await Assert.ThrowsAsync<COMException>(() => tracked);
        Assert.False(NativePickerTracker.IsOpen);
    }
}
