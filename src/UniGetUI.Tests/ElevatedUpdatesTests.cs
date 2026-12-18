using System.Text.Json;
using Avalonia.Automation;
using Devolutions.Now.Policy.Api;
using Devolutions.Now.Policy.Model;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages.AgentSettings;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages.PolicyEditor;
using UniGetUI.PackageEngine.AgentBroker.PolicyManagement;
using UniGetUI.PackageEngine.AgentBroker.PolicyWriteElevation;
using UniGetUI.Tests.PolicyEditor;
using Decision = Devolutions.Now.Policy.Model.Decision;
using Elevation = Devolutions.Now.Policy.Model.Elevation;
using ManagerName = Devolutions.Now.Policy.Model.ManagerName;
using Operation = Devolutions.Now.Policy.Model.Operation;

namespace UniGetUI.Tests;

public sealed class ElevatedUpdatesTests
{
    // ---- The rule --------------------------------------------------------------------------

    [Fact]
    public void NoPolicyDoesNotAllowElevatedUpdates()
    {
        Assert.Equal(ElevatedUpdatesPolicyState.NotAllowed, ElevatedUpdatesRule.Inspect(null).State);
    }

    [Fact]
    public void TheManagedRuleAllowsElevatedUpdatesOnlyWhileEnabled()
    {
        PolicyEditorDraftDocument policy = ElevatedUpdatesRule.WithRule(Draft());
        Assert.Equal(ElevatedUpdatesPolicyState.AllowedByUniGetUI, ElevatedUpdatesRule.Inspect(policy).State);

        policy.Rules.Single(rule => rule.Id == ElevatedUpdatesRule.RuleId).Enabled = false;
        Assert.Equal(ElevatedUpdatesPolicyState.NotAllowed, ElevatedUpdatesRule.Inspect(policy).State);
    }

    [Fact]
    public void ABroadAllowRuleAlreadyAllowsElevatedUpdates()
    {
        PolicyEditorDraftDocument policy = Draft(AllowRule("allow-everything"));

        ElevatedUpdatesInspection inspection = ElevatedUpdatesRule.Inspect(policy);

        Assert.Equal(ElevatedUpdatesPolicyState.AllowedByOtherRule, inspection.State);
        Assert.Equal("allow-everything", inspection.CoveringRuleId);
    }

    [Theory]
    [InlineData("manager")]
    [InlineData("package")]
    [InlineData("standard-only")]
    [InlineData("installs-only")]
    [InlineData("custom-parameters")]
    [InlineData("disabled")]
    public void ANarrowedAllowRuleDoesNotCountAsAllowingEveryElevatedUpdate(string narrowing)
    {
        PolicyEditorDraftRule rule = AllowRule("narrow");
        switch (narrowing)
        {
            case "manager": rule.Match.Managers = [ManagerName.Winget]; break;
            case "package":
                rule.Match.PackageIdentifierMode = PackageIdentifierMode.Exact;
                rule.Match.ExactPackageIdentifiers = ["Contoso.App"];
                break;
            case "standard-only": rule.Match.ExecutionElevation = [Elevation.Standard]; break;
            case "installs-only": rule.Match.Operations = [Operation.Install]; break;
            case "custom-parameters": rule.Match.HasCustomParameters = TriState.True; break;
            case "disabled": rule.Enabled = false; break;
        }

        Assert.Equal(ElevatedUpdatesPolicyState.NotAllowed, ElevatedUpdatesRule.Inspect(Draft(rule)).State);
    }

    [Fact]
    public void AnAllowByDefaultPolicyAllowsElevatedUpdates()
    {
        PolicyEditorDraftDocument policy = Draft();
        policy.Enforcement.DefaultDecision = Decision.Allow;

        Assert.Equal(ElevatedUpdatesPolicyState.AllowedByDefault, ElevatedUpdatesRule.Inspect(policy).State);
    }

    [Fact]
    public void TheManagedRuleMatchesOnlyPlainUpdates()
    {
        PolicyEditorDraftRule rule = ElevatedUpdatesRule.Create();

        Assert.Equal(Decision.Allow, rule.Decision);
        Assert.Equal([Operation.Update], rule.Match.Operations);
        // Elevated or not: a manager that finds out partway that it needs elevation keeps the Agent.
        Assert.Empty(rule.Match.ExecutionElevation);
        // An update that is not plain does not match, so it gets the default decision (and so the
        // administrator prompt) instead of being denied by this rule.
        Assert.Equal(TriState.False, rule.Match.Interactive);
        Assert.Equal(TriState.False, rule.Match.SkipHashCheck);
        Assert.Equal(TriState.False, rule.Match.PreRelease);
        Assert.Equal(TriState.False, rule.Match.HasCustomParameters);
        Assert.Equal(TriState.False, rule.Match.HasCustomInstallLocation);
        Assert.Equal(TriState.False, rule.Match.HasPrePostCommands);
        Assert.Equal(TriState.False, rule.Match.HasKillBeforeOperation);
        Assert.Equal(TriState.False, rule.Match.HasUninstallPrevious);
        // Without constraints an Allow rule would also take custom arguments, commands and locations.
        PolicyEditorDraftConstraints constraints = Assert.IsType<PolicyEditorDraftConstraints>(rule.Constraints);
        Assert.False(constraints.AllowCustomParameters);
        Assert.False(constraints.AllowPrePostCommands);
        Assert.False(constraints.AllowCustomInstallLocation);
        Assert.False(constraints.AllowSkipHashCheck);
        Assert.False(constraints.AllowInteractive);
        Assert.False(constraints.AllowKillBeforeOperation);
        Assert.False(constraints.AllowUninstallPrevious);
        Assert.False(constraints.AllowPreRelease);
    }

    [Fact]
    public void ADenyRuleThatCoversEveryElevatedUpdateBlocksThemWhateverAllowsThem()
    {
        PolicyEditorDraftRule denyAll = DenyRule("deny-updates");
        denyAll.Match = new PolicyEditorDraftMatch { Operations = [Operation.Update] };

        ElevatedUpdatesInspection inspection = ElevatedUpdatesRule.Inspect(
            ElevatedUpdatesRule.WithRule(Draft(AllowRule("allow-everything"), denyAll)));

        Assert.Equal(ElevatedUpdatesPolicyState.BlockedByRule, inspection.State);
        Assert.Equal("deny-updates", inspection.CoveringRuleId);
    }

    [Fact]
    public void SeparateAllowRulesForStandardAndElevatedUpdatesAllowThemTogether()
    {
        PolicyEditorDraftRule standard = AllowRule("allow-standard-updates");
        standard.Match = new PolicyEditorDraftMatch { Operations = [Operation.Update], ExecutionElevation = [Elevation.Standard] };
        PolicyEditorDraftRule elevated = AllowRule("allow-elevated-updates");
        elevated.Match = new PolicyEditorDraftMatch { Operations = [Operation.Update], ExecutionElevation = [Elevation.Elevated] };

        ElevatedUpdatesInspection inspection = ElevatedUpdatesRule.Inspect(Draft(standard, elevated));

        Assert.Equal(ElevatedUpdatesPolicyState.AllowedByOtherRule, inspection.State);
        Assert.Equal("allow-elevated-updates", inspection.CoveringRuleId);
        // Either alone does not: Chocolatey's first, unelevated request needs the standard one.
        Assert.Equal(ElevatedUpdatesPolicyState.NotAllowed, ElevatedUpdatesRule.Inspect(Draft(elevated)).State);
    }

    [Fact]
    public void ADenyRuleForStandardUpdatesBlocksThemToo()
    {
        // Chocolatey's update starts unelevated: denied there, it never reaches its elevated retry.
        PolicyEditorDraftRule denyStandard = DenyRule("deny-standard-updates");
        denyStandard.Match = new PolicyEditorDraftMatch
        {
            Operations = [Operation.Update],
            ExecutionElevation = [Elevation.Standard],
        };

        ElevatedUpdatesInspection inspection = ElevatedUpdatesRule.Inspect(
            ElevatedUpdatesRule.WithRule(Draft(denyStandard)));

        Assert.Equal(ElevatedUpdatesPolicyState.BlockedByRule, inspection.State);
        Assert.Equal("deny-standard-updates", inspection.CoveringRuleId);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("**")]
    public void AUniversalPackagePatternNarrowsNothing(string pattern)
    {
        PolicyEditorDraftRule allowAll = AllowRule("allow-all-packages");
        allowAll.Match.PackageIdentifierMode = PackageIdentifierMode.Patterns;
        allowAll.Match.PackageIdentifierPatterns = ["Contoso.*", pattern];
        PolicyEditorDraftRule denyAll = DenyRule("deny-all-packages");
        denyAll.Match = new PolicyEditorDraftMatch
        {
            Operations = [Operation.Update],
            PackageIdentifierMode = PackageIdentifierMode.Patterns,
            PackageIdentifierPatterns = [pattern],
        };

        ElevatedUpdatesInspection allowed = ElevatedUpdatesRule.Inspect(Draft(allowAll));
        ElevatedUpdatesInspection blocked = ElevatedUpdatesRule.Inspect(ElevatedUpdatesRule.WithRule(Draft(denyAll)));

        Assert.Equal(ElevatedUpdatesPolicyState.AllowedByOtherRule, allowed.State);
        Assert.Equal(ElevatedUpdatesPolicyState.BlockedByRule, blocked.State);
        Assert.Equal("deny-all-packages", blocked.CoveringRuleId);
    }

    [Fact]
    public void ADenyRuleForOnePackageDoesNotBlockThem()
    {
        PolicyEditorDraftDocument policy = ElevatedUpdatesRule.WithRule(Draft(DenyRule("block-contoso")));

        Assert.Equal(ElevatedUpdatesPolicyState.AllowedByUniGetUI, ElevatedUpdatesRule.Inspect(policy).State);
    }

    [Fact]
    public void AnEditedManagedRuleNoLongerCounts()
    {
        PolicyEditorDraftDocument policy = ElevatedUpdatesRule.WithRule(Draft());
        policy.Rules.Single(rule => rule.Id == ElevatedUpdatesRule.RuleId).Match.Managers = [ManagerName.Winget];

        Assert.Equal(ElevatedUpdatesPolicyState.NotAllowed, ElevatedUpdatesRule.Inspect(policy).State);
    }

    [Fact]
    public void AnotherRuleThatAllowsThemOutranksTheManagedRule()
    {
        // Removing the managed rule would not turn these updates off.
        PolicyEditorDraftDocument policy = ElevatedUpdatesRule.WithRule(Draft(AllowRule("allow-everything")));

        ElevatedUpdatesInspection inspection = ElevatedUpdatesRule.Inspect(policy);

        Assert.Equal(ElevatedUpdatesPolicyState.AllowedByOtherRule, inspection.State);
        Assert.Equal("allow-everything", inspection.CoveringRuleId);
    }

    [Fact]
    public void AnAllowByDefaultPolicyOutranksTheManagedRule()
    {
        PolicyEditorDraftDocument policy = ElevatedUpdatesRule.WithRule(Draft());
        policy.Enforcement.DefaultDecision = Decision.Allow;

        Assert.Equal(ElevatedUpdatesPolicyState.AllowedByDefault, ElevatedUpdatesRule.Inspect(policy).State);
    }

    [Fact]
    public void AuditModeIsReported()
    {
        PolicyEditorDraftDocument policy = Draft();
        policy.Enforcement.AuditMode = true;

        Assert.True(ElevatedUpdatesRule.Inspect(policy).AuditMode);
    }

    [Fact]
    public void TheManagedRuleIsAddedOnceAndEvaluatedAfterEveryOtherRule()
    {
        PolicyEditorDraftDocument policy = Draft(DenyRule("block-contoso"), AllowRule("allow-some"));

        PolicyEditorDraftDocument updated = ElevatedUpdatesRule.WithRule(ElevatedUpdatesRule.WithRule(policy));
        PolicyDraftDocument saved = PolicyDraftDocument.ParseJson(PolicyEditorRawSyntax.ToCanonicalRaw(updated));

        Assert.Equal(["block-contoso", "allow-some", ElevatedUpdatesRule.RuleId], saved.Rules.Select(rule => rule.Id));
        Assert.True(saved.Rules.SkipLast(1).All(rule => rule.Priority < saved.Rules.Last().Priority));
        Assert.Equal(2, policy.Rules.Count);
    }

    [Fact]
    public void RemovingTheManagedRuleKeepsEveryOtherRule()
    {
        PolicyEditorDraftDocument policy = ElevatedUpdatesRule.WithRule(Draft(DenyRule("block-contoso")));

        PolicyEditorDraftDocument updated = ElevatedUpdatesRule.WithoutRule(policy);

        Assert.Equal(["block-contoso"], updated.Rules.Select(rule => rule.Id));
    }

    // ---- Writing it ------------------------------------------------------------------------

    [Fact]
    public async Task AllowingCreatesAPolicyWhenTheAgentHasNone()
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement("token-missing"));

        ElevatedUpdatesChangeOutcome outcome = await harness.Policy.SetAllowedAsync(true, CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, outcome.Status);
        PolicyEditorWriteRequest request = Assert.IsType<PolicyEditorWriteRequest>(harness.Write.LastRequest);
        Assert.Equal(PolicyReplacementOperation.Create, request.Operation);
        Assert.Equal("token-missing", request.ExpectedStoreToken);
        Assert.Equal("receipt-1", request.ValidationReceipt);
        PolicyDraftDocument written = PolicyDraftDocument.ParseJson(request.Draft.GetRawText());
        Assert.Equal(ElevatedUpdatesRule.NewPolicyId, written.Metadata.Id);
        Assert.Equal(Decision.Deny, written.Enforcement.DefaultDecision);
        Assert.Equal([ElevatedUpdatesRule.RuleId], written.Rules.Select(rule => rule.Id));
    }

    [Fact]
    public async Task AllowingAddsTheRuleToTheActivePolicy()
    {
        PolicyDocument active = Enforced(PolicyEditorTestFixtures.BuildDocument(rules: PolicyEditorTestFixtures.BuildFullRule("contoso")));
        var harness = new Harness(PolicyEditorTestFixtures.BuildActiveManagement(active, "token-1"));

        ElevatedUpdatesChangeOutcome outcome = await harness.Policy.SetAllowedAsync(true, CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, outcome.Status);
        PolicyEditorWriteRequest request = Assert.IsType<PolicyEditorWriteRequest>(harness.Write.LastRequest);
        Assert.Equal(PolicyReplacementOperation.Update, request.Operation);
        PolicyDraftDocument written = PolicyDraftDocument.ParseJson(request.Draft.GetRawText());
        Assert.Equal(["contoso", ElevatedUpdatesRule.RuleId], written.Rules.Select(rule => rule.Id));
        Assert.Equal("contoso-policy", written.Metadata.Id);
    }

    [Fact]
    public async Task NothingIsWrittenWhenThePolicyAlreadySaysSo()
    {
        var harness = new Harness(Active(ElevatedUpdatesRule.WithRule(Draft())));

        ElevatedUpdatesChangeOutcome outcome = await harness.Policy.SetAllowedAsync(true, CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, outcome.Status);
        Assert.Equal(0, harness.Validation.CallCount);
        Assert.Equal(0, harness.Write.CallCount);
    }

    [Fact]
    public async Task DismissingTheAdministratorPromptChangesNothing()
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement());
        harness.Write.NextOutcome = PolicyWriteOutcome.Failure(PolicyWriteFailureKind.UacCanceled);

        ElevatedUpdatesChangeOutcome outcome = await harness.Policy.SetAllowedAsync(true, CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Canceled, outcome.Status);
    }

    [Fact]
    public async Task APolicyChangedMeanwhileIsReadAgainWithoutWritingItAgain()
    {
        // Each write starts its own elevated helper: a second one would ask for approval again.
        var harness = new Harness(
            PolicyEditorTestFixtures.BuildMissingManagement("stale"),
            PolicyEditorTestFixtures.BuildActiveManagement(Enforced(PolicyEditorTestFixtures.BuildDocument()), "fresh"));
        harness.Write.Outcomes.Enqueue(PolicyWriteOutcome.Failure(
            PolicyWriteFailureKind.BrokerRejected,
            new ErrorResponse { Code = ErrorCode.StalePolicyStoreToken }));

        ElevatedUpdatesChangeOutcome outcome = await harness.Policy.SetAllowedAsync(true, CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Contains("Try again", outcome.Message);
        Assert.Equal(1, harness.Write.CallCount);
    }

    [Fact]
    public async Task APolicyChangedMeanwhileThatAlreadyHasTheChangeIsApplied()
    {
        var harness = new Harness(
            PolicyEditorTestFixtures.BuildMissingManagement("stale"),
            Active(ElevatedUpdatesRule.WithRule(Draft())));
        harness.Write.Outcomes.Enqueue(PolicyWriteOutcome.Failure(
            PolicyWriteFailureKind.BrokerRejected,
            new ErrorResponse { Code = ErrorCode.StalePolicyStoreToken }));

        ElevatedUpdatesChangeOutcome outcome = await harness.Policy.SetAllowedAsync(true, CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, outcome.Status);
        Assert.Equal(1, harness.Write.CallCount);
    }

    [Fact]
    public async Task APolicyReplacedRightAfterItWasSavedIsReadAgainWithoutWritingItAgain()
    {
        var harness = new Harness(
            PolicyEditorTestFixtures.BuildMissingManagement("stale"),
            PolicyEditorTestFixtures.BuildActiveManagement(Enforced(PolicyEditorTestFixtures.BuildDocument()), "fresh"));
        harness.Write.Outcomes.Enqueue(PolicyWriteOutcome.Success(
            PolicyEditorTestFixtures.BuildReplacementResponse(PolicyEditorTestFixtures.BuildDocument()),
            savedThenSuperseded: true));

        ElevatedUpdatesChangeOutcome outcome = await harness.Policy.SetAllowedAsync(true, CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Equal(1, harness.Write.CallCount);
    }

    [Fact]
    public async Task APolicyTheAgentDoesNotLetChangeIsNotTouched()
    {
        PolicyManagementSnapshot readOnly = PolicyEditorTestFixtures.BuildMissingManagement();
        readOnly.WriteCapability = PolicyWriteCapability.ReadOnly;
        var harness = new Harness(readOnly);

        ElevatedUpdatesChangeOutcome outcome = await harness.Policy.SetAllowedAsync(true, CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Equal(0, harness.Validation.CallCount);
    }

    [Fact]
    public async Task ADraftTheAgentRejectsIsNotWritten()
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement());
        harness.Validation.Reject = true;

        ElevatedUpdatesChangeOutcome outcome = await harness.Policy.SetAllowedAsync(true, CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Contains("rule is broken", outcome.Message);
        Assert.Equal(0, harness.Write.CallCount);
    }

    // ---- The setting -----------------------------------------------------------------------

    [Fact]
    public async Task TurningOnWhenAnotherRuleAllowsOnlyDelegatesToTheAgent()
    {
        var harness = new Harness(Active(Draft(AllowRule("allow-everything"))));

        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOnAsync(CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, outcome.Status);
        Assert.True(harness.Delegation);
        Assert.Equal(0, harness.Write.CallCount);
    }

    [Fact]
    public async Task TurningOnWritesTheRuleThenDelegatesToTheAgent()
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement());

        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOnAsync(CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, outcome.Status);
        Assert.Equal(1, harness.Write.CallCount);
        Assert.True(harness.Delegation);
    }

    [Fact]
    public async Task TurningOnStaysOffWhenThePromptIsDismissed()
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement());
        harness.Write.NextOutcome = PolicyWriteOutcome.Failure(PolicyWriteFailureKind.UacCanceled);

        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOnAsync(CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Canceled, outcome.Status);
        Assert.False(harness.Delegation);
    }

    [Fact]
    public async Task TurningOffStopsDelegatingWhenNoAllowRuleIsLeft()
    {
        var harness = new Harness(Active(ElevatedUpdatesRule.WithRule(Draft())))
        {
            Delegation = true,
        };

        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOffAsync(CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, outcome.Status);
        PolicyDraftDocument written = PolicyDraftDocument.ParseJson(harness.Write.LastRequest!.Draft.GetRawText());
        Assert.Empty(written.Rules);
        Assert.False(harness.Delegation);
    }

    [Fact]
    public async Task TurningOffKeepsDelegatingWhileADenyRuleIsLeft()
    {
        // Without delegation, UniGetUI would run Contoso's operations itself, past the rule.
        var harness = new Harness(Active(ElevatedUpdatesRule.WithRule(Draft(DenyRule("block-contoso")))))
        {
            Delegation = true,
        };

        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOffAsync(CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, outcome.Status);
        PolicyDraftDocument written = PolicyDraftDocument.ParseJson(harness.Write.LastRequest!.Draft.GetRawText());
        Assert.Equal(["block-contoso"], written.Rules.Select(rule => rule.Id));
        Assert.True(harness.Delegation);

        // A disabled Deny rule bans nothing.
        PolicyEditorDraftDocument disabled = ElevatedUpdatesRule.WithRule(Draft(DenyRule("block-contoso")));
        disabled.Rules.Single(rule => rule.Id == "block-contoso").Enabled = false;
        var other = new Harness(Active(disabled)) { Delegation = true };
        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, (await other.Setting.TurnOffAsync(CancellationToken.None)).Status);
        Assert.False(other.Delegation);
    }

    [Fact]
    public async Task TurningOffRemovesADisabledManagedRuleAndStopsDelegating()
    {
        // The managed rule was disabled after the page was read: nothing allows the updates, but
        // the rule is still there and delegation still on.
        PolicyEditorDraftDocument draft = ElevatedUpdatesRule.WithRule(Draft());
        draft.Rules.Single(rule => rule.Id == ElevatedUpdatesRule.RuleId).Enabled = false;
        var harness = new Harness(Active(draft)) { Delegation = true };

        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOffAsync(CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, outcome.Status);
        PolicyDraftDocument written = PolicyDraftDocument.ParseJson(harness.Write.LastRequest!.Draft.GetRawText());
        Assert.Empty(written.Rules);
        Assert.False(harness.Delegation);
    }

    [Fact]
    public async Task TurningOffKeepsDelegatingWhenThePolicyDefaultStillAllows()
    {
        // A Deny rule hides the managed rule, so turning off removes it; the Allow default still
        // lets the Agent run other operations, such as installs.
        PolicyEditorDraftRule denyAll = DenyRule("deny-updates");
        denyAll.Match = new PolicyEditorDraftMatch { Operations = [Operation.Update] };
        PolicyEditorDraftDocument policy = ElevatedUpdatesRule.WithRule(Draft(denyAll));
        policy.Enforcement.DefaultDecision = Decision.Allow;
        var harness = new Harness(Active(policy)) { Delegation = true };

        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOffAsync(CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, outcome.Status);
        PolicyDraftDocument written = PolicyDraftDocument.ParseJson(harness.Write.LastRequest!.Draft.GetRawText());
        Assert.Equal(["deny-updates"], written.Rules.Select(rule => rule.Id));
        Assert.True(harness.Delegation);
    }

    [Fact]
    public async Task TurningOffKeepsDelegatingWhenOtherAllowRulesRemain()
    {
        PolicyEditorDraftRule narrow = AllowRule("allow-contoso");
        narrow.Match.Managers = [ManagerName.Winget];
        var harness = new Harness(Active(ElevatedUpdatesRule.WithRule(Draft(narrow))))
        {
            Delegation = true,
        };

        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOffAsync(CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, outcome.Status);
        Assert.True(harness.Delegation);
    }

    [Fact]
    public async Task TurningOffCannotRemoveAnAdministratorsRule()
    {
        var harness = new Harness(Active(Draft(AllowRule("allow-everything")))) { Delegation = true };

        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);
        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOffAsync(CancellationToken.None);

        Assert.True(status.IsOn);
        Assert.False(status.CanTurnOff);
        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Equal("The policy rule allow-everything allows these updates. Change the policy to turn them off.", outcome.Message);
        Assert.Equal(0, harness.Write.CallCount);
    }

    [Fact]
    public async Task ADenyRuleKeepsItFromBeingTurnedOn()
    {
        PolicyEditorDraftRule denyAll = DenyRule("deny-updates");
        denyAll.Match = new PolicyEditorDraftMatch { Operations = [Operation.Update] };
        var harness = new Harness(Active(Draft(denyAll)));

        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);
        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOnAsync(CancellationToken.None);

        Assert.False(status.CanTurnOn);
        Assert.Contains("deny-updates", DevolutionsAgentSectionViewModel.DescribeNote(status));
        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Equal(0, harness.Write.CallCount);
        Assert.False(harness.Delegation);
    }

    [Fact]
    public async Task AuditModeKeepsItFromBeingTurnedOn()
    {
        PolicyEditorDraftDocument policy = Draft();
        policy.Enforcement.AuditMode = true;
        var harness = new Harness(Active(policy));

        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);
        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOnAsync(CancellationToken.None);

        Assert.False(status.CanTurnOn);
        Assert.NotEmpty(DevolutionsAgentSectionViewModel.DescribeNote(status));
        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Equal(0, harness.Write.CallCount);
        Assert.False(harness.Delegation);
    }

    [Fact]
    public async Task TurningOnDoesNotReplaceAManagedRuleAnAdministratorEdited()
    {
        // Narrowed to WinGet, but it may allow something else for it: replacing it would lose that.
        PolicyEditorDraftDocument policy = ElevatedUpdatesRule.WithRule(Draft());
        policy.Rules.Single(rule => rule.Id == ElevatedUpdatesRule.RuleId).Match.Managers = [ManagerName.Winget];
        var harness = new Harness(Active(policy));

        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);
        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOnAsync(CancellationToken.None);

        Assert.False(status.CanTurnOn);
        Assert.Contains(ElevatedUpdatesRule.RuleId, DevolutionsAgentSectionViewModel.DescribeNote(status));
        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Equal(0, harness.Write.CallCount);
        Assert.False(harness.Delegation);
    }

    [Fact]
    public async Task AManagedRuleEditedToAllowMoreIsTheAdministratorsAndIsNeverRemoved()
    {
        PolicyEditorDraftDocument policy = ElevatedUpdatesRule.WithRule(Draft());
        policy.Rules.Single(rule => rule.Id == ElevatedUpdatesRule.RuleId).Match.Operations =
            [Operation.Install, Operation.Update, Operation.Uninstall];
        var harness = new Harness(Active(policy)) { Delegation = true };

        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);
        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOffAsync(CancellationToken.None);

        Assert.Equal(ElevatedUpdatesPolicyState.AllowedByOtherRule, status.Inspection.State);
        Assert.True(status.IsOn);
        Assert.False(status.CanTurnOff);
        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Equal(0, harness.Write.CallCount);
        Assert.True(harness.Delegation);
        Assert.Single(ElevatedUpdatesRule.WithoutRule(policy).Rules, rule => rule.Id == ElevatedUpdatesRule.RuleId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TurningOnWarnsThatGlobalScoopUpdatesFailWhileScoopIsInUse(bool scoopInUse)
    {
        // The Agent refuses an elevated Scoop update before evaluating any rule, so the policy
        // cannot be asked about running it here: once delegated, it fails.
        Func<bool> original = ElevatedUpdatesSetting.ScoopIsInUse;
        ElevatedUpdatesSetting.ScoopIsInUse = () => scoopInUse;
        try
        {
            var harness = new Harness(Active(Draft()));

            ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);

            Assert.True(status.TurningOnStartsDelegation);
            Assert.Equal(scoopInUse, DevolutionsAgentSectionViewModel.DescribeNote(status)
                .Contains(ElevatedUpdatesSetting.DescribeScoopGlobalUpdatesFail()));
        }
        finally
        {
            ElevatedUpdatesSetting.ScoopIsInUse = original;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANoteNamingWhatAllowsThemAlsoWarnsAboutWinGetWhenDelegationStarts(bool allowByDefault)
    {
        PolicyEditorDraftDocument policy = allowByDefault ? Draft() : Draft(AllowRule("allow-everything"));
        if (allowByDefault)
            policy.Enforcement.DefaultDecision = Decision.Allow;
        var harness = new Harness(Active(policy));

        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);

        Assert.True(status.TurningOnStartsDelegation);
        Assert.EndsWith(ElevatedUpdatesSetting.DescribeWhatDelegationChanges(), DevolutionsAgentSectionViewModel.DescribeNote(status));

        harness.Delegation = true;
        status = await harness.Setting.ReadAsync(CancellationToken.None);
        Assert.DoesNotContain(ElevatedUpdatesSetting.DescribeWhatDelegationChanges(), DevolutionsAgentSectionViewModel.DescribeNote(status));
    }

    [Fact]
    public async Task TheNoteSaysWhyASwitchThatIsOnCannotBeTurnedOff()
    {
        var harness = new Harness(Active(ElevatedUpdatesRule.WithRule(Draft())))
        {
            Delegation = true,
            Eligibility = new(PolicyWriteElevationEligibilityStatus.ProtectedInstallRequired),
        };

        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);

        Assert.True(status.IsOn);
        Assert.False(status.CanTurnOff);
        Assert.NotEmpty(DevolutionsAgentSectionViewModel.DescribeNote(status));
    }

    [Fact]
    public async Task TheNoteSaysNothingAboutWritingWhenTheSwitchCanBeTurnedOnWithoutAPolicyChange()
    {
        // The rule is there; turning delegation on is all it takes, and that needs no write: the
        // note only says what delegating changes.
        var harness = new Harness(Active(ElevatedUpdatesRule.WithRule(Draft())))
        {
            Eligibility = new(PolicyWriteElevationEligibilityStatus.ProtectedInstallRequired),
        };

        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);

        Assert.True(status.CanTurnOn);
        Assert.Equal(ElevatedUpdatesSetting.DescribeWhatDelegationChanges(), DevolutionsAgentSectionViewModel.DescribeNote(status));
    }

    [Fact]
    public async Task ChangingTheSwitchAnnouncesWhyItFlippedBack()
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement());
        harness.Write.NextOutcome = PolicyWriteOutcome.Failure(PolicyWriteFailureKind.BrokerRejected, new ErrorResponse { Code = ErrorCode.InternalError });
        var announced = new TaskCompletionSource<(string? Message, AutomationLiveSetting Live)>();
        var viewModel = new DevolutionsAgentSectionViewModel(
            harness.Setting,
            () => harness.Delegation,
            value => harness.Delegation = value,
            (message, live) => announced.TrySetResult((message, live)));
        await viewModel.RefreshAsync();

        viewModel.ElevatedUpdatesEnabled = true;
        var (message, live) = await announced.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(AutomationLiveSetting.Assertive, live);
        Assert.Equal(viewModel.ElevatedUpdatesError, message);
        Assert.False(viewModel.ElevatedUpdatesEnabled);
    }

    [Fact]
    public async Task AFailedChangeWhoseStatusCannotBeReadShowsWhatWasLastConfirmed()
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement());
        var announced = new TaskCompletionSource<(string? Message, AutomationLiveSetting Live)>();
        var viewModel = new DevolutionsAgentSectionViewModel(
            harness.Setting,
            () => harness.Delegation,
            value => harness.Delegation = value,
            (message, live) => announced.TrySetResult((message, live)));
        await viewModel.RefreshAsync();
        Assert.False(viewModel.ElevatedUpdatesEnabled);
        harness.Management.Failure = new InvalidOperationException("Agent went away");

        viewModel.ElevatedUpdatesEnabled = true;
        await announced.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(viewModel.ElevatedUpdatesEnabled);
        Assert.False(viewModel.DelegationEnabled);
        Assert.False(viewModel.HasElevatedUpdatesNote);
        Assert.Equal("", viewModel.ElevatedUpdatesNote);
    }

    [Fact]
    public async Task AnAgentThatStopsAnsweringKeepsTheSwitchAsLastConfirmed()
    {
        // Delegation and the rule are still there, and apply again once the Agent is back.
        var harness = new Harness(Active(ElevatedUpdatesRule.WithRule(Draft()))) { Delegation = true };
        var viewModel = new DevolutionsAgentSectionViewModel(
            harness.Setting,
            () => harness.Delegation,
            value => harness.Delegation = value);
        await viewModel.RefreshAsync();
        Assert.True(viewModel.ElevatedUpdatesEnabled);

        harness.Management.Override = new BrokerPolicyManagementResult(BrokerPolicyManagementStatus.AgentUnavailable, null);
        await viewModel.RefreshAsync();

        Assert.True(viewModel.ElevatedUpdatesEnabled);
        Assert.False(viewModel.CanChangeElevatedUpdates);
        Assert.True(harness.Delegation);

        // What is stored here turns it off whatever the policy says.
        harness.Delegation = false;
        await viewModel.RefreshAsync();
        Assert.False(viewModel.ElevatedUpdatesEnabled);
        harness.Delegation = true;
        harness.ElevationProhibited = true;
        await viewModel.RefreshAsync();
        Assert.False(viewModel.ElevatedUpdatesEnabled);
        harness.ElevationProhibited = false;
        await viewModel.RefreshAsync();
        Assert.True(viewModel.ElevatedUpdatesEnabled);
    }

    [Fact]
    public async Task AStatusThatCannotBeReadStillFollowsWhatIsStoredHere()
    {
        var harness = new Harness(Active(ElevatedUpdatesRule.WithRule(Draft()))) { Delegation = true };
        var viewModel = new DevolutionsAgentSectionViewModel(
            harness.Setting,
            () => harness.Delegation,
            value => harness.Delegation = value,
            getElevationProhibited: () => harness.ElevationProhibited);
        await viewModel.RefreshAsync();
        Assert.True(viewModel.ElevatedUpdatesEnabled);

        harness.Management.Failure = new InvalidOperationException("broken");
        harness.ElevationProhibited = true;
        await viewModel.RefreshAsync();
        Assert.False(viewModel.ElevatedUpdatesEnabled);
        harness.ElevationProhibited = false;
        harness.Delegation = false;
        await viewModel.RefreshAsync();
        Assert.False(viewModel.ElevatedUpdatesEnabled);
        harness.Delegation = true;
        await viewModel.RefreshAsync();
        Assert.True(viewModel.ElevatedUpdatesEnabled);
    }

    [Fact]
    public void DenyRulesLimitedToVersionsNameTheVersionsToAskAbout()
    {
        PolicyEditorDraftDocument policy = Draft();
        static PolicyEditorDraftRule Rule(string id, Decision decision, Action<PolicyEditorDraftMatch> match, bool enabled = true)
        {
            PolicyEditorDraftRule rule = ElevatedUpdatesRule.Create();
            rule.Id = id;
            rule.Decision = decision;
            rule.Enabled = enabled;
            rule.Match = new PolicyEditorDraftMatch();
            match(rule.Match);
            return rule;
        }
        policy.Rules.Add(Rule("exact", Decision.Deny, m => { m.VersionMode = PackageVersionMode.Exact; m.ExactVersions = ["1.2.3"]; }));
        policy.Rules.Add(Rule("range", Decision.Deny, m => { m.VersionMode = PackageVersionMode.Range; m.VersionRange = new() { MinVersion = "3.0.0", MaxVersion = "4.0.0" }; }));
        policy.Rules.Add(Rule("below", Decision.Deny, m => { m.VersionMode = PackageVersionMode.Range; m.VersionRange = new() { MaxVersion = "2.0.0" }; }));
        policy.Rules.Add(Rule("allow", Decision.Allow, m => { m.VersionMode = PackageVersionMode.Exact; m.ExactVersions = ["9.0.0"]; }));
        policy.Rules.Add(Rule("off", Decision.Deny, m => { m.VersionMode = PackageVersionMode.Exact; m.ExactVersions = ["8.0.0"]; }, enabled: false));
        policy.Rules.Add(Rule("installs", Decision.Deny, m => { m.Operations = [Operation.Install]; m.VersionMode = PackageVersionMode.Exact; m.ExactVersions = ["7.0.0"]; }));

        Assert.Equal(["1.2.3", "3.0.0", "4.0.0", "0.0.0", "2.0.0"], ElevatedUpdatesRule.VersionsDenyRulesName(policy));
        Assert.Empty(ElevatedUpdatesRule.VersionsDenyRulesName(null));

        // A range excluding pre-releases denies its lower bound's release, not the bound itself.
        policy.Rules.Add(Rule("beta", Decision.Deny, m => { m.VersionMode = PackageVersionMode.Range; m.VersionRange = new() { MinVersion = "5.0.0-beta" }; }));
        policy.Rules.Add(Rule("beta-included", Decision.Deny, m => { m.VersionMode = PackageVersionMode.Range; m.VersionRange = new() { MinVersion = "6.0.0-rc", IncludePrerelease = true }; }));
        // Rules for other managers or other packages cannot deny this one.
        policy.Rules.Add(Rule("pip", Decision.Deny, m => { m.Managers = [ManagerName.Pip]; m.VersionMode = PackageVersionMode.Exact; m.ExactVersions = ["1!2.0"]; }));
        policy.Rules.Add(Rule("chocolatey", Decision.Deny, m => { m.Managers = [ManagerName.Chocolatey]; m.VersionMode = PackageVersionMode.Exact; m.ExactVersions = ["10.0.0"]; }));
        policy.Rules.Add(Rule("other-package", Decision.Deny, m =>
        {
            m.PackageIdentifierMode = PackageIdentifierMode.Exact;
            m.ExactPackageIdentifiers = ["Other.App"];
            m.VersionMode = PackageVersionMode.Exact;
            m.ExactVersions = ["11.0.0"];
        }));
        policy.Rules.Add(Rule("this-package", Decision.Deny, m =>
        {
            m.PackageIdentifierMode = PackageIdentifierMode.Exact;
            m.ExactPackageIdentifiers = ["contoso.app"];
            m.VersionMode = PackageVersionMode.Exact;
            m.ExactVersions = ["12.0.0"];
        }));

        Assert.Equal(
            ["1.2.3", "3.0.0", "4.0.0", "0.0.0", "2.0.0", "5.0.0-beta", "5.0.0", "6.0.0-rc", "10.0.0", "12.0.0"],
            ElevatedUpdatesRule.VersionsDenyRulesName(policy, "Chocolatey", "Contoso.App"));
        Assert.Contains("1!2.0", ElevatedUpdatesRule.VersionsDenyRulesName(policy));
    }

    [Fact]
    public void ExactDenyVersionsNoNewerThanTheUpdateAreLeftOut()
    {
        // After an update to 3.0.0, a future update installs a newer version: an exact Deny for
        // 1.0.0 or 3.0.0 denies none of them. A version the manager cannot compare, and a range's
        // bounds, are still asked about.
        PolicyEditorDraftDocument policy = Draft();
        PolicyEditorDraftRule exact = ElevatedUpdatesRule.Create();
        exact.Id = "exact";
        exact.Decision = Decision.Deny;
        exact.Match = new PolicyEditorDraftMatch { VersionMode = PackageVersionMode.Exact, ExactVersions = ["1.0.0", "3.0.0", "4.0.0", "nightly"] };
        PolicyEditorDraftRule range = ElevatedUpdatesRule.Create();
        range.Id = "range";
        range.Decision = Decision.Deny;
        range.Match = new PolicyEditorDraftMatch { VersionMode = PackageVersionMode.Range, VersionRange = new() { MinVersion = "1.0.0" } };
        policy.Rules.Add(exact);
        policy.Rules.Add(range);
        static int? Compare(string a, string b) =>
            System.Version.TryParse(a, out var x) && System.Version.TryParse(b, out var y) ? x.CompareTo(y) : null;

        Assert.Equal(["4.0.0", "nightly", "1.0.0"],
            ElevatedUpdatesRule.VersionsDenyRulesName(policy, updatedTo: "3.0.0", compareVersions: Compare));
        Assert.Equal(["1.0.0", "3.0.0", "4.0.0", "nightly"],
            ElevatedUpdatesRule.VersionsDenyRulesName(policy, compareVersions: Compare));
    }

    [Fact]
    public void DenyRangesEndingNoLaterThanTheUpdateAreLeftOut()
    {
        // After an update to 3.0.0, a range up to 2.0.0 matches no later update. One up to 3.0.0
        // still may, since the policy orders it as semantic versions (3.0.0-1, a later revision,
        // is below 3.0.0 there). A range reaching past it, one whose upper bound cannot be
        // compared, and one open above still count.
        PolicyEditorDraftDocument policy = Draft();
        foreach ((string id, string min, string? max) in new[]
        {
            ("old", "1.0.0", "2.0.0"), ("ending-at", "2.5.0", "3.0.0"), ("past", "2.6.0", "4.0.0"),
            ("unknown", "2.7.0", "nightly"), ("open", "2.8.0", (string?)null),
        })
        {
            PolicyEditorDraftRule range = ElevatedUpdatesRule.Create();
            range.Id = id;
            range.Decision = Decision.Deny;
            range.Match = new PolicyEditorDraftMatch { VersionMode = PackageVersionMode.Range, VersionRange = new() { MinVersion = min, MaxVersion = max } };
            policy.Rules.Add(range);
        }
        // A manager's comparison is never given a missing bound.
        static int? Compare(string a, string b)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(a);
            return System.Version.TryParse(a, out var x) && System.Version.TryParse(b, out var y) ? x.CompareTo(y) : null;
        }

        Assert.Equal(["2.5.0", "3.0.0", "2.6.0", "4.0.0", "2.7.0", "nightly", "2.8.0"],
            ElevatedUpdatesRule.VersionsDenyRulesName(policy, updatedTo: "3.0.0", compareVersions: Compare));
        Assert.Contains("2.0.0", ElevatedUpdatesRule.VersionsDenyRulesName(policy, compareVersions: Compare));
    }

    [Fact]
    public void ADenyRangeEndingAtTheSameNumbersIsKeptForALaterRevision()
    {
        // WinGet installed 1.0.0-1, a revision it finds newer than 1.0.0. A range up to 1.0.0 that
        // includes pre-releases still covers 1.0.0-2 under the policy's ordering.
        PolicyEditorDraftDocument policy = Draft();
        PolicyEditorDraftRule range = ElevatedUpdatesRule.Create();
        range.Id = "range";
        range.Decision = Decision.Deny;
        range.Match = new PolicyEditorDraftMatch
        {
            VersionMode = PackageVersionMode.Range,
            VersionRange = new() { MinVersion = "0.9.0", MaxVersion = "1.0.0", IncludePrerelease = true },
        };
        policy.Rules.Add(range);
        static int? RevisionsAreNewer(string a, string b) => (a, b) switch
        {
            ("1.0.0", "1.0.0-1") => -1,
            ("1.0.0-1", "1.0.0") => 1,
            _ => string.CompareOrdinal(a, b),
        };

        Assert.Equal(["0.9.0", "1.0.0"],
            ElevatedUpdatesRule.VersionsDenyRulesName(policy, updatedTo: "1.0.0-1", compareVersions: RevisionsAreNewer));
        // After 1.0.1-1, though, no later version can fall in it.
        Assert.Empty(
            ElevatedUpdatesRule.VersionsDenyRulesName(policy, updatedTo: "1.0.1-1", compareVersions: RevisionsAreNewer));
    }

    [Fact]
    public async Task ChangingTheSwitchAnnouncesWhereItEndedUp()
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement());
        var announced = new TaskCompletionSource<(string? Message, AutomationLiveSetting Live)>();
        var viewModel = new DevolutionsAgentSectionViewModel(
            harness.Setting,
            () => harness.Delegation,
            value => harness.Delegation = value,
            (message, live) => announced.TrySetResult((message, live)));
        await viewModel.RefreshAsync();

        viewModel.ElevatedUpdatesEnabled = true;
        var (message, live) = await announced.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(AutomationLiveSetting.Polite, live);
        Assert.Contains("Enabled", message);
        Assert.True(viewModel.ElevatedUpdatesEnabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangeAppliedJustBeforeTheAgentStopsAnsweringStaysAsApplied(bool enable)
    {
        // Another Allow rule, which does not cover updates, keeps delegation on once the managed
        // rule is removed.
        PolicyEditorDraftRule installs = AllowRule("allow-installs");
        installs.Match = new PolicyEditorDraftMatch { Operations = [Operation.Install] };
        PolicyEditorDraftDocument policy = enable ? Draft(installs) : ElevatedUpdatesRule.WithRule(Draft(installs));
        var harness = new Harness(Active(policy)) { Delegation = !enable };
        harness.Write.ManagementAfterWrite = new BrokerPolicyManagementResult(BrokerPolicyManagementStatus.AgentUnavailable, null);
        var announced = new TaskCompletionSource<string?>();
        var viewModel = new DevolutionsAgentSectionViewModel(
            harness.Setting,
            () => harness.Delegation,
            value => harness.Delegation = value,
            (message, _) => announced.TrySetResult(message));
        await viewModel.RefreshAsync();
        Assert.Equal(!enable, viewModel.ElevatedUpdatesEnabled);
        Assert.True(viewModel.CanChangeElevatedUpdates);

        viewModel.ElevatedUpdatesEnabled = enable;
        string? message = await announced.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, harness.Write.CallCount);
        Assert.True(harness.Delegation);
        Assert.Equal(enable, viewModel.ElevatedUpdatesEnabled);
        Assert.Contains(enable ? "Enabled" : "Disabled", message);
    }

    [Fact]
    public async Task TurningItOnUnderAnotherRuleReadsThePolicyAgain()
    {
        // The policy goes into audit mode after the status was read: delegating then would let
        // through far more than updates.
        PolicyEditorDraftDocument audited = Draft(AllowRule("allow-all"));
        audited.Enforcement.AuditMode = true;
        var harness = new Harness(Active(Draft(AllowRule("allow-all"))), Active(audited));

        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOnAsync(CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Contains("audit mode", outcome.Message);
        Assert.False(harness.Delegation);
        Assert.Equal(0, harness.Write.CallCount);

        // Still allowed when read again: delegation starts and nothing is written.
        var allowed = new Harness(Active(Draft(AllowRule("allow-all"))));
        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, (await allowed.Setting.TurnOnAsync(CancellationToken.None)).Status);
        Assert.True(allowed.Delegation);
        Assert.Equal(0, allowed.Write.CallCount);
    }

    [Fact]
    public async Task AManagedRuleADenyRuleHidesCanBeRemoved()
    {
        PolicyEditorDraftRule denyUpdates = DenyRule("deny-updates");
        denyUpdates.Match = new PolicyEditorDraftMatch { Operations = [Operation.Update] };
        var harness = new Harness(Active(ElevatedUpdatesRule.WithRule(Draft(denyUpdates)))) { Delegation = true };
        var announced = new TaskCompletionSource<string?>();
        var viewModel = new DevolutionsAgentSectionViewModel(
            harness.Setting,
            () => harness.Delegation,
            value => harness.Delegation = value,
            (message, _) => announced.TrySetResult(message));
        await viewModel.RefreshAsync();

        Assert.False(viewModel.ElevatedUpdatesEnabled);
        Assert.False(viewModel.CanChangeElevatedUpdates);
        Assert.True(viewModel.CanRemoveHiddenRule);
        Assert.Contains(ElevatedUpdatesRule.RuleId, viewModel.ElevatedUpdatesNote);

        await viewModel.RemoveHiddenRuleCommand.ExecuteAsync(null);
        string? message = await announced.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, harness.Write.CallCount);
        PolicyEditorDraftDocument written = PolicyEditorMapper.ToDraft(
            PolicyDraftDocument.ParseJson(harness.Write.LastRequest!.Draft.GetRawText()));
        Assert.False(ElevatedUpdatesRule.HasManagedRule(written));
        Assert.Contains("deny-updates", written.Rules.Select(rule => rule.Id));
        Assert.Contains(ElevatedUpdatesRule.RuleId, message);
        Assert.Contains("was removed", message);
        Assert.False(viewModel.CanRemoveHiddenRule);
        Assert.Equal("", viewModel.ElevatedUpdatesError);
    }

    [Fact]
    public async Task AHiddenManagedRuleEditedSinceIsNotAnnouncedAsRemoved()
    {
        PolicyEditorDraftRule denyUpdates = DenyRule("deny-updates");
        denyUpdates.Match = new PolicyEditorDraftMatch { Operations = [Operation.Update] };
        var harness = new Harness(Active(ElevatedUpdatesRule.WithRule(Draft(denyUpdates)))) { Delegation = true };
        var announced = new TaskCompletionSource<string?>();
        var viewModel = new DevolutionsAgentSectionViewModel(
            harness.Setting,
            () => harness.Delegation,
            value => harness.Delegation = value,
            (message, _) => announced.TrySetResult(message));
        await viewModel.RefreshAsync();
        Assert.True(viewModel.CanRemoveHiddenRule);

        // An administrator edits the rule after the section read the policy: it is theirs now.
        PolicyEditorDraftDocument edited = ElevatedUpdatesRule.WithRule(Draft(denyUpdates));
        edited.Rules.Single(rule => rule.Id == ElevatedUpdatesRule.RuleId).Match.ExactPackageIdentifiers = ["Contoso.App"];
        edited.Rules.Single(rule => rule.Id == ElevatedUpdatesRule.RuleId).Match.PackageIdentifierMode = PackageIdentifierMode.Exact;
        harness.Management.Override = new BrokerPolicyManagementResult(BrokerPolicyManagementStatus.Retrieved, Active(edited));

        await viewModel.RemoveHiddenRuleCommand.ExecuteAsync(null);
        string? message = await announced.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, harness.Write.CallCount);
        Assert.DoesNotContain("was removed", message);
        Assert.Contains("left it in the policy", message);
    }

    [Fact]
    public async Task AHiddenManagedRuleIsNotOfferedForRemovalUnderAuditMode()
    {
        // Turning it off fails under audit mode, which runs the updates whatever the rules say.
        PolicyEditorDraftRule denyUpdates = DenyRule("deny-updates");
        denyUpdates.Match = new PolicyEditorDraftMatch { Operations = [Operation.Update] };
        PolicyEditorDraftDocument audited = ElevatedUpdatesRule.WithRule(Draft(denyUpdates));
        audited.Enforcement.AuditMode = true;
        var harness = new Harness(Active(audited));

        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);

        Assert.True(status.Inspection.ManagedRuleHidden);
        Assert.False(status.IsOn);
        Assert.False(status.CanRemoveHiddenRule);
    }

    [Fact]
    public void OnlyTheManagedRuleAsWrittenAndEnabledCountsAsHidden()
    {
        PolicyEditorDraftRule denyUpdates = DenyRule("deny-updates");
        denyUpdates.Match = new PolicyEditorDraftMatch { Operations = [Operation.Update] };
        PolicyEditorDraftDocument disabled = ElevatedUpdatesRule.WithRule(Draft(denyUpdates));
        disabled.Rules.Single(rule => rule.Id == ElevatedUpdatesRule.RuleId).Enabled = false;

        Assert.True(ElevatedUpdatesRule.Inspect(ElevatedUpdatesRule.WithRule(Draft(denyUpdates))).ManagedRuleHidden);
        Assert.False(ElevatedUpdatesRule.Inspect(Draft(denyUpdates)).ManagedRuleHidden);
        Assert.False(ElevatedUpdatesRule.Inspect(disabled).ManagedRuleHidden);
    }

    [Fact]
    public async Task AnUnprotectedInstallationCannotTurnItOn()
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement())
        {
            Eligibility = new(PolicyWriteElevationEligibilityStatus.ProtectedInstallRequired),
        };

        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);

        Assert.False(status.CanTurnOn);
        Assert.NotEmpty(DevolutionsAgentSectionViewModel.DescribeNote(status));
    }

    [Fact]
    public async Task TheSectionKeepsItsSwitchesDisabledWhileTheTipChangesTheSetting()
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement()) { Delegation = true };
        var section = new DevolutionsAgentSectionViewModel(
            harness.Setting, () => harness.Delegation, value => harness.Delegation = value);
        var gate = new TaskCompletionSource();
        harness.Write.Gate = gate.Task;

        // The tip turns it on while the section is shown.
        Task<ElevatedUpdatesChangeOutcome> turningOn = harness.Setting.TurnOnAsync(CancellationToken.None);
        section.OnChangeStarted();
        await section.RefreshAsync();

        Assert.True(section.IsApplying);
        Assert.False(section.CanChangeElevatedUpdates);

        // A delegation change slipped in meanwhile does not undo what the tip sets.
        section.DelegationEnabled = false;
        gate.SetResult();
        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, (await turningOn).Status);
        await section.RefreshAsync();

        Assert.True(harness.Delegation);
        Assert.False(section.IsApplying);
        Assert.True(section.DelegationEnabled);
    }

    [Fact]
    public async Task TheSectionStopsApplyingOnceTheTipsChangeEndsEvenWhenItsStatusCannotBeRead()
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement()) { Delegation = true };
        var section = new DevolutionsAgentSectionViewModel(
            harness.Setting, () => harness.Delegation, value => harness.Delegation = value);
        var gate = new TaskCompletionSource();
        harness.Write.Gate = gate.Task;

        Task<ElevatedUpdatesChangeOutcome> turningOn = harness.Setting.TurnOnAsync(CancellationToken.None);
        section.OnChangeStarted();
        Assert.True(section.IsApplying);

        gate.SetResult();
        await turningOn;
        // The Agent goes away before the section reads the result.
        harness.Management.Failure = new InvalidOperationException("Agent went away");
        await section.RefreshAsync();

        Assert.False(section.IsApplying);
        Assert.False(section.IsLoading);
    }

    [Fact]
    public async Task APolicyOutsideItsValidityDatesDoesNotCountAsOn()
    {
        PolicyEditorDraftDocument policy = ElevatedUpdatesRule.WithRule(Draft());
        policy.Metadata.ValidUntil = DateTimeOffset.UtcNow.AddDays(-1);
        var harness = new Harness(Active(policy)) { Delegation = true };

        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);
        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOnAsync(CancellationToken.None);

        Assert.True(status.AllowedByPolicy);
        Assert.False(status.IsOn);
        Assert.False(status.CanTurnOn);
        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Contains("validity dates", outcome.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ElevationProhibitedWhileThePolicyIsWrittenStopsDelegation()
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement());
        var gate = new TaskCompletionSource();
        harness.Write.Gate = gate.Task;

        Task<ElevatedUpdatesChangeOutcome> turningOn = harness.Setting.TurnOnAsync(CancellationToken.None);
        harness.ElevationProhibited = true;
        gate.SetResult();
        ElevatedUpdatesChangeOutcome outcome = await turningOn;

        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Equal(ElevatedUpdatesSetting.DescribeElevationProhibited(), outcome.Message);
        Assert.False(harness.Delegation);
        // The rule it wrote is taken back: the switch cannot turn it off while elevation is prohibited.
        Assert.Equal(2, harness.Write.CallCount);
        Assert.False((await harness.Setting.ReadAsync(CancellationToken.None)).AllowedByPolicy);
    }

    [Fact]
    public async Task ARuleSomeoneElseAddedIsNotTakenBackOnceElevationIsProhibited()
    {
        // The policy is missing when the switch is read, and already holds the managed rule,
        // written by someone else, when it is about to be written.
        PolicyDocument theirs = PolicyEditorMapper.ToDocument(
            ElevatedUpdatesRule.WithRule(ElevatedUpdatesRule.CreatePolicy()),
            revision: 2,
            publishedAt: DateTimeOffset.Parse("2026-08-02T00:00:00Z"));
        var harness = new Harness(
            PolicyEditorTestFixtures.BuildMissingManagement(),
            PolicyEditorTestFixtures.BuildActiveManagement(theirs));
        int prohibitedReads = 0;
        var setting = new ElevatedUpdatesSetting(
            harness.Management,
            new FixedEligibility(() => PolicyWriteElevationEligibility.Eligible),
            harness.Policy,
            () => harness.Delegation,
            value => harness.Delegation = value,
            () => prohibitedReads++ > 0);

        ElevatedUpdatesChangeOutcome outcome = await setting.TurnOnAsync(CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Equal(ElevatedUpdatesSetting.DescribeElevationProhibited(), outcome.Message);
        Assert.Equal(0, harness.Write.CallCount);
        Assert.False(harness.Delegation);
    }

    [Fact]
    public async Task ARuleSavedThenSupersededIsTakenBackOnceElevationIsProhibited()
    {
        // The write commits, then another writer replaces the policy with one that keeps the
        // managed rule as UniGetUI wrote it: that rule is this change's own.
        PolicyDocument keptOurs = PolicyEditorMapper.ToDocument(
            ElevatedUpdatesRule.WithRule(ElevatedUpdatesRule.CreatePolicy()),
            revision: 3,
            publishedAt: DateTimeOffset.Parse("2026-08-03T00:00:00Z"));
        var harness = new Harness(
            PolicyEditorTestFixtures.BuildMissingManagement(),
            PolicyEditorTestFixtures.BuildMissingManagement(),
            PolicyEditorTestFixtures.BuildActiveManagement(keptOurs));
        var gate = new TaskCompletionSource();
        harness.Write.Gate = gate.Task;
        harness.Write.OutcomeForCall = call => call == 1
            ? PolicyWriteOutcome.Success(PolicyEditorTestFixtures.BuildReplacementResponse(keptOurs), savedThenSuperseded: true)
            : null;

        Task<ElevatedUpdatesChangeOutcome> turningOn = harness.Setting.TurnOnAsync(CancellationToken.None);
        harness.ElevationProhibited = true;
        gate.SetResult();
        ElevatedUpdatesChangeOutcome outcome = await turningOn;

        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Equal(ElevatedUpdatesSetting.DescribeElevationProhibited(), outcome.Message);
        Assert.False(harness.Delegation);
        Assert.Equal(2, harness.Write.CallCount);
        Assert.False((await harness.Setting.ReadAsync(CancellationToken.None)).AllowedByPolicy);
    }

    [Fact]
    public async Task ACommittedWriteWhoseRefreshFailedIsTakenBackOnceElevationIsProhibited()
    {
        // The Agent committed the rule, but the refresh after it timed out: the policy is read
        // again, without writing again, and the rule, being this change's own, is taken back.
        PolicyDocument written = PolicyEditorMapper.ToDocument(
            ElevatedUpdatesRule.WithRule(ElevatedUpdatesRule.CreatePolicy()),
            revision: 2,
            publishedAt: DateTimeOffset.Parse("2026-08-02T00:00:00Z"));
        var harness = new Harness(
            PolicyEditorTestFixtures.BuildMissingManagement(),
            PolicyEditorTestFixtures.BuildMissingManagement(),
            PolicyEditorTestFixtures.BuildActiveManagement(written));
        var gate = new TaskCompletionSource();
        harness.Write.Gate = gate.Task;
        harness.Write.OutcomeForCall = call => call == 1
            ? PolicyWriteOutcome.Failure(
                PolicyWriteFailureKind.WriteResultUnknown,
                diagnosticCode: PolicyWriteDiagnosticCodes.PostCommitRefreshTimeout)
            : null;

        Task<ElevatedUpdatesChangeOutcome> turningOn = harness.Setting.TurnOnAsync(CancellationToken.None);
        harness.ElevationProhibited = true;
        gate.SetResult();
        ElevatedUpdatesChangeOutcome outcome = await turningOn;

        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Equal(ElevatedUpdatesSetting.DescribeElevationProhibited(), outcome.Message);
        Assert.Equal(2, harness.Write.CallCount);
        Assert.False((await harness.Setting.ReadAsync(CancellationToken.None)).AllowedByPolicy);
    }

    [Fact]
    public async Task AWriteWhoseResultIsUnknownIsReadAgainWithoutWritingAgain()
    {
        PolicyDocument written = PolicyEditorMapper.ToDocument(
            ElevatedUpdatesRule.WithRule(ElevatedUpdatesRule.CreatePolicy()),
            revision: 2,
            publishedAt: DateTimeOffset.Parse("2026-08-02T00:00:00Z"));
        var harness = new Harness(
            PolicyEditorTestFixtures.BuildMissingManagement(),
            PolicyEditorTestFixtures.BuildMissingManagement(),
            PolicyEditorTestFixtures.BuildActiveManagement(written));
        harness.Write.NextOutcome = PolicyWriteOutcome.Failure(PolicyWriteFailureKind.WriteResultUnknown);

        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOnAsync(CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, outcome.Status);
        Assert.True(harness.Delegation);
        Assert.Equal(1, harness.Write.CallCount);
    }

    [Fact]
    public async Task AnUnconfirmedWriteIsReportedWhenThePolicyCannotBeReadAgain()
    {
        // The write may have committed, and the read after it fails: the change may be in effect.
        var unavailable = new BrokerPolicyManagementResult(BrokerPolicyManagementStatus.AgentUnavailable, null);
        PolicyManagementSnapshot missingSnapshot = PolicyEditorTestFixtures.BuildMissingManagement();
        missingSnapshot.WriteCapability = PolicyWriteCapability.Writable;
        var missing = new BrokerPolicyManagementResult(BrokerPolicyManagementStatus.Retrieved, missingSnapshot);
        var harness = new Harness(missing, missing, unavailable);
        harness.Write.NextOutcome = PolicyWriteOutcome.Failure(PolicyWriteFailureKind.WriteResultUnknown);

        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOnAsync(CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Contains("could not confirm", outcome.Message);
        Assert.Equal(1, harness.Write.CallCount);

        // Without a write first, the same read failure is only an unreadable policy.
        var unread = new Harness(unavailable);
        ElevatedUpdatesChangeOutcome plain = await unread.Policy.SetAllowedAsync(true, CancellationToken.None);
        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, plain.Status);
        Assert.DoesNotContain("could not confirm", plain.Message);
        Assert.Equal(0, unread.Write.CallCount);
    }

    [Fact]
    public async Task AWriteWhoseResultIsUnknownIsTakenBackOnceElevationIsProhibited()
    {
        // The write may have committed: the rule found when the policy is read again is this
        // change's own, and is taken back once elevation was prohibited meanwhile.
        PolicyDocument written = PolicyEditorMapper.ToDocument(
            ElevatedUpdatesRule.WithRule(ElevatedUpdatesRule.CreatePolicy()),
            revision: 2,
            publishedAt: DateTimeOffset.Parse("2026-08-02T00:00:00Z"));
        var harness = new Harness(
            PolicyEditorTestFixtures.BuildMissingManagement(),
            PolicyEditorTestFixtures.BuildMissingManagement(),
            PolicyEditorTestFixtures.BuildActiveManagement(written));
        var gate = new TaskCompletionSource();
        harness.Write.Gate = gate.Task;
        harness.Write.OutcomeForCall = call => call == 1
            ? PolicyWriteOutcome.Failure(PolicyWriteFailureKind.WriteResultUnknown)
            : null;

        Task<ElevatedUpdatesChangeOutcome> turningOn = harness.Setting.TurnOnAsync(CancellationToken.None);
        harness.ElevationProhibited = true;
        gate.SetResult();
        ElevatedUpdatesChangeOutcome outcome = await turningOn;

        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Equal(ElevatedUpdatesSetting.DescribeElevationProhibited(), outcome.Message);
        Assert.Equal(2, harness.Write.CallCount);
        Assert.False((await harness.Setting.ReadAsync(CancellationToken.None)).AllowedByPolicy);
    }

    [Fact]
    public async Task AWriteWhoseResultIsUnknownIsNotReportedAsSomeoneElsesChange()
    {
        // The policy read again does not have the rule yet, but the write may still commit: the
        // user is told to check the policy, not that someone else changed it.
        var harness = new Harness(
            PolicyEditorTestFixtures.BuildMissingManagement(),
            PolicyEditorTestFixtures.BuildMissingManagement(),
            PolicyEditorTestFixtures.BuildMissingManagement());
        harness.Write.NextOutcome = PolicyWriteOutcome.Failure(PolicyWriteFailureKind.WriteResultUnknown);

        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOnAsync(CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Contains("could not confirm", outcome.Message, StringComparison.Ordinal);
        Assert.Equal(1, harness.Write.CallCount);
        Assert.False(harness.Delegation);
    }

    [Fact]
    public async Task ARuleEditedBeforeItIsTakenBackIsReportedAsLeftInThePolicy()
    {
        // The rule was written, then an administrator narrowed it before elevation was found
        // prohibited: taking it back leaves it, and the user is told it is still in the policy.
        PolicyDocument written = PolicyEditorMapper.ToDocument(
            ElevatedUpdatesRule.WithRule(ElevatedUpdatesRule.CreatePolicy()),
            revision: 2,
            publishedAt: DateTimeOffset.Parse("2026-08-02T00:00:00Z"));
        PolicyEditorDraftDocument edited = ElevatedUpdatesRule.WithRule(ElevatedUpdatesRule.CreatePolicy());
        PolicyEditorDraftRule rule = edited.Rules.Single(candidate => candidate.Id == ElevatedUpdatesRule.RuleId);
        rule.Match.PackageIdentifierMode = PackageIdentifierMode.Exact;
        rule.Match.ExactPackageIdentifiers = ["Contoso.App"];
        var harness = new Harness(
            PolicyEditorTestFixtures.BuildMissingManagement(),
            PolicyEditorTestFixtures.BuildMissingManagement(),
            Active(edited));
        var gate = new TaskCompletionSource();
        harness.Write.Gate = gate.Task;
        harness.Write.OutcomeForCall = call => call == 1
            ? PolicyWriteOutcome.Success(PolicyEditorTestFixtures.BuildReplacementResponse(written))
            : null;

        Task<ElevatedUpdatesChangeOutcome> turningOn = harness.Setting.TurnOnAsync(CancellationToken.None);
        harness.ElevationProhibited = true;
        gate.SetResult();
        ElevatedUpdatesChangeOutcome outcome = await turningOn;

        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.NotEqual(ElevatedUpdatesSetting.DescribeElevationProhibited(), outcome.Message);
        Assert.Contains("left it in the policy", outcome.Message, StringComparison.Ordinal);
        Assert.Equal(1, harness.Write.CallCount);
        Assert.False(harness.Delegation);
    }

    [Fact]
    public async Task ARuleThatCannotBeTakenBackOnceElevationIsProhibitedIsReported()
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement());
        var gate = new TaskCompletionSource();
        harness.Write.Gate = gate.Task;
        harness.Write.OutcomeForCall = call => call == 2
            ? PolicyWriteOutcome.Failure(PolicyWriteFailureKind.UacCanceled)
            : null;

        Task<ElevatedUpdatesChangeOutcome> turningOn = harness.Setting.TurnOnAsync(CancellationToken.None);
        harness.ElevationProhibited = true;
        gate.SetResult();
        ElevatedUpdatesChangeOutcome outcome = await turningOn;

        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Contains(ElevatedUpdatesRule.RuleId, outcome.Message, StringComparison.Ordinal);
        Assert.NotEqual(ElevatedUpdatesSetting.DescribeElevationProhibited(), outcome.Message);
        // The dismissed prompt that kept the rule is named, rather than nothing after the colon.
        Assert.EndsWith(UniGetUI.Core.Tools.CoreTools.Translate("The elevation prompt was dismissed. No changes were saved."), outcome.Message, StringComparison.Ordinal);
        Assert.False(harness.Delegation);
    }

    [Fact]
    public async Task ARefreshTheUserAsksForIsAnnounced()
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement());
        string? announced = null;
        var section = new DevolutionsAgentSectionViewModel(
            harness.Setting, () => harness.Delegation, value => harness.Delegation = value,
            (message, _) => announced = message);

        await section.RefreshAndAnnounceCommand.ExecuteAsync(null);

        Assert.NotNull(announced);
        Assert.StartsWith(section.StatusTitle, announced, StringComparison.Ordinal);
        Assert.Contains(section.StatusDetail, announced, StringComparison.Ordinal);
    }

    [Fact]
    public void ABrokerThatIsNotRunningIsNotReportedAsAStoppedAgent()
    {
        // The Agent may be running with its package broker disabled.
        var status = new ElevatedUpdatesStatus(
            new BrokerPolicyManagementResult(BrokerPolicyManagementStatus.BrokerNotRunning),
            PolicyWriteElevationEligibility.Eligible,
            ElevatedUpdatesRule.Inspect(null),
            DelegationEnabled: false);

        (string title, string detail) = DevolutionsAgentSectionViewModel.DescribeStatus(status);

        Assert.Equal("The Devolutions Agent package broker is not running", title);
        Assert.Contains("package broker is enabled", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThePolicyUniGetUICreatesIsDescribedWithOneRule()
    {
        // Turning the switch on with no policy creates one holding the managed rule alone.
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement());
        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, (await harness.Setting.TurnOnAsync(CancellationToken.None)).Status);
        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);

        Assert.Equal(
            $"Package policy: {ElevatedUpdatesRule.NewPolicyId}, with 1 rule",
            DevolutionsAgentSectionViewModel.DescribeStatus(status).Detail);

        PolicyManagementSnapshot snapshot = status.Snapshot!;
        snapshot.Policy!.Rules.Add(snapshot.Policy.Rules[0]);
        Assert.Equal(
            $"Package policy: {ElevatedUpdatesRule.NewPolicyId}, with 2 rules",
            DevolutionsAgentSectionViewModel.DescribeStatus(status).Detail);
    }

    [Fact]
    public void AnAgentRefusalShowsTheTranslatedReasonRatherThanTheAgentsText()
    {
        var status = new ElevatedUpdatesStatus(
            new BrokerPolicyManagementResult(BrokerPolicyManagementStatus.AccessDenied, ErrorMessage: "denied\u0007 by agent"),
            PolicyWriteElevationEligibility.Eligible,
            ElevatedUpdatesRule.Inspect(null),
            DelegationEnabled: false);

        (string title, string detail) = DevolutionsAgentSectionViewModel.DescribeStatus(status);

        Assert.Equal("Access to policy management was denied", title);
        Assert.DoesNotContain("by agent", detail, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownAgentErrorIsShownWithoutControlCharacters()
    {
        var status = new ElevatedUpdatesStatus(
            new BrokerPolicyManagementResult((BrokerPolicyManagementStatus)999, ErrorMessage: "bad\u0007\u001b[2Jtext" + new string('x', 5000)),
            PolicyWriteElevationEligibility.Eligible,
            ElevatedUpdatesRule.Inspect(null),
            DelegationEnabled: false);

        string detail = DevolutionsAgentSectionViewModel.DescribeStatus(status).Detail;

        Assert.StartsWith("bad[2Jtext", detail, StringComparison.Ordinal);
        Assert.True(detail.Length <= BrokerPolicyManagementLimits.MaxSanitizedTextLength);
    }

    [Fact]
    public async Task ProhibitedElevationKeepsItOffAndExplainsWhy()
    {
        var harness = new Harness(Active(ElevatedUpdatesRule.WithRule(Draft())))
        {
            Delegation = true,
            ElevationProhibited = true,
        };

        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);

        // The policy allows them and operations are delegated, but UniGetUI requests no elevation.
        Assert.False(status.IsOn);
        Assert.False(status.CanTurnOn);
        Assert.Equal(ElevatedUpdatesSetting.DescribeElevationProhibited(), DevolutionsAgentSectionViewModel.DescribeNote(status));
    }

    [Fact]
    public async Task ProhibitedElevationRefusesTurningItOn()
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement()) { ElevationProhibited = true };

        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOnAsync(CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Equal(ElevatedUpdatesSetting.DescribeElevationProhibited(), outcome.Message);
        Assert.False(harness.Delegation);
        Assert.Null(harness.Write.LastRequest);
    }

    [Fact]
    public async Task TurningItOnWarnsThatReinstallOnlyWinGetUpdatesAreNoLongerListed()
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement());

        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);

        Assert.True(status.TurningOnStartsDelegation);
        Assert.Equal(ElevatedUpdatesSetting.DescribeWhatDelegationChanges(), DevolutionsAgentSectionViewModel.DescribeNote(status));

        // Already delegating: turning it on changes nothing else.
        harness.Delegation = true;
        status = await harness.Setting.ReadAsync(CancellationToken.None);
        Assert.False(status.TurningOnStartsDelegation);
        Assert.Equal("", DevolutionsAgentSectionViewModel.DescribeNote(status));
    }

    [Fact]
    public async Task AnUnreachableAgentCannotTurnItOn()
    {
        var harness = new Harness(new BrokerPolicyManagementResult(BrokerPolicyManagementStatus.AgentUnavailable));

        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);

        Assert.False(status.CanTurnOn);
        Assert.Equal(
            "Devolutions Agent is not running",
            DevolutionsAgentSectionViewModel.DescribeStatus(status).Title);
    }

    [Fact]
    public void AnAllowRuleLimitedToElevatedRequestsDoesNotCount()
    {
        // Chocolatey's first, unelevated request would miss it and run here, retry included.
        PolicyEditorDraftRule elevatedOnly = AllowRule("allow-elevated");
        elevatedOnly.Match.ExecutionElevation = [Elevation.Elevated];

        Assert.Equal(ElevatedUpdatesPolicyState.NotAllowed, ElevatedUpdatesRule.Inspect(Draft(elevatedOnly)).State);

        elevatedOnly.Match.ExecutionElevation = [Elevation.Standard, Elevation.Elevated];
        Assert.Equal(ElevatedUpdatesPolicyState.AllowedByOtherRule, ElevatedUpdatesRule.Inspect(Draft(elevatedOnly)).State);
    }

    [Fact]
    public void APolicyOutsideItsValidityDatesIsReported()
    {
        PolicyEditorDraftDocument policy = ElevatedUpdatesRule.WithRule(Draft());
        policy.Metadata.ValidUntil = DateTimeOffset.Parse("2026-01-01T00:00:00Z");

        Assert.True(ElevatedUpdatesRule.Inspect(policy, DateTimeOffset.Parse("2026-06-01T00:00:00Z")).OutsideValidityWindow);
        Assert.False(ElevatedUpdatesRule.Inspect(policy, DateTimeOffset.Parse("2025-06-01T00:00:00Z")).OutsideValidityWindow);

        policy.Metadata.ValidUntil = null;
        policy.Metadata.ValidFrom = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        Assert.True(ElevatedUpdatesRule.Inspect(policy, DateTimeOffset.Parse("2025-06-01T00:00:00Z")).OutsideValidityWindow);
    }

    [Fact]
    public async Task AnExpiredPolicyKeepsItFromBeingTurnedOn()
    {
        PolicyEditorDraftDocument policy = Draft();
        policy.Metadata.ValidUntil = DateTimeOffset.Parse("2020-01-01T00:00:00Z");
        var harness = new Harness(Active(policy));

        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);
        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOnAsync(CancellationToken.None);

        Assert.False(status.CanTurnOn);
        Assert.Contains("validity dates", DevolutionsAgentSectionViewModel.DescribeNote(status));
        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Equal(0, harness.Write.CallCount);
        Assert.False(harness.Delegation);
    }

    [Fact]
    public async Task TurningOffFailsWhenThePolicyCannotBeRead()
    {
        var harness = new Harness(new BrokerPolicyManagementResult(BrokerPolicyManagementStatus.AgentUnavailable))
        {
            Delegation = true,
        };

        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOffAsync(CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.True(harness.Delegation);
    }

    [Fact]
    public async Task TurningOffFailsWhenThePolicyReadAgainAllowsTheUpdatesAnotherWay()
    {
        PolicyEditorDraftDocument allowByDefault = Draft();
        allowByDefault.Enforcement.DefaultDecision = Decision.Allow;
        var harness = new Harness(
            Active(ElevatedUpdatesRule.WithRule(Draft())),
            Active(ElevatedUpdatesRule.WithRule(Draft())),
            Active(allowByDefault))
        {
            Delegation = true,
        };
        harness.Write.Outcomes.Enqueue(PolicyWriteOutcome.Failure(
            PolicyWriteFailureKind.BrokerRejected,
            new ErrorResponse { Code = ErrorCode.StalePolicyStoreToken }));

        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOffAsync(CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        // No rule is behind an Allow default.
        Assert.Equal("The policy allows every operation that no rule denies. Change the policy to turn these updates off.", outcome.Message);
        Assert.Equal(1, harness.Write.CallCount);
        Assert.True(harness.Delegation);
    }

    [Fact]
    public async Task UnderAuditModeDelegatedUpdatesAreOnAndCannotBeTurnedOffByRemovingTheRule()
    {
        // The Agent runs what its rules deny under audit mode: a deny-by-default policy with no
        // rule for these updates, or a Deny rule, stops nothing while operations are delegated.
        PolicyEditorDraftRule denyUpdates = DenyRule("deny-updates");
        denyUpdates.Match = new PolicyEditorDraftMatch { Operations = [Operation.Update] };
        PolicyEditorDraftDocument denied = Draft(denyUpdates);
        denied.Enforcement.AuditMode = true;
        var deniedHarness = new Harness(Active(denied)) { Delegation = true };

        ElevatedUpdatesStatus deniedStatus = await deniedHarness.Setting.ReadAsync(CancellationToken.None);

        Assert.True(deniedStatus.IsOn);
        Assert.Contains("audit mode", DevolutionsAgentSectionViewModel.DescribeNote(deniedStatus));
        Assert.Contains("audit mode", ElevatedUpdatesSetting.DescribeWhyThePolicyPreventsTurningOn(deniedStatus.Inspection));

        // Removing the managed rule would keep delegation on for the narrow Allow rule, and the
        // updates with it.
        PolicyEditorDraftRule allowInstalls = AllowRule("allow-installs");
        allowInstalls.Match = new PolicyEditorDraftMatch { Operations = [Operation.Install] };
        PolicyEditorDraftDocument managed = ElevatedUpdatesRule.WithRule(Draft(allowInstalls));
        managed.Enforcement.AuditMode = true;
        var harness = new Harness(Active(managed)) { Delegation = true };

        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);
        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOffAsync(CancellationToken.None);

        Assert.True(status.IsOn);
        Assert.False(status.CanTurnOff);
        Assert.Equal(ElevatedUpdatesChangeStatus.Failed, outcome.Status);
        Assert.Contains("audit mode", outcome.Message);
        Assert.Equal(0, harness.Write.CallCount);
        Assert.True(harness.Delegation);
    }

    [Fact]
    public async Task AuditModeIsExplainedBeforeTheRuleThatAllowsTheUpdates()
    {
        PolicyEditorDraftDocument policy = Draft(AllowRule("allow-everything"));
        policy.Enforcement.AuditMode = true;
        var harness = new Harness(Active(policy)) { Delegation = true };

        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);

        Assert.Contains("audit mode", DevolutionsAgentSectionViewModel.DescribeNote(status));
    }

    [Theory]
    [InlineData(PolicyWriteElevationEligibilityStatus.HelperMissing, "helper is missing")]
    [InlineData(PolicyWriteElevationEligibilityStatus.ProtectedInstallRequired, "not administrator-protected")]
    public async Task TheNoteSaysWhyThePolicyCannotBeWrittenHere(PolicyWriteElevationEligibilityStatus eligibility, string expected)
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement())
        {
            Eligibility = new(eligibility),
        };

        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);

        Assert.Contains(expected, DevolutionsAgentSectionViewModel.DescribeNote(status));
    }

    [Fact]
    public async Task TheNoteGivesTheAgentsReasonForAReadOnlyPolicy()
    {
        PolicyManagementSnapshot readOnly = PolicyEditorTestFixtures.BuildMissingManagement();
        readOnly.WriteCapability = PolicyWriteCapability.ReadOnly;
        readOnly.ReadOnlyReason = PolicyReadOnlyReason.ManagementDisabled;
        var harness = new Harness(readOnly);

        ElevatedUpdatesStatus status = await harness.Setting.ReadAsync(CancellationToken.None);

        Assert.Equal("Policy management is disabled in Devolutions Agent.", DevolutionsAgentSectionViewModel.DescribeNote(status));
    }

    [Fact]
    public async Task ChangingDelegationAnnouncesIt()
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement());
        var announced = new List<(string? Message, AutomationLiveSetting Live)>();
        var viewModel = new DevolutionsAgentSectionViewModel(
            harness.Setting,
            () => harness.Delegation,
            value => harness.Delegation = value,
            (message, live) => announced.Add((message, live)));

        viewModel.DelegationEnabled = true;

        var (message, live) = Assert.Single(announced);
        Assert.Equal(AutomationLiveSetting.Polite, live);
        Assert.Contains("Delegate package operations", message);
        Assert.Contains("Enabled", message);
        Assert.True(harness.Delegation);
    }

    [Fact]
    public void ARejectedDraftIsDescribedFromTheBoundedFindings()
    {
        var bounded = new PolicyEditorValidationOutcome(
            new PolicyValidationResult
            {
                IsValid = false,
                Findings = [new PolicyFinding { Severity = PolicyFindingSeverity.Error, Message = "raw text" }],
            },
            BoundedFindings: [new PolicyValidationFinding("", null, PolicyValidationSeverity.Error, "bounded text")]);
        Assert.Equal("bounded text", ElevatedUpdatesPolicyService.DescribeRejectedDraft(bounded));

        var raw = new PolicyEditorValidationOutcome(new PolicyValidationResult
        {
            IsValid = false,
            Findings = [new PolicyFinding { Severity = PolicyFindingSeverity.Error, Message = "bad\u0007 rule " + new string('x', 2000) }],
        });
        string described = ElevatedUpdatesPolicyService.DescribeRejectedDraft(raw);
        Assert.DoesNotContain('\u0007', described);
        Assert.True(described.Length <= 500);

        var transport = new PolicyEditorValidationOutcome(null, ErrorCode.PayloadTooLarge);
        Assert.Equal("The policy is too large for Devolutions Agent.", ElevatedUpdatesPolicyService.DescribeRejectedDraft(transport));
    }

    [Fact]
    public void AManagedRuleWhoseConstraintsWereRemovedIsTheAdministrators()
    {
        PolicyEditorDraftDocument policy = ElevatedUpdatesRule.WithRule(Draft());
        policy.Rules.Single(rule => rule.Id == ElevatedUpdatesRule.RuleId).Constraints = null;

        ElevatedUpdatesInspection inspection = ElevatedUpdatesRule.Inspect(policy);

        Assert.Equal(ElevatedUpdatesPolicyState.AllowedByOtherRule, inspection.State);
        Assert.False(ElevatedUpdatesRule.HasManagedRule(policy));
    }

    [Fact]
    public async Task TurningOffRemovesTheManagedRuleEvenWhileADenyRuleHidesIt()
    {
        // Removing the Deny rule later would otherwise bring the updates back.
        PolicyEditorDraftRule denyAll = DenyRule("deny-updates");
        denyAll.Match = new PolicyEditorDraftMatch { Operations = [Operation.Update] };
        var harness = new Harness(Active(ElevatedUpdatesRule.WithRule(Draft(denyAll)))) { Delegation = true };

        ElevatedUpdatesChangeOutcome outcome = await harness.Policy.SetAllowedAsync(false, CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, outcome.Status);
        PolicyDraftDocument written = PolicyDraftDocument.ParseJson(harness.Write.LastRequest!.Draft.GetRawText());
        Assert.Equal(["deny-updates"], written.Rules.Select(rule => rule.Id));
    }

    [Fact]
    public async Task AllowingWritesNothingWhenAnotherRuleAlreadyAllowsTheUpdates()
    {
        var harness = new Harness(Active(Draft(AllowRule("allow-everything"))));

        ElevatedUpdatesChangeOutcome outcome = await harness.Policy.SetAllowedAsync(true, CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, outcome.Status);
        Assert.Equal(0, harness.Validation.CallCount);
        Assert.Equal(0, harness.Write.CallCount);
    }

    [Fact]
    public async Task AReadOnlyPolicyThatAlreadyAllowsTheUpdatesNeedsNoWrite()
    {
        PolicyManagementSnapshot readOnly = Active(ElevatedUpdatesRule.WithRule(Draft()));
        readOnly.WriteCapability = PolicyWriteCapability.ReadOnly;
        var harness = new Harness(readOnly);

        ElevatedUpdatesChangeOutcome outcome = await harness.Policy.SetAllowedAsync(true, CancellationToken.None);

        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, outcome.Status);
        Assert.Equal(0, harness.Validation.CallCount);
    }

    [Fact]
    public async Task ChangingTheSettingTellsEveryViewToReadItAgain()
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement());
        // Other tests' changes may run meanwhile: only this harness's are counted.
        List<bool?> applied = [];
        EventHandler<ElevatedUpdatesChangedEventArgs> onChanged = (sender, args) =>
        {
            if (ReferenceEquals(sender, harness.Setting))
                applied.Add(args.AppliedValue);
        };
        ElevatedUpdatesSetting.Changed += onChanged;
        try
        {
            await harness.Setting.TurnOnAsync(CancellationToken.None);
            // Elevation prohibited since: the change fails, and says nothing applied.
            harness.ElevationProhibited = true;
            await harness.Setting.TurnOnAsync(CancellationToken.None);
        }
        finally
        {
            ElevatedUpdatesSetting.Changed -= onChanged;
        }

        Assert.Equal([true, null], applied);
    }

    [Fact]
    public async Task AChangeTheTipAppliedStaysAsAppliedWhenTheAgentStopsAnsweringRightAfter()
    {
        var harness = new Harness(PolicyEditorTestFixtures.BuildMissingManagement());
        var viewModel = new DevolutionsAgentSectionViewModel(
            harness.Setting,
            () => harness.Delegation,
            value => harness.Delegation = value);
        await viewModel.RefreshAsync();
        Assert.False(viewModel.ElevatedUpdatesEnabled);

        // The tip turns it on through its own instance; the Agent then stops answering.
        harness.Write.ManagementAfterWrite = new BrokerPolicyManagementResult(BrokerPolicyManagementStatus.AgentUnavailable, null);
        ElevatedUpdatesChangeOutcome outcome = await harness.Setting.TurnOnAsync(CancellationToken.None);
        Assert.Equal(ElevatedUpdatesChangeStatus.Applied, outcome.Status);
        await viewModel.OnSettingChangedAsync(true);

        Assert.True(viewModel.ElevatedUpdatesEnabled);

        // A change that did not apply leaves what was confirmed.
        await viewModel.OnSettingChangedAsync(null);
        Assert.True(viewModel.ElevatedUpdatesEnabled);
    }

    [Fact]
    public async Task ARemovalWhosePromptWasDismissedIsNotAnnouncedAsDone()
    {
        PolicyEditorDraftRule denyUpdates = DenyRule("deny-updates");
        denyUpdates.Match = new PolicyEditorDraftMatch { Operations = [Operation.Update] };
        var harness = new Harness(Active(ElevatedUpdatesRule.WithRule(Draft(denyUpdates)))) { Delegation = true };
        harness.Write.NextOutcome = PolicyWriteOutcome.Failure(PolicyWriteFailureKind.UacCanceled);
        var announced = new TaskCompletionSource<string?>();
        var viewModel = new DevolutionsAgentSectionViewModel(
            harness.Setting,
            () => harness.Delegation,
            value => harness.Delegation = value,
            (message, _) => announced.TrySetResult(message));
        await viewModel.RefreshAsync();

        await viewModel.RemoveHiddenRuleCommand.ExecuteAsync(null);
        string? message = await announced.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, harness.Write.CallCount);
        Assert.DoesNotContain("was removed", message);
        Assert.True(viewModel.CanRemoveHiddenRule);
    }

    // ---- Helpers ---------------------------------------------------------------------------

    private static PolicyEditorDraftDocument Draft(params PolicyEditorDraftRule[] rules)
    {
        PolicyEditorDraftDocument draft = PolicyEditorTemplates.CreateNew("contoso-policy", "Contoso");
        draft.Rules.AddRange(rules);
        return draft;
    }

    // A rule must name at least one criterion: "every operation" is how a policy allows everything.
    private static PolicyEditorDraftRule AllowRule(string id) => new()
    {
        Id = id,
        Enabled = true,
        Decision = Decision.Allow,
        Match = new PolicyEditorDraftMatch { Operations = [Operation.Install, Operation.Update, Operation.Uninstall] },
        Constraints = new PolicyEditorDraftConstraints(),
    };

    private static PolicyEditorDraftRule DenyRule(string id) => new()
    {
        Id = id,
        Enabled = true,
        Decision = Decision.Deny,
        Match = new PolicyEditorDraftMatch
        {
            PackageIdentifierMode = PackageIdentifierMode.Exact,
            ExactPackageIdentifiers = ["Contoso.App"],
        },
    };

    // The shared fixture policy is in audit mode and valid for one year only, either of which
    // keeps the setting from being turned on; clearing the dates keeps these tests off the clock.
    private static PolicyDocument Enforced(PolicyDocument policy)
    {
        policy.Enforcement.AuditMode = false;
        policy.Metadata.ValidFrom = null;
        policy.Metadata.ValidUntil = null;
        return policy;
    }

    private static PolicyManagementSnapshot Active(PolicyEditorDraftDocument draft) =>
        PolicyEditorTestFixtures.BuildActiveManagement(
            PolicyEditorMapper.ToDocument(draft, revision: 1, publishedAt: DateTimeOffset.Parse("2026-08-01T00:00:00Z")));

    private sealed class Harness
    {
        public QueuedManagementService Management { get; }
        public EchoValidationClient Validation { get; } = new();
        public QueuedWriteClient Write { get; } = new();
        public ElevatedUpdatesPolicyService Policy { get; }
        public ElevatedUpdatesSetting Setting { get; }
        public bool Delegation { get; set; }
        public bool ElevationProhibited { get; set; }
        public PolicyWriteElevationEligibility Eligibility { get; set; } = PolicyWriteElevationEligibility.Eligible;

        public Harness(params PolicyManagementSnapshot[] snapshots)
            : this(snapshots.Select(snapshot =>
            {
                snapshot.WriteCapability = snapshot.WriteCapability == default
                    ? PolicyWriteCapability.Writable
                    : snapshot.WriteCapability;
                return new BrokerPolicyManagementResult(BrokerPolicyManagementStatus.Retrieved, snapshot);
            }).ToArray())
        {
        }

        public Harness(params BrokerPolicyManagementResult[] results)
        {
            Management = new QueuedManagementService(results);
            Write.Management = Management;
            Policy = new ElevatedUpdatesPolicyService(Management, Validation, Write);
            Setting = new ElevatedUpdatesSetting(
                Management,
                new FixedEligibility(() => Eligibility),
                Policy,
                () => Delegation,
                value => Delegation = value,
                () => ElevationProhibited);
        }
    }

    /// <summary>Answers with each result in turn, then keeps answering with the last one.</summary>
    private sealed class QueuedManagementService(BrokerPolicyManagementResult[] results) : IBrokerPolicyManagementService
    {
        private int _next;

        public BrokerPolicyManagementResult? Override { get; set; }

        public Exception? Failure { get; set; }

        public Task<BrokerPolicyManagementResult> GetManagementAsync(CancellationToken cancellationToken)
        {
            if (Failure is { } failure)
                return Task.FromException<BrokerPolicyManagementResult>(failure);
            if (Override is { } overridden)
                return Task.FromResult(overridden);

            BrokerPolicyManagementResult result = results[Math.Min(_next, results.Length - 1)];
            _next++;
            return Task.FromResult(result);
        }

        public Task<BrokerPolicyValidationOutcome> ValidateAsync(JsonElement draft, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    /// <summary>Accepts any draft and returns it as the canonical draft, like a lenient Agent.</summary>
    private sealed class EchoValidationClient : IPolicyValidationClient
    {
        public int CallCount { get; private set; }
        public bool Reject { get; set; }

        public Task<PolicyEditorValidationOutcome> ValidateAsync(JsonElement draft, CancellationToken cancellationToken)
        {
            CallCount++;
            if (Reject)
            {
                return Task.FromResult(new PolicyEditorValidationOutcome(new PolicyValidationResult
                {
                    IsValid = false,
                    Findings =
                    [
                        new PolicyFinding { Severity = PolicyFindingSeverity.Error, Message = "rule is broken" },
                    ],
                }));
            }

            return Task.FromResult(new PolicyEditorValidationOutcome(new PolicyValidationResult
            {
                IsValid = true,
                ValidationReceipt = "receipt-1",
                CanonicalDraft = PolicyDraftDocument.ParseJson(draft.GetRawText()),
                Findings = [],
            }));
        }
    }

    /// <summary>
    /// Writes succeed by default, and the management service then reports the written policy, as
    /// the Agent does. Queued outcomes are returned first.
    /// </summary>
    private sealed class QueuedWriteClient : IPolicyWriteClient
    {
        public Queue<PolicyWriteOutcome> Outcomes { get; } = new();
        public PolicyWriteOutcome? NextOutcome { get; set; }
        public QueuedManagementService? Management { get; set; }

        /// <summary>What the Agent reports after a write that succeeds, instead of the written policy.</summary>
        public BrokerPolicyManagementResult? ManagementAfterWrite { get; set; }
        public int CallCount { get; private set; }
        public PolicyEditorWriteRequest? LastRequest { get; private set; }

        /// <summary>When set, writes wait for it, as one waits for the administrator prompt.</summary>
        public Task? Gate { get; set; }

        /// <summary>The outcome of the write with this number (from 1), when it returns one.</summary>
        public Func<int, PolicyWriteOutcome?>? OutcomeForCall { get; set; }

        public async Task<PolicyWriteOutcome> WriteAsync(PolicyEditorWriteRequest request, CancellationToken cancellationToken)
        {
            CallCount++;
            LastRequest = request;
            if (Gate is { } gate)
                await gate;
            if (OutcomeForCall?.Invoke(CallCount) is { } forCall)
                return forCall;
            if (Outcomes.TryDequeue(out PolicyWriteOutcome? queued))
                return queued;
            if (NextOutcome is { } next)
                return next;

            PolicyDocument saved = PolicyEditorMapper.ToDocument(
                PolicyEditorMapper.ToDraft(PolicyDraftDocument.ParseJson(request.Draft.GetRawText())),
                revision: 2,
                publishedAt: DateTimeOffset.Parse("2026-08-02T00:00:00Z"));
            PolicyReplacementResponse response = PolicyEditorTestFixtures.BuildReplacementResponse(saved);
            response.Management.WriteCapability = PolicyWriteCapability.Writable;
            Management?.Override = ManagementAfterWrite ?? new BrokerPolicyManagementResult(
                    BrokerPolicyManagementStatus.Retrieved,
                    response.Management);

            return PolicyWriteOutcome.Success(response);
        }
    }

    private sealed class FixedEligibility(Func<PolicyWriteElevationEligibility> value) : IPolicyWriteElevationEligibility
    {
        public Task<PolicyWriteElevationEligibility> EvaluateAsync(CancellationToken cancellationToken) =>
            Task.FromResult(value());
    }
}
