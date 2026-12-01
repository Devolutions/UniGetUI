using System.Text;
using System.Text.Json;
using Devolutions.Now.Policy.Api;
using Devolutions.Now.Policy.Model;
using UniGetUI.Core.Logging;
using UniGetUI.PackageEngine.AgentBroker.PolicyWriteElevation;
using ModelDecision = Devolutions.Now.Policy.Model.Decision;
using ModelElevation = Devolutions.Now.Policy.Model.Elevation;
using ModelManagerName = Devolutions.Now.Policy.Model.ManagerName;
using ModelOperation = Devolutions.Now.Policy.Model.Operation;
using ModelScope = Devolutions.Now.Policy.Model.Scope;

namespace UniGetUI.PackageEngine.AgentBroker.PolicyManagement;

public enum AutoElevateUpdatesPolicyState
{
    EnabledInPolicy,
    PartiallyEnabledInPolicy,
    DisabledInPolicy,
    PolicyMissing,
    ReadOnlyPolicy,
    InvalidPolicy,
    AgentUnavailable,
    UnsupportedAgent,
    WriteIneligible,
    UnsupportedPlatform,
}

public sealed record AutoElevateUpdatesPolicyInspection(
    AutoElevateUpdatesPolicyState State,
    bool CanWritePolicy,
    bool HasElevatedUpdateRules,
    PolicyReadOnlyReason? ReadOnlyReason = null,
    PolicyWriteElevationEligibilityStatus? EligibilityStatus = null,
    BrokerPolicyManagementStatus? ManagementStatus = null,
    string? ErrorMessage = null);

public enum AutoElevateUpdatesPolicyWriteStatus
{
    Succeeded,
    UserCanceled,
    StaleConflict,
    ReadOnlyPolicy,
    InvalidPolicy,
    AgentUnavailable,
    UnsupportedAgent,
    WriteIneligible,
    ValidationFailed,
    WriteFailed,
    WriteResultUnknown,
    UnsupportedPlatform,
}

public sealed record AutoElevateUpdatesPolicyWriteResult(
    AutoElevateUpdatesPolicyWriteStatus Status,
    bool PolicyChanged = false,
    bool HasElevatedUpdateRules = false,
    PolicyReadOnlyReason? ReadOnlyReason = null,
    PolicyWriteElevationEligibilityStatus? EligibilityStatus = null,
    string? ErrorMessage = null)
{
    public bool Succeeded => Status is AutoElevateUpdatesPolicyWriteStatus.Succeeded;
}

public interface IAutoElevateUpdatesPolicyService
{
    Task<AutoElevateUpdatesPolicyInspection> InspectAsync(CancellationToken cancellationToken);
    Task<AutoElevateUpdatesPolicyWriteResult> EnableAsync(CancellationToken cancellationToken);
    Task<AutoElevateUpdatesPolicyWriteResult> DisableAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Manages the canonical Devolutions Agent policy rules that allow elevated updates of
/// already-installed packages from trusted default sources while keeping installs, uninstalls,
/// and elevated custom arguments restricted.
/// </summary>
public sealed class AutoElevateUpdatesPolicyService : IAutoElevateUpdatesPolicyService
{
    public const string ManagedRuleIdPrefix = "unigetui.auto-elevate-updates.";
    public const string WinGetRuleId = ManagedRuleIdPrefix + "winget";
    public const string ChocolateyRuleId = ManagedRuleIdPrefix + "chocolatey";
    public const string PowerShellRuleId = ManagedRuleIdPrefix + "powershell";
    public const string PowerShell7RuleId = ManagedRuleIdPrefix + "powershell7";
    public const string DotNetRuleId = ManagedRuleIdPrefix + "dotnet";
    public const uint ManagedRulePriority = 1000;
    public const string DefaultNewPolicyId = "unigetui-auto-elevate-updates";
    public const string DefaultNewPolicyPublisher = "UniGetUI";

    private readonly IBrokerPolicyManagementService _managementService;
    private readonly IPolicyWriteElevator _writeElevator;
    private readonly IPolicyWriteElevationEligibility _writeElevationEligibility;
    private readonly Func<bool> _isWindows;

    public AutoElevateUpdatesPolicyService()
        : this(
            new BrokerPolicyManagementService(),
            CreateDefaultWriteElevator(),
            new PackagedPolicyWriteElevationEligibility(),
            OperatingSystem.IsWindows)
    {
    }

    public AutoElevateUpdatesPolicyService(
        IBrokerPolicyManagementService managementService,
        IPolicyWriteElevator writeElevator,
        IPolicyWriteElevationEligibility writeElevationEligibility,
        Func<bool>? isWindows = null)
    {
        _managementService = managementService ?? throw new ArgumentNullException(nameof(managementService));
        _writeElevator = writeElevator ?? throw new ArgumentNullException(nameof(writeElevator));
        _writeElevationEligibility = writeElevationEligibility ?? throw new ArgumentNullException(nameof(writeElevationEligibility));
        _isWindows = isWindows ?? OperatingSystem.IsWindows;
    }

    private static IPolicyWriteElevator CreateDefaultWriteElevator()
    {
#if WINDOWS
        return new WindowsPolicyWriteElevator();
#else
        return new UnsupportedPolicyWriteElevator();
#endif
    }

    public static bool IsManagedRuleId(string? id) =>
        !string.IsNullOrEmpty(id)
        && id.StartsWith(ManagedRuleIdPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Creates the four canonical Format 1.0.0 policy rules managed by UniGetUI's automatic
    /// update elevation setting.
    /// </summary>
    public static IReadOnlyList<PolicyRule> CreateCanonicalRules() =>
    [
        new PolicyRule
        {
            Id = WinGetRuleId,
            Enabled = true,
            Priority = ManagedRulePriority,
            Decision = ModelDecision.Allow,
            Reason = "Automatically elevate WinGet package updates through Devolutions Agent.",
            Match = new PolicyMatch
            {
                Operations = [ModelOperation.Update],
                Managers = [ModelManagerName.Winget],
                SourceNames = ["winget"],
                ExecutionElevation = [ModelElevation.Elevated],
            },
            Constraints = CreateStrictConstraints(),
        },
        new PolicyRule
        {
            Id = ChocolateyRuleId,
            Enabled = true,
            Priority = ManagedRulePriority,
            Decision = ModelDecision.Allow,
            Reason = "Automatically elevate Chocolatey package updates through Devolutions Agent.",
            Match = new PolicyMatch
            {
                Operations = [ModelOperation.Update],
                Managers = [ModelManagerName.Chocolatey],
                SourceNames = ["community", "chocolatey"],
                Scopes = [ModelScope.Machine],
                ExecutionElevation = [ModelElevation.Elevated],
            },
            Constraints = CreateStrictConstraints(),
        },
        new PolicyRule
        {
            Id = PowerShellRuleId,
            Enabled = true,
            Priority = ManagedRulePriority,
            Decision = ModelDecision.Allow,
            Reason = "Automatically elevate Windows PowerShell module updates through Devolutions Agent.",
            Match = new PolicyMatch
            {
                Operations = [ModelOperation.Update],
                Managers = [ModelManagerName.PowerShell],
                SourceNames = ["PSGallery"],
                Scopes = [ModelScope.Machine],
                ExecutionElevation = [ModelElevation.Elevated],
            },
            Constraints = CreateStrictConstraints(),
        },
        new PolicyRule
        {
            Id = PowerShell7RuleId,
            Enabled = true,
            Priority = ManagedRulePriority,
            Decision = ModelDecision.Allow,
            Reason = "Automatically elevate PowerShell 7 module updates through Devolutions Agent.",
            Match = new PolicyMatch
            {
                Operations = [ModelOperation.Update],
                Managers = [ModelManagerName.PowerShell7],
                SourceNames = ["PSGallery"],
                Scopes = [ModelScope.Machine],
                ExecutionElevation = [ModelElevation.Elevated],
            },
            Constraints = CreateStrictConstraints(),
        },
        new PolicyRule
        {
            Id = DotNetRuleId,
            Enabled = true,
            Priority = ManagedRulePriority,
            Decision = ModelDecision.Allow,
            Reason = "Automatically elevate .NET Tool updates through Devolutions Agent.",
            Match = new PolicyMatch
            {
                Operations = [ModelOperation.Update],
                Managers = [ModelManagerName.Dotnet],
                SourceNames = ["nuget.org"],
                ExecutionElevation = [ModelElevation.Elevated],
            },
            Constraints = CreateStrictConstraints(),
        },
    ];

    public static PolicyConstraints CreateStrictConstraints() => new()
    {
        AllowInteractive = false,
        AllowSkipHashCheck = false,
        AllowPreRelease = false,
        AllowCustomInstallLocation = false,
        AllowCustomParameters = false,
        AllowPrePostCommands = false,
        AllowKillBeforeOperation = false,
        AllowUninstallPrevious = false,
        AllowUpgrade = false,
    };

    public async Task<AutoElevateUpdatesPolicyInspection> InspectAsync(CancellationToken cancellationToken)
    {
        if (!_isWindows())
        {
            return new AutoElevateUpdatesPolicyInspection(
                AutoElevateUpdatesPolicyState.UnsupportedPlatform,
                CanWritePolicy: false,
                HasElevatedUpdateRules: false);
        }

        BrokerPolicyManagementResult management = await _managementService
            .GetManagementAsync(cancellationToken)
            .ConfigureAwait(false);
        if (management.Status != BrokerPolicyManagementStatus.Retrieved || management.Snapshot is null)
        {
            AutoElevateUpdatesPolicyState state = management.Status switch
            {
                BrokerPolicyManagementStatus.Unsupported => AutoElevateUpdatesPolicyState.UnsupportedAgent,
                BrokerPolicyManagementStatus.UnsupportedPlatform => AutoElevateUpdatesPolicyState.UnsupportedPlatform,
                _ => AutoElevateUpdatesPolicyState.AgentUnavailable,
            };
            return new AutoElevateUpdatesPolicyInspection(
                state,
                CanWritePolicy: false,
                HasElevatedUpdateRules: false,
                ManagementStatus: management.Status,
                ErrorMessage: management.ErrorMessage);
        }

        PolicyManagementSnapshot snapshot = management.Snapshot;
        if (snapshot.State == PolicyManagementState.Invalid)
        {
            return new AutoElevateUpdatesPolicyInspection(
                AutoElevateUpdatesPolicyState.InvalidPolicy,
                CanWritePolicy: false,
                HasElevatedUpdateRules: false,
                ManagementStatus: management.Status);
        }

        bool hasElevatedUpdateRules = snapshot.State == PolicyManagementState.Active
            && snapshot.Policy is not null
            && HasElevatedUpdateAllowRule(snapshot.Policy);

        if (snapshot.WriteCapability != PolicyWriteCapability.Writable)
        {
            return new AutoElevateUpdatesPolicyInspection(
                AutoElevateUpdatesPolicyState.ReadOnlyPolicy,
                CanWritePolicy: false,
                HasElevatedUpdateRules: hasElevatedUpdateRules,
                ReadOnlyReason: snapshot.ReadOnlyReason,
                ManagementStatus: management.Status);
        }

        PolicyWriteElevationEligibility eligibility = await _writeElevationEligibility
            .EvaluateAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!eligibility.IsEligible)
        {
            return new AutoElevateUpdatesPolicyInspection(
                AutoElevateUpdatesPolicyState.WriteIneligible,
                CanWritePolicy: false,
                HasElevatedUpdateRules: hasElevatedUpdateRules,
                EligibilityStatus: eligibility.Status,
                ManagementStatus: management.Status);
        }

        if (snapshot.State == PolicyManagementState.Missing)
        {
            return new AutoElevateUpdatesPolicyInspection(
                AutoElevateUpdatesPolicyState.PolicyMissing,
                CanWritePolicy: true,
                HasElevatedUpdateRules: false,
                ManagementStatus: management.Status);
        }

        PolicyDocument? policy = snapshot.Policy;
        if (policy is null)
        {
            return new AutoElevateUpdatesPolicyInspection(
                AutoElevateUpdatesPolicyState.AgentUnavailable,
                CanWritePolicy: false,
                HasElevatedUpdateRules: false,
                ManagementStatus: management.Status,
                ErrorMessage: "The active policy management snapshot did not include a policy document.");
        }

        AutoElevateUpdatesPolicyState ruleState = AreCanonicalRulesActive(policy)
            ? AutoElevateUpdatesPolicyState.EnabledInPolicy
            : HasAnyManagedRules(policy)
                ? AutoElevateUpdatesPolicyState.PartiallyEnabledInPolicy
                : AutoElevateUpdatesPolicyState.DisabledInPolicy;

        return new AutoElevateUpdatesPolicyInspection(
            ruleState,
            CanWritePolicy: true,
            HasElevatedUpdateRules: hasElevatedUpdateRules,
            ManagementStatus: management.Status);
    }

    public Task<AutoElevateUpdatesPolicyWriteResult> EnableAsync(CancellationToken cancellationToken) =>
        ApplyPolicyChangeAsync(enable: true, cancellationToken);

    public Task<AutoElevateUpdatesPolicyWriteResult> DisableAsync(CancellationToken cancellationToken) =>
        ApplyPolicyChangeAsync(enable: false, cancellationToken);

    private async Task<AutoElevateUpdatesPolicyWriteResult> ApplyPolicyChangeAsync(
        bool enable,
        CancellationToken cancellationToken)
    {
        if (!_isWindows())
        {
            return new AutoElevateUpdatesPolicyWriteResult(
                AutoElevateUpdatesPolicyWriteStatus.UnsupportedPlatform);
        }

        BrokerPolicyManagementResult management = await _managementService
            .GetManagementAsync(cancellationToken)
            .ConfigureAwait(false);
        if (management.Status != BrokerPolicyManagementStatus.Retrieved || management.Snapshot is null)
        {
            AutoElevateUpdatesPolicyWriteStatus failureStatus = management.Status switch
            {
                BrokerPolicyManagementStatus.Unsupported => AutoElevateUpdatesPolicyWriteStatus.UnsupportedAgent,
                BrokerPolicyManagementStatus.UnsupportedPlatform => AutoElevateUpdatesPolicyWriteStatus.UnsupportedPlatform,
                _ => AutoElevateUpdatesPolicyWriteStatus.AgentUnavailable,
            };
            return new AutoElevateUpdatesPolicyWriteResult(
                failureStatus,
                ErrorMessage: management.ErrorMessage);
        }

        PolicyManagementSnapshot snapshot = management.Snapshot;
        if (snapshot.State == PolicyManagementState.Invalid)
        {
            return new AutoElevateUpdatesPolicyWriteResult(
                AutoElevateUpdatesPolicyWriteStatus.InvalidPolicy);
        }

        bool hasElevatedUpdateRules = snapshot.State == PolicyManagementState.Active
            && snapshot.Policy is not null
            && HasElevatedUpdateAllowRule(snapshot.Policy);

        if (snapshot.WriteCapability != PolicyWriteCapability.Writable)
        {
            return new AutoElevateUpdatesPolicyWriteResult(
                AutoElevateUpdatesPolicyWriteStatus.ReadOnlyPolicy,
                HasElevatedUpdateRules: hasElevatedUpdateRules,
                ReadOnlyReason: snapshot.ReadOnlyReason);
        }

        PolicyWriteElevationEligibility eligibility = await _writeElevationEligibility
            .EvaluateAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!eligibility.IsEligible)
        {
            return new AutoElevateUpdatesPolicyWriteResult(
                AutoElevateUpdatesPolicyWriteStatus.WriteIneligible,
                HasElevatedUpdateRules: hasElevatedUpdateRules,
                EligibilityStatus: eligibility.Status);
        }

        PolicyDraftDocument draft;
        PolicyElevationOperation operation;

        if (enable)
        {
            if (snapshot.State == PolicyManagementState.Missing)
            {
                draft = BuildNewPolicyDraftWithManagedRules();
                operation = PolicyElevationOperation.Create;
            }
            else if (snapshot.Policy is { } activePolicy)
            {
                if (AreCanonicalRulesActive(activePolicy))
                {
                    return new AutoElevateUpdatesPolicyWriteResult(
                        AutoElevateUpdatesPolicyWriteStatus.Succeeded,
                        PolicyChanged: false,
                        HasElevatedUpdateRules: true);
                }

                draft = BuildDraftWithManagedRules(activePolicy);
                operation = PolicyElevationOperation.Update;
            }
            else
            {
                return new AutoElevateUpdatesPolicyWriteResult(
                    AutoElevateUpdatesPolicyWriteStatus.AgentUnavailable,
                    ErrorMessage: "The active policy management snapshot did not include a policy document.");
            }
        }
        else
        {
            if (snapshot.State == PolicyManagementState.Missing)
            {
                return new AutoElevateUpdatesPolicyWriteResult(
                    AutoElevateUpdatesPolicyWriteStatus.Succeeded,
                    PolicyChanged: false,
                    HasElevatedUpdateRules: false);
            }

            if (snapshot.Policy is not { } activePolicy)
            {
                return new AutoElevateUpdatesPolicyWriteResult(
                    AutoElevateUpdatesPolicyWriteStatus.AgentUnavailable,
                    ErrorMessage: "The active policy management snapshot did not include a policy document.");
            }

            if (!HasAnyManagedRules(activePolicy))
            {
                return new AutoElevateUpdatesPolicyWriteResult(
                    AutoElevateUpdatesPolicyWriteStatus.Succeeded,
                    PolicyChanged: false,
                    HasElevatedUpdateRules: hasElevatedUpdateRules);
            }

            draft = BuildDraftWithoutManagedRules(activePolicy);
            operation = PolicyElevationOperation.Update;
        }

        string serializedDraft = PolicySerializer.Serialize(draft);
        if (Encoding.UTF8.GetByteCount(serializedDraft) > BrokerPolicyManagementLimits.MaxRequestBodyBytes)
        {
            return new AutoElevateUpdatesPolicyWriteResult(
                AutoElevateUpdatesPolicyWriteStatus.ValidationFailed,
                ErrorMessage: "The updated policy draft exceeds the maximum size supported by Devolutions Agent.");
        }

        JsonElement draftElement = ParseToClonedElement(serializedDraft);
        BrokerPolicyValidationOutcome validation = await _managementService
            .ValidateAsync(draftElement, cancellationToken)
            .ConfigureAwait(false);
        if (validation.Status != BrokerPolicyValidationStatus.Completed)
        {
            AutoElevateUpdatesPolicyWriteStatus validationFailureStatus = validation.Status switch
            {
                BrokerPolicyValidationStatus.AgentUnavailable => AutoElevateUpdatesPolicyWriteStatus.AgentUnavailable,
                BrokerPolicyValidationStatus.Unsupported => AutoElevateUpdatesPolicyWriteStatus.UnsupportedAgent,
                BrokerPolicyValidationStatus.UnsupportedPlatform => AutoElevateUpdatesPolicyWriteStatus.UnsupportedPlatform,
                _ => AutoElevateUpdatesPolicyWriteStatus.ValidationFailed,
            };
            return new AutoElevateUpdatesPolicyWriteResult(
                validationFailureStatus,
                ErrorMessage: validation.ErrorMessage);
        }

        if (validation.Validation is not
            {
                IsValid: true,
                CanonicalDraft: { } canonicalDraft,
                ValidationReceipt: { Length: > 0 } receipt,
            })
        {
            string? firstFinding = validation.Diagnostics?.Findings.FirstOrDefault()?.Message;
            Logger.Warn($"[AgentBroker] Auto-elevate updates policy draft failed validation: {firstFinding ?? "unknown reason"}");
            return new AutoElevateUpdatesPolicyWriteResult(
                AutoElevateUpdatesPolicyWriteStatus.ValidationFailed,
                ErrorMessage: firstFinding ?? validation.ErrorMessage ?? "The policy draft failed validation.");
        }

        JsonElement canonicalElement = ParseToClonedElement(PolicySerializer.Serialize(canonicalDraft));
        var writeRequest = new PolicyElevationWriteRequest(
            canonicalElement,
            snapshot.StoreToken,
            receipt)
        {
            Operation = operation,
            ConflictHandling = PolicyElevationConflictHandling.Reject,
        };

        PolicyElevationResult elevationResult = await _writeElevator
            .ReplacePolicyAsync(writeRequest, cancellationToken)
            .ConfigureAwait(false);

        if (elevationResult.Outcome is PolicyElevationOutcome.Cancelled
            && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        return MapElevationResult(elevationResult, enable);
    }

    private static AutoElevateUpdatesPolicyWriteResult MapElevationResult(
        PolicyElevationResult result,
        bool enable)
    {
        if (result.Succeeded)
        {
            return new AutoElevateUpdatesPolicyWriteResult(
                AutoElevateUpdatesPolicyWriteStatus.Succeeded,
                PolicyChanged: true,
                HasElevatedUpdateRules: enable);
        }

        if (result.Outcome is PolicyElevationOutcome.UserDeclinedElevation or PolicyElevationOutcome.Cancelled)
        {
            return new AutoElevateUpdatesPolicyWriteResult(
                AutoElevateUpdatesPolicyWriteStatus.UserCanceled,
                ErrorMessage: result.ErrorMessage);
        }

        if (result.Outcome is PolicyElevationOutcome.BrokerRejected
            && string.Equals(
                result.BrokerErrorCode,
                ErrorCode.StalePolicyStoreToken.ToString(),
                StringComparison.Ordinal))
        {
            return new AutoElevateUpdatesPolicyWriteResult(
                AutoElevateUpdatesPolicyWriteStatus.StaleConflict,
                ErrorMessage: result.ErrorMessage);
        }

        AutoElevateUpdatesPolicyWriteStatus status = result.Outcome switch
        {
            PolicyElevationOutcome.BrokerUnavailable => AutoElevateUpdatesPolicyWriteStatus.AgentUnavailable,
            PolicyElevationOutcome.UnsupportedPlatform => AutoElevateUpdatesPolicyWriteStatus.UnsupportedPlatform,
            PolicyElevationOutcome.HelperUnavailable or PolicyElevationOutcome.HelperUntrusted =>
                AutoElevateUpdatesPolicyWriteStatus.WriteIneligible,
            PolicyElevationOutcome.WriteResultUnknown => AutoElevateUpdatesPolicyWriteStatus.WriteResultUnknown,
            _ => AutoElevateUpdatesPolicyWriteStatus.WriteFailed,
        };

        Logger.Warn(
            $"[AgentBroker] Auto-elevate updates policy write failed: outcome={result.Outcome}, "
            + $"brokerError={result.BrokerErrorCode ?? "none"}, message={result.ErrorMessage ?? "none"}");

        return new AutoElevateUpdatesPolicyWriteResult(
            status,
            ErrorMessage: result.ErrorMessage);
    }

    internal static PolicyDraftDocument BuildNewPolicyDraftWithManagedRules() => new()
    {
        PolicyFormatVersion = PolicyFormatVersion.Current,
        Metadata = new PolicyDraftMetadata
        {
            Id = DefaultNewPolicyId,
            Publisher = DefaultNewPolicyPublisher,
            Description = "Package broker policy managed by UniGetUI.",
        },
        Enforcement = new PolicyEnforcement
        {
            DefaultDecision = ModelDecision.Deny,
            AuditMode = false,
        },
        Rules = [.. CreateCanonicalRules()],
    };

    internal static PolicyDraftDocument BuildDraftWithManagedRules(PolicyDocument activePolicy)
    {
        ArgumentNullException.ThrowIfNull(activePolicy);
        List<PolicyRule> rules = activePolicy.Rules
            .Where(rule => !IsManagedRuleId(rule.Id))
            .Select(CloneRule)
            .ToList();
        rules.AddRange(CreateCanonicalRules());
        return CloneToDraftWithRules(activePolicy, rules);
    }

    internal static PolicyDraftDocument BuildDraftWithoutManagedRules(PolicyDocument activePolicy)
    {
        ArgumentNullException.ThrowIfNull(activePolicy);
        List<PolicyRule> rules = activePolicy.Rules
            .Where(rule => !IsManagedRuleId(rule.Id))
            .Select(CloneRule)
            .ToList();
        return CloneToDraftWithRules(activePolicy, rules);
    }

    internal static bool AreCanonicalRulesActive(PolicyDocument policy)
    {
        List<PolicyRule> managed = policy.Rules.Where(rule => IsManagedRuleId(rule.Id)).ToList();
        IReadOnlyList<PolicyRule> canonical = CreateCanonicalRules();
        if (managed.Count != canonical.Count)
        {
            return false;
        }

        foreach (PolicyRule expected in canonical)
        {
            PolicyRule? actual = managed.FirstOrDefault(
                rule => string.Equals(rule.Id, expected.Id, StringComparison.Ordinal));
            if (actual is null || !RuleMatchesCanonical(actual, expected))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool HasAnyManagedRules(PolicyDocument policy) =>
        policy.Rules.Any(rule => IsManagedRuleId(rule.Id));

    internal static bool HasElevatedUpdateAllowRule(PolicyDocument policy) =>
        policy.Rules.Any(rule =>
            rule.Enabled
            && rule.Decision == ModelDecision.Allow
            && (rule.Match.Operations.Count == 0
                || rule.Match.Operations.Contains(ModelOperation.Update))
            && (rule.Match.ExecutionElevation.Count == 0
                || rule.Match.ExecutionElevation.Contains(ModelElevation.Elevated)));

    private static bool RuleMatchesCanonical(PolicyRule actual, PolicyRule expected)
    {
        if (!actual.Enabled
            || actual.Priority != expected.Priority
            || actual.Decision != expected.Decision
            || actual.Constraints is null)
        {
            return false;
        }

        PolicyMatch a = actual.Match;
        PolicyMatch e = expected.Match;
        if (!SetEquals(a.Operations, e.Operations)
            || !SetEquals(a.Managers, e.Managers)
            || !StringSetEqualsIgnoreCase(a.SourceNames, e.SourceNames)
            || !SetEquals(a.Scopes, e.Scopes)
            || !SetEquals(a.ExecutionElevation, e.ExecutionElevation)
            || a.Architectures.Count > 0
            || a.PackageIdentifiers is not null
            || a.Version is not null
            || a.Interactive is not null
            || a.SkipHashCheck is not null
            || a.PreRelease is not null
            || a.HasCustomParameters is not null
            || a.HasCustomInstallLocation is not null
            || a.HasPrePostCommands is not null
            || a.HasKillBeforeOperation is not null
            || a.HasUninstallPrevious is not null)
        {
            return false;
        }

        PolicyConstraints c = actual.Constraints;
        return !c.AllowInteractive
            && !c.AllowSkipHashCheck
            && !c.AllowPreRelease
            && !c.AllowCustomInstallLocation
            && c.AllowedInstallLocationPatterns.Count == 0
            && !c.AllowCustomParameters
            && c.AllowedCustomParameters.Count == 0
            && c.AllowedCustomParameterPatterns.Count == 0
            && c.DeniedCustomParameters.Count == 0
            && !c.AllowPrePostCommands
            && !c.AllowKillBeforeOperation
            && !c.AllowUninstallPrevious
            && !c.AllowUpgrade;
    }

    private static bool SetEquals<T>(IReadOnlyCollection<T> left, IReadOnlyCollection<T> right)
        where T : notnull
    {
        var leftSet = new HashSet<T>(left);
        return leftSet.SetEquals(right);
    }

    private static bool StringSetEqualsIgnoreCase(
        IReadOnlyCollection<string> left,
        IReadOnlyCollection<string> right)
    {
        var leftSet = new HashSet<string>(left, StringComparer.OrdinalIgnoreCase);
        return leftSet.SetEquals(right);
    }

    private static JsonElement ParseToClonedElement(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static PolicyDraftDocument CloneToDraftWithRules(
        PolicyDocument activePolicy,
        List<PolicyRule> rules) => new()
        {
            PolicyFormatVersion = activePolicy.PolicyFormatVersion,
            Metadata = new PolicyDraftMetadata
            {
                Id = activePolicy.Metadata.Id,
                Publisher = activePolicy.Metadata.Publisher,
                ValidFrom = activePolicy.Metadata.ValidFrom,
                ValidUntil = activePolicy.Metadata.ValidUntil,
                Description = activePolicy.Metadata.Description,
                SupportUrl = activePolicy.Metadata.SupportUrl,
            },
            Enforcement = new PolicyEnforcement
            {
                DefaultDecision = activePolicy.Enforcement.DefaultDecision,
                AuditMode = activePolicy.Enforcement.AuditMode,
            },
            Rules = rules,
        };

    private static PolicyRule CloneRule(PolicyRule rule) => new()
    {
        Id = rule.Id,
        Enabled = rule.Enabled,
        Priority = rule.Priority,
        Decision = rule.Decision,
        Reason = rule.Reason,
        Match = CloneMatch(rule.Match),
        Constraints = rule.Constraints is null ? null : CloneConstraints(rule.Constraints),
    };

    private static PolicyMatch CloneMatch(PolicyMatch match) => new()
    {
        Operations = [.. match.Operations],
        Managers = [.. match.Managers],
        SourceNames = [.. match.SourceNames],
        PackageIdentifiers = ClonePackageIdentifiers(match.PackageIdentifiers),
        Version = CloneVersion(match.Version),
        Scopes = [.. match.Scopes],
        Architectures = [.. match.Architectures],
        ExecutionElevation = [.. match.ExecutionElevation],
        Interactive = match.Interactive,
        SkipHashCheck = match.SkipHashCheck,
        PreRelease = match.PreRelease,
        HasCustomParameters = match.HasCustomParameters,
        HasCustomInstallLocation = match.HasCustomInstallLocation,
        HasPrePostCommands = match.HasPrePostCommands,
        HasKillBeforeOperation = match.HasKillBeforeOperation,
        HasUninstallPrevious = match.HasUninstallPrevious,
    };

    private static PackageIdentifierCondition? ClonePackageIdentifiers(
        PackageIdentifierCondition? condition)
    {
        if (condition is null)
            return null;

        var clone = new PackageIdentifierCondition();
        if (condition.Patterns?.Count > 0)
            clone.UsePatterns([.. condition.Patterns]);
        else
            clone.UseExact([.. condition.Exact ?? []]);
        return clone;
    }

    private static VersionCondition? CloneVersion(VersionCondition? condition)
    {
        if (condition is null)
            return null;

        var clone = new VersionCondition();
        if (condition.Range is not null)
        {
            clone.UseRange(new VersionRange
            {
                MinVersion = condition.Range.MinVersion,
                MaxVersion = condition.Range.MaxVersion,
                IncludePrerelease = condition.Range.IncludePrerelease,
            });
        }
        else
        {
            clone.UseExact([.. condition.Exact ?? []]);
        }

        return clone;
    }

    private static PolicyConstraints CloneConstraints(PolicyConstraints constraints) => new()
    {
        AllowInteractive = constraints.AllowInteractive,
        AllowSkipHashCheck = constraints.AllowSkipHashCheck,
        AllowPreRelease = constraints.AllowPreRelease,
        AllowCustomInstallLocation = constraints.AllowCustomInstallLocation,
        AllowedInstallLocationPatterns = [.. constraints.AllowedInstallLocationPatterns],
        AllowCustomParameters = constraints.AllowCustomParameters,
        AllowedCustomParameters = [.. constraints.AllowedCustomParameters],
        AllowedCustomParameterPatterns = [.. constraints.AllowedCustomParameterPatterns],
        DeniedCustomParameters = [.. constraints.DeniedCustomParameters],
        AllowPrePostCommands = constraints.AllowPrePostCommands,
        AllowKillBeforeOperation = constraints.AllowKillBeforeOperation,
        AllowUninstallPrevious = constraints.AllowUninstallPrevious,
        AllowUpgrade = constraints.AllowUpgrade,
    };
}
