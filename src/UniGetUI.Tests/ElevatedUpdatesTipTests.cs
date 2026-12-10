using Devolutions.Now.Policy.Api;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages.AgentSettings;
using UniGetUI.PackageEngine.AgentBroker.PolicyManagement;
using UniGetUI.PackageEngine.AgentBroker.PolicyWriteElevation;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Managers.NpmManager;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.Tests.PolicyEditor;

namespace UniGetUI.Tests;

public sealed class ElevatedUpdatesTipTests
{
    private static Package Update()
    {
        var manager = new Npm();
        return new Package("Example tool", "example.tool", "1.0", "2.0",
            new ManagerSource(manager, "npm", new Uri("https://example.test/feed")), manager);
    }

    private static ElevatedUpdatesStatus StatusWith(PolicyManagementSnapshot snapshot)
    {
        snapshot.WriteCapability = PolicyWriteCapability.Writable;
        return new ElevatedUpdatesStatus(
            new BrokerPolicyManagementResult(BrokerPolicyManagementStatus.Retrieved, snapshot),
            PolicyWriteElevationEligibility.Eligible,
            ElevatedUpdatesRule.Inspect(null),
            DelegationEnabled: false);
    }

    [Fact]
    public async Task AFreshAgentWithoutAPolicyIsOfferedTheTipWithoutAskingIt()
    {
        // Without a valid policy the Agent refuses to evaluate anything: asking it would fail.
        bool asked = false;

        ElevatedUpdatesTip.TipOffer offered = await ElevatedUpdatesTip.MayOfferAsync(
            StatusWith(PolicyEditorTestFixtures.BuildMissingManagement()),
            () => { asked = true; throw new InvalidOperationException("The Agent has no policy."); });

        Assert.Equal(ElevatedUpdatesTip.TipOffer.Offer, offered);
        Assert.False(asked);
    }

    [Fact]
    public async Task AnActivePolicyIsAskedWhetherItDeniesTheUpdate()
    {
        var status = StatusWith(PolicyEditorTestFixtures.BuildActiveManagement());
        Assert.True(status.CanTurnOn);

        Assert.Equal(ElevatedUpdatesTip.TipOffer.NotForThisPackage, await ElevatedUpdatesTip.MayOfferAsync(status, () => Task.FromResult(true)));
        Assert.Equal(ElevatedUpdatesTip.TipOffer.Offer, await ElevatedUpdatesTip.MayOfferAsync(status, () => Task.FromResult(false)));
    }

    [Fact]
    public async Task ASwitchThatCannotBeTurnedOnIsAskedAboutAgainLaterWithoutAskingThePolicy()
    {
        bool asked = false;
        var status = new ElevatedUpdatesStatus(
            new BrokerPolicyManagementResult(BrokerPolicyManagementStatus.AgentUnavailable),
            PolicyWriteElevationEligibility.Eligible,
            ElevatedUpdatesRule.Inspect(null),
            DelegationEnabled: false);
        Assert.False(status.CanTurnOn);

        Assert.Equal(ElevatedUpdatesTip.TipOffer.NotNow, await ElevatedUpdatesTip.MayOfferAsync(
            status, () => { asked = true; return Task.FromResult(false); }));
        Assert.False(asked);
    }

    [Fact]
    public void APlainUpdateIsOneTheManagedRuleAllows()
    {
        using var operation = new UpdatePackageOperation(Update(), new InstallOptions(), IgnoreParallelInstalls: true);

        Assert.True(ElevatedUpdatesTip.IsPlainUpdate(operation));
    }

    [Fact]
    public void AnUpdateThatNeededWinGetsLocalIdentifierIsNotOne()
    {
        // The Agent cannot retry with the installed entry's identifier.
        var package = Update();
        package.OverridenOptions.WinGet_UseLocalIdentifier = true;
        using var operation = new UpdatePackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);

        Assert.False(ElevatedUpdatesTip.IsPlainUpdate(operation));
    }

    [Fact]
    public void AnUpdateRetriedWithoutArchitectureAndScopeIsNotOne()
    {
        // The policy would be asked about a request with neither, which no fresh update sends.
        var package = Update();
        package.OverridenOptions.WinGet_DropArchAndScope = true;
        using var operation = new UpdatePackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);

        Assert.False(ElevatedUpdatesTip.IsPlainUpdate(operation));
    }

    [Fact]
    public void AnUpdateThatUninstallsFirstIsNotOne()
    {
        // The Agent never uninstalls before updating, so delegating changes what this update does.
        using var operation = new UpdatePackageOperation(
            Update(), new InstallOptions { UninstallBeforeUpdate = true }, IgnoreParallelInstalls: true);

        Assert.False(ElevatedUpdatesTip.IsPlainUpdate(operation));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void TheSavedOptionsOfTheNextUpdateMustAskForAPlainOneToo(bool interactive, bool plain)
    {
        // The update that just ran may have been a plain one while the saved options, which the
        // next one runs with, ask for an interactive update the managed rule leaves out.
        Assert.Equal(plain, ElevatedUpdatesTip.IsPlainUpdate(Update(), new InstallOptions { InteractiveInstallation = interactive }));
    }

    [Fact]
    public void AnUpdateToACustomLocationIsNotOne()
    {
        using var operation = new UpdatePackageOperation(
            Update(), new InstallOptions { CustomInstallLocation = "C:\\Apps\\Example" }, IgnoreParallelInstalls: true);

        Assert.False(ElevatedUpdatesTip.IsPlainUpdate(operation));
    }
}
