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

    /// <summary>An enabled Deny rule denies every elevated update, whatever allows them.</summary>
    BlockedByRule,
}

/// <param name="State">How the policy treats plain elevated updates.</param>
/// <param name="CoveringRuleId">The rule that decides them, when one does.</param>
/// <param name="AuditMode">
/// The policy is in audit mode: the Agent lets through requests it would deny, so delegating
/// to it allows far more than plain updates.
/// </param>
/// <param name="OutsideValidityWindow">
/// Today is outside the policy's validity dates: the Agent refuses every operation, whatever its
/// rules say, until the policy is valid again.
/// </param>
/// <param name="ManagedRuleEdited">
/// A rule carries the managed rule's id but no longer matches what UniGetUI writes: an
/// administrator changed it, so UniGetUI neither replaces nor removes it.
/// </param>
public sealed record ElevatedUpdatesInspection(
    ElevatedUpdatesPolicyState State,
    string? CoveringRuleId = null,
    bool AuditMode = false,
    bool OutsideValidityWindow = false,
    bool ManagedRuleEdited = false,
    bool ManagedRuleHidden = false)
{
    public static ElevatedUpdatesInspection NotAllowed { get; } = new(ElevatedUpdatesPolicyState.NotAllowed);
}

/// <summary>
/// The policy rule UniGetUI manages for the "update installed apps without administrator prompts"
/// setting, and the inspection of what else in the policy allows or blocks those updates. The
/// setting stores nothing of its own: whether it is on is <see cref="ElevatedUpdatesStatus.IsOn"/>,
/// read from the policy and delegation each time, and turning it off removes only this rule.
/// </summary>
public static class ElevatedUpdatesRule
{
    /// <summary>The identifier of the managed rule. It is how UniGetUI finds its own rule again.</summary>
    public const string RuleId = "unigetui-elevated-updates";

    /// <summary>The identifier of a policy UniGetUI creates when none exists yet.</summary>
    public const string NewPolicyId = "unigetui-local-policy";

    public const string NewPolicyPublisher = "UniGetUI";

    /// <summary>
    /// Builds the managed rule: it allows plain updates, elevated or not. A plain update has no
    /// custom installer arguments, pre/post commands, custom install location, skipped hash
    /// check, interactive or pre-release run, process to close or previous version to remove.
    /// The match excludes the rest, so such an update is left to the default decision (and so to
    /// the administrator prompt) instead of being denied by this rule; every constraint is off as
    /// well, as a second guard. Matching non-elevated updates too lets a manager that finds out
    /// partway that it needs elevation (Chocolatey, in a folder it can write, retries elevated after
    /// access denied) keep the
    /// Agent's route. The broker itself refuses an update of a package that is not installed.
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
            Interactive = TriState.False,
            SkipHashCheck = TriState.False,
            PreRelease = TriState.False,
            HasCustomParameters = TriState.False,
            HasCustomInstallLocation = TriState.False,
            HasPrePostCommands = TriState.False,
            HasKillBeforeOperation = TriState.False,
            HasUninstallPrevious = TriState.False,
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
    public static ElevatedUpdatesInspection Inspect(PolicyEditorDraftDocument? policy, DateTimeOffset? now = null)
    {
        if (policy is null)
            return ElevatedUpdatesInspection.NotAllowed;

        bool auditMode = policy.Enforcement.AuditMode is true;
        bool outsideValidity = IsOutsideValidityWindow(policy, now ?? DateTimeOffset.UtcNow);
        bool edited = policy.Rules.Any(rule => HasManagedId(rule) && !IsManagedRule(rule));

        // A Deny rule is not outranked by an Allow rule, whatever their order. One limited to
        // standard requests counts too: Chocolatey's update, in a folder it can write, starts unelevated, and never reaches
        // its elevated retry when that first request is denied.
        if (policy.Rules.FirstOrDefault(rule =>
                rule.Enabled && rule.Decision == Decision.Deny
                && (CoversEveryPlainUpdate(rule.Match, Elevation.Elevated) || CoversEveryPlainUpdate(rule.Match, Elevation.Standard))) is { } denying)
        {
            // The managed rule, enabled and as UniGetUI writes it, lets the updates through again
            // once the Deny rule is gone.
            bool hidden = policy.Rules.Any(rule => rule.Enabled && IsManagedRule(rule));
            return new(ElevatedUpdatesPolicyState.BlockedByRule, denying.Id, auditMode, outsideValidity, edited, hidden);
        }

        // Looked at before the managed rule: removing that one would not turn these updates off.
        // A managed rule an administrator edited is theirs, and counts here.
        if (policy.Rules.FirstOrDefault(rule =>
                rule.Enabled && !IsManagedRule(rule) && AllowsEveryPlainUpdate(rule)) is { } covering)
            return new(ElevatedUpdatesPolicyState.AllowedByOtherRule, covering.Id, auditMode, outsideValidity, edited);

        // Two rules may share the work, one for standard requests and one for elevated ones.
        List<PolicyEditorDraftRule> otherAllows = [.. policy.Rules.Where(rule =>
            rule.Enabled && !IsManagedRule(rule) && rule.Decision == Decision.Allow)];
        if (otherAllows.FirstOrDefault(rule => CoversEveryPlainUpdate(rule.Match, Elevation.Elevated)) is { } elevatedAllow
            && otherAllows.Any(rule => CoversEveryPlainUpdate(rule.Match, Elevation.Standard)))
            return new(ElevatedUpdatesPolicyState.AllowedByOtherRule, elevatedAllow.Id, auditMode, outsideValidity, edited);

        if (policy.Enforcement.DefaultDecision == Decision.Allow)
            return new(ElevatedUpdatesPolicyState.AllowedByDefault, null, auditMode, outsideValidity, edited);

        if (policy.Rules.Any(rule => rule.Enabled && IsManagedRule(rule)))
            return new(ElevatedUpdatesPolicyState.AllowedByUniGetUI, RuleId, auditMode, outsideValidity, edited);

        return new(ElevatedUpdatesPolicyState.NotAllowed, null, auditMode, outsideValidity, edited);
    }

    /// <summary>The same validity window the policy editor warns about, and the Agent enforces.</summary>
    private static bool IsOutsideValidityWindow(PolicyEditorDraftDocument policy, DateTimeOffset now) =>
        policy.Metadata.ValidFrom is { } from && now < from.ToUniversalTime()
        || policy.Metadata.ValidUntil is { } until && now > until.ToUniversalTime();

    /// <summary>
    /// Returns a copy of <paramref name="policy"/> with the managed rule present and enabled, after
    /// every other rule, so that a rule an administrator wrote is evaluated first. Rules are kept
    /// in evaluation order and serialized with priorities numbered by position
    /// (<see cref="PolicyEditorRawSyntax.ToCanonicalRaw"/>), as the policy editor saves them.
    /// </summary>
    public static PolicyEditorDraftDocument WithRule(PolicyEditorDraftDocument policy)
    {
        PolicyEditorDraftDocument updated = WithoutRule(policy);
        PolicyEditorDraftRule rule = Create();
        rule.Priority = (uint)updated.Rules.Count;
        updated.Rules.Add(rule);
        return updated;
    }

    /// <summary>
    /// Returns a copy of <paramref name="policy"/> without the managed rule. A rule that carries its
    /// id but was edited is kept: what it allows is no longer only what UniGetUI wrote.
    /// </summary>
    public static PolicyEditorDraftDocument WithoutRule(PolicyEditorDraftDocument policy)
    {
        PolicyEditorDraftDocument updated = policy.Clone();
        updated.Rules.RemoveAll(IsManagedRule);
        return updated;
    }

    /// <summary>Whether <paramref name="policy"/> contains a rule with the managed rule's id, edited or not.</summary>
    public static bool HasRuleWithManagedId(PolicyEditorDraftDocument policy) => policy.Rules.Any(HasManagedId);

    /// <summary>Whether <paramref name="policy"/> contains the managed rule as UniGetUI writes it.</summary>
    public static bool HasManagedRule(PolicyEditorDraftDocument policy) => policy.Rules.Any(IsManagedRule);

    /// <summary>
    /// The versions enabled Deny rules limited to versions name, for updates: their exact
    /// versions, and their range's bounds (0.0.0 for a range open below). A request that names
    /// no version matches none of these rules, so a future update, whose version is unknown, is
    /// asked about with each of them.
    /// </summary>
    /// <param name="managerName">The package's manager: a rule naming other managers only is left out.</param>
    /// <param name="packageId">The package's identifier: a rule naming other exact identifiers only is left out.</param>
    /// <param name="updatedTo">The version the update installed: a future update installs a newer one.</param>
    /// <param name="compareVersions">
    /// The manager's comparison, which leaves out exact versions it finds no newer than
    /// <paramref name="updatedTo"/>; one it cannot compare is kept. A range is left out only when
    /// its upper bound's numbers are below those of <paramref name="updatedTo"/>, which the
    /// manager agrees with: the policy orders a range as semantic versions, under which a later
    /// revision or pre-release of the same numbers (1.0.0-2 after 1.0.0-1) may still fall in it.
    /// </param>
    public static IReadOnlyList<string> VersionsDenyRulesName(
        PolicyEditorDraftDocument? policy, string? managerName = null, string? packageId = null,
        string? updatedTo = null, Func<string, string, int?>? compareVersions = null)
    {
        if (policy is null)
            return [];

        // The draft's managers are the policy model's, the broker's the API's: they share their names.
        string? manager = UniGetUI.PackageEngine.AgentBroker.BrokerRequestBuilder.TryMapManagerName(managerName ?? "", out Devolutions.Now.Policy.Api.ManagerName mapped)
            ? mapped.ToString()
            : null;
        var versions = new List<string>();
        foreach (PolicyEditorDraftRule rule in policy.Rules)
        {
            if (!rule.Enabled || rule.Decision != Decision.Deny
                || (rule.Match.Operations.Count > 0 && !rule.Match.Operations.Contains(Operation.Update)))
                continue;
            if (managerName is not null && rule.Match.Managers.Count > 0
                && !rule.Match.Managers.Any(named => string.Equals(named.ToString(), manager, StringComparison.Ordinal)))
                continue;
            if (packageId is not null && rule.Match.PackageIdentifierMode == PackageIdentifierMode.Exact
                && !rule.Match.ExactPackageIdentifiers.Contains(packageId, StringComparer.OrdinalIgnoreCase))
                continue;

            switch (rule.Match.VersionMode)
            {
                case PackageVersionMode.Exact:
                    versions.AddRange(rule.Match.ExactVersions.Where(version =>
                        string.IsNullOrWhiteSpace(updatedTo) || compareVersions is null
                        || compareVersions(version, updatedTo) is not <= 0));
                    break;
                case PackageVersionMode.Range when rule.Match.VersionRange is { } range:
                    // A range whose numbers all end below the version just installed matches no
                    // later update, whatever revision or pre-release it carries.
                    if (!string.IsNullOrWhiteSpace(updatedTo) && compareVersions is not null
                        && !string.IsNullOrWhiteSpace(range.MaxVersion)
                        && compareVersions(range.MaxVersion, updatedTo) is < 0
                        && NumbersBelow(range.MaxVersion, updatedTo))
                        break;
                    versions.Add(string.IsNullOrWhiteSpace(range.MinVersion) ? "0.0.0" : range.MinVersion);
                    // A range that excludes pre-releases does not match its pre-release lower
                    // bound, but does match that bound's release (2.0.0 for 2.0.0-beta).
                    if (!range.IncludePrerelease && ReleaseOf(range.MinVersion) is { } release)
                        versions.Add(release);
                    if (!string.IsNullOrWhiteSpace(range.MaxVersion))
                        versions.Add(range.MaxVersion);
                    break;
            }
        }
        return [.. versions.Where(version => !string.IsNullOrWhiteSpace(version)).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// Whether the dotted numbers that start <paramref name="version"/> (up to its first '-' or
    /// '+') are below those of <paramref name="other"/>, missing ones counting as zero; false when
    /// either does not start with such numbers alone.
    /// </summary>
    private static bool NumbersBelow(string version, string other)
    {
        if (NumbersOf(version) is not { } a || NumbersOf(other) is not { } b)
            return false;
        for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            long x = i < a.Length ? a[i] : 0, y = i < b.Length ? b[i] : 0;
            if (x != y)
                return x < y;
        }
        return false;

        static long[]? NumbersOf(string value)
        {
            int end = value.IndexOfAny(['-', '+']);
            string[] parts = (end < 0 ? value : value[..end]).Trim().Split('.');
            var numbers = new long[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i].Length is 0 || !parts[i].All(char.IsAsciiDigit)
                    || !long.TryParse(parts[i], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out numbers[i]))
                    return null;
            }
            return numbers;
        }
    }

    private static string? ReleaseOf(string? version)
    {
        int dash = version?.IndexOf('-') ?? -1;
        int build = version?.IndexOf('+') ?? -1;
        return dash > 0 && (build < 0 || dash < build) ? version![..dash] : null;
    }

    /// <summary>
    /// Whether <paramref name="policy"/> can allow any request: its default decision is Allow, or
    /// it contains an enabled Allow rule.
    /// </summary>
    public static bool CanAllowAnyRequest(PolicyEditorDraftDocument policy) =>
        policy.Enforcement.DefaultDecision == Decision.Allow
        || policy.Rules.Any(rule => rule.Enabled && rule.Decision == Decision.Allow);

    /// <summary>
    /// Whether delegating to the Agent still does something under <paramref name="policy"/>: it
    /// can allow a request, or an enabled Deny rule bans what UniGetUI would otherwise run itself.
    /// </summary>
    public static bool StillDecidesRequests(PolicyEditorDraftDocument policy) =>
        CanAllowAnyRequest(policy)
        || policy.Rules.Any(rule => rule.Enabled && rule.Decision == Decision.Deny);

    private static bool HasManagedId(PolicyEditorDraftRule rule) =>
        string.Equals(rule.Id, RuleId, StringComparison.Ordinal);

    /// <summary>
    /// Whether <paramref name="rule"/> is the managed rule as UniGetUI writes it, enabled or not:
    /// its id, decision, match and constraints block. Its priority and reason are not compared. A
    /// rule whose constraints block was removed was edited, even though every constraint UniGetUI
    /// writes is off.
    /// </summary>
    private static bool IsManagedRule(PolicyEditorDraftRule rule)
    {
        if (!HasManagedId(rule))
            return false;

        PolicyEditorDraftRule template = Create();
        return rule.Decision == template.Decision
            && SameMatch(rule.Match, template.Match)
            && rule.Constraints is { } constraints
            && SameConstraints(constraints, template.Constraints!);
    }

    private static bool SameSet<T>(IReadOnlyCollection<T> a, IReadOnlyCollection<T> b) =>
        a.Count == b.Count && a.ToHashSet().SetEquals(b);

    private static bool SameMatch(PolicyEditorDraftMatch a, PolicyEditorDraftMatch b) =>
        SameSet(a.Operations, b.Operations)
        && SameSet(a.Managers, b.Managers)
        && SameSet(a.SourceNames, b.SourceNames)
        && a.PackageIdentifierMode == b.PackageIdentifierMode
        && SameSet(a.ExactPackageIdentifiers, b.ExactPackageIdentifiers)
        && SameSet(a.PackageIdentifierPatterns, b.PackageIdentifierPatterns)
        && a.VersionMode == b.VersionMode
        && SameSet(a.ExactVersions, b.ExactVersions)
        && a.VersionRange is null == b.VersionRange is null
        && SameSet(a.Scopes, b.Scopes)
        && SameSet(a.Architectures, b.Architectures)
        && SameSet(a.ExecutionElevation, b.ExecutionElevation)
        && a.Interactive == b.Interactive
        && a.SkipHashCheck == b.SkipHashCheck
        && a.PreRelease == b.PreRelease
        && a.HasCustomParameters == b.HasCustomParameters
        && a.HasCustomInstallLocation == b.HasCustomInstallLocation
        && a.HasPrePostCommands == b.HasPrePostCommands
        && a.HasKillBeforeOperation == b.HasKillBeforeOperation
        && a.HasUninstallPrevious == b.HasUninstallPrevious;

    private static bool SameConstraints(PolicyEditorDraftConstraints a, PolicyEditorDraftConstraints b) =>
        a.AllowInteractive == b.AllowInteractive
        && a.AllowSkipHashCheck == b.AllowSkipHashCheck
        && a.AllowPreRelease == b.AllowPreRelease
        && a.AllowCustomInstallLocation == b.AllowCustomInstallLocation
        && SameSet(a.AllowedInstallLocationPatterns, b.AllowedInstallLocationPatterns)
        && a.AllowCustomParameters == b.AllowCustomParameters
        && SameSet(a.AllowedCustomParameters, b.AllowedCustomParameters)
        && SameSet(a.AllowedCustomParameterPatterns, b.AllowedCustomParameterPatterns)
        && SameSet(a.DeniedCustomParameters, b.DeniedCustomParameters)
        && a.AllowPrePostCommands == b.AllowPrePostCommands
        && a.AllowKillBeforeOperation == b.AllowKillBeforeOperation
        && a.AllowUninstallPrevious == b.AllowUninstallPrevious
        && a.AllowUpgrade == b.AllowUpgrade;

    /// <summary>
    /// Whether <paramref name="rule"/> allows every plain update, elevated or not, as the managed
    /// rule does. An Allow rule limited to elevated requests misses the first, unelevated request
    /// of a manager that elevates only after access is denied (Chocolatey): that request would go
    /// here, and its elevated retry with it.
    /// </summary>
    private static bool AllowsEveryPlainUpdate(PolicyEditorDraftRule rule) =>
        rule.Decision == Decision.Allow
        && CoversEveryPlainUpdate(rule.Match, Elevation.Elevated)
        && CoversEveryPlainUpdate(rule.Match, Elevation.Standard);

    /// <summary>
    /// Whether <paramref name="match"/> matches a plain update with <paramref name="elevation"/> of
    /// any package from any source. A match narrowed in any way (a manager, a source, a package, a version, a scope, an
    /// architecture, or a request characteristic a plain update does not have) does not count; a
    /// package pattern list that includes a universal pattern (<c>*</c>, <c>**</c>) narrows nothing.
    /// </summary>
    private static bool CoversEveryPlainUpdate(PolicyEditorDraftMatch match, Elevation elevation) =>
        (match.Operations.Count == 0 || match.Operations.Contains(Operation.Update))
        && (match.ExecutionElevation.Count == 0 || match.ExecutionElevation.Contains(elevation))
        && match.Managers.Count == 0
        && match.SourceNames.Count == 0
        && (match.PackageIdentifierMode == PackageIdentifierMode.Omitted
            || (match.PackageIdentifierMode == PackageIdentifierMode.Patterns
                && match.PackageIdentifierPatterns.Any(PolicyEditorAdvisories.IsUniversalPattern)))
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
