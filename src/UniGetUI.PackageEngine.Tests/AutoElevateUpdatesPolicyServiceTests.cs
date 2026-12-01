using System.Text.Json;
using Devolutions.Now.Policy.Api;
using Devolutions.Now.Policy.Model;
using UniGetUI.PackageEngine.AgentBroker.PolicyManagement;
using UniGetUI.PackageEngine.AgentBroker.PolicyWriteElevation;
using ModelDecision = Devolutions.Now.Policy.Model.Decision;
using ModelElevation = Devolutions.Now.Policy.Model.Elevation;
using ModelManagerName = Devolutions.Now.Policy.Model.ManagerName;
using ModelOperation = Devolutions.Now.Policy.Model.Operation;
using ModelScope = Devolutions.Now.Policy.Model.Scope;

namespace UniGetUI.PackageEngine.Tests;

public sealed class AutoElevateUpdatesPolicyServiceTests
{
    [Fact]
    public void CanonicalRulesMatchFormat100AndStrictConstraints()
    {
        IReadOnlyList<PolicyRule> rules = AutoElevateUpdatesPolicyService.CreateCanonicalRules();
        Assert.Equal(5, rules.Count);

        PolicyDraftDocument draft = AutoElevateUpdatesPolicyService.BuildNewPolicyDraftWithManagedRules();
        Assert.Equal(PolicyFormatVersion.Current, draft.PolicyFormatVersion);
        Assert.Equal(ModelDecision.Deny, draft.Enforcement.DefaultDecision);
        Assert.False(draft.Enforcement.AuditMode);

        // Round-trip via PolicySerializer to ensure schema & NativeAOT serialization validity.
        string json = PolicySerializer.Serialize(draft);
        PolicyDraftDocument parsed = PolicyDraftDocument.ParseJson(json);
        Assert.Equal(5, parsed.Rules.Count);

        foreach (PolicyRule rule in parsed.Rules)
        {
            Assert.True(rule.Enabled);
            Assert.Equal(AutoElevateUpdatesPolicyService.ManagedRulePriority, rule.Priority);
            Assert.Equal(ModelDecision.Allow, rule.Decision);
            Assert.Equal([ModelOperation.Update], rule.Match.Operations);
            Assert.Equal([ModelElevation.Elevated], rule.Match.ExecutionElevation);
            Assert.NotNull(rule.Constraints);
            Assert.False(rule.Constraints!.AllowInteractive);
            Assert.False(rule.Constraints.AllowSkipHashCheck);
            Assert.False(rule.Constraints.AllowPreRelease);
            Assert.False(rule.Constraints.AllowCustomInstallLocation);
            Assert.False(rule.Constraints.AllowCustomParameters);
            Assert.False(rule.Constraints.AllowPrePostCommands);
            Assert.False(rule.Constraints.AllowKillBeforeOperation);
            Assert.False(rule.Constraints.AllowUninstallPrevious);
            Assert.False(rule.Constraints.AllowUpgrade);
        }

        PolicyRule winget = Assert.Single(parsed.Rules, r => r.Id == AutoElevateUpdatesPolicyService.WinGetRuleId);
        Assert.Equal([ModelManagerName.Winget], winget.Match.Managers);
        Assert.Equal(["winget"], winget.Match.SourceNames);
        Assert.Empty(winget.Match.Scopes);

        PolicyRule choco = Assert.Single(parsed.Rules, r => r.Id == AutoElevateUpdatesPolicyService.ChocolateyRuleId);
        Assert.Equal([ModelManagerName.Chocolatey], choco.Match.Managers);
        Assert.Equal(["community", "chocolatey"], choco.Match.SourceNames);
        Assert.Equal([ModelScope.Machine], choco.Match.Scopes);

        PolicyRule ps = Assert.Single(parsed.Rules, r => r.Id == AutoElevateUpdatesPolicyService.PowerShellRuleId);
        Assert.Equal([ModelManagerName.PowerShell], ps.Match.Managers);
        Assert.Equal(["PSGallery"], ps.Match.SourceNames);
        Assert.Equal([ModelScope.Machine], ps.Match.Scopes);

        PolicyRule ps7 = Assert.Single(parsed.Rules, r => r.Id == AutoElevateUpdatesPolicyService.PowerShell7RuleId);
        Assert.Equal([ModelManagerName.PowerShell7], ps7.Match.Managers);
        Assert.Equal(["PSGallery"], ps7.Match.SourceNames);
        Assert.Equal([ModelScope.Machine], ps7.Match.Scopes);

        PolicyRule dotnet = Assert.Single(parsed.Rules, r => r.Id == AutoElevateUpdatesPolicyService.DotNetRuleId);
        Assert.Equal([ModelManagerName.Dotnet], dotnet.Match.Managers);
        Assert.Equal(["nuget.org"], dotnet.Match.SourceNames);
        Assert.Empty(dotnet.Match.Scopes);
    }

    [Fact]
    public async Task EnableAsync_CreatesFailClosedPolicyWhenPolicyIsMissing()
    {
        var management = new StubManagementService(BuildMissingSnapshot("token-missing"));
        var elevator = new RecordingPolicyWriteElevator(PolicyElevationOutcome.Replaced);
        var service = CreateService(management, elevator);

        AutoElevateUpdatesPolicyWriteResult result = await service.EnableAsync(CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.True(result.PolicyChanged);
        Assert.Equal(1, management.ValidateCalls);
        PolicyElevationWriteRequest write = Assert.Single(elevator.Requests);
        Assert.Equal(PolicyElevationOperation.Create, write.Operation);
        Assert.Equal("token-missing", write.ExpectedStoreToken);
        Assert.Equal("receipt-valid", write.ValidationReceipt);

        PolicyDraftDocument written = PolicyDraftDocument.ParseJson(write.Draft.GetRawText());
        Assert.Equal(ModelDecision.Deny, written.Enforcement.DefaultDecision);
        Assert.Equal(5, written.Rules.Count);
        Assert.All(written.Rules, r => Assert.True(AutoElevateUpdatesPolicyService.IsManagedRuleId(r.Id)));
    }

    [Fact]
    public async Task EnableAsync_UpsertsManagedRulesAndPreservesExistingRulesIdempotently()
    {
        PolicyRule userRule = BuildUserRule("it.deny-custom-pkg", ModelDecision.Deny, priority: 10);
        PolicyRule staleManagedRule = new()
        {
            Id = AutoElevateUpdatesPolicyService.WinGetRuleId,
            Enabled = false,
            Priority = 500,
            Decision = ModelDecision.Allow,
            Match = new PolicyMatch
            {
                Operations = [ModelOperation.Update],
                Managers = [ModelManagerName.Winget],
            },
            Constraints = AutoElevateUpdatesPolicyService.CreateStrictConstraints(),
        };
        PolicyDocument activePolicy = BuildActivePolicy(userRule, staleManagedRule);
        var management = new StubManagementService(BuildActiveSnapshot(activePolicy, "token-active"));
        var elevator = new RecordingPolicyWriteElevator(PolicyElevationOutcome.Replaced);
        var service = CreateService(management, elevator);

        AutoElevateUpdatesPolicyWriteResult result = await service.EnableAsync(CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.True(result.PolicyChanged);
        PolicyElevationWriteRequest write = Assert.Single(elevator.Requests);
        Assert.Equal(PolicyElevationOperation.Update, write.Operation);
        Assert.Equal("token-active", write.ExpectedStoreToken);

        PolicyDraftDocument written = PolicyDraftDocument.ParseJson(write.Draft.GetRawText());
        Assert.Equal(6, written.Rules.Count);
        PolicyRule preserved = Assert.Single(written.Rules, r => r.Id == "it.deny-custom-pkg");
        Assert.Equal(ModelDecision.Deny, preserved.Decision);
        Assert.Equal(10u, preserved.Priority);
        Assert.Equal(5, written.Rules.Count(r => AutoElevateUpdatesPolicyService.IsManagedRuleId(r.Id)));
        PolicyRule replacedWinGet = Assert.Single(written.Rules, r => r.Id == AutoElevateUpdatesPolicyService.WinGetRuleId);
        Assert.True(replacedWinGet.Enabled);
        Assert.Equal(1000u, replacedWinGet.Priority);
    }

    [Fact]
    public async Task EnableAsync_NoOpsWithoutUacWhenCanonicalRulesAreAlreadyActive()
    {
        PolicyDocument activePolicy = BuildActivePolicy(
            [.. AutoElevateUpdatesPolicyService.CreateCanonicalRules()]);
        var management = new StubManagementService(BuildActiveSnapshot(activePolicy, "token-1"));
        var elevator = new RecordingPolicyWriteElevator(PolicyElevationOutcome.Replaced);
        var service = CreateService(management, elevator);

        AutoElevateUpdatesPolicyWriteResult result = await service.EnableAsync(CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.False(result.PolicyChanged);
        Assert.Equal(0, management.ValidateCalls);
        Assert.Empty(elevator.Requests);
    }

    [Fact]
    public async Task DisableAsync_RemovesOnlyManagedRulesAndPreservesOtherRules()
    {
        PolicyRule userRule = BuildUserRule("it.allow-internal", ModelDecision.Allow, priority: 50);
        PolicyDocument activePolicy = BuildActivePolicy(
            [userRule, .. AutoElevateUpdatesPolicyService.CreateCanonicalRules()]);
        var management = new StubManagementService(BuildActiveSnapshot(activePolicy, "token-2"));
        var elevator = new RecordingPolicyWriteElevator(PolicyElevationOutcome.Replaced);
        var service = CreateService(management, elevator);

        AutoElevateUpdatesPolicyWriteResult result = await service.DisableAsync(CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.True(result.PolicyChanged);
        PolicyElevationWriteRequest write = Assert.Single(elevator.Requests);
        Assert.Equal(PolicyElevationOperation.Update, write.Operation);

        PolicyDraftDocument written = PolicyDraftDocument.ParseJson(write.Draft.GetRawText());
        PolicyRule remaining = Assert.Single(written.Rules);
        Assert.Equal("it.allow-internal", remaining.Id);
        Assert.Equal(50u, remaining.Priority);
    }

    [Fact]
    public async Task DisableAsync_NoOpsWhenNoManagedRulesPresent()
    {
        PolicyDocument activePolicy = BuildActivePolicy(BuildUserRule("it.only-rule", ModelDecision.Deny, 10));
        var management = new StubManagementService(BuildActiveSnapshot(activePolicy, "token-3"));
        var elevator = new RecordingPolicyWriteElevator(PolicyElevationOutcome.Replaced);
        var service = CreateService(management, elevator);

        AutoElevateUpdatesPolicyWriteResult result = await service.DisableAsync(CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.False(result.PolicyChanged);
        Assert.Empty(elevator.Requests);
    }

    [Fact]
    public async Task EnableAsync_MapsUacCancelToUserCanceled()
    {
        var management = new StubManagementService(BuildMissingSnapshot("token-missing"));
        var elevator = new RecordingPolicyWriteElevator(PolicyElevationOutcome.UserDeclinedElevation);
        var service = CreateService(management, elevator);

        AutoElevateUpdatesPolicyWriteResult result = await service.EnableAsync(CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(AutoElevateUpdatesPolicyWriteStatus.UserCanceled, result.Status);
    }

    [Fact]
    public async Task EnableAsync_MapsStaleStoreTokenToStaleConflict()
    {
        var management = new StubManagementService(BuildMissingSnapshot("token-old"));
        var elevator = new RecordingPolicyWriteElevator(
            PolicyElevationOutcome.BrokerRejected,
            brokerErrorCode: ErrorCode.StalePolicyStoreToken.ToString());
        var service = CreateService(management, elevator);

        AutoElevateUpdatesPolicyWriteResult result = await service.EnableAsync(CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(AutoElevateUpdatesPolicyWriteStatus.StaleConflict, result.Status);
    }

    [Fact]
    public async Task InspectAndEnable_HandleReadOnlyPolicyWithAndWithoutUpdateRules()
    {
        PolicyDocument withRules = BuildActivePolicy(
            [.. AutoElevateUpdatesPolicyService.CreateCanonicalRules()]);
        var managementWithRules = new StubManagementService(
            BuildActiveSnapshot(withRules, "token-ro-1", PolicyWriteCapability.ReadOnly, PolicyReadOnlyReason.InsufficientPermissions));
        var elevator = new RecordingPolicyWriteElevator(PolicyElevationOutcome.Replaced);
        var serviceWithRules = CreateService(managementWithRules, elevator);

        AutoElevateUpdatesPolicyInspection inspectionWithRules = await serviceWithRules.InspectAsync(CancellationToken.None);
        Assert.Equal(AutoElevateUpdatesPolicyState.ReadOnlyPolicy, inspectionWithRules.State);
        Assert.False(inspectionWithRules.CanWritePolicy);
        Assert.True(inspectionWithRules.HasElevatedUpdateRules);

        AutoElevateUpdatesPolicyWriteResult enableWithRules = await serviceWithRules.EnableAsync(CancellationToken.None);
        Assert.Equal(AutoElevateUpdatesPolicyWriteStatus.ReadOnlyPolicy, enableWithRules.Status);
        Assert.True(enableWithRules.HasElevatedUpdateRules);
        Assert.Empty(elevator.Requests);

        PolicyDocument withoutRules = BuildActivePolicy(BuildUserRule("it.deny-all", ModelDecision.Deny, 1));
        var managementWithoutRules = new StubManagementService(
            BuildActiveSnapshot(withoutRules, "token-ro-2", PolicyWriteCapability.ReadOnly, PolicyReadOnlyReason.ManagementDisabled));
        var serviceWithoutRules = CreateService(managementWithoutRules, elevator);

        AutoElevateUpdatesPolicyInspection inspectionWithoutRules = await serviceWithoutRules.InspectAsync(CancellationToken.None);
        Assert.Equal(AutoElevateUpdatesPolicyState.ReadOnlyPolicy, inspectionWithoutRules.State);
        Assert.False(inspectionWithoutRules.CanWritePolicy);
        Assert.False(inspectionWithoutRules.HasElevatedUpdateRules);
    }

    [Fact]
    public async Task InspectAsync_ClassifiesPartialUnavailableInvalidAndIneligibleStates()
    {
        PolicyRule partialRule = AutoElevateUpdatesPolicyService.CreateCanonicalRules()[0];
        var partialService = CreateService(
            new StubManagementService(BuildActiveSnapshot(BuildActivePolicy(partialRule), "t-1")),
            new RecordingPolicyWriteElevator(PolicyElevationOutcome.Replaced));
        Assert.Equal(
            AutoElevateUpdatesPolicyState.PartiallyEnabledInPolicy,
            (await partialService.InspectAsync(CancellationToken.None)).State);

        var unavailableService = CreateService(
            new StubManagementService(new BrokerPolicyManagementResult(BrokerPolicyManagementStatus.BrokerNotRunning)),
            new RecordingPolicyWriteElevator(PolicyElevationOutcome.Replaced));
        Assert.Equal(
            AutoElevateUpdatesPolicyState.AgentUnavailable,
            (await unavailableService.InspectAsync(CancellationToken.None)).State);

        var unsupportedService = CreateService(
            new StubManagementService(new BrokerPolicyManagementResult(BrokerPolicyManagementStatus.Unsupported)),
            new RecordingPolicyWriteElevator(PolicyElevationOutcome.Replaced));
        Assert.Equal(
            AutoElevateUpdatesPolicyState.UnsupportedAgent,
            (await unsupportedService.InspectAsync(CancellationToken.None)).State);

        var invalidSnapshot = new PolicyManagementSnapshot
        {
            State = PolicyManagementState.Invalid,
            ConfiguredPath = "C:\\ProgramData\\Devolutions\\Agent\\policy.json",
            StoreToken = "token-invalid",
            Source = PolicyConfigurationSource.DefaultPath,
            WriteCapability = PolicyWriteCapability.Writable,
        };
        var invalidService = CreateService(
            new StubManagementService(new BrokerPolicyManagementResult(BrokerPolicyManagementStatus.Retrieved, invalidSnapshot)),
            new RecordingPolicyWriteElevator(PolicyElevationOutcome.Replaced));
        Assert.Equal(
            AutoElevateUpdatesPolicyState.InvalidPolicy,
            (await invalidService.InspectAsync(CancellationToken.None)).State);

        var ineligibleService = CreateService(
            new StubManagementService(BuildMissingSnapshot("t-2")),
            new RecordingPolicyWriteElevator(PolicyElevationOutcome.Replaced),
            eligibility: PolicyWriteElevationEligibilityStatus.ProtectedInstallRequired);
        AutoElevateUpdatesPolicyInspection ineligible = await ineligibleService.InspectAsync(CancellationToken.None);
        Assert.Equal(AutoElevateUpdatesPolicyState.WriteIneligible, ineligible.State);
        Assert.False(ineligible.CanWritePolicy);
    }

    private static AutoElevateUpdatesPolicyService CreateService(
        StubManagementService management,
        RecordingPolicyWriteElevator elevator,
        PolicyWriteElevationEligibilityStatus eligibility = PolicyWriteElevationEligibilityStatus.Eligible) =>
        new(
            management,
            elevator,
            new StubEligibility(eligibility),
            isWindows: () => true);

    private static PolicyRule BuildUserRule(string id, ModelDecision decision, uint priority) => new()
    {
        Id = id,
        Enabled = true,
        Priority = priority,
        Decision = decision,
        Reason = "IT rule",
        Match = new PolicyMatch
        {
            Operations = [ModelOperation.Install],
            Managers = [ModelManagerName.Winget],
        },
        Constraints = decision == ModelDecision.Allow
            ? AutoElevateUpdatesPolicyService.CreateStrictConstraints()
            : null,
    };

    private static PolicyDocument BuildActivePolicy(params PolicyRule[] rules) => new()
    {
        PolicyFormatVersion = PolicyFormatVersion.Current,
        Metadata = new PolicyMetadata
        {
            Id = "contoso-policy",
            Publisher = "Contoso",
            Revision = 1,
            PublishedAt = DateTimeOffset.Parse("2026-11-01T00:00:00Z"),
        },
        Enforcement = new PolicyEnforcement
        {
            DefaultDecision = ModelDecision.Deny,
            AuditMode = false,
        },
        Rules = [.. rules],
    };

    private static BrokerPolicyManagementResult BuildActiveSnapshot(
        PolicyDocument policy,
        string storeToken,
        PolicyWriteCapability writeCapability = PolicyWriteCapability.Writable,
        PolicyReadOnlyReason? readOnlyReason = null) =>
        new(
            BrokerPolicyManagementStatus.Retrieved,
            new PolicyManagementSnapshot
            {
                State = PolicyManagementState.Active,
                ConfiguredPath = "C:\\ProgramData\\Devolutions\\Agent\\policy.json",
                StoreToken = storeToken,
                Source = PolicyConfigurationSource.DefaultPath,
                WriteCapability = writeCapability,
                ReadOnlyReason = readOnlyReason,
                Policy = policy,
            });

    private static BrokerPolicyManagementResult BuildMissingSnapshot(string storeToken) =>
        new(
            BrokerPolicyManagementStatus.Retrieved,
            new PolicyManagementSnapshot
            {
                State = PolicyManagementState.Missing,
                ConfiguredPath = "C:\\ProgramData\\Devolutions\\Agent\\policy.json",
                StoreToken = storeToken,
                Source = PolicyConfigurationSource.DefaultPath,
                WriteCapability = PolicyWriteCapability.Writable,
            });

    private sealed class StubManagementService(BrokerPolicyManagementResult managementResult)
        : IBrokerPolicyManagementService
    {
        public int ValidateCalls { get; private set; }

        public Task<BrokerPolicyManagementResult> GetManagementAsync(CancellationToken cancellationToken) =>
            Task.FromResult(managementResult);

        public Task<BrokerPolicyValidationOutcome> ValidateAsync(JsonElement draft, CancellationToken cancellationToken)
        {
            ValidateCalls++;
            PolicyDraftDocument canonical = PolicyDraftDocument.ParseJson(draft.GetRawText());
            return Task.FromResult(new BrokerPolicyValidationOutcome(
                BrokerPolicyValidationStatus.Completed,
                new PolicyValidationResult
                {
                    IsValid = true,
                    CanonicalDraft = canonical,
                    ValidationReceipt = "receipt-valid",
                    Findings = [],
                }));
        }
    }

    private sealed class RecordingPolicyWriteElevator(
        PolicyElevationOutcome outcome,
        string? brokerErrorCode = null)
        : IPolicyWriteElevator
    {
        public List<PolicyElevationWriteRequest> Requests { get; } = [];

        public Task<PolicyElevationResult> ReplacePolicyAsync(
            PolicyElevationWriteRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new PolicyElevationResult(
                outcome,
                request,
                BrokerErrorCode: brokerErrorCode,
                CommittedStoreToken: outcome == PolicyElevationOutcome.Replaced ? "token-committed" : null));
        }
    }

    private sealed class StubEligibility(PolicyWriteElevationEligibilityStatus status)
        : IPolicyWriteElevationEligibility
    {
        public Task<PolicyWriteElevationEligibility> EvaluateAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new PolicyWriteElevationEligibility(status));
    }
}
