using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Managers.BunManager;
using UniGetUI.PackageEngine.Managers.CargoManager;
using UniGetUI.PackageEngine.Managers.NpmManager;
using UniGetUI.PackageEngine.Managers.PipManager;
#if WINDOWS
using UniGetUI.PackageEngine.Managers.PowerShell7Manager;
using UniGetUI.PackageEngine.Managers.PowerShellManager;
#endif
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Structs;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;

namespace UniGetUI.PackageEngine.Tests;

/// <summary>
/// What a locally built command selects, which a policy check of an operation run here is asked
/// about in place of the package as it stands.
/// </summary>
public sealed class LocalCommandShapeTests
{
    [Fact]
    public void CargoPinsTheListedVersionWhenTheOptionsChooseNone()
    {
        var manager = new Cargo();
        var package = new PackageBuilder().WithManager(manager).WithId("ripgrep")
            .WithVersion("14.0.0").WithNewVersion("14.1.0").Build();

        var shape = manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Update);

        Assert.Equal("14.1.0", shape?.Version);
    }

    [Fact]
    public void NpmAndBunPinTheListedVersions()
    {
        foreach (var manager in new UniGetUI.PackageEngine.ManagerClasses.Manager.PackageManager[] { new Npm(), new Bun() })
        {
            var package = new PackageBuilder().WithManager(manager).WithId("left-pad")
                .WithVersion("1.0.0").WithNewVersion("1.3.0").Build();

            Assert.Equal("1.3.0", manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Update)?.Version);
            Assert.Equal("1.0.0", manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Install)?.Version);
            Assert.Equal("1.2.0", manager.OperationHelper.DescribeLocalCommand(
                package, new InstallOptions { Version = "1.2.0" }, OperationType.Install)?.Version);
        }
    }

    [Fact]
    public void PipAddsBreakSystemPackagesAfterItsRetry()
    {
        var manager = new Pip();
        var package = new PackageBuilder().WithManager(manager).WithId("black").Build();
        Assert.Null(manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Install));

        package.OverridenOptions.Pip_BreakSystemPackages = true;

        Assert.Contains("--break-system-packages",
            manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Install)!.AddedArguments);
    }

#if WINDOWS
    [Fact]
    public void PowerShellWithoutItsScopeParameterPassesNoScope()
    {
        var manager = new PowerShell();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Module")
            .WithOptions(new OverridenInstallationOptions(scope: PackageScope.Machine)).Build();
        package.OverridenOptions.PowerShell_DoNotSetScopeParameter = true;

        var shape = manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Install);

        Assert.True(shape!.PassesNoScope);
        Assert.Null(shape.Scope);
    }

    [Fact]
    public void PowerShell7PassesTheSavedScopeRatherThanTheDetectedOne()
    {
        var manager = new PowerShell7();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Module")
            .WithOptions(new OverridenInstallationOptions(scope: PackageScope.Machine)).Build();

        var shape = manager.OperationHelper.DescribeLocalCommand(
            package, new InstallOptions { InstallationScope = PackageScope.User }, OperationType.Update);

        Assert.Equal(PackageScope.User, shape?.Scope);
    }

    [Fact]
    public void PowerShellAddsAllowClobberAfterItsRetry()
    {
        var manager = new PowerShell();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Module").Build();
        package.OverridenOptions.PowerShell_AllowClobber = true;

        var shape = manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Install);

        Assert.Contains("-AllowClobber", shape!.AddedArguments);
        Assert.Equal(PackageScope.User, shape.Scope);
    }
#endif
}
