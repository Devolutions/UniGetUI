using System.Text.Json.Nodes;
using UniGetUI.Core.Data;
using UniGetUI.Interface;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Classes.Serializable;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.PipManager;
using UniGetUI.PackageEngine.PackageClasses;

namespace UniGetUI.Tests;

// `uniget backup local create` and `uniget backup cloud create` export the installed packages,
// which are plain packages rather than bundle entries.
public sealed class IpcBackupBundleTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        Path.GetTempPath(),
        "UniGetUI.IpcBackupBundleTests",
        Guid.NewGuid().ToString("N")
    );

    public IpcBackupBundleTests()
    {
        Directory.CreateDirectory(_testRoot);
        CoreData.TEST_DataDirectoryOverride = _testRoot;
    }

    public void Dispose()
    {
        CoreData.TEST_DataDirectoryOverride = null;
        try
        {
            Directory.Delete(_testRoot, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task BackupOfInstalledPackagesKeepsThemInstallable()
    {
        var pip = new Pip();
        var localPc = new ManagerSource(pip, "Local PC", new Uri("https://localhost/"), isVirtualManager: true);
        IPackage[] installed =
        [
            new Package("Requests", "requests", "2.32.3", pip.DefaultSource, pip),
            new Package("Some Tool", "some-tool", "1.0", localPc, pip),
        ];

        string json = await IpcBundleApi.CreateBundleAsync(installed);
        var bundle = new SerializableBundle(JsonNode.Parse(json)!);

        var exported = Assert.Single(bundle.packages);
        Assert.Equal("requests", exported.Id);
        Assert.Equal("2.32.3", exported.Version);
        Assert.Equal(pip.Id, exported.ManagerName);
        var incompatible = Assert.Single(bundle.incompatible_packages);
        Assert.Equal("some-tool", incompatible.Id);
    }
}
