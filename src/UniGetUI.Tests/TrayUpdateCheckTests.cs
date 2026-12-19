#if WINDOWS
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.SettingsEngine.SecureSettings;
using UniGetUI.PackageEngine.PackageLoader;

namespace UniGetUI.Tests;

public sealed class TrayUpdateCheckTests : IDisposable
{
    private sealed class RecordingUpgradableLoader() : UpgradablePackagesLoader([])
    {
        public int ReloadCount { get; private set; }

        public void SetLoading(bool value) => IsLoading = value;

        public override Task ReloadPackages()
        {
            ReloadCount++;
            return Task.CompletedTask;
        }
    }

    private readonly UpgradablePackagesLoader _previousLoader = UpgradablePackagesLoader.Instance;
    private readonly RecordingUpgradableLoader _loader;
    private readonly string _testRoot = Path.Combine(
        Path.GetTempPath(),
        nameof(TrayUpdateCheckTests),
        Guid.NewGuid().ToString("N")
    );

    public TrayUpdateCheckTests()
    {
        Directory.CreateDirectory(_testRoot);
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        SecureSettings.TEST_SecureSettingsRootOverride = Path.Combine(_testRoot, "SecureSettings");
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        Directory.CreateDirectory(CoreData.UniGetUIInstallationOptionsDirectory);
        Settings.ResetSettings();
        _loader = new RecordingUpgradableLoader();
    }

    public void Dispose()
    {
        UpgradablePackagesLoader.Instance = _previousLoader;
        Settings.ResetSettings();
        CoreData.TEST_DataDirectoryOverride = null;
        SecureSettings.TEST_SecureSettingsRootOverride = null;
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    [Fact]
    public void RequestUpdateCheck_StartsACheckWhenIdle()
    {
        TrayService.RequestUpdateCheck();

        Assert.Equal(1, _loader.ReloadCount);
    }

    [Fact]
    public void RequestUpdateCheck_DoesNothingWhileACheckIsRunning()
    {
        _loader.SetLoading(true);

        TrayService.RequestUpdateCheck();

        Assert.Equal(0, _loader.ReloadCount);
    }
}
#endif
