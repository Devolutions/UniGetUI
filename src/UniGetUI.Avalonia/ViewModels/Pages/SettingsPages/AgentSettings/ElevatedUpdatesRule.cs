using Devolutions.Now.Policy.Model;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages.PolicyEditor;

namespace UniGetUI.Avalonia.ViewModels.Pages.SettingsPages.AgentSettings;

/// <summary>Whether the package broker policy lets updates run as administrator without a prompt.</summary>
public enum ElevatedUpdatesPolicyState
{
    /// <summary>No rule lets elevated updates through.</summary>
    NotAllowed,

    /// <summary>The rule UniGetUI manages (<see cref="ElevatedUpdatesRule.RuleId"/>) allows them.</summary>
    AllowedByUniGetUI,

    /// <summary>Another rule, written by an administrator, already allows every elevated update.</summary>
    AllowedByOtherRule,

    /// <summary>The policy allows every request that no rule denies.</summary>
    AllowedByDefault,
}

public sealed record ElevatedUpdatesInspection(ElevatedUpdatesPolicyState State, string? CoveringRuleId = null)
{
    public static ElevatedUpdatesInspection NotAllowed { get; } = new(ElevatedUpdatesPolicyState.NotAllowed);
}

/// <summary>
/// The one policy rule behind the "update installed apps without administrator prompts" setting.
/// The setting stores nothing of its own: it is on exactly when this rule is in the active policy
/// and enabled, so it can never disagree with the policy, and turning it off removes only this rule.
/// </summary>
public static class ElevatedUpdatesRule
{
    /// <summary>The identifier of the managed rule. It is how UniGetUI finds its own rule again.</summary>
    public const string RuleId = "unigetui-elevated-updates";

    /// <summary>The identifier of a policy UniGetUI creates when none exists yet.</summary>
    public const string NewPolicyId = "unigetui-local-policy";

    public const string NewPolicyPublisher = "UniGetUI";

    /// <summary>
    /// Builds the managed rule: it allows updates that run elevated, and only plain ones. Every
    /// constraint is off, because an Allow rule without constraints would also let an update
    /// through with custom installer arguments, pre/post commands or a custom install location,
    /// which an administrator-level process must not take from an unprompted request. The broker
    /// itself refuses an update of a package that is not already installed for the machine.
    /// </summary>
    public static PolicyEditorDraftRule Create() => new()
    {
        Id = RuleId,
        Enabled = true,
        Decision = Decision.Allow,
        Reason = "Updates of installed packages run without an administrator prompt. Managed by UniGetUI.",
        Match = new PolicyEditorDraftMatch
        {
            Operations = [Operation.Update],
            ExecutionElevation = [Elevation.Elevated],
        },
        Constraints = new PolicyEditorDraftConstraints(),
    };

    /// <summary>The policy UniGetUI writes when the Agent has none: deny by default, no rules.</summary>
    public static PolicyEditorDraftDocument CreatePolicy()
    {
        PolicyEditorDraftDocument draft = PolicyEditorTemplates.CreateNew(NewPolicyId, NewPolicyPublisher);
        draft.Metadata.Description = "Created by UniGetUI.";
        return draft;
    }

    /// <summary>Tells whether, and how, <paramref name="policy"/> allows elevated updates.</summary>
    public static ElevatedUpdatesInspection Inspect(PolicyEditorDraftDocument? policy)
    {
        if (policy is null)
            return ElevatedUpdatesInspection.NotAllowed;

        if (policy.Rules.Any(rule => rule.Enabled && IsManagedRule(rule)))
            return new(ElevatedUpdatesPolicyState.AllowedByUniGetUI, RuleId);

        if (policy.Rules.FirstOrDefault(rule => rule.Enabled && AllowsEveryPlainElevatedUpdate(rule)) is { } covering)
            return new(ElevatedUpdatesPolicyState.AllowedByOtherRule, covering.Id);

        if (policy.Enforcement.DefaultDecision == Decision.Allow)
            return new(ElevatedUpdatesPolicyState.AllowedByDefault);

        return ElevatedUpdatesInspection.NotAllowed;
    }

    /// <summary>
    /// Returns a copy of <paramref name="policy"/> with the managed rule present and enabled, after
    /// every other rule, so that a rule an administrator wrote is evaluated first: a Deny rule
    /// keeps winning over it. Rules are kept in evaluation order and serialized with priorities
    /// numbered by position (<see cref="PolicyEditorRawSyntax.ToCanonicalRaw"/>), as the policy
    /// editor saves them.
    /// </summary>
    public static PolicyEditorDraftDocument WithRule(PolicyEditorDraftDocument policy)
    {
        PolicyEditorDraftDocument updated = WithoutRule(policy);
        PolicyEditorDraftRule rule = Create();
        rule.Priority = (uint)updated.Rules.Count;
        updated.Rules.Add(rule);
        return updated;
    }

    /// <summary>Returns a copy of <paramref name="policy"/> without the managed rule.</summary>
    public static PolicyEditorDraftDocument WithoutRule(PolicyEditorDraftDocument policy)
    {
        PolicyEditorDraftDocument updated = policy.Clone();
        updated.Rules.RemoveAll(IsManagedRule);
        return updated;
    }

    /// <summary>Whether <paramref name="policy"/> contains any enabled Allow rule.</summary>
    public static bool HasEnabledAllowRule(PolicyEditorDraftDocument policy) =>
        policy.Rules.Any(rule => rule.Enabled && rule.Decision == Decision.Allow);

    private static bool IsManagedRule(PolicyEditorDraftRule rule) =>
        string.Equals(rule.Id, RuleId, StringComparison.Ordinal);

    /// <summary>
    /// Whether <paramref name="rule"/> allows a plain elevated update of any package from any
    /// source. A rule narrowed in any way (a manager, a source, a package, a version, a scope, an
    /// architecture, or a request characteristic a plain update does not have) does not count.
    /// </summary>
    private static bool AllowsEveryPlainElevatedUpdate(PolicyEditorDraftRule rule)
    {
        PolicyEditorDraftMatch match = rule.Match;
        return rule.Decision == Decision.Allow
            && (match.Operations.Count == 0 || match.Operations.Contains(Operation.Update))
            && (match.ExecutionElevation.Count == 0 || match.ExecutionElevation.Contains(Elevation.Elevated))
            && match.Managers.Count == 0
            && match.SourceNames.Count == 0
            && match.PackageIdentifierMode == PackageIdentifierMode.Omitted
            && match.VersionMode == PackageVersionMode.Omitted
            && match.Scopes.Count == 0
            && match.Architectures.Count == 0
            && match.Interactive != TriState.True
            && match.SkipHashCheck != TriState.True
            && match.PreRelease != TriState.True
            && match.HasCustomParameters != TriState.True
            && match.HasCustomInstallLocation != TriState.True
            && match.HasPrePostCommands != TriState.True
            && match.HasKillBeforeOperation != TriState.True
            && match.HasUninstallPrevious != TriState.True;
    }
}
