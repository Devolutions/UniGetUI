using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.Classes.Packages.Classes;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Managers.PacmanManager;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;

namespace UniGetUI.PackageEngine.Tests;

public sealed class PacmanOperationTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        Path.GetTempPath(),
        nameof(PacmanOperationTests),
        Guid.NewGuid().ToString("N")
    );

    public PacmanOperationTests()
    {
        Directory.CreateDirectory(_testRoot);
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        Settings.ResetSettings();
    }

    public void Dispose()
    {
        Settings.ResetSettings();
        CoreData.TEST_DataDirectoryOverride = null;
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    [Fact]
    public void UpdateIsAFullSystemUpgradeThatHoldsBackIgnoredPackages()
    {
        IgnoredUpdatesDatabase.Add("pacman\\linux");
        IgnoredUpdatesDatabase.Add("pacman\\firefox", "150.0-1");
        IgnoredUpdatesDatabase.Add("pacman\\gimp", $"<{DateTime.Today.AddDays(5):yyyy-MM-dd}");
        IgnoredUpdatesDatabase.Add("pacman\\vlc", $"<{DateTime.Today.AddDays(-5):yyyy-MM-dd}");
        IgnoredUpdatesDatabase.Add("pacman\\libsoup");
        IgnoredUpdatesDatabase.Add("pacman\\--sysroot=/tmp");
        IgnoredUpdatesDatabase.Add("pacman\\a,b");
        IgnoredUpdatesDatabase.Add("pip\\requests");

        var manager = new Pacman();
        var package = new PackageBuilder().WithManager(manager).WithId("libsoup").Build();

        var args = manager.OperationHelper.GetParameters(
            package,
            new Serializable.InstallOptions(),
            OperationType.Update
        );

        Assert.Equal(["-Syu", "--noconfirm", "libsoup", "--needed", "--ignore", "firefox,gimp,linux"], args);
    }

    [Fact]
    public void UpdateWithNothingIgnoredPassesNoIgnoreOption()
    {
        Assert.Empty(PacmanPkgOperationHelper.HeldBackPackages("Pacman", "libsoup"));
    }

    [Theory]
    [InlineData(OperationType.Install, "-S")]
    [InlineData(OperationType.Uninstall, "-Rs")]
    public void OtherOperationsIgnoreNothing(OperationType operation, string verb)
    {
        IgnoredUpdatesDatabase.Add("pacman\\linux");
        var manager = new Pacman();
        var package = new PackageBuilder().WithManager(manager).WithId("libsoup").Build();

        var args = manager.OperationHelper.GetParameters(package, new Serializable.InstallOptions(), operation);

        Assert.Equal([verb, "--noconfirm", "libsoup"], args);
    }
}
