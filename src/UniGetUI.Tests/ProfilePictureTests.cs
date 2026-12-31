using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using UniGetUI.Avalonia.Views.Controls;
using UniGetUI.Avalonia.Views.Pages.SettingsPages;
using UniGetUI.Core.Data;
using CoreSettings = UniGetUI.Core.SettingsEngine.Settings;

namespace UniGetUI.Tests;

public sealed class ProfilePictureTests : IDisposable
{
    /// <summary>The size GitHub serves profile pictures at.</summary>
    private const int PictureSide = 460;

    private readonly HeadlessUnitTestSession _session =
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(ProfilePictureTests).Assembly);
    private readonly string _testRoot = Path.Combine(Path.GetTempPath(), nameof(ProfilePictureTests), Guid.NewGuid().ToString("N"));

    public ProfilePictureTests()
    {
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        CoreSettings.ResetSettings();
    }

    public void Dispose()
    {
        CoreSettings.ResetSettings();
        CoreData.TEST_DataDirectoryOverride = null;
        Directory.Delete(_testRoot, recursive: true);
    }

    [Fact]
    public Task TheSidebarPictureIsScaledDownSmoothly() => _session.Dispatch(
        () => AssertScaledDownSmoothly(new UserAvatarControl()), CancellationToken.None);

    [Fact]
    public Task TheBackupPagePictureIsScaledDownSmoothly() => _session.Dispatch(
        () => AssertScaledDownSmoothly(new Backup()), CancellationToken.None);

    /// <summary>
    /// Fine black and white stripes average to an even grey when every source pixel counts, and to
    /// uneven bands when most of them are skipped.
    /// </summary>
    private static void AssertScaledDownSmoothly(Control view)
    {
        var window = new Window { Width = 900, Height = 700, Content = view };
        try
        {
            window.Show();
            Image image = view.GetVisualDescendants().OfType<Image>().Single();
            image.Source = Stripes();
            foreach (Visual ancestor in image.GetVisualAncestors())
                ancestor.IsVisible = true; // signed out, the picture is hidden
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            using WriteableBitmap frame = window.CaptureRenderedFrame()!;
            Point center = image.TranslatePoint(new Point(image.Bounds.Width / 2, image.Bounds.Height / 2), window)!.Value;
            byte[] row = ReadRow(frame, (int)center.X - 8, (int)center.Y, 16);

            Assert.InRange(row.Max() - row.Min(), 0, 16);
            Assert.InRange(row[0], 96, 160);
        }
        finally
        {
            window.Close();
        }
    }

    private static WriteableBitmap Stripes()
    {
        var bitmap = new WriteableBitmap(new PixelSize(PictureSide, PictureSide), new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Opaque);
        int[] line = [.. Enumerable.Range(0, PictureSide).Select(x => x % 2 == 0 ? unchecked((int)0xFF000000) : -1)];
        using ILockedFramebuffer buffer = bitmap.Lock();
        for (int y = 0; y < PictureSide; y++)
            Marshal.Copy(line, 0, buffer.Address + y * buffer.RowBytes, PictureSide);
        return bitmap;
    }

    /// <summary>The green channel, which is in the same place in both 32-bit layouts.</summary>
    private static byte[] ReadRow(WriteableBitmap bitmap, int x, int y, int count)
    {
        byte[] pixels = new byte[count * 4];
        using ILockedFramebuffer buffer = bitmap.Lock();
        Marshal.Copy(buffer.Address + y * buffer.RowBytes + x * 4, pixels, 0, pixels.Length);
        return [.. Enumerable.Range(0, count).Select(i => pixels[i * 4 + 1])];
    }
}
