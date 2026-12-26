using UniGetUI.PackageOperations;

namespace UniGetUI.PackageEngine.Tests;

public sealed class WinGetDownloadMeterTests
{
    [Fact]
    public void MeasureDownloadedBytes_ReadsTheGrowingInstaller()
    {
        string root = Path.Combine(Path.GetTempPath(), "unigetui-meter-" + Guid.NewGuid().ToString("N"));
        string packageDir = Path.Combine(root, "7zip.7zip.26.06");
        Directory.CreateDirectory(packageDir);
        string installer = Path.Combine(packageDir, "7z2606-x64.msi");
        File.WriteAllBytes(installer, new byte[2048]);
        File.WriteAllText(Path.Combine(packageDir, "installer.yaml"), "ignored");

        try
        {
            long size = WinGetDownloadMeter.MeasureDownloadedBytes("7zip.7zip", "26.06", [root]);
            Assert.Equal(2048, size);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void MeasureDownloadedBytes_ReadsTheExtensionlessWinGetFile()
    {
        string root = Path.Combine(Path.GetTempPath(), "unigetui-meter-" + Guid.NewGuid().ToString("N"));
        string packageDir = Path.Combine(root, "VideoLAN.VLC.3.0.24");
        Directory.CreateDirectory(packageDir);
        File.WriteAllBytes(Path.Combine(packageDir, "DO1113.tmp"), new byte[16]);
        File.WriteAllBytes(
            Path.Combine(packageDir, "22172095ce4c2d5f5b600bb4c142d78105db29a77fa59a931941876f3b20f6d0"),
            new byte[4096]
        );
        File.WriteAllText(Path.Combine(packageDir, "winget.log"), "ignored");

        try
        {
            long size = WinGetDownloadMeter.MeasureDownloadedBytes("VideoLAN.VLC", "3.0.24", [root]);
            Assert.Equal(4096, size);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void MeasureDownloadedBytes_IgnoresAnOlderVersionFolder()
    {
        string root = Path.Combine(Path.GetTempPath(), "unigetui-meter-" + Guid.NewGuid().ToString("N"));
        string older = Path.Combine(root, "7zip.7zip.25.00");
        string current = Path.Combine(root, "7zip.7zip.26.06");
        Directory.CreateDirectory(older);
        Directory.CreateDirectory(current);
        File.WriteAllBytes(Path.Combine(older, "old.msi"), new byte[8000]);
        File.WriteAllBytes(Path.Combine(current, "partial"), new byte[1000]);

        try
        {
            long size = WinGetDownloadMeter.MeasureDownloadedBytes("7zip.7zip", "26.06", [root]);
            Assert.Equal(1000, size);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
