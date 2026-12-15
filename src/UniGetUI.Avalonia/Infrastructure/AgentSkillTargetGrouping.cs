using Devolutions.AgentSkills;
using UniGetUI.Core.Tools;

namespace UniGetUI.Avalonia.Infrastructure;

internal sealed record AgentSkillTargetGroup(
    string Id,
    IReadOnlyList<string> AgentIds,
    IReadOnlyList<string> MatchedAgentIds,
    string DisplayName,
    string PathLabel,
    string Subtitle,
    bool IsShared,
    bool IsDetected)
{
    public string DetectionLabel => IsShared
        ? CoreTools.Translate("Uses the shared skills folder")
        : IsDetected
            ? CoreTools.Translate("Detected on this device")
            : CoreTools.Translate("Not detected on this device");
}

internal static class AgentSkillTargetGrouping
{
    public static IReadOnlyList<AgentSkillTargetGroup> BuildGroups(
        IReadOnlyList<AgentInfo> agents,
        string? userProfile = null)
    {
        List<AgentInfo> withPath = [.. agents.Where(agent => !string.IsNullOrWhiteSpace(agent.GlobalSkillsDirectory))];
        if (withPath.Count == 0)
            return [];

        List<AgentSkillTargetGroup> groups = [];
        HashSet<string> sharedKeys = new(StringComparer.OrdinalIgnoreCase);

        List<AgentInfo> universal = [.. withPath.Where(agent => agent.IsUniversal)];
        if (universal.Count > 0)
        {
            string home = (userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).Trim();
            string canonicalSharedPath = home.Length > 0
                ? Path.Combine(home, ".agents", "skills")
                : universal[0].GlobalSkillsDirectory!;
            sharedKeys.Add(NormalizeDirectoryKey(canonicalSharedPath));

            List<AgentInfo> sharedMembers =
            [
                .. withPath
                    .Where(agent => agent.IsUniversal || sharedKeys.Contains(NormalizeDirectoryKey(agent.GlobalSkillsDirectory!)))
                    .OrderByDescending(agent => agent.IsDetected)
                    .ThenBy(agent => agent.DisplayName, StringComparer.OrdinalIgnoreCase),
            ];

            string[] sharedIds = [.. sharedMembers.Select(agent => agent.Id).Distinct(StringComparer.OrdinalIgnoreCase)];
            string canonicalId = sharedIds.FirstOrDefault(id => id.Equals("universal", StringComparison.OrdinalIgnoreCase))
                ?? sharedIds[0];
            groups.Add(new AgentSkillTargetGroup(
                Id: canonicalId,
                AgentIds: [canonicalId],
                MatchedAgentIds: sharedIds,
                DisplayName: CoreTools.Translate("Shared agent skills folder"),
                PathLabel: FormatSkillsDirectory(canonicalSharedPath, userProfile),
                Subtitle: FormatUsedBySubtitle(sharedMembers),
                IsShared: true,
                IsDetected: sharedMembers.Any(agent => agent.IsDetected)));
        }

        List<AgentSkillTargetGroup> toolSpecific = [];
        foreach (IGrouping<string, AgentInfo> byDirectory in withPath
                     .Where(agent => !agent.IsUniversal && !sharedKeys.Contains(NormalizeDirectoryKey(agent.GlobalSkillsDirectory!)))
                     .GroupBy(agent => NormalizeDirectoryKey(agent.GlobalSkillsDirectory!), StringComparer.OrdinalIgnoreCase))
        {
            List<AgentInfo> members =
            [
                .. byDirectory
                    .OrderByDescending(agent => agent.IsDetected)
                    .ThenBy(agent => agent.DisplayName, StringComparer.OrdinalIgnoreCase),
            ];

            string[] ids = [.. members.Select(agent => agent.Id).Distinct(StringComparer.OrdinalIgnoreCase)];
            string displayName = members.Count switch
            {
                1 => members[0].DisplayName,
                <= 3 => string.Join(" / ", members.Select(agent => agent.DisplayName)),
                _ => CoreTools.Translate("{0} + {1} others", members[0].DisplayName, members.Count - 1),
            };
            string subtitle = members.Count > 3 ? FormatUsedBySubtitle(members) : "";

            toolSpecific.Add(new AgentSkillTargetGroup(
                Id: ids[0],
                AgentIds: ids,
                MatchedAgentIds: ids,
                DisplayName: displayName,
                PathLabel: FormatSkillsDirectory(members[0].GlobalSkillsDirectory!, userProfile),
                Subtitle: subtitle,
                IsShared: false,
                IsDetected: members.Any(agent => agent.IsDetected)));
        }

        groups.AddRange(toolSpecific
            .OrderByDescending(group => group.IsDetected)
            .ThenBy(group => group.DisplayName, StringComparer.OrdinalIgnoreCase));

        return groups;
    }

    public static string FormatSkillsDirectory(string? path, string? userProfile = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";

        string trimmed = TrimTrailingSeparators(path.Trim());
        string home = TrimTrailingSeparators(
            (userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).Trim());

        if (home.Length == 0)
            return trimmed;

        if (trimmed.Equals(home, StringComparison.OrdinalIgnoreCase))
            return "~";

        if (trimmed.Length > home.Length
            && trimmed.StartsWith(home, StringComparison.OrdinalIgnoreCase)
            && IsDirectorySeparator(trimmed[home.Length]))
        {
            return "~" + trimmed[home.Length..];
        }

        return trimmed;
    }

    internal static string NormalizeDirectoryKey(string path)
        => TrimTrailingSeparators(path.Trim()).Replace('\\', '/');

    private static string TrimTrailingSeparators(string path)
    {
        int end = path.Length;
        while (end > 1 && IsDirectorySeparator(path[end - 1]))
            end--;
        return end == path.Length ? path : path[..end];
    }

    private static bool IsDirectorySeparator(char c) => c is '/' or '\\';

    public static string FormatInstalledSummary(
        IReadOnlyList<string>? installedAgentIds,
        IReadOnlyList<AgentInfo> agents,
        string? userProfile = null)
    {
        List<string> labels = CollectInstalledLabels(installedAgentIds, agents, userProfile, detailed: false);
        if (labels.Count == 0)
            return "";
        if (labels.Count <= 3)
            return string.Join(", ", labels);
        return $"{string.Join(", ", labels.Take(2))} +{labels.Count - 2}";
    }

    public static string FormatInstalledDetails(
        IReadOnlyList<string>? installedAgentIds,
        IReadOnlyList<AgentInfo> agents,
        string? userProfile = null)
    {
        List<string> labels = CollectInstalledLabels(installedAgentIds, agents, userProfile, detailed: true);
        return string.Join(Environment.NewLine, labels);
    }

    private static List<string> CollectInstalledLabels(
        IReadOnlyList<string>? installedAgentIds,
        IReadOnlyList<AgentInfo> agents,
        string? userProfile,
        bool detailed)
    {
        if (installedAgentIds is not { Count: > 0 })
            return [];

        HashSet<string> installed = new(installedAgentIds, StringComparer.OrdinalIgnoreCase);
        HashSet<string> consumed = new(StringComparer.OrdinalIgnoreCase);
        List<string> labels = [];

        foreach (AgentSkillTargetGroup group in BuildGroups(agents, userProfile))
        {
            if (!group.MatchedAgentIds.Any(installed.Contains))
                continue;

            foreach (string id in group.MatchedAgentIds)
                consumed.Add(id);

            if (group.IsShared)
            {
                labels.Add(detailed
                    ? group.PathLabel.Length > 0 ? $"{group.DisplayName} ({group.PathLabel})" : group.DisplayName
                    : group.PathLabel.Length > 0 ? CoreTools.Translate("Shared ({0})", group.PathLabel) : CoreTools.Translate("Shared"));
            }
            else
            {
                labels.Add(detailed && group.PathLabel.Length > 0
                    ? $"{group.DisplayName} ({group.PathLabel})"
                    : group.DisplayName);
            }
        }

        foreach (string id in installedAgentIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!consumed.Contains(id))
                labels.Add(FallbackAgentName(id));
        }

        return labels;
    }

    private static string FallbackAgentName(string id) => id switch
    {
        "claude-code" => "Claude Code",
        "github-copilot" => "GitHub Copilot",
        "codex" => "Codex",
        "cursor" => "Cursor",
        _ => string.Join(' ', id.Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => char.ToUpperInvariant(word[0]) + word[1..])),
    };

    private static string FormatUsedBySubtitle(IReadOnlyList<AgentInfo> members)
    {
        List<string> names =
        [
            .. members
                .Where(agent => !agent.Id.Equals("universal", StringComparison.OrdinalIgnoreCase))
                .Select(agent => agent.DisplayName)
                .Distinct(StringComparer.OrdinalIgnoreCase),
        ];
        if (names.Count == 0)
            return "";

        if (names.Count <= 4)
            return CoreTools.Translate("Used by {0}", string.Join(", ", names));

        return CoreTools.Translate("Used by {0}, and {1} others", string.Join(", ", names.Take(3)), names.Count - 3);
    }
}
