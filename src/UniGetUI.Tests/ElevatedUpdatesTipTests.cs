using Devolutions.Now.Policy.Api;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages.AgentSettings;
using UniGetUI.PackageEngine.AgentBroker.PolicyManagement;
using UniGetUI.PackageEngine.AgentBroker.PolicyWriteElevation;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Managers.NpmManager;
using UniGetUI.PackageEngine.Managers.PipManager;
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

    private static Package DotNetUpdate()
    {
        var manager = new UniGetUI.PackageEngine.Managers.DotNetManager.DotNet();
        return new Package("Example tool", "example-tool", "1.0", "2.0",
            new ManagerSource(manager, "nuget.org", new Uri("https://api.nuget.org/v3/index.json")), manager);
    }

    private static Package PipUpdate()
    {
        var manager = new Pip();
        return new Package("Example tool", "example-tool", "1.0", "2.0",
            new ManagerSource(manager, "pip", new Uri("https://example.test/simple")), manager);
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
            () => Task.FromResult(true),
            () => { asked = true; throw new InvalidOperationException("The Agent has no policy."); });

        Assert.Equal(ElevatedUpdatesTip.TipOffer.Offer, offered);
        Assert.False(asked);
    }

    [Fact]
    public async Task AnAgentThatDoesNotUpdateThePackagesManagerIsNotOfferedTheTipEvenWithoutAPolicy()
    {
        ElevatedUpdatesTip.TipOffer offered = await ElevatedUpdatesTip.MayOfferAsync(
            StatusWith(PolicyEditorTestFixtures.BuildMissingManagement()),
            () => Task.FromResult(false),
            () => Task.FromResult(false));

        Assert.Equal(ElevatedUpdatesTip.TipOffer.NotForThisPackage, offered);
    }

    [Fact]
    public void OnlyAManagerWhoseUpdatesTheAgentAdvertisesIsUpdatedByIt()
    {
        var capabilities = new Devolutions.Now.Policy.Api.CapabilitiesResponse
        {
            ResponseKind = Devolutions.Now.Policy.Api.BrokerApi.CapabilitiesResponseKind,
            ResponseVersion = Devolutions.Now.Policy.Api.BrokerApi.Version,
            MaxRequestBodyBytes = 1_000_000,
            Transports = [Devolutions.Now.Policy.Api.Transport.HttpNamedPipe],
            Managers =
            [
                new Devolutions.Now.Policy.Api.ManagerCapability
                {
                    Manager = Devolutions.Now.Policy.Api.ManagerName.Npm,
                    Operations = [Devolutions.Now.Policy.Api.Operation.Install, Devolutions.Now.Policy.Api.Operation.Update],
                    Scopes = [Devolutions.Now.Policy.Api.Scope.User],
                    Architectures = [Devolutions.Now.Policy.Api.Architecture.Neutral],
                },
                new Devolutions.Now.Policy.Api.ManagerCapability
                {
                    Manager = Devolutions.Now.Policy.Api.ManagerName.Pip,
                    Operations = [Devolutions.Now.Policy.Api.Operation.Install],
                    Scopes = [Devolutions.Now.Policy.Api.Scope.User],
                    Architectures = [Devolutions.Now.Policy.Api.Architecture.Neutral],
                },
            ],
        };

        Assert.True(UniGetUI.PackageEngine.AgentBroker.BrokerRequestBuilder.AdvertisesUpdate(capabilities, Update().Manager.Name));
        Assert.False(UniGetUI.PackageEngine.AgentBroker.BrokerRequestBuilder.AdvertisesUpdate(capabilities, PipUpdate().Manager.Name));
        Assert.False(UniGetUI.PackageEngine.AgentBroker.BrokerRequestBuilder.AdvertisesUpdate(capabilities, DotNetUpdate().Manager.Name));
    }

    [Fact]
    public async Task AnActivePolicyIsAskedWhetherItDeniesTheUpdate()
    {
        var status = StatusWith(PolicyEditorTestFixtures.BuildActiveManagement());
        Assert.True(status.CanTurnOn);

        Assert.Equal(ElevatedUpdatesTip.TipOffer.NotForThisPackage, await ElevatedUpdatesTip.MayOfferAsync(status, () => Task.FromResult(true), () => Task.FromResult(true)));
        Assert.Equal(ElevatedUpdatesTip.TipOffer.Offer, await ElevatedUpdatesTip.MayOfferAsync(status, () => Task.FromResult(true), () => Task.FromResult(false)));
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
            status, () => { asked = true; return Task.FromResult(true); }, () => { asked = true; return Task.FromResult(false); }));
        Assert.False(asked);
    }

    [Fact]
    public void APlainUpdateIsOneTheManagedRuleAllows()
    {
        using var operation = new UpdatePackageOperation(Update(), new InstallOptions(), IgnoreParallelInstalls: true);

        Assert.True(ElevatedUpdatesTip.IsPlainUpdate(operation));
    }

    [Fact]
    public void WhatARetryChangesAfterTheUpdateSucceededDoesNotChangeItsCheck()
    {
        var package = Update();
        using var operation = new UpdatePackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);
        var candidate = ElevatedUpdatesTip.TipCandidate.Capture(operation);

        package.OverridenOptions.WinGet_UseLocalIdentifier = true;
        operation.Options.InteractiveInstallation = true;

        Assert.True(ElevatedUpdatesTip.IsPlainUpdate(candidate));
        Assert.False(ElevatedUpdatesTip.IsPlainUpdate(operation));
    }

    [Fact]
    public void TheVersionAnUpdateInstalledIsReadFromTheOptionsItRanWith()
    {
        // Options changed after the update succeeded, while its check waits for the Agent, would
        // leave out a Deny rule for the version it installed.
        using var operation = new UpdatePackageOperation(PipUpdate(), new InstallOptions { Version = "1.5", VersionIsExplicit = true }, IgnoreParallelInstalls: true);
        var candidate = ElevatedUpdatesTip.TipCandidate.Capture(operation);

        operation.Options.Version = "9.0";

        Assert.Equal("1.5", candidate.UpdatedTo);
    }

    [Fact]
    public async Task TheCheckRunsInTheBackgroundAndNothingItThrowsReachesTheUpdate()
    {
        using var operation = new UpdatePackageOperation(Update(), new InstallOptions(), IgnoreParallelInstalls: true);
        using var gate = new ManualResetEventSlim();
        var checkedCandidate = new TaskCompletionSource<ElevatedUpdatesTip.TipCandidate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = ElevatedUpdatesTip.Consider;
        ElevatedUpdatesTip.Consider = candidate =>
        {
            gate.Wait(TimeSpan.FromSeconds(10));
            checkedCandidate.SetResult(candidate);
            throw new InvalidOperationException("The check failed.");
        };
        try
        {
            // Returns while the check is still blocked, and without its exception.
            ElevatedUpdatesTip.OnSucceeded(operation);
            Assert.False(checkedCandidate.Task.IsCompleted);
            gate.Set();

            Assert.Same(operation, (await checkedCandidate.Task.WaitAsync(TimeSpan.FromSeconds(10))).Operation);
        }
        finally
        {
            gate.Set();
            ElevatedUpdatesTip.Consider = original;
        }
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

    [Fact]
    public async Task AnUpdateThatSucceedsWhileAnotherIsCheckedIsCheckedNext()
    {
        // The first package's check rejects only that package: the update that succeeded
        // meanwhile is checked after it, not dropped.
        var candidates = new TipCandidates<string>();
        var firstStarted = new TaskCompletionSource();
        var releaseFirst = new TaskCompletionSource();
        List<string> checkedItems = [];

        async Task<bool> Check(string item)
        {
            checkedItems.Add(item);
            if (item == "first")
            {
                firstStarted.SetResult();
                await releaseFirst.Task;
            }
            return true;
        }

        Task first = Task.Run(() => candidates.AddAsync("first", Check));
        await firstStarted.Task;
        Task second = candidates.AddAsync("second", Check);
        releaseFirst.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(["first", "second"], checkedItems);
    }

    [Fact]
    public async Task ACheckThatEndsTheBatchDropsThePendingUpdates()
    {
        var candidates = new TipCandidates<string>();
        var firstStarted = new TaskCompletionSource();
        var releaseFirst = new TaskCompletionSource();
        List<string> checkedItems = [];

        async Task<bool> Check(string item)
        {
            checkedItems.Add(item);
            if (item == "first")
            {
                firstStarted.SetResult();
                await releaseFirst.Task;
                return false;
            }
            return true;
        }

        Task first = Task.Run(() => candidates.AddAsync("first", Check));
        await firstStarted.Task;
        Task second = candidates.AddAsync("second", Check);
        releaseFirst.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(["first"], checkedItems);
    }

    [Fact]
    public async Task AOneOffElevatedUpdateDoesNotPromiseTheNextOneItsElevation()
    {
        // "Update as administrator" made this one succeed; the next runs with the saved options,
        // as a standard request the Agent would run without the privileges it needed.
        using var operation = new UpdatePackageOperation(
            DotNetUpdate(), new InstallOptions { RunAsAdministrator = true }, IgnoreParallelInstalls: true);

        Assert.False(await ElevatedUpdatesTip.NextUpdateGetsElevationThroughAgentAsync(operation, new InstallOptions()));
        Assert.True(await ElevatedUpdatesTip.NextUpdateGetsElevationThroughAgentAsync(operation, new InstallOptions { RunAsAdministrator = true }));
    }

    [Fact]
    public async Task AnElevatedUpdateTheAgentRefusesIsNotOne()
    {
        // The Agent runs Pip only without administrator rights: a protected environment that
        // needed them cannot be updated through it.
        using var operation = new UpdatePackageOperation(
            PipUpdate(), new InstallOptions { RunAsAdministrator = true }, IgnoreParallelInstalls: true);

        Assert.False(await ElevatedUpdatesTip.NextUpdateGetsElevationThroughAgentAsync(operation, new InstallOptions { RunAsAdministrator = true }));
    }

    [Fact]
    public async Task ElevationTheManagerLearnedDuringTheRunDoesNotCount()
    {
        // A retry after access was denied: the Agent may not stream the output that would tell
        // the next update to retry elevated, so only a request that starts elevated counts.
        Package package = DotNetUpdate();
        using var operation = new UpdatePackageOperation(package, new InstallOptions(), IgnoreParallelInstalls: true);
        package.OverridenOptions.RunAsAdministrator = true;
        ElevatedUpdatesTip.TipCandidate candidate = ElevatedUpdatesTip.TipCandidate.Capture(operation);
        package.OverridenOptions.RunAsAdministrator = null;

        Assert.False(await ElevatedUpdatesTip.NextUpdateGetsElevationThroughAgentAsync(candidate.Operation, new InstallOptions()));
    }

    [Theory]
    [InlineData(false, true, false, 0)]
    [InlineData(false, true, true, 0)]
    [InlineData(false, false, false, 1)]
    [InlineData(true, true, false, 1)]
    [InlineData(true, true, true, 2)]
    [InlineData(true, false, true, 3)]
    public void WhatTurningItOnChangesBesidesUpdatesIsConfirmedInFull(bool startsDelegation, bool canApprove, bool scoopInUse, int count)
    {
        IReadOnlyList<string> consequences = ElevatedUpdatesTip.DescribeConsequences(startsDelegation, canApprove, scoopInUse);

        Assert.Equal(count, consequences.Count);
        Assert.Equal(startsDelegation && scoopInUse,
            consequences.Contains(ElevatedUpdatesSetting.DescribeScoopGlobalUpdatesFail()));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void TheConsequencesAreReadAsDelegationStandsWhenTheButtonIsPressed(bool delegated, bool warnsAboutWinGet)
    {
        // The toast stays open: delegation turned off since it was shown is turned on again by
        // pressing it, so its warnings are confirmed.
        var original = ElevatedUpdatesTip.DelegationIsOn;
        ElevatedUpdatesTip.DelegationIsOn = () => delegated;
        try
        {
            Assert.Equal(warnsAboutWinGet, ElevatedUpdatesTip.ConsequencesNow().Any(consequence => consequence.Contains("WinGet")));
        }
        finally
        {
            ElevatedUpdatesTip.DelegationIsOn = original;
        }
    }

    [Fact]
    public async Task ChangingDelegationReloadsTheListingOnlyOnceTheCurrentScanEnds()
    {
        var scan = new TaskCompletionSource();
        List<string> calls = [];
        Task reload = AgentDelegation.ReloadListingAfterCurrentScanAsync(
            async () => { calls.Add("wait"); await scan.Task; },
            () => { calls.Add("reload"); return Task.CompletedTask; });

        Assert.Equal(["wait"], calls);
        scan.SetResult();
        await reload;
        Assert.Equal(["wait", "reload"], calls);
    }

    [Theory]
    [InlineData(false, true, 1)]
    [InlineData(true, false, 1)]
    [InlineData(true, true, 0)]
    public void ChangingDelegationReloadsTheUpdates(bool current, bool requested, int reloads)
    {
        // WinGet lists updates it can only apply by reinstalling only while nothing is delegated.
        bool stored = current;
        int reloaded = 0;

        AgentDelegation.Set(requested, () => stored, value => stored = value, () => reloaded++);

        Assert.Equal(requested, stored);
        Assert.Equal(reloads, reloaded);
    }
}

