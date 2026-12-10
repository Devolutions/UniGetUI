using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.Managers.VcpkgManager;

namespace UniGetUI.PackageEngine.Tests;

[Collection(VcpkgGitDependencyTestCollection.Name)]
public sealed class VcpkgManagerTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        AppContext.BaseDirectory,
        nameof(VcpkgManagerTests),
        Guid.NewGuid().ToString("N")
    );

    public VcpkgManagerTests()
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

    // Issue #4141: vcpkg refuses to run while another vcpkg holds its installed tree, so
    // parallel installs, updates and removals failed instead of waiting their turn.
    [Fact]
    public void VcpkgSerializesItsOperations()
    {
        Assert.True(new Vcpkg().Capabilities.SerializesOperations);
    }
}
