using System.Collections.ObjectModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Devolutions.AgentSkills;
using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.Avalonia.Views;
using UniGetUI.Core.Tools;
using UniGetUI.Extensions.AgentSkills;

namespace UniGetUI.Avalonia.Views.DialogPages;

public sealed partial class SkillInstallTarget : ObservableObject
{
    internal SkillInstallTarget(AgentSkillTargetGroup group, bool selected)
    {
        Id = group.Id;
        AgentIds = group.AgentIds;
        DisplayName = group.DisplayName;
        PathLabel = group.PathLabel;
        Subtitle = group.Subtitle;
        IsShared = group.IsShared;
        IsDetected = group.IsDetected;
        DetectionLabel = group.DetectionLabel;
        _isSelected = selected;
    }

    public SkillInstallTarget(AgentInfo agent, bool selected)
        : this(
            new AgentSkillTargetGroup(
                agent.Id,
                [agent.Id],
                [agent.Id],
                agent.DisplayName,
                AgentSkillTargetGrouping.FormatSkillsDirectory(agent.GlobalSkillsDirectory),
                "",
                agent.IsUniversal,
                agent.IsDetected),
            selected)
    {
    }

    public string Id { get; }
    public IReadOnlyList<string> AgentIds { get; }
    public string DisplayName { get; }
    public string PathLabel { get; }
    public bool HasPathLabel => PathLabel.Length > 0;
    public string Subtitle { get; }
    public bool HasSubtitle => Subtitle.Length > 0;
    public bool IsShared { get; }
    public bool IsDetected { get; }
    public string DetectionLabel { get; }

    [ObservableProperty]
    private bool _isSelected;
}

public sealed record AgentSkillsInstallSelection(IReadOnlyList<string> AgentIds, bool RememberAsDefault);

public partial class AgentSkillsInstallDialog : ImmersiveDialog
{
    public ObservableCollection<SkillInstallTarget> Targets { get; } = [];
    public ObservableCollection<SkillInstallTarget> PrimaryTargets { get; } = [];
    public ObservableCollection<SkillInstallTarget> DetectedTargets { get; } = [];
    public ObservableCollection<SkillInstallTarget> OtherTargets { get; } = [];
    public SkillInstallTarget? SharedTarget { get; }
    public bool HasSharedTarget => SharedTarget is not null;
    public bool HasDetectedTargets => DetectedTargets.Count > 0;
    public bool HasOtherTargets => OtherTargets.Count > 0;
    public bool ShowOtherTargets { get; set; }
    public string OtherTargetsHeader => CoreTools.Translate("Other tools ({0})", OtherTargets.Count);
    public IReadOnlyList<SkillItem> Skills { get; }
    public bool HasSkills => Skills.Count > 0;
    public string Summary { get; }
    public string DialogTitle { get; }
    public AgentSkillsInstallSelection? Selection { get; private set; }

    public AgentSkillsInstallDialog(IReadOnlyList<SkillItem> skills, IReadOnlyList<AgentInfo> agents,
        IReadOnlyList<string>? defaultTargets)
    {
        InitializeComponent();
        Skills = skills;
        DialogTitle = skills.Count == 1
            ? CoreTools.Translate("Install {0}", skills[0].Name)
            : CoreTools.Translate("Install {0} skills", skills.Count);
        Summary = skills.Count == 1
            ? CoreTools.Translate("Choose where to install {0}.", skills[0].Name)
            : CoreTools.Translate("Choose where to install these {0} skills.", skills.Count);
        HashSet<string>? savedDefaults = defaultTargets is { Count: > 0 }
            ? defaultTargets.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        foreach (AgentSkillTargetGroup group in AgentSkillTargetGrouping.BuildGroups(agents))
        {
            bool selected = savedDefaults is not null
                ? group.MatchedAgentIds.Any(savedDefaults.Contains)
                : group.IsShared || group.IsDetected;
            var target = new SkillInstallTarget(group, selected);
            Targets.Add(target);
            if (group.IsShared)
            {
                SharedTarget = target;
                PrimaryTargets.Add(target);
            }
            else if (group.IsDetected)
            {
                DetectedTargets.Add(target);
                PrimaryTargets.Add(target);
            }
            else
            {
                OtherTargets.Add(target);
            }
        }

        ShowOtherTargets = OtherTargets.Any(target => target.IsSelected) || PrimaryTargets.Count == 0;

        DataContext = this;
        InstallButton.Click += (_, _) => Confirm();
        CancelButton.Click += (_, _) => Close();
        Selection = null;
    }

    public static async Task<AgentSkillsInstallSelection?> ShowAsync(IReadOnlyList<SkillItem> skills,
        IReadOnlyList<AgentInfo> agents, IReadOnlyList<string>? defaultTargets)
    {
        if (MainWindow.Instance is not { } owner)
            throw new InvalidOperationException("The main window is not available to show the skill install confirmation.");

        var dialog = new AgentSkillsInstallDialog(skills, agents, defaultTargets);
        await dialog.ShowDialog(owner);
        return dialog.Selection;
    }

    private void Confirm()
    {
        string[] selected = Targets
            .Where(target => target.IsSelected)
            .SelectMany(target => target.AgentIds)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (selected.Length == 0)
        {
            TargetValidationText.IsVisible = true;
            TargetValidationText.BringIntoView();
            Dispatcher.UIThread.Post(() => TargetValidationText.Focus(), DispatcherPriority.Background);
            return;
        }

        Selection = new AgentSkillsInstallSelection(selected, RememberTargetsCheckBox.IsChecked == true);
        Close();
    }
}
