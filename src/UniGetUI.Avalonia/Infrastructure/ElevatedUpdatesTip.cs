using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Devolutions.Now.Policy.Api;
using UniGetUI.Avalonia.ViewModels;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages.AgentSettings;
using UniGetUI.Avalonia.ViewModels.Pages.SettingsPages.PolicyEditor;
using UniGetUI.Avalonia.Views;
using UniGetUI.Avalonia.Views.DialogPages;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.AgentBroker;
using UniGetUI.PackageEngine.AgentBroker.PolicyManagement;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageOperations;

namespace UniGetUI.Avalonia.Infrastructure;

/// <summary>
/// Once, after an update that needed administrator approval, offers to let the Devolutions Agent
/// run such updates without the prompt, when the Agent is there and the setting can be turned on.
/// </summary>
internal static class ElevatedUpdatesTip
{
    // Updates that succeeded while another one's check ran: one is checked at a time, so that an
    // update batch asks the Agent once, and the next one is checked when a check rejects only
    // the package it was about.
    private static readonly TipCandidates<TipCandidate> Candidates = new();

    /// <summary>
    /// An update that succeeded, with what its run left that a retry, or the run's end, changes
    /// afterwards, read when it succeeded: whether its manager had learned elevation (an update
    /// built for the Agent that ran here gives that back once it ends), which way it ran, whether
    /// it closed programs first, WinGet's local retries, and the options it ran with.
    /// </summary>
    internal sealed record TipCandidate(
        PackageOperation Operation,
        bool LearnedElevation,
        bool RanThroughAgent,
        bool RanElevated,
        bool ClosedProgramsFirst,
        bool RetriedAsOnlyHereCan,
        InstallOptions Options)
    {
        public static TipCandidate Capture(PackageOperation operation)
        {
            // Under the overrides lock: another operation's probe may clear them for a moment.
            (bool learnedElevation, bool retriedAsOnlyHereCan) = operation.ReadOverrides(overrides => (
                overrides.RunAsAdministrator is true,
                overrides.WinGet_UseLocalIdentifier || overrides.WinGet_DropArchAndScope));
            return new(
                operation,
                learnedElevation,
                operation.RanThroughAgent,
                operation.WillRunElevated,
                operation.ClosedProgramsFirst,
                retriedAsOnlyHereCan,
                operation.Options.Copy());
        }

        /// <summary>The version the update installed, read from the options it ran with.</summary>
        public string UpdatedTo =>
            UpdateVersionPin.HonoredUpdateVersion(Operation.Package, Options) ?? Operation.Package.NewVersionString;
    }

    /// <summary>
    /// Runs a candidate's check; tests replace it. It runs off the thread that reported the
    /// success, and nothing it throws reaches that operation.
    /// </summary>
    internal static Func<TipCandidate, Task> Consider { get; set; } = ConsiderAsync;

    // When the last check found the setting could not be turned on, or failed: the Agent may be
    // started or the policy fixed meanwhile, so a later update looks again after a while.
    private static long _retryAfter;
    internal static TimeSpan RetryDelay = TimeSpan.FromMinutes(10);

    public static void Watch(AbstractOperation operation)
    {
        if (!OperatingSystem.IsWindows() || operation is not UpdatePackageOperation update)
            return;

        update.OperationSucceeded += (_, _) => OnSucceeded(update);
    }

    /// <summary>
    /// Reads what the update's run left, then checks it in the background: the check is optional,
    /// may read the registry (WinGet's portable folders) and ask the Agent, and must neither delay
    /// the other success handlers nor make the update fail.
    /// </summary>
    internal static void OnSucceeded(PackageOperation update)
    {
        TipCandidate candidate;
        try
        {
            candidate = TipCandidate.Capture(update);
        }
        catch (Exception ex)
        {
            Logger.Warn("[ElevatedUpdates] Could not read the update to check whether to suggest updates without prompts");
            Logger.Warn(ex);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Consider(candidate);
            }
            catch (Exception ex)
            {
                Logger.Warn("[ElevatedUpdates] Could not check whether to suggest updates without prompts");
                Logger.Warn(ex);
            }
        });
    }

    // Only an update the Agent could have run: its manager is one the broker supports, and its
    // source is not a virtual one (the Local PC source), which the broker never takes.
    internal static bool IsWorthSuggestingAfter(TipCandidate candidate) =>
        !Settings.Get(Settings.K.ElevatedUpdatesTipShown)
        && !candidate.RanThroughAgent
        && candidate.RanElevated
        && BrokerRequestBuilder.SupportsManager(candidate.Operation.Package.Manager.Name)
        && !candidate.Operation.Package.Source.IsVirtualManager
        && IsPlainUpdate(candidate)
        && !CoreTools.IsAdministrator();

    /// <summary>
    /// Whether the update is one the rule UniGetUI writes allows: its request carries none of
    /// the options that rule leaves out (interactive, hash check skipped, pre-release, custom
    /// arguments or location, processes to close, pre/post commands, uninstall-previous), and it
    /// does not uninstall first, which the Agent never does. The location is the one the request
    /// would carry, such as a WinGet portable package's detected folder. Offering the tip after
    /// any other update would promise what turning it on does not do.
    /// </summary>
    internal static bool IsPlainUpdate(PackageOperation operation) => IsPlainUpdate(TipCandidate.Capture(operation));

    internal static bool IsPlainUpdate(TipCandidate candidate)
    {
        // Programs a "close the app and retry" closed first are held by the operation, not in
        // its options: the rule leaves out updates that close programs.
        if (candidate.ClosedProgramsFirst)
            return false;

        // WinGet's retries with the installed entry's identifier, or without architecture and
        // scope, exist only here: the Agent would select the catalog package, which is what
        // failed, and the policy would be asked about a request no fresh update sends.
        if (candidate.RetriedAsOnlyHereCan)
            return false;

        return IsPlainUpdate(candidate.Operation.Package, candidate.Options);
    }

    /// <summary>Whether an update of <paramref name="package"/> with these options is one the managed rule allows.</summary>
    internal static bool IsPlainUpdate(IPackage package, InstallOptions saved)
    {
        if (saved.UninstallBeforeUpdate || package.RequiresReinstallToUpdate)
            return false;

        try
        {
            var options = BrokerRequestBuilder.Build(
                package,
                saved,
                OperationType.Update,
                PackageOperation.GetBrokerInstallLocation(package, saved, OperationType.Update)).Options;
            return options.Interactive is not true
                && options.SkipHashCheck is not true
                && options.PreRelease is not true
                && (options.CustomParameters?.Count ?? 0) == 0
                && string.IsNullOrEmpty(options.CustomInstallLocation)
                && (options.KillBeforeOperation?.Count ?? 0) == 0
                && string.IsNullOrEmpty(options.PreOperationCommand)
                && string.IsNullOrEmpty(options.PostOperationCommand)
                && options.UninstallPrevious is not true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    private static Task ConsiderAsync(TipCandidate candidate) =>
        IsWorthSuggestingAfter(candidate) ? Candidates.AddAsync(candidate, ConsiderOneAsync) : Task.CompletedTask;

    /// <summary>Checks one update; returns whether the updates still pending are worth checking.</summary>
    private static async Task<bool> ConsiderOneAsync(TipCandidate candidate)
    {
        PackageOperation operation = candidate.Operation;
        // Another update's check may have shown it, or found it could not be turned on.
        if (!IsWorthSuggestingAfter(candidate) || Environment.TickCount64 < Interlocked.Read(ref _retryAfter))
            return true;

        try
        {
            // The next update runs with the saved options, not with a one-off choice this one
            // may have carried ("Update as administrator", "Retry as administrator"): they must
            // ask for a plain update too, whether or not the Agent has a policy to ask.
            InstallOptions saved = await InstallOptionsFactory.LoadApplicableAsync(operation.Package);
            if (!IsPlainUpdate(operation.Package, saved)
                || !await NextUpdateGetsElevationThroughAgentAsync(operation, saved, candidate.LearnedElevation))
                return true;

            var setting = new ElevatedUpdatesSetting();
            ElevatedUpdatesStatus status = await setting.ReadAsync(CancellationToken.None);
            TipOffer offer = await MayOfferAsync(
                status,
                () => PackageOperation.AgentAcceptsNextUpdateAsync(operation.Package, saved, CancellationToken.None),
                () => PackageOperation.AgentPolicyDeniesElevatedUpdateAsync(
                    operation.Package,
                    saved,
                    CancellationToken.None,
                    ElevatedUpdatesRule.VersionsDenyRulesName(
                        status.Snapshot?.Policy is { } policy ? PolicyEditorMapper.ToDraft(policy) : null,
                        operation.Package.Manager.Name,
                        operation.Package.Id,
                        // A Deny for a version no newer than the one just installed denies no future update.
                        candidate.UpdatedTo,
                        operation.Package.Manager.CompareVersions)));
            if (offer is TipOffer.NotNow)
            {
                LookAgainLater();
                return false;
            }
            // Only this package is denied: another update may still get the tip, now.
            if (offer is TipOffer.NotForThisPackage)
                return true;

            // Operations report success from their own thread.
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!Settings.Get(Settings.K.ElevatedUpdatesTipShown) && Show(setting))
                    Settings.Set(Settings.K.ElevatedUpdatesTipShown, true);
            });
            // Shown, or hidden (automatic updates in the background), in which case a later
            // update offers it: either way, the rest of this batch need not ask the Agent again.
            return false;
        }
        catch (Exception ex)
        {
            Logger.Warn("[ElevatedUpdates] Could not check whether to suggest updates without prompts");
            Logger.Warn(ex);
            LookAgainLater();
            return false;
        }
    }

    /// <summary>
    /// Whether the next update gets, through the Agent, the elevation this one succeeded with: it
    /// asks for it (saved options, or what the manager requires), or the manager learned it during
    /// this run (a retry after access was denied), which it learns again on the Agent's route. A
    /// one-off "Update as administrator" gives the next update none, and a standard request would
    /// fail as this one would have. The Agent must also accept the update as it would then send it.
    /// Whether the manager learned it is read when the update succeeded (<paramref name="learnedByManager"/>).
    /// </summary>
    internal static async Task<bool> NextUpdateGetsElevationThroughAgentAsync(
        PackageOperation operation, InstallOptions saved, bool learnedByManager)
    {
        if (!learnedByManager && !await PackageOperation.AgentUpdateStartsElevatedAsync(operation.Package, saved))
            return false;

        InstallOptions elevated = saved.Copy();
        elevated.RunAsAdministrator = true;
        return BrokerRequestValidator.Validate(
            operation.Package,
            elevated,
            OperationType.Update,
            PackageOperation.GetBrokerInstallLocation(operation.Package, saved, OperationType.Update)).Count == 0;
    }

    /// <summary>
    /// Whether the tip may be offered: the setting can be turned on, and no rule denies the update
    /// that just ran, which would make its next one fail once the Agent runs them. A rule denying
    /// that package concerns it alone: another update may still get the tip. Without an active
    /// policy there is no rule to deny it, and the Agent evaluates nothing, so it is not asked.
    /// Whatever the policy, the Agent's capabilities must cover the next update as it would send
    /// it (its manager, scope and architecture), since it refuses any other before a policy is
    /// consulted; another package's update may get the tip.
    /// </summary>
    internal static async Task<TipOffer> MayOfferAsync(
        ElevatedUpdatesStatus status,
        Func<Task<bool>> agentUpdatesThisManager,
        Func<Task<bool>> policyDeniesThisUpdate)
    {
        if (!status.CanTurnOn)
            return TipOffer.NotNow;
        if (!await agentUpdatesThisManager())
            return TipOffer.NotForThisPackage;
        if (status.Snapshot?.State == PolicyManagementState.Active && await policyDeniesThisUpdate())
            return TipOffer.NotForThisPackage;
        return TipOffer.Offer;
    }

    internal enum TipOffer
    {
        Offer,

        /// <summary>The setting cannot be turned on: asked again after a while.</summary>
        NotNow,

        /// <summary>The policy denies this package's updates: another package's update may get it.</summary>
        NotForThisPackage,
    }

    private static void LookAgainLater() =>
        Interlocked.Exchange(ref _retryAfter, Environment.TickCount64 + (long)RetryDelay.TotalMilliseconds);

    /// <summary>
    /// Whether this account can approve an elevation prompt itself: an operation Devolutions Agent
    /// does not run, such as an install once the policy denies by default, can then still run here.
    /// </summary>
    private static bool CanApproveElevationHere() =>
        CoreTools.IsAdministrator() || TokenElevation.CanElevateAsCurrentAccount();

    /// <summary>Shows the tip, unless the window is hidden or minimized. Returns whether it did.</summary>
    private static bool Show(ElevatedUpdatesSetting setting)
    {
        if (MainWindow.Instance is not { IsVisible: true, WindowState: not WindowState.Minimized, DataContext: MainWindowViewModel main })
            return false;

        // The toast is narrow and cut after a few lines: what turning it on changes besides
        // updates is confirmed in a dialog before it is turned on, never left where it may be cut.
        var toast = new InfoBarViewModel
        {
            Title = CoreTools.Translate("Skip administrator prompts for updates?"),
            Message = CoreTools.Translate("Devolutions Agent can update apps that are already installed without asking for administrator approval each time. Turning this on asks for approval once."),
            Severity = InfoBarSeverity.Informational,
            IsClosable = true,
            IsOpen = true,
            ActionButtonText = CoreTools.Translate("Turn on"),
        };
        toast.ActionButtonCommand = new AsyncRelayCommand(async () =>
        {
            toast.IsOpen = false;
            // Read when it is pressed: the toast stays open, and delegation may have been turned
            // off in Settings since it was shown, which turning this on turns on again.
            IReadOnlyList<string> consequences = ConsequencesNow();
            if (consequences.Count > 0 && !await ConfirmConsequencesAsync(consequences))
                return;
            await TurnOnAsync(setting, main);
        });
        toast.OnClosed = () => main.DismissToast(toast);
        main.ShowToast(toast);
        return true;
    }

    /// <summary>
    /// What turning the setting on changes besides updates: on an account that cannot approve
    /// elevation, other elevated operations are refused unless the policy allows them; and when it
    /// starts delegation, WinGet's reinstall-only updates are no longer listed and, while Scoop is
    /// in use, its updates for all users fail.
    /// </summary>
    internal static IReadOnlyList<string> DescribeConsequences(bool startsDelegation, bool canApproveElevationHere, bool scoopInUse)
    {
        List<string> consequences = [];
        if (!canApproveElevationHere)
            consequences.Add(CoreTools.Translate("On this account, other operations that need administrator rights, such as installs, uninstalls, and interactive or pre-release updates, will then be refused unless the Agent's policy allows them."));
        if (startsDelegation)
            consequences.Add(CoreTools.Translate("WinGet updates that can only be applied by reinstalling the app are then no longer listed."));
        if (startsDelegation && scoopInUse)
            consequences.Add(ElevatedUpdatesSetting.DescribeScoopGlobalUpdatesFail());
        return consequences;
    }

    /// <summary>Whether operations are delegated now; tests replace it.</summary>
    internal static Func<bool> DelegationIsOn { get; set; } = () => Settings.Get(Settings.K.UseAgentBroker);

    /// <summary>What turning the setting on would change besides updates, as things stand now.</summary>
    internal static IReadOnlyList<string> ConsequencesNow() =>
        DescribeConsequences(!DelegationIsOn(), CanApproveElevationHere(), ElevatedUpdatesSetting.ScoopIsInUse());

    private static async Task<bool> ConfirmConsequencesAsync(IReadOnlyList<string> consequences)
    {
        if (MainWindow.Instance is not { } owner)
            return false;

        var body = new StackPanel { Spacing = 12 };
        foreach (string consequence in consequences)
            body.Children.Add(new TextBlock { Text = consequence, TextWrapping = TextWrapping.Wrap });

        var dialog = new ImmersiveConfirmationDialog(
            CoreTools.Translate("Skip administrator prompts for updates?"),
            body,
            CoreTools.Translate("Turn on"),
            CoreTools.Translate("Cancel"))
        {
            MaxWidth = 560,
            FocusPrimaryButton = false,
        };
        await dialog.ShowDialog(owner);
        return dialog.Result is true;
    }

    private static async Task TurnOnAsync(ElevatedUpdatesSetting setting, MainWindowViewModel main)
    {
        ElevatedUpdatesChangeOutcome outcome;
        try
        {
            outcome = await setting.TurnOnAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            Logger.Error("[ElevatedUpdates] Could not turn on updates without prompts");
            Logger.Error(ex);
            outcome = new(ElevatedUpdatesChangeStatus.Failed, ex.Message);
        }

        if (outcome.Status == ElevatedUpdatesChangeStatus.Canceled)
            return;

        var result = new InfoBarViewModel
        {
            Title = outcome.Status == ElevatedUpdatesChangeStatus.Applied
                ? CoreTools.Translate("Most updates of installed apps no longer ask for administrator approval")
                : CoreTools.Translate("Updates without administrator prompts could not be turned on"),
            Message = outcome.Status == ElevatedUpdatesChangeStatus.Applied
                ? CoreTools.Translate("Updates from installer feeds still ask. Options Devolutions Agent cannot run, such as custom arguments for Chocolatey, make an update fail until they are removed. You can turn this off in Settings, under Administrator rights.")
                : outcome.Message ?? "",
            Severity = outcome.Status == ElevatedUpdatesChangeStatus.Applied
                ? InfoBarSeverity.Success
                : InfoBarSeverity.Error,
            IsClosable = true,
            IsOpen = true,
        };
        result.OnClosed = () => main.DismissToast(result);
        main.ShowToast(result);
    }
}

/// <summary>
/// Items checked one at a time, in the order they came: one added while another is checked waits
/// for its turn instead of being dropped.
/// </summary>
internal sealed class TipCandidates<T>
{
    private readonly ConcurrentQueue<T> _pending = new();
    private int _checking;

    /// <param name="check">Checks one item; returns whether the items still pending are worth checking.</param>
    public async Task AddAsync(T item, Func<T, Task<bool>> check)
    {
        _pending.Enqueue(item);
        // Whoever holds the turn checks what is pending; one added just as it lets go is picked
        // up by the loop's next pass.
        while (!_pending.IsEmpty && Interlocked.Exchange(ref _checking, 1) == 0)
        {
            try
            {
                while (_pending.TryDequeue(out T? next))
                {
                    if (!await check(next))
                        _pending.Clear();
                }
            }
            finally
            {
                Interlocked.Exchange(ref _checking, 0);
            }
        }
    }
}
