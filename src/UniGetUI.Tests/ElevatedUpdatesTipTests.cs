using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Managers.NpmManager;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.Tests;

public sealed class ElevatedUpdatesTipTests
{
    private static Package Update()
    {
        var manager = new Npm();
        return new Package("Example tool", "example.tool", "1.0", "2.0",
            new ManagerSource(manager, "npm", new Uri("https://example.test/feed")), manager);
    }

    [Fact]
    public void APlainUpdateIsOneTheManagedRuleAllows()
    {
        using var operation = new UpdatePackageOperation(Update(), new InstallOptions(), IgnoreParallelInstalls: true);

        Assert.True(ElevatedUpdatesTip.IsPlainUpdate(operation));
    }

    [Fact]
    public void AnUpdateThatUninstallsFirstIsNotOne()
    {
        // The Agent never uninstalls before updating, so delegating changes what this update does.
        using var operation = new UpdatePackageOperation(
            Update(), new InstallOptions { UninstallBeforeUpdate = true }, IgnoreParallelInstalls: true);

        Assert.False(ElevatedUpdatesTip.IsPlainUpdate(operation));
    }

    [Fact]
    public void AnUpdateToACustomLocationIsNotOne()
    {
        using var operation = new UpdatePackageOperation(
            Update(), new InstallOptions { CustomInstallLocation = "C:\\Apps\\Example" }, IgnoreParallelInstalls: true);

        Assert.False(ElevatedUpdatesTip.IsPlainUpdate(operation));
    }
}
