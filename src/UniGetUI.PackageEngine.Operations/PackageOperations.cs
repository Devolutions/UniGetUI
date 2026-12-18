using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using UniGetUI.Core.Classes;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine.AgentBroker;
using UniGetUI.PackageEngine.Classes.Packages.Classes;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Operations.LockedFiles;
using UniGetUI.PackageEngine.Operations.Reboot;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Structs;
using UniGetUI.PackageOperations;
using BrokerArchitecture = Devolutions.Now.Policy.Api.Architecture;
using BrokerClient = Devolutions.Now.Policy.Client.BrokerClient;
using BrokerClientErrorKind = Devolutions.Now.Policy.Client.BrokerClientErrorKind;
using BrokerClientException = Devolutions.Now.Policy.Client.BrokerClientException;
using BrokerDecision = Devolutions.Now.Policy.Api.Decision;
using BrokerDecisionInfo = Devolutions.Now.Policy.Api.DecisionInfo;
using BrokerElevation = Devolutions.Now.Policy.Api.Elevation;
using BrokerEvaluationResponse = Devolutions.Now.Policy.Api.EvaluationResponse;
using BrokerEventFrame = Devolutions.Now.Policy.Api.EventFrame;
using BrokerEventFrameException = Devolutions.Now.Policy.Api.EventFrameException;
using BrokerExecutionResponse = Devolutions.Now.Policy.Api.ExecutionResponse;
using BrokerOperationEventChannel = Devolutions.Now.Policy.Client.OperationEventChannel;
using BrokerOperationStatus = Devolutions.Now.Policy.Api.OperationStatus;
using BrokerScope = Devolutions.Now.Policy.Api.Scope;
using BrokerStatusResponse = Devolutions.Now.Policy.Api.StatusResponse;
using OperationCancelQuery = Devolutions.Now.Policy.Client.OperationCancelQuery;
using OperationStatusQuery = Devolutions.Now.Policy.Client.OperationStatusQuery;
using PackageOperationRequest = Devolutions.Now.Policy.Client.PackageOperationRequest;
#if WINDOWS
using UniGetUI.PackageEngine.Managers.WingetManager;
#endif

namespace UniGetUI.PackageEngine.Operations
{
    public abstract class PackageOperation : AbstractProcessOperation
    {
        /// <summary>
        /// Raised when an operation that must be routed through the Devolutions Agent broker
        /// cannot proceed because the broker is not available, or does not accept this client.
        /// The payload is the user-facing title and message. The UI layer subscribes to this to
        /// show an error message box.
        /// </summary>
        public static event EventHandler<BrokerFailureDescription>? BrokerUnavailable;

        /// <summary>
        /// Test seam: substitutes the transport used to reach the agent broker so tests can
        /// simulate broker outages without a real named pipe. Always null in production.
        /// </summary>
        internal static Func<Devolutions.Now.Policy.Client.IBrokerTransport>? BrokerTransportFactory;

        internal static Func<CancellationToken, Task<BrokerUnreachableCause>>? BrokerUnreachableDiagnosis;

        /// <summary>
        /// Interval between broker operation status polls. Internal so tests can shorten it.
        /// </summary>
        internal static int BrokerStatusPollIntervalMs = 500;

        /// <summary>
        /// Maximum time to wait for the broker to accept a cancel request.
        /// </summary>
        internal static TimeSpan BrokerCancelRequestTimeout = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Maximum time to wait for a canceled broker operation to reach a terminal status.
        /// </summary>
        internal static TimeSpan BrokerCancelConfirmTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Upper bound for a brokered operation to reach a terminal status before the
        /// operation is reported as failed. Protects against a broker that keeps
        /// reporting a non-terminal status indefinitely.
        /// </summary>
        internal static TimeSpan BrokerOperationTimeout = TimeSpan.FromHours(1);

        /// <summary>
        /// How long a manager that cannot run two operations at once stays busy for an Agent
        /// operation that may still be running.
        /// </summary>
        internal static TimeSpan BrokerUnresolvedOperationWait = TimeSpan.FromHours(1);

        protected List<string> DesktopShortcutsBeforeStart = [];
        protected List<string>? StartMenuShortcutsBeforeStart;

        public readonly IPackage Package;
        public readonly InstallOptions Options;
        public readonly OperationType Role;
        private readonly UninstallPackageOperation? _uninstallBeforeReinstall;
        private readonly UninstallPackageOperation? _uninstallPrerequisite;
        internal static TimeSpan ReinstallCheckTimeout { get; set; } = TimeSpan.FromSeconds(60);

        /// <summary>How long listing the sources a local command may use can take before the policy is deemed impossible to ask.</summary>
        internal static TimeSpan SourceListingTimeout { get; set; } = TimeSpan.FromSeconds(30);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<
            string,
            Lazy<Task<string?>>
        > _reinstallChecks = new();
        private bool _reinstallsThisAttempt;
        private readonly bool _autoPinned;
        private OperationType CommandRole => _reinstallsThisAttempt ? OperationType.Install : Role;

        internal void AdoptReinstallStepFailure()
        {
            if (_uninstallBeforeReinstall is null)
                return;
            if (_uninstallBeforeReinstall.FailedBecauseApplicationRunning)
                FailedBecauseApplicationRunning = true;
            else if (_uninstallBeforeReinstall.FailedBecauseWindowsInstallerBusy)
                FailedBecauseWindowsInstallerBusy = true;
            else
                return;
            Metadata.FailureMessage = _uninstallBeforeReinstall.Metadata.FailureMessage;
        }
        internal bool IsReinstallStep { get; init; }
        public bool FailedBecauseApplicationRunning { get; private set; }
        public IReadOnlyList<LockingProcess> LockingProcesses { get; private set; } = [];
        private bool _failedBecauseFileInUse;
        private IReadOnlyList<LockingProcess> _lockingProcessesToClose = [];
        public bool FailedBecauseUpdateNotSupported { get; private set; }

        /// <summary>
        /// Whether the last attempt closed programs first, as a "close the app and retry" chose:
        /// held here rather than in <see cref="InstallOptions.KillBeforeOperation"/> when it ran here.
        /// </summary>
        public bool ClosedProgramsFirst =>
            _closeRunningAppProcessNames.Count > 0
            || _lockingProcessesToClose.Count > 0
            || _brokerKillBeforeOperationAdded.Count > 0;
        protected bool FailureChangedPackage { get; private set; }
        internal bool FailedBecauseWindowsInstallerBusy { get; private set; }
        internal bool WaitsForWindowsInstallerBeforeNextAttempt { get; private set; }
        internal const int MaxWindowsInstallerBusyRetries = 3;
        private int _windowsInstallerBusyRetries;
        public Task SuccessHandled { get; private set; } = Task.CompletedTask;
        private IReadOnlyList<string> _closeRunningAppProcessNames = [];

        /// <summary>
        /// Whether this operation was built to run through the Devolutions Agent, which then
        /// owns its kill/pre/post actions and never reinstalls on update.
        /// </summary>
        private readonly bool _builtForAgent;
        private readonly AbstractOperation? _fixedPrerequisite;

        /// <summary>The kill/pre actions to run here when an Agent-built run goes local.</summary>
        private readonly IReadOnlyList<InnerOperation> _localOnlyPreOperations = [];

        /// <summary>The post actions to run here when an Agent-built run goes local.</summary>
        private readonly IReadOnlyList<InnerOperation> _localOnlyPostOperations = [];

        /// <summary>
        /// An Agent-built update that would reinstall when run here. It keeps the Agent's route:
        /// reinstalling needs the uninstall step and checks planned when the operation is built.
        /// </summary>
        private readonly bool _reinstallsOnlyLocally;

        /// <summary>The route of the current run, decided once before anything runs.</summary>
        private bool? _runRoutesThroughAgent;

        /// <summary>The route the current run's own flow sees through <see cref="OperationRoute"/>.</summary>
        private StrongBox<bool?>? _runRoute;

        /// <summary>The package's overrides when the current run started.</summary>
        private OverridenInstallationOptions? _overridesAtRunStart;

        /// <summary>
        /// An Agent operation this run could not see end: its tracking timed out, or its
        /// cancellation could not be confirmed. It may still be running.
        /// </summary>
        private string? _unresolvedBrokerOperationId;
        private bool _unresolvedBrokerOperationElevated;

        /// <summary>
        /// Whether a request this run sent to the Agent may still be running: from the moment
        /// it is sent until a terminal status, or a refusal that starts no work, is seen. Its
        /// operation id is <see cref="_unresolvedBrokerOperationId"/>, when one was returned.
        /// </summary>
        private bool _brokerOperationMayBeRunning;

        /// <summary>Whether this run goes here because the Agent would not take it.</summary>
        private bool _runsHereInsteadOfAgent;

        /// <summary>For an uninstall an install runs first, that install, which inherits what this uninstall learns.</summary>
        private PackageOperation? _replacementInstall;

        // What the policy was last asked about for running this run here (PolicyRequestKey), or
        // null when the route was decided without asking it (the Agent was away, refused this
        // copy of UniGetUI, or had no policy).
        private string? _policyCheckedRequest;

        // The privileges the policy was last asked about for this run, with _policyCheckedRequest.
        private bool? _policyCheckedElevated;

        // The package overrides that shape the command (PolicyRelevantOverrides) when the policy
        // was last asked about it, and when the command run was last prepared.
        private string? _policyCheckedOverrides;
        private string? _preparedOverrides;

        // Whether the command run, as last prepared, asks for elevation itself.
        private bool _preparedRequestsElevation;

        // Whether this attempt passed its checks, so that building its command may keep what the
        // attempt needs afterwards (WinGet's installer trust). Until then a command is built only
        // to show what it would run, and what building it changed is given back.
        private bool _attemptCleared;

        /// <summary>Runs before an attempt that runs here is prepared, after it was checked; tests set it.</summary>
        /// <summary>Replaces reloading a missing executable before a local attempt runs, in tests.</summary>
        internal static Func<IPackage, bool>? ReloadMissingExecutableForTests;

        internal static Action<IPackage>? BeforeLocalAttemptPreparedForTests { get; set; }

        // The policy's decision about the Agent's own request when the route was decided, or null
        // when it was not asked.
        private BrokerDecisionInfo? _agentDecision;

        // Serializes what reads or writes a package's overrides through its manager's helpers,
        // so a probe that gives back what it changed cannot interleave with another operation.
        private static readonly ConditionalWeakTable<IPackage, Lock> OverridesLocks = new();

        private Lock OverridesLock => OverridesLocks.GetValue(Package, _ => new Lock());

        /// <summary>
        /// Reads the package's overrides under the lock helper calls and the route decision's
        /// probe hold while they change them, for a moment, and give them back.
        /// </summary>
        public T ReadOverrides<T>(Func<OverridenInstallationOptions, T> read)
        {
            lock (OverridesLock)
                return read(Package.OverridenOptions);
        }

        /// <summary>For tests: the lock <see cref="ReadOverrides"/> takes for a package.</summary>
        internal static Lock OverridesLockForTests(IPackage package) => OverridesLocks.GetValue(package, _ => new Lock());

        // The package override fields this run's own helper calls changed, with what they left.
        private OwnOverrides? _ownOverrides;

        /// <summary>
        /// The package override fields a run's own helper calls changed, each with the value the
        /// last call that changed it left, noted under the package's overrides lock. A field the
        /// run did not change is not in it, even when another operation changed it meanwhile, so
        /// it is never given back as this run's.
        /// </summary>
        internal sealed class OwnOverrides
        {
            internal OverridenInstallationOptions Values;
            private readonly HashSet<string> _fields = [];

            /// <summary>Notes the fields one helper call changed, from <paramref name="before"/> it ran to <paramref name="after"/>.</summary>
            internal void Note(OverridenInstallationOptions before, OverridenInstallationOptions after)
            {
                Track(nameof(OverridenInstallationOptions.Scope), before.Scope, after.Scope, ref Values.Scope);
                Track(nameof(OverridenInstallationOptions.RunAsAdministrator), before.RunAsAdministrator, after.RunAsAdministrator, ref Values.RunAsAdministrator);
                Track(nameof(OverridenInstallationOptions.PowerShell_DoNotSetScopeParameter), before.PowerShell_DoNotSetScopeParameter, after.PowerShell_DoNotSetScopeParameter, ref Values.PowerShell_DoNotSetScopeParameter);
                Track(nameof(OverridenInstallationOptions.PowerShell_AllowClobber), before.PowerShell_AllowClobber, after.PowerShell_AllowClobber, ref Values.PowerShell_AllowClobber);
                Track(nameof(OverridenInstallationOptions.PowerShell_UpdateThroughInstall), before.PowerShell_UpdateThroughInstall, after.PowerShell_UpdateThroughInstall, ref Values.PowerShell_UpdateThroughInstall);
                Track(nameof(OverridenInstallationOptions.WinGet_SpecifyVersion), before.WinGet_SpecifyVersion, after.WinGet_SpecifyVersion, ref Values.WinGet_SpecifyVersion);
                Track(nameof(OverridenInstallationOptions.Pip_BreakSystemPackages), before.Pip_BreakSystemPackages, after.Pip_BreakSystemPackages, ref Values.Pip_BreakSystemPackages);
                Track(nameof(OverridenInstallationOptions.Uv_PythonRequest), before.Uv_PythonRequest, after.Uv_PythonRequest, ref Values.Uv_PythonRequest);
                Track(nameof(OverridenInstallationOptions.Uv_ManagedPython), before.Uv_ManagedPython, after.Uv_ManagedPython, ref Values.Uv_ManagedPython);
                Track(nameof(OverridenInstallationOptions.Uv_NoPythonDownloads), before.Uv_NoPythonDownloads, after.Uv_NoPythonDownloads, ref Values.Uv_NoPythonDownloads);
                Track(nameof(OverridenInstallationOptions.WinGet_DropArchAndScope), before.WinGet_DropArchAndScope, after.WinGet_DropArchAndScope, ref Values.WinGet_DropArchAndScope);
                Track(nameof(OverridenInstallationOptions.WinGet_UseLocalIdentifier), before.WinGet_UseLocalIdentifier, after.WinGet_UseLocalIdentifier, ref Values.WinGet_UseLocalIdentifier);
                Track(nameof(OverridenInstallationOptions.PinUpdateToNewVersion), before.PinUpdateToNewVersion, after.PinUpdateToNewVersion, ref Values.PinUpdateToNewVersion);
            }

            private void Track<T>(string field, T before, T after, ref T value)
            {
                if (EqualityComparer<T>.Default.Equals(before, after))
                    return;
                value = after;
                _fields.Add(field);
            }

            /// <summary>Whether this run changed <paramref name="field"/> and it still holds what this run left (<paramref name="left"/>).</summary>
            internal bool StillHolds<T>(string field, T now, T left) =>
                _fields.Contains(field) && EqualityComparer<T>.Default.Equals(now, left);

            internal OwnOverrides Copy()
            {
                var copy = new OwnOverrides { Values = Values };
                copy._fields.UnionWith(_fields);
                return copy;
            }
        }

        // The overrides this install was checked with, before its uninstall prerequisite ran.
        private OverridenInstallationOptions? _overridesBeforePrerequisite;

        // Whether this run runs here while delegation is on (OperationRoute.HeldToAgentPolicy).
        private StrongBox<bool>? _runHeldToPolicy;

        /// <summary>
        /// Notes what this run's helper calls since <paramref name="before"/>, read under the same
        /// hold of OverridesLock, changed in the package overrides.
        /// </summary>
        private void NoteOwnOverrides(OverridenInstallationOptions before) =>
            (_ownOverrides ??= new()).Note(before, Package.OverridenOptions);

        /// <summary>
        /// Test seam: substitutes whether this process runs elevated, for the privileges the
        /// policy is asked about. Always null in production.
        /// </summary>
        internal static Func<bool>? ProcessElevationForTests;

        private static bool ProcessIsElevated() => ProcessElevationForTests?.Invoke() ?? CoreTools.IsAdministrator();

        /// <summary>
        /// Runs here whatever the setting: an uninstall-previous step queued by an update that
        /// runs here. Sent to the Agent, it would name no version, which can select the copy
        /// the update just installed.
        /// </summary>
        internal bool KeepsLocalRoute { get; init; }
        private readonly List<string> _brokerKillBeforeOperationAdded = [];
        private readonly string _genericFailureTitle;
        private readonly string _genericFailureMessage;

        protected abstract Task HandleSuccess();
        protected abstract Task HandleFailure();
        protected abstract void Initialize();

        protected void SnapshotStartMenuShortcutsOnStart()
        {
            OperationStarting += (_, _) =>
            {
                if (StartMenuShortcutsBeforeStart is not null)
                    return;

                if (StartMenuShortcutsDatabase.ShouldTrackShortcuts(Package))
                    StartMenuShortcutsBeforeStart =
                        StartMenuShortcutsDatabase.GetShortcutsOnDisk();
            };
        }

        public PackageOperation(
            IPackage package,
            InstallOptions options,
            OperationType role,
            bool IgnoreParallelInstalls = false,
            AbstractOperation? req = null
        )
            // Eligibility is read once: the setting may change while the operation is built.
            : this(package, options, role, IgnoreParallelInstalls, req, IsBrokerEligible(package)) { }

        private PackageOperation(
            IPackage package,
            InstallOptions options,
            OperationType role,
            bool IgnoreParallelInstalls,
            AbstractOperation? req,
            bool builtForAgent
        )
            : base(
                !IgnoreParallelInstalls,
                _getPreInstallOps(options, role, builtForAgent, req),
                _getPostInstallOps(package, options, role, builtForAgent)
            )
        {
            Package = package;
            Role = role;
            _builtForAgent = builtForAgent;
            _fixedPrerequisite = req;
            if (_builtForAgent)
            {
                _localOnlyPreOperations = _getPreInstallOps(options, role, brokered: false);
                _localOnlyPostOperations = _getPostInstallOps(package, options, role, brokered: false);
            }
            if (role is OperationType.Install)
            {
                _uninstallPrerequisite = req as UninstallPackageOperation;
                // The install was checked with the overrides it had before its prerequisite ran;
                // what the uninstall learned on its retries (a Pip scope, elevation) is given back.
                if (_uninstallPrerequisite is { } prerequisite)
                {
                    prerequisite._replacementInstall = this;
                    // Normally taken when the install is checked (RefusalBeforeStartAsync), before
                    // the prerequisite prepares anything; a prerequisite started on its own takes it here.
                    prerequisite.OperationStarting += (_, _) =>
                    {
                        lock (OverridesLock)
                            _overridesBeforePrerequisite ??= package.OverridenOptions;
                    };
                    prerequisite.OperationSucceeded += (_, _) =>
                    {
                        // Only the Agent's route checked the install ahead with these overrides;
                        // run here, it keeps what the uninstall learned (Scoop's --global, for
                        // one), and each of its attempts is checked as it runs.
                        if (_overridesBeforePrerequisite is not { } before || !_builtForAgent || !RoutesThroughAgent)
                            return;
                        // Only what the uninstall itself left: another operation on the package
                        // (an update's WinGet retry, for one) may have changed others meanwhile.
                        lock (OverridesLock)
                            package.OverridenOptions = GiveBackOwnChanges(
                                package.OverridenOptions, before, prerequisite._ownOverrides);
                    };
                }
            }
            if (role is OperationType.Update)
            {
                var unpinned = options.WithoutSavedVersion();
                options = UpdateVersionPin.Apply(package, unpinned, role);
                _autoPinned = !ReferenceEquals(options, unpinned);
            }
            _reinstallsOnlyLocally =
                _builtForAgent && ReinstallsOnUpdate(package, options, role, brokered: false);
            if (ReinstallsOnUpdate(package, options, role, _builtForAgent))
            {
                Options = PinReinstallVersion(package, options);
                Logger.Info(
                    $"Queuing {package} version {package.VersionString} for uninstall before it is reinstalled as version {package.NewVersionString}..."
                );
                var uninstallOptions = options.Copy();
                uninstallOptions.RemoveDataOnUninstall = false;
                uninstallOptions.KillBeforeOperation = [];
                _uninstallBeforeReinstall = new UninstallPackageOperation(
                    package,
                    uninstallOptions
                )
                {
                    IsReinstallStep = true,
                };
                OverridenInstallationOptions? overridesBeforeUninstall = null;
                _uninstallBeforeReinstall.OperationStarting += (_, _) =>
                    overridesBeforeUninstall ??= package.OverridenOptions;
                _uninstallBeforeReinstall.OperationSucceeded += (_, _) =>
                {
                    // Only what the uninstall step itself left, as for an uninstall prerequisite.
                    if (overridesBeforeUninstall is { } overrides)
                    {
                        lock (OverridesLock)
                            package.OverridenOptions = GiveBackOwnChanges(
                                package.OverridenOptions, overrides, _uninstallBeforeReinstall._ownOverrides);
                    }
                };
                _uninstallBeforeReinstall.OperationFailed += (_, _) => AdoptReinstallStepFailure();
                _reinstallsThisAttempt = true;
            }
            else
            {
                Options = options;
            }

            Initialize();
            _genericFailureTitle = Metadata.FailureTitle;
            _genericFailureMessage = Metadata.FailureMessage;

            Enqueued += (_, _) =>
            {
                if (Package.Manager.OperationHelper.AppliesElevationRequirementsWhenQueued)
                {
                    lock (OverridesLock)
                        Package.Manager.OperationHelper.ApplyElevationRequirements(Package, Options, CommandRole);
                }

                ApplyRouteCapabilities();
                Package.SetTag(PackageTag.OnQueue);
            };
            StatusChanged += (_, status) =>
            {
                if (status is OperationStatus.Canceled)
                    Package.SetTag(PackageTag.Default);
            };
            OperationSucceeded += (_, _) => Package.Manager.InvalidateInstalledPackages();
            OperationSucceeded += (_, _) => RecordPendingRebootState();
            OperationSucceeded += (_, _) =>
            {
                if (!IsReinstallStep)
                    RetryAfterRestartStore.Cancel(Package.Manager.Id, Package.Id);
            };
            OperationSucceeded += (_, _) => SuccessHandled = HandleSuccess();
            OperationFailed += (_, _) => HandleFailure();
        }

        private void RecordPendingRebootState()
        {
            try
            {
                if (SystemRestartRequired)
                    PendingRebootStore.Record(Package, Role);
                else if (Role is OperationType.Uninstall)
                    PendingRebootStore.Clear(Package.Manager.Id, Package.Id);
            }
            catch (Exception ex)
            {
                Logger.Warn("Failed to update the pending-reboot store");
                Logger.Warn(ex);
            }
        }

        public static bool HasPendingOperation(IPackage package, OperationType role)
        {
            if (package.Tag is not (PackageTag.OnQueue or PackageTag.BeingProcessed))
                return false;

            Logger.Warn(
                $"Skipping {role} of {package.Id} because an operation for this package is already queued or running"
            );
            return true;
        }

        private bool RequiresAdminRights() => RequiresAdminRights(Options);

        private bool RequiresAdminRights(InstallOptions options) =>
            BrokerRequestValidator.RequestsElevation(Package, options);

        private volatile int _ranElevated = -1;

        // Whether the command this run would run here needs elevation, as the route decision
        // found by building it, for the badges of a run that goes here.
        private bool _localCommandNeedsElevation;

        /// <summary>
        /// Whether the last attempt of this operation was accepted and run by the Devolutions
        /// Agent broker, rather than by UniGetUI itself.
        /// </summary>
        public bool RanThroughAgent { get; private set; }

        /// <summary>
        /// Whether the last attempt ended because the user dismissed the elevation prompt: the
        /// elevator reported an exit code, but nothing ran elevated.
        /// </summary>
        public bool ElevationPromptDismissed { get; private set; }

        /// <summary>
        /// Whether the last attempt was run in this process by the manager's own installer code
        /// (<see cref="IManagedPackageOperationHelper"/>), which reports no exit code: it
        /// succeeded, or it started its installer (<see cref="ManagedRunEvidence.Started"/>),
        /// whatever that returned.
        /// </summary>
        public bool CompletedInProcess { get; private set; }

        /// <summary>
        /// The scope the request the Agent ran named, which may differ from the one the local
        /// command would pass (PowerShell 7's saved scope); null when it named none.
        /// </summary>
        public string? AgentRequestScope { get; private set; }

        public virtual bool WillRunElevated =>
            _ranElevated switch
            {
                1 => true,
                0 => false,
                _ => ProcessIsElevated() || RequiresAdminRights(),
            };

        public static bool CanRetrySkippingIntegrityChecks(
            IPackageManager manager,
            InstallOptions options,
            OperationType role,
            bool willRunElevated
        )
        {
            if (!manager.Capabilities.CanSkipIntegrityChecks || options.SkipHashCheck)
                return false;

            return IntegrityCheckSkipIsHonored(manager, role, willRunElevated);
        }

        private static bool IntegrityCheckSkipIsHonored(
            IPackageManager manager,
            OperationType role,
            bool willRunElevated
        )
        {
#if WINDOWS
            if (manager is WinGet winget)
                return role is not OperationType.Uninstall
                    && (!willRunElevated || winget.HonorsIntegrityCheckSkipWhenElevated);
#endif
            return true;
        }

        protected override void ApplyRetryAction(string retryMode)
        {
            ClearCloseRunningAppAttempt();
            switch (retryMode)
            {
                case RetryMode.Retry_AsAdmin:
                    Options.RunAsAdministrator = true;
                    break;
                case RetryMode.Retry_Interactive:
                    Options.InteractiveInstallation = true;
                    break;
                case RetryMode.Retry_SkipIntegrity:
                    Options.SkipHashCheck = true;
                    break;
                case RetryMode.Retry_CloseRunningApp:
                    QueueCloseRunningAppAttempt();
                    break;
                case RetryMode.Retry_CloseLockingApps:
                    _lockingProcessesToClose = LockingProcesses.Where(process => process.CanBeClosed).ToArray();
                    break;
                case RetryMode.Retry:
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Retry mode {retryMode} is not supported in this context"
                    );
            }
            if (
                _uninstallBeforeReinstall is not null
                && _uninstallBeforeReinstall.Status is not OperationStatus.Succeeded
            )
            {
                _uninstallBeforeReinstall.Options.RunAsAdministrator |= Options.RunAsAdministrator;
                _uninstallBeforeReinstall.Options.InteractiveInstallation |=
                    Options.InteractiveInstallation;
            }
            Metadata.OperationInformation =
                "Retried package operation for Package="
                + Package.Id
                + " with Manager="
                + Package.Manager.Name
                + "\nUpdated installation options: "
                + Options.ToString()
                + "\nOverriden options: "
                + Package.OverridenOptions.ToString();
        }

        protected override void PrepareProcessEnvironment() =>
            Package.Manager.PrepareProcessEnvironment(
                process.StartInfo.Environment,
                IsBackgroundOperation,
                Package.Name
            );

        protected sealed override void PrepareProcessStartInfo()
        {
            bool IsAdmin = CoreTools.IsAdministrator();
            Package.SetTag(PackageTag.OnQueue);
            IReadOnlyList<string> operationParameters;
            bool requiresAdminRights;
            string? overriddenScope;
            lock (OverridesLock)
            {
                var ownBefore = Package.OverridenOptions;
                _preparedOverrides = PolicyRelevantOverrides(ownBefore);
                // An attempt that has not passed its checks yet may still be refused: helpers keep
                // nothing for it, since another operation on the package may be waiting for what
                // they keep, and what building it changed is given back.
                bool committed = _attemptCleared;
                var ownOverridesBefore = committed ? null : _ownOverrides?.Copy();
                OperationRoute.ProbeScope? probing = committed ? null : OperationRoute.BeginProbe();
                try
                {
                    operationParameters = Package.Manager.OperationHelper.GetParameters(
                        Package,
                        Options,
                        CommandRole
                    );
                    // Read with the parameters: another operation's probe may set elevation on the
                    // package for a moment once the lock is released.
                    requiresAdminRights = RequiresAdminRights();
                    _preparedRequestsElevation = requiresAdminRights;
                    overriddenScope = Package.OverridenOptions.Scope;
                    NoteOwnOverrides(ownBefore);
                }
                finally
                {
                    probing?.Dispose();
                    if (!committed)
                    {
                        Package.OverridenOptions = GiveBackChangedOverrides(Package.OverridenOptions, ownBefore);
                        _ownOverrides = ownOverridesBefore;
                    }
                }
            }
            var callVector = Package.Manager.Status.OperationCallArgs;

            if (requiresAdminRights && IsAdmin is false)
            {
                IsAdmin = true;
                if (
                    OperatingSystem.IsLinux()
                    || OperatingSystem.IsMacOS()
                    || Settings.Get(Settings.K.DoCacheAdminRights)
                    || Settings.Get(Settings.K.DoCacheAdminRightsForBatches)
                )
                {
                    RequestCachingOfUACPrompt();
                }

                process.StartInfo.FileName = CoreData.ElevatorPath;
                if (callVector.Count > 0)
                {
                    SetArgumentVector(
                        [
                            .. ElevatorArgumentPrefix(),
                            Package.Manager.Status.ExecutablePath,
                            .. callVector,
                            .. operationParameters,
                        ]
                    );
                }
                else
                {
                    process.StartInfo.Arguments =
                        $"{CoreData.ElevatorArgs} \"{Package.Manager.Status.ExecutablePath}\" {Package.Manager.Status.ExecutableCallArgs} {string.Join(" ", operationParameters)}".TrimStart();
                }
            }
            else
            {
                process.StartInfo.FileName = Package.Manager.Status.ExecutablePath;
                if (callVector.Count > 0)
                {
                    SetArgumentVector([.. callVector, .. operationParameters]);
                }
                else
                {
                    process.StartInfo.Arguments =
                        $"{Package.Manager.Status.ExecutableCallArgs} {string.Join(" ", operationParameters)}";
                }
            }

            if (IsAdmin && IsWinGetManager(Package.Manager))
            {
                RedirectWinGetTempFolder();
            }

            process.StartInfo.StandardOutputEncoding = Package.Manager.OutputEncoding;
            process.StartInfo.StandardErrorEncoding = Package.Manager.OutputEncoding;

            _ranElevated = IsAdmin ? 1 : 0;

            // The Agent runs with the elevation requested, whatever this process runs with. A
            // managed installer's placeholder command asks for none: what its helper said it
            // starts elevated (an MSI through runas) still shows.
            ApplyCapabilities(
                _runRoutesThroughAgent is true
                    ? requiresAdminRights
                    : IsAdmin || (_localCommandNeedsElevation && Package.Manager.OperationHelper is IManagedPackageOperationHelper),
                Options.InteractiveInstallation,
                (Options.SkipHashCheck && Role is not OperationType.Uninstall),
                overriddenScope ?? Options.InstallationScope,
                throughAgent: _runRoutesThroughAgent is true
            );
        }

        /// <summary>
        /// Shows what the operation will run with. Once the route is decided, an operation the
        /// Agent runs shows the Agent instead of a UAC prompt, and one that runs here what its
        /// command will have: the elevation it requests, including what the route decision found
        /// building that command (Scoop's global scope), or this process's own. Until then (queued),
        /// only the elevation the manager's helpers requested.
        /// </summary>
        // What the badges last read under the overrides lock: whether the command requests
        // elevation, and the scope the package's overrides name.
        private (bool RequiresAdminRights, string? Scope)? _badgeOverrides;

        internal void ApplyRouteCapabilitiesForTests() => ApplyRouteCapabilities();

        private void ApplyRouteCapabilities()
        {
            // Read under the lock when it is free: another operation's probe may set elevation or
            // a scope on the package for a moment, which this run's badges must not show. This may
            // run on the UI thread, and a command another operation builds under the lock can wait
            // for a WinGet catalog: the badge then reads without it rather than waiting.
            // When the lock is busy, the badge shows what it last read under it; before any such
            // read it keeps what it shows, which the run updates when it prepares its command.
            bool requiresAdminRights;
            string? overriddenScope;
            if (OverridesLock.TryEnter(TimeSpan.Zero))
            {
                try
                {
                    requiresAdminRights = RequiresAdminRights();
                    overriddenScope = Package.OverridenOptions.Scope;
                    _badgeOverrides = (requiresAdminRights, overriddenScope);
                }
                finally
                {
                    OverridesLock.Exit();
                }
            }
            else if (_badgeOverrides is { } last)
            {
                (requiresAdminRights, overriddenScope) = last;
            }
            else
            {
                return;
            }
            ApplyCapabilities(
                _runRoutesThroughAgent is false
                    ? requiresAdminRights || _localCommandNeedsElevation || CoreTools.IsAdministrator()
                    : requiresAdminRights,
                Options.InteractiveInstallation,
                (Options.SkipHashCheck && Role is not OperationType.Uninstall),
                overriddenScope ?? Options.InstallationScope,
                throughAgent: _runRoutesThroughAgent is true
            );
        }

        /// <summary>
        /// Override to intercept operations and route through the Devolutions Agent broker
        /// when the UseAgentBroker setting is enabled and the manager is supported by the
        /// broker protocol. Falls back to process-based execution otherwise.
        /// </summary>
        protected override async Task<OperationVeredict> PerformOperation()
        {
            try
            {
                return await PerformAttemptAsync();
            }
            finally
            {
                // The next attempt is checked again before its command keeps anything.
                _attemptCleared = false;
            }
        }

        private async Task<OperationVeredict> PerformAttemptAsync()
        {
            // Observational stage marker only: structured progress starts as indeterminate
            // with the role's stage label (e.g. "Installing..."). Re-reported on every
            // attempt, so AutoRetry restarts also reset any previous speed. This changes
            // nothing about execution, retries, elevation, proxy, or result handling.
            ReportProgress(
                Role switch
                {
                    OperationType.Install => OperationProgress.ForStage(
                        OperationProgressStage.Installing
                    ),
                    OperationType.Update => OperationProgress.ForStage(
                        OperationProgressStage.Updating
                    ),
                    OperationType.Uninstall => OperationProgress.ForStage(
                        OperationProgressStage.Uninstalling
                    ),
                    _ => OperationProgress.Unknown,
                }
            );

            RanThroughAgent = false;
            ElevationPromptDismissed = false;
            CompletedInProcess = false;
            if (WaitsForWindowsInstallerBeforeNextAttempt && !await WaitForWindowsInstallerAsync())
                return OperationVeredict.Canceled;

            // A run started outside MainThread (tests) has no route of its own yet.
            if (_runRoute is null || !OperationRoute.IsCurrent(_runRoute))
            {
                _runRoute = OperationRoute.Begin();
                _runHeldToPolicy = OperationRoute.BeginPolicyHold();
            }

            // Normally decided before the pre-operations; automatic retries keep that route.
            await ResolveRouteAsync();
            bool throughAgent = RoutesThroughAgent;
            _runRoute.Value = throughAgent;
            Logger.Info($"[AgentBroker] Route for {Package.Id}: {(throughAgent ? "Devolutions Agent" : "local")} (manager={Package.Manager.Name}, virtualSource={Package.Source.IsVirtualManager})");

            if (IsReinstallStep && throughAgent)
            {
                Line(
                    "The Devolutions Agent was enabled after this update was queued; the package was left installed. Retry the update to run it through the Agent.",
                    LineType.Error
                );
                return OperationVeredict.Failure;
            }

            // Checked in the manager's turn, once the environment it runs with was refreshed: an
            // operation before it may have changed what the command selects (CARGO_INSTALL_ROOT).
            if (!throughAgent)
                return await InManagerTurn(CheckThenPerformLocalAttemptAsync, refreshEnvironment: true);

            // An uninstall that an install running here runs first may itself go through the
            // Agent: a retry of it (Chocolatey's elevation) changes what that install inherits, so
            // the install is checked as it would then run before the package is removed.
            if (await ReplacementInstallRefusalAsync() is { } replacementRefusal)
                return FailWith(replacementRefusal);

            // The Agent's request is built from the overrides, not from the local command, which
            // was only shown: helpers keep nothing for a command that does not run here.
            return await InManagerTurn(PerformBrokerOperation, refreshEnvironment: false);
        }

        /// <summary>
        /// Checks an attempt that runs here and runs it, in the manager's turn: what the policy is
        /// asked about is built from the environment the command runs with.
        /// </summary>
        private async Task<OperationVeredict> CheckThenPerformLocalAttemptAsync()
        {
            if (await CheckAndPrepareLocalAttemptAsync() is { } refusal)
                return FailWith(refusal);
            return await PerformLocalOperation();
        }

        /// <summary>
        /// Checks an attempt that runs here and prepares the command that runs, or says why it
        /// must not run.
        /// </summary>
        private async Task<BrokerFailureDescription?> CheckAndPrepareLocalAttemptAsync()
        {
            // What an attempt needs is known only once it is prepared: an attempt retried
            // after access was denied, for one, now asks for elevation.
            // Steps that keep the local route (uninstall-previous) skip the Agent while it is
            // enabled, so they are held to the same rule as a run the Agent would not take.
            // The command run is prepared after the policy was asked about it, and another
            // operation on the package may change its privileges meanwhile (an elevation a
            // retry learned): asked again until what runs is what was asked about.
            for (int check = 1; ; check++)
            {
                if (await LocalAttemptRefusalAsync() is { } attemptRefusal)
                    return attemptRefusal;

                // The parameters were prepared before the route was known, and only to show
                // them. The command that runs is built once it is known to be the one checked,
                // under the same lock, so what it keeps is never a refused attempt's.
                BeforeLocalAttemptPreparedForTests?.Invoke(Package);
                bool asChecked = true;
                lock (OverridesLock)
                {
                    // Elevation this account cannot approve, which another operation may have set
                    // since the check (a retry that learned it), does not run here either, whether
                    // or not the policy was asked.
                    bool elevationToCheck = (_runsHereInsteadOfAgent || (KeepsLocalRoute && IsBrokerEligible(Package)))
                        && !CanRunLocallyInsteadOfBroker();
                    if (_policyCheckedRequest is not null || elevationToCheck)
                    {
                        PrepareProcessStartInfo();
                        asChecked = PreparedAsPolicyChecked()
                            && !(elevationToCheck && (_preparedRequestsElevation || Package.Manager.Capabilities.ElevatesItself));
                    }
                    if (asChecked)
                    {
                        _attemptCleared = true;
                        PrepareProcessStartInfo();
                    }
                }
                if (asChecked)
                    return null;
                if (check == MaxPolicyChecksPerAttempt)
                {
                    Line("The privileges of this attempt kept changing while Devolutions Agent was asked about it.", LineType.Error);
                    return new BrokerFailureDescription(
                        CoreTools.Translate("The policy could not be checked"),
                        CoreTools.Translate(
                            "UniGetUI did not run this attempt because its privileges kept changing while Devolutions Agent was asked whether its policy allows it."));
                }
            }
        }

        /// <summary>
        /// Runs the operation, here or through the Agent, waiting first for any other operation
        /// of a manager that cannot run two operations at once, whichever way that one runs.
        /// </summary>
        private async Task<OperationVeredict> InManagerTurn(
            Func<Task<OperationVeredict>> run,
            bool refreshEnvironment
        )
        {
            if (!Package.Manager.Capabilities.SerializesOperations)
                return await run();

            SemaphoreSlim gate = ManagerOperationGates.GetOrAdd(
                Package.Manager.Name,
                _ => new SemaphoreSlim(1, 1)
            );
            if (!await gate.WaitAsync(0))
            {
                Line(
                    CoreTools.Translate(
                        "Waiting for another {0} operation to finish...",
                        Package.Manager.DisplayName
                    ),
                    LineType.ProgressIndicator
                );
                IsWaitingForManager = true;
                try
                {
                    await gate.WaitAsync(CancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return OperationVeredict.Canceled;
                }
                finally
                {
                    IsWaitingForManager = false;
                }
            }

            _unresolvedBrokerOperationId = null;
            _brokerOperationMayBeRunning = false;
            try
            {
                if (refreshEnvironment)
                    RefreshProcessEnvironment();
                return await run();
            }
            finally
            {
                if (_brokerOperationMayBeRunning)
                    _ = ReleaseWhenBrokerOperationEndsAsync(
                        gate, _unresolvedBrokerOperationId, _unresolvedBrokerOperationElevated, Package.Manager.DisplayName);
                else
                    gate.Release();
            }
        }

        /// <summary>
        /// Keeps a manager that cannot run two operations at once busy until an Agent operation
        /// that may still be running ends, so no operation of that manager starts here meanwhile.
        /// Only a terminal status ends the wait early: a broker that cannot be reached may still
        /// be running it, and a request whose answer was lost has no id to ask about. Bounded by
        /// <see cref="BrokerUnresolvedOperationWait"/>.
        /// </summary>
        private static async Task ReleaseWhenBrokerOperationEndsAsync(
            SemaphoreSlim gate,
            string? operationId,
            bool elevated,
            string managerName
        )
        {
            TimeSpan wait = BrokerUnresolvedOperationWait;
            try
            {
                using var deadline = new CancellationTokenSource(wait);
                if (operationId is null)
                {
                    Logger.Warn(
                        $"[AgentBroker] {managerName} operations wait up to {wait}, since a request whose answer was lost may be running on the broker");
                    try
                    {
                        await Task.Delay(Timeout.Infinite, deadline.Token);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    Logger.Warn($"[AgentBroker] {managerName} operations may start again");
                    return;
                }

                Logger.Warn(
                    $"[AgentBroker] {managerName} operations wait until broker operation {operationId} ends, since it may still be running");
                string? lastFailure = null;
                while (true)
                {
                    try
                    {
                        using var client = CreateBrokerClient(elevated);
                        BrokerStatusResponse status = await QueryBrokerTerminalStatus(client, operationId, deadline.Token);
                        Logger.Info($"[AgentBroker] Broker operation {operationId} ended: {status.Status}");
                        return;
                    }
                    catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        // Logged once per distinct failure: this may repeat until the deadline.
                        if (ex.Message != lastFailure)
                            Logger.Warn($"[AgentBroker] Could not read the status of broker operation {operationId}: {ex.Message}");
                        lastFailure = ex.Message;
                    }

                    try
                    {
                        await Task.Delay(BrokerStatusPollIntervalMs, deadline.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }

                Logger.Warn(
                    $"[AgentBroker] Broker operation {operationId} did not report an end within {wait}; {managerName} operations may start again");
            }
            finally
            {
                gate.Release();
            }
        }

        protected override void OnRunStarting()
        {
            _runRoute = OperationRoute.Begin();
            _runHeldToPolicy = OperationRoute.BeginPolicyHold();
            // Under the lock: a probe of another operation sets and gives back overrides under it.
            lock (OverridesLock)
            {
                // An uninstall-previous step names the superseded version from its first attempt:
                // an earlier uninstall of that row may have left WinGet's retry without it, which
                // could select the copy the update just installed.
                if (KeepsLocalRoute && CommandRole is OperationType.Uninstall
                    && Package.OverridenOptions.WinGet_SpecifyVersion is false)
                {
                    var overrides = Package.OverridenOptions;
                    overrides.WinGet_SpecifyVersion = null;
                    Package.OverridenOptions = overrides;
                }
                _overridesAtRunStart = Package.OverridenOptions;
            }
            // A run canceled or refused before it reaches the Agent did not run through it, nor
            // with the privileges the last one prepared: its own preparation sets them.
            RanThroughAgent = false;
            _ranElevated = -1;
            ElevationPromptDismissed = false;
            CompletedInProcess = false;
            _localCommandNeedsElevation = false;
            base.OnRunStarting();
        }

        protected override void OnRunCompleted()
        {
            // What a run built for the Agent learned here (elevation, -AllowClobber, WinGet's
            // local identifier...) is local-path state: the next run may go through the Agent,
            // whose request guards refuse some of it. A run that goes here again relearns it.
            // Only those fields are given back, and only where they changed, so the scope the
            // success handlers record and what another operation learned are left alone.
            // A field is given back only while it still holds what this run left in it: one that
            // another operation on the package changed since (its own retry) is that one's.
            if (_builtForAgent && _runRoutesThroughAgent is false
                && _overridesAtRunStart is { } atStart && _ownOverrides is { } own)
            {
                using var _ = OverridesLock.EnterScope();
                var overrides = Package.OverridenOptions;
                if (overrides.RunAsAdministrator != atStart.RunAsAdministrator
                    && own.StillHolds(nameof(OverridenInstallationOptions.RunAsAdministrator), overrides.RunAsAdministrator, own.Values.RunAsAdministrator))
                    overrides.RunAsAdministrator = atStart.RunAsAdministrator;
                if (overrides.PowerShell_AllowClobber != atStart.PowerShell_AllowClobber
                    && own.StillHolds(nameof(OverridenInstallationOptions.PowerShell_AllowClobber), overrides.PowerShell_AllowClobber, own.Values.PowerShell_AllowClobber))
                    overrides.PowerShell_AllowClobber = atStart.PowerShell_AllowClobber;
                if (overrides.WinGet_UseLocalIdentifier != atStart.WinGet_UseLocalIdentifier
                    && own.StillHolds(nameof(OverridenInstallationOptions.WinGet_UseLocalIdentifier), overrides.WinGet_UseLocalIdentifier, own.Values.WinGet_UseLocalIdentifier))
                    overrides.WinGet_UseLocalIdentifier = atStart.WinGet_UseLocalIdentifier;
                // Set by WinGet's not-applicable retry: an Agent request would omit the scope
                // and architecture the user asked for.
                if (overrides.WinGet_DropArchAndScope != atStart.WinGet_DropArchAndScope
                    && own.StillHolds(nameof(OverridenInstallationOptions.WinGet_DropArchAndScope), overrides.WinGet_DropArchAndScope, own.Values.WinGet_DropArchAndScope))
                    overrides.WinGet_DropArchAndScope = atStart.WinGet_DropArchAndScope;
                Package.OverridenOptions = overrides;
            }
            _overridesAtRunStart = null;
            _ownOverrides = null;
            _runsHereInsteadOfAgent = false;
            _policyCheckedRequest = null;
            _policyCheckedElevated = null;
            _policyCheckedOverrides = null;
            _agentDecision = null;

            // The next run, retried or requested by the user, looks at the Agent again.
            _runRoutesThroughAgent = null;
            _windowsInstallerBusyRetries = 0;
            WaitsForWindowsInstallerBeforeNextAttempt = false;
            base.OnRunCompleted();
        }

        private async Task<bool> WaitForWindowsInstallerAsync()
        {
            WaitsForWindowsInstallerBeforeNextAttempt = false;
#if WINDOWS
            if (Package.Manager is WinGet winget)
            {
                Line(
                    CoreTools.Translate("Another installation is in progress. Waiting for it to finish before trying again..."),
                    LineType.ProgressIndicator
                );
                try
                {
                    await winget.WaitForWindowsInstallerAsync(CancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
            }
#else
            await Task.CompletedTask;
#endif
            return true;
        }

        private async Task<OperationVeredict> PerformLocalOperation()
        {
            if (Package.Manager.OperationHelper is IManagedPackageOperationHelper managed)
            {
                try
                {
                    // The installer code says whether it started anything elevated (an MSI
                    // through runas), which the command line this operation built does not.
                    var elevated = ManagedRunElevation.Begin();
                    OverridenInstallationOptions ownBefore;
                    lock (OverridesLock)
                        ownBefore = Package.OverridenOptions;
                    var result = await managed.TryPerformAsync(Package, Options, CommandRole,
                        message => Line(message, LineType.Information), ReportProgress, CancellationToken);
                    // What the installer code set in the overrides is this run's too.
                    lock (OverridesLock)
                        NoteOwnOverrides(ownBefore);
                    if (result is not null)
                    {
                        // A success ran, and so did a failure whose installer started (an MSI
                        // through runas returning 1603); another failure may be a refusal from the
                        // checks made before anything is installed, or a dismissed prompt.
                        CompletedInProcess = result.Value is OperationVeredict.Success || elevated.Started;
                        if (CompletedInProcess)
                            _ranElevated = elevated.Elevated || CoreTools.IsAdministrator() ? 1 : 0;
                        return result.Value;
                    }
                    // Resolution may have pinned an initially unversioned request before fallback,
                    // or added arguments (Cargo's preserved build settings): checked again before
                    // the command that runs keeps anything.
                    _attemptCleared = false;
                    PrepareProcessStartInfo();
                    // Prepared as the attempt's own check prepares it: what runs is what the
                    // policy was asked about, even when another operation changed the overrides
                    // while it was asked.
                    if (await CheckAndPrepareLocalAttemptAsync() is { } fallbackRefusal)
                        return FailWith(fallbackRefusal);
                }
                catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
                {
                    return OperationVeredict.Canceled;
                }
            }

            // A reloaded executable changes the command: it is checked again and prepared as the
            // attempt's own check prepares it, since another operation may have changed the
            // overrides (a scope, elevation) since that check.
            if (ReloadMissingExecutableForTests?.Invoke(Package)
                ?? (Package.Manager.IsReady() && Package.Manager.TryReloadMissingExecutable()))
            {
                _attemptCleared = false;
                if (await CheckAndPrepareLocalAttemptAsync() is { } reloadRefusal)
                    return FailWith(reloadRefusal);
            }

            return await base.PerformOperation();
        }

        private static readonly ConcurrentDictionary<string, SemaphoreSlim> ManagerOperationGates =
            new();

        internal static SemaphoreSlim ManagerGateForTests(string managerName) =>
            ManagerOperationGates.GetOrAdd(managerName, _ => new SemaphoreSlim(1, 1));

        internal static bool ManagerIsBusyForTests(string managerName) =>
            ManagerOperationGates.TryGetValue(managerName, out var gate) && gate.CurrentCount == 0;

        /// <summary>
        /// Whether this run goes through the Devolutions Agent broker: the route decided for
        /// the run, or, before that, whether the operation is eligible for it.
        /// </summary>
        private bool RoutesThroughAgent =>
            _runRoutesThroughAgent ?? (IsBrokerEligible(Package) && !KeepsLocalRoute);

        /// <summary>
        /// Decides, once per run and before anything runs, whether it goes through the Agent.
        /// An eligible run goes local only for a user who could approve the elevation prompt,
        /// and only when the Agent will not take it before evaluating any rule: it is
        /// unreachable, refuses this copy of UniGetUI, has no valid policy, or no rule of its
        /// policy covers the request. Deciding up front keeps everything the route changes
        /// consistent: kill/pre/post actions, WinGet's parameters, and automatic retries.
        /// </summary>
        private async Task ResolveRouteAsync()
        {
            if (_runRoutesThroughAgent is not null)
                return;

            // Brokered semantics while the Agent is asked; the result is set below.
            _runRoute?.Value = null;
            bool throughAgent = IsBrokerEligible(Package) && !KeepsLocalRoute;
            // Only an operation built for the Agent has the local actions to run here instead.
            if (throughAgent && _builtForAgent && !_reinstallsOnlyLocally
                && await WhyTheAgentWillNotRunThisAsync() is { } reason)
            {
                Line(reason.Explanation, LineType.Information);
                Logger.Info($"[AgentBroker] Running {Package.Id} locally because {reason.LogReason}");
                throughAgent = false;
                _runsHereInsteadOfAgent = true;
            }

            _runRoutesThroughAgent = throughAgent;
            _runRoute?.Value = throughAgent;
            if (throughAgent)
                CloseLockingProcessesThroughAgent();
            // Only a run the policy was asked about binds what its command selects (PowerShell's
            // repository) to what the policy was asked about: one that runs here because the Agent
            // is away, refuses this copy or has no policy runs as it would without the Agent.
            _runHeldToPolicy?.Value = (_runsHereInsteadOfAgent && _policyCheckedRequest is not null)
                || (KeepsLocalRoute && IsBrokerEligible(Package));
            // A run here that the Agent's route did not probe: some managers make the command
            // elevated only while building it (Scoop's global scope), after the pre-operations.
            // Only the managers the Agent supports, whose helpers its route already probes: no
            // other helper has its command built an extra time.
            // A managed installer (installer feeds) says itself whether it launches one elevated.
            // Off the calling thread, which may be the UI's, and for a bounded time: building a
            // WinGet command can wait for its catalog, which the pre-command may be what restores.
            if (!throughAgent && !_runsHereInsteadOfAgent)
            {
                if (BrokerRequestBuilder.SupportsManager(Package.Manager.Name))
                    _localCommandNeedsElevation = await BoundedBadgeProbeAsync(ProbeLocalElevation);
                else if (Package.Manager.OperationHelper is IManagedPackageOperationHelper managed)
                    _localCommandNeedsElevation = await BoundedBadgeProbeAsync(() => ManagedStartsElevated(managed));
            }
            // Asking the Agent applies the manager's elevation requirements, which may differ from
            // what the badges showed when the operation was queued, whichever route it takes.
            ApplyRouteCapabilities();
        }

        /// <summary>How long the badge waits for a probe before showing what it already knows.</summary>
        internal static TimeSpan BadgeProbeTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Runs a probe that only the badge depends on, off the calling thread, for at most
        /// <see cref="BadgeProbeTimeout"/>: one that has not answered by then is left to finish
        /// on its own, and counts as no elevation.
        /// </summary>
        private async Task<bool> BoundedBadgeProbeAsync(Func<bool> probe)
        {
            Task<bool> probing = Task.Run(probe);
            try
            {
                return await probing.WaitAsync(BadgeProbeTimeout, CancellationToken);
            }
            catch (TimeoutException)
            {
                Logger.Warn($"Telling whether {Package.Id}'s command needs elevation took too long: its badge shows what is already known");
                _ = probing.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return false;
            }
        }

        private bool ManagedStartsElevated(IManagedPackageOperationHelper managed)
        {
            try
            {
                return managed.StartsElevated(Package, Options.Copy(), Role) is true;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not tell whether {Package.Id}'s installer starts elevated: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Whether the local command needs elevation, found by building it as the probe of the
        /// Agent's route does, and giving back what building it changed. It is built from a copy of
        /// the options, which some helpers change (Apt's elevation, WinGet's update architecture):
        /// a run that a pre-operation stops must not keep what only the badge asked about.
        /// </summary>
        /// <summary>
        /// Builds the local command only to see whether it needs elevation, for the badge, on a
        /// copy of the package's overrides that only this flow sees (<see cref="IsolatedOverrides"/>):
        /// it takes the overrides lock only to copy them, so a build that waits (a WinGet catalog)
        /// holds back no one, and leaves nothing behind even when the badge stopped waiting for it.
        /// </summary>
        private bool ProbeLocalElevation()
        {
            OverridenInstallationOptions copy;
            lock (OverridesLock)
                copy = Package.OverridenOptions;
            using var isolated = IsolatedOverrides.Begin(Package, copy);
            using var probing = OperationRoute.BeginProbe();
            using var local = OperationRoute.Use(false);
            try
            {
                InstallOptions options = Options.Copy();
                if (RequiresAdminRights(options) || Package.Manager.Capabilities.ElevatesItself)
                    return true;
                Package.Manager.OperationHelper.GetParameters(Package, options, CommandRole);
                return RequiresAdminRights(options) || Package.Manager.Capabilities.ElevatesItself;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Only the badge depends on it: the run builds its command again, and reports
                // what fails there.
                Logger.Warn($"Could not tell whether {Package.Id}'s command needs elevation: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Asks the Agent, without running anything, whether it would take this operation.
        /// Returns why not when it will refuse it before evaluating any rule or through its
        /// default decision, or null when it takes it or decides otherwise (an explicit rule,
        /// a request it would reject): the Agent path then reports the outcome.
        /// </summary>
        private async Task<(string Explanation, string LogReason)?> WhyTheAgentWillNotRunThisAsync()
        {
            (string, string) unavailable = (
                CoreTools.Translate("Devolutions Agent is not available, so UniGetUI will run this operation itself and ask for administrator approval if it is needed."),
                "the broker is unavailable");

            lock (OverridesLock)
            {
                var ownBefore = Package.OverridenOptions;
                Package.Manager.OperationHelper.ApplyElevationRequirements(Package, Options, CommandRole);
                Package.Manager.OperationHelper.ApplyOperationOverrides(Package, Options, CommandRole);
                NoteOwnOverrides(ownBefore);
            }
            // Asked of the command that would run here, which some managers make elevated only
            // while building it; the Agent is then asked with its own request, and the policy
            // about the local one as that command builds it.
            (bool needsElevation, LocalPolicyRequest local) = ProbeLocalAttempt();
            // The probe gives back the overrides it set; the badge still shows what it found.
            _localCommandNeedsElevation = needsElevation;
            // Running it here takes approving the elevation prompt only when it needs elevation.
            // Anyone can run the rest here, Agent or not, so the Agent is no boundary for them.
            if (needsElevation && !CanRunLocallyInsteadOfBroker())
                return null;

            // The privileges it would have here: an elevated UniGetUI passes its token on.
            bool elevatedHere = needsElevation || ProcessIsElevated();

            AgentRequestSnapshot agent = SnapshotAgentRequest();
            // A request the Agent could not take, or that cannot be built, runs here only once the
            // policy was asked about it, never merely because the Agent is away.
            bool agentCouldTakeIt = agent.Request is not null;
            using var client = CreateBrokerClient(agent.Elevated);
            // A refusal of the evaluation itself can be a policy decision, not a refused client.
            bool evaluating = false;
            // Once the policy must be asked about what would run here, an answer that does not
            // come, for whatever reason, keeps the Agent's route.
            bool localCheckRequired = false;
            try
            {
                if (!await client.IsAvailable(CancellationToken))
                    return agentCouldTakeIt ? unavailable : null;

                await client.GetCapabilities(CancellationToken);

                if (agent.Error is BrokerRequestValidationException rejected)
                {
                    // The Agent cannot take this request, whatever its policy says: run it here
                    // as a request no rule covers would be, if the policy can be asked about it
                    // and does not decide against running it as it would run here.
                    if (BuildBareBrokerRequest() is null)
                        return null;

                    localCheckRequired = true;
                    local = await WithSourcesAsync(local);
                    if (local.Request is null)
                        return null;

                    evaluating = true;
                    if (!LetsItRunHere(await EvaluateLocalAsync(local, elevatedHere)))
                        return null;

                    _policyCheckedRequest = LocalKey(local, elevatedHere);
                    Logger.Info($"[AgentBroker] The broker cannot take {Package.Id} as configured: {string.Join(" ", rejected.Issues)}");
                    return (CoreTools.Translate("Devolutions Agent cannot run this operation with its current options, so UniGetUI will run it itself and ask for administrator approval if it is needed."),
                        "the broker cannot take the request as configured");
                }
                if (agent.Request is not { } request)
                    return null;

                evaluating = true;
                BrokerEvaluationResponse evaluation = await client.Evaluate(request, CancellationToken);
                _agentDecision = evaluation.Decision;
                if (evaluation.Decision.Decision == BrokerDecision.Allow || !IsDefaultDecision(evaluation.Decision))
                    return null;

                // What runs here may differ from the Agent's request: its privileges, its version,
                // which the manager picks when nothing pins it, and what the local command selects
                // (PowerShell's scope, for one). No rule may refuse that. A local command the Agent
                // could not check would fail its first attempt, after the pre-operations.
                localCheckRequired = true;
                local = await WithSourcesAsync(local);
                if (local.Request is not { } localRequest)
                    return null;
                string localKey = LocalKey(local, elevatedHere);
                if ((local.Sources is not null || local.OtherScopes is not null || local.OtherArchitectures is not null
                        || PolicyRequestKey(localRequest, elevatedHere) != PolicyRequestKey(request, agent.Elevated))
                    && !LetsItRunHere(await EvaluateLocalAsync(local, elevatedHere)))
                    return null;

                _policyCheckedRequest = localKey;
                return (CoreTools.Translate("No rule of the Devolutions Agent policy covers this operation, so UniGetUI will run it itself and ask for administrator approval if it is needed."),
                    "no policy rule covers the request");
            }
            // Nothing was submitted: a broker that does not answer in time is as away as one
            // that cannot be reached.
            catch (BrokerClientException ex) when (agentCouldTakeIt && !localCheckRequired && BrokerIsAway(ex))
            {
                return unavailable;
            }
            catch (BrokerClientException ex) when (agentCouldTakeIt && !evaluating && BrokerFailureDescriber.DescribeCapabilitiesAccessFailure(ex) is not null)
            {
                Logger.Warn($"[AgentBroker] The broker refused this client (HTTP {ex.StatusCode}, {ex.BrokerError?.Code}): {ex.Message}");
                return (
                    CoreTools.Translate("Devolutions Agent did not accept this copy of UniGetUI, so UniGetUI will run this operation itself and ask for administrator approval if it is needed."),
                    "the broker refused this client");
            }
            catch (BrokerClientException ex) when (agentCouldTakeIt && !localCheckRequired && BrokerFailureDescriber.IsPausedWithoutPolicy(ex))
            {
                return (
                    CoreTools.Translate("Devolutions Agent has no valid package policy, so UniGetUI will run this operation itself and ask for administrator approval if it is needed."),
                    "the broker has no valid policy");
            }
            catch (BrokerClientException ex)
            {
                Logger.Warn($"[AgentBroker] Could not ask the broker whether it takes {Package.Id}: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// A request the policy can be asked about when the Agent refuses this one whatever its
        /// policy says. Only what no rule can tell apart may change: the arm32 architecture, which
        /// the Agent cannot name. Rules match on everything else the Agent refuses (pre/post
        /// commands, custom arguments, a custom location, processes to close, uninstall-previous,
        /// the privileges), so a request without it could miss a rule that refuses the operation:
        /// null then, and the operation stays with the Agent.
        /// </summary>
        internal PackageOperationRequest? BuildBareBrokerRequest()
        {
            if (!string.Equals(Options.Architecture, Architecture.arm32, StringComparison.OrdinalIgnoreCase))
                return null;
            // The programs a retry closes are part of the request too: one whose executable is
            // unknown cannot be named to a rule, and some managers' requests refuse any.
            if (_lockingProcessesToClose.Any(process => process.ExecutableName.Length == 0))
                return null;

            InstallOptions bare = WithPendingAgentKillActions().Copy();
            bare.Architecture = "";
            try
            {
                return BrokerRequestBuilder.Build(Package, bare, CommandRole, GetBrokerEffectiveInstallLocation());
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        /// <summary>
        /// The version the command run here installs, when it pins one: an install's saved
        /// version, if the manager honors it, or an update's pinned or honored version. Null when
        /// the manager picks it, which may be a newer release than the one listed.
        /// </summary>
        private string? LocalTargetVersion() => CommandRole switch
        {
            OperationType.Install when Options.Version.Length > 0
                && Package.Manager.Capabilities.SupportsCustomVersions => Options.Version,
            OperationType.Update => UpdateVersionPin.HonoredUpdateVersion(
                Package,
                UpdateVersionPin.Apply(Package, Options.WithoutSavedVersion(), OperationType.Update)),
            _ => null,
        };

        private bool UseLocalCommand(PackageOperationRequest request, out LocalCommandShape? shape)
        {
            shape = Package.Manager.OperationHelper.DescribeLocalCommand(Package, Options, CommandRole);
            bool changed = false;

            // A request that names no version leaves it unknown already.
            if (request.Package.Version is not null)
            {
                string? target = shape?.Version ?? LocalTargetVersion();
                if (!string.Equals(target, request.Package.Version, StringComparison.Ordinal))
                {
                    request.Package.Version = target;
                    changed = true;
                }
            }

            // Programs a retry closes before running here, like the kill actions in the options.
            List<string> closes = [.. _closeRunningAppProcessNames];
            // A rule names a program by its executable: one closed by its process id because its
            // executable is unknown cannot be asked about.
            if (_lockingProcessesToClose.FirstOrDefault(process => process.ExecutableName.Length == 0) is { } unnamed)
                throw new BrokerRequestValidationException([CoreTools.Translate(
                    "UniGetUI would close {0}, whose executable it cannot tell, so the Devolutions Agent policy cannot be asked about closing it.",
                    unnamed.DisplayName)]);
            closes.AddRange(_lockingProcessesToClose.Select(process => process.ExecutableName));
            foreach (string close in closes)
            {
                request.Options.KillBeforeOperation ??= [];
                if (request.Options.KillBeforeOperation.Contains(close, StringComparer.OrdinalIgnoreCase))
                    continue;
                request.Options.KillBeforeOperation = [.. request.Options.KillBeforeOperation, close];
                changed = true;
            }

            if (shape is null)
                return changed;

            if (shape.PackageId is { } id && !string.Equals(id, request.Package.Id, StringComparison.Ordinal))
            {
                request.Package.Id = id;
                changed = true;
            }

            // An uninstall's request names no location, but its command may pass one (.NET Tool's
            // tool path, Cargo's root), which a rule may name.
            if (shape.InstallLocation is { Length: > 0 } location
                && !string.Equals(location, request.Options.CustomInstallLocation, StringComparison.Ordinal))
            {
                if (BrokerRequestValidator.CheckInstallLocation(request.Manager, location) is { } issue)
                    throw new BrokerRequestValidationException([issue]);
                request.Options.CustomInstallLocation = location;
                changed = true;
            }

            if (shape.DropsArchitectureAndScope)
            {
                if (request.Package.Architecture is not null)
                {
                    request.Package.Architecture = null;
                    changed = true;
                }
                if (request.Options.Scope is not null)
                {
                    request.Options.Scope = null;
                    changed = true;
                }
            }
            else if (shape.PassesNoScope)
            {
                if (request.Options.Scope is not null)
                {
                    request.Options.Scope = null;
                    changed = true;
                }
            }
            else if (shape.Scope is { } scope
                && BrokerRequestBuilder.MapRequestScope(request.Manager, scope) is var mapped
                && mapped != request.Options.Scope)
            {
                request.Options.Scope = mapped;
                changed = true;
            }

            // A saved architecture the command does not pass (WinGet's neutral, Chocolatey's x64)
            // selects nothing: the manager picks the installer, and is asked about as such.
            if (shape.PassesNoArchitecture && request.Package.Architecture is not null)
            {
                request.Package.Architecture = null;
                changed = true;
            }

            if (shape.AddedArguments.Count > 0)
            {
                // The Agent refuses arguments for these managers, whoever adds them: a retry that
                // adds its own (-AllowClobber, --break-system-packages) cannot be checked.
                if (!BrokerRequestValidator.AcceptsCustomParameters(request.Manager))
                    throw new BrokerRequestValidationException([CoreTools.Translate(
                        "UniGetUI retries this {0} operation with {1}, an argument Devolutions Agent does not accept, so its policy cannot be asked about the retry.",
                        Package.Manager.DisplayName,
                        string.Join(' ', shape.AddedArguments))]);
                request.Options.CustomParameters = [.. request.Options.CustomParameters ?? [], .. shape.AddedArguments];
                changed = true;
            }

            return changed;
        }

        private const int MaxPolicyChecksPerAttempt = 3;

        /// <summary>
        /// Whether the prepared command is the one the policy was last asked about, when this run
        /// is held to it: it runs with the privileges asked about, and was built from the same
        /// overrides (identifier, scope, architecture, arguments a retry adds). Another operation
        /// on the package may change either while the policy is asked.
        /// </summary>
        private bool PreparedAsPolicyChecked() =>
            _policyCheckedRequest is null
            || ((_policyCheckedElevated is not { } checkedElevated
                    // As the check counts it: elevation the command asks for, or the process has.
                    || (_preparedRequestsElevation || ProcessIsElevated()) == checkedElevated)
                && (_policyCheckedOverrides is null || _policyCheckedOverrides == _preparedOverrides));

        /// <summary>
        /// The package overrides that select what a command does, as text to compare. Elevation is
        /// compared on its own, from the prepared command, and PowerShell_UpdateThroughInstall is
        /// written by building the command from the options, so neither is part of it.
        /// </summary>
        internal static string PolicyRelevantOverrides(OverridenInstallationOptions overrides) =>
            string.Join('|',
                overrides.Scope ?? "",
                overrides.PowerShell_DoNotSetScopeParameter,
                overrides.PowerShell_AllowClobber,
                overrides.WinGet_SpecifyVersion?.ToString() ?? "",
                overrides.Pip_BreakSystemPackages,
                overrides.Uv_PythonRequest ?? "",
                overrides.Uv_ManagedPython?.ToString() ?? "",
                overrides.Uv_NoPythonDownloads,
                overrides.WinGet_DropArchAndScope,
                overrides.WinGet_UseLocalIdentifier,
                overrides.PinUpdateToNewVersion);

        /// <summary>
        /// Why an attempt that runs here instead of through the Agent must not run, or null to let
        /// it: it needs elevation this account cannot approve, or the policy refuses it. Steps that
        /// keep the local route (uninstall-previous) skip the Agent while it is enabled, so they are
        /// held to the same rule. The local command is built only to see whether it needs elevation
        /// and what the policy is asked about, and what that changed is given back.
        /// </summary>
        private async Task<BrokerFailureDescription?> LocalAttemptRefusalAsync()
        {
            bool insteadOfAgent = _runsHereInsteadOfAgent || (KeepsLocalRoute && IsBrokerEligible(Package));
            LocalPolicyRequest? probed = null;
            bool needsElevation = false;
            if (insteadOfAgent)
            {
                (needsElevation, LocalPolicyRequest request) = ProbeLocalAttempt();
                probed = request;
            }
            if (needsElevation && !CanRunLocallyInsteadOfBroker())
            {
                Line(
                    "This attempt needs administrator privileges, which this account cannot approve here.",
                    LineType.Error);
                return new BrokerFailureDescription(
                    CoreTools.Translate("The operation needs administrator privileges"),
                    CoreTools.Translate(
                        "Devolutions Agent did not run this operation, and UniGetUI cannot ask for administrator approval for it on this account."));
            }

            if (await LocalAttemptPolicyRefusalAsync(needsElevation, probed) is { } refusal)
                return refusal;
            return await ReplacementInstallRefusalAsync();
        }

        /// <summary>
        /// For an uninstall that an install runs first, when that install runs here instead of
        /// through the Agent: why this attempt must not remove the package, or null. The install
        /// inherits what this attempt learned (a Pip argument, elevation), so it is checked as it
        /// would then run, before the package is removed rather than after.
        /// </summary>
        private async Task<BrokerFailureDescription?> ReplacementInstallRefusalAsync()
        {
            if (_replacementInstall is not { _runsHereInsteadOfAgent: true } install
                || await install.LocalAttemptRefusalAsync() is not { } refusal)
                return null;

            Line($"The installation that would replace {Package.Id} cannot run here: {refusal.Message}", LineType.Error);
            return new BrokerFailureDescription(
                refusal.Title,
                CoreTools.Translate(
                    "{0} was not uninstalled: the installation that would replace it cannot run. {1}",
                    Package.Name,
                    refusal.Message));
        }

        /// <summary>Whether a policy decision lets an operation run here: it allows it, or no rule covers it.</summary>
        private static bool LetsItRunHere(BrokerDecisionInfo decision) =>
            decision.Decision == BrokerDecision.Allow || IsDefaultDecision(decision);

        /// <summary>The policy's decision about <paramref name="request"/> at the given elevation.</summary>
        private async Task<BrokerDecisionInfo> EvaluateAsync(PackageOperationRequest request, bool elevated)
        {
            using var client = CreateBrokerClient(elevated);
            await client.GetCapabilities(CancellationToken);
            return (await client.Evaluate(request, CancellationToken)).Decision;
        }

        /// <summary>
        /// The request the policy is asked about for running this here: the Agent's own, or, when
        /// the Agent refuses that whatever its policy says, <see cref="BuildBareBrokerRequest"/>.
        /// Throws when neither can be built.
        /// </summary>
        private PackageOperationRequest BuildPolicyRequest()
        {
            try
            {
                return BrokerRequestBuilder.Build(
                    Package, Options, CommandRole, GetBrokerEffectiveInstallLocation());
            }
            catch (BrokerRequestValidationException) when (BuildBareBrokerRequest() is { } bare)
            {
                return bare;
            }
        }

        /// <summary>
        /// Everything of <paramref name="request"/> a policy rule can match on, with the elevation
        /// it is asked about at, so that a retry that changes any of it is told apart.
        /// </summary>
        private static string PolicyRequestKey(PackageOperationRequest request, bool elevated)
        {
            static string Join(IEnumerable<string>? values) => values is null ? "" : string.Join('\u001e', values);
            return string.Join(
                '\u001f',
                elevated,
                request.Operation,
                request.Manager,
                request.Source?.Name,
                request.Source?.Url,
                request.Package?.Id,
                request.Package?.Version,
                request.Package?.Architecture,
                request.Options?.Scope,
                request.Options?.Interactive,
                request.Options?.SkipHashCheck,
                request.Options?.PreRelease,
                Join(request.Options?.CustomParameters),
                request.Options?.CustomInstallLocation,
                Join(request.Options?.KillBeforeOperation),
                request.Options?.PreOperationCommand,
                request.Options?.PostOperationCommand,
                request.Options?.UninstallPrevious);
        }

        /// <summary>
        /// Why a local attempt must not run, or null to let it. A run that went here after asking
        /// the policy asks again when an attempt runs differently from what it asked about: a retry
        /// that changes the privileges (Chocolatey after access was denied) or the scope (Pip).
        /// A step that keeps the local route (uninstall-previous) never asks the Agent to run it,
        /// so it asks the policy about its first attempt too. A broker that went away, timed out,
        /// refuses this copy of UniGetUI or lost its policy lets the attempt run, as it would have
        /// let the run go here.
        /// </summary>
        private async Task<BrokerFailureDescription?> LocalAttemptPolicyRefusalAsync(
            bool needsElevation,
            LocalPolicyRequest? prebuilt = null)
        {
            bool keepsLocalRoute = KeepsLocalRoute && IsBrokerEligible(Package);
            if (!keepsLocalRoute && !(_runsHereInsteadOfAgent && _policyCheckedRequest is not null))
                return null;

            bool elevatedHere = needsElevation || ProcessIsElevated();
            LocalPolicyRequest local;
            string overridesAsked;
            // Under the lock: a probe of another operation sets and gives back overrides under it.
            // A probe's request comes with the overrides it was built from: read now, they may
            // be another operation's since, which the request was not built from.
            lock (OverridesLock)
            {
                local = prebuilt ?? BuildLocalPolicyRequest();
                overridesAsked = local.Overrides ?? PolicyRelevantOverrides(Package.OverridenOptions);
            }
            local = await WithSourcesAsync(local);
            if (local.Request is not { })
            {
                Exception ex = local.Error!;
                string issues = ex is BrokerRequestValidationException rejected
                    ? string.Join(" ", rejected.Issues)
                    : ex.Message;
                Line($"Devolutions Agent cannot check this attempt against its policy: {issues}", LineType.Error);
                return new BrokerFailureDescription(
                    CoreTools.Translate("The policy could not be checked"),
                    CoreTools.Translate(
                        "UniGetUI did not run this attempt because Devolutions Agent cannot check it against its policy: {0}",
                        issues));
            }

            string key = LocalKey(local, elevatedHere);
            if (key == _policyCheckedRequest)
            {
                _policyCheckedElevated = elevatedHere;
                _policyCheckedOverrides = overridesAsked;
                return null;
            }

            // An attempt that differs from what the policy already allowed (its privileges, scope
            // or arguments) runs only once the policy allows it too: when the Agent cannot answer
            // now, it does not run. Only a step never checked yet runs as the Agent's absence lets it.
            bool changesWhatWasChecked = _policyCheckedRequest is not null;
            BrokerFailureDescription Unchecked()
            {
                Line("Devolutions Agent could not be asked about this attempt, which differs from what its policy allowed.", LineType.Error);
                return new BrokerFailureDescription(
                    CoreTools.Translate("The policy could not be checked"),
                    CoreTools.Translate(
                        "UniGetUI did not run this attempt because it could not ask Devolutions Agent whether its policy allows it."));
            }

            BrokerDecisionInfo decision;
            try
            {
                using var client = CreateBrokerClient(elevatedHere);
                try
                {
                    await client.GetCapabilities(CancellationToken);
                }
                catch (BrokerClientException ex) when (BrokerFailureDescriber.DescribeCapabilitiesAccessFailure(ex) is not null)
                {
                    // Nothing was decided, so nothing is recorded as checked: a later attempt that
                    // differs (its privileges) is not taken for a change to what the policy allowed.
                    return changesWhatWasChecked ? Unchecked() : null;
                }

                decision = await EvaluateLocalAsync(client, local);
            }
            catch (BrokerClientException ex) when (BrokerIsAway(ex) || BrokerFailureDescriber.IsPausedWithoutPolicy(ex))
            {
                return changesWhatWasChecked ? Unchecked() : null;
            }

            catch (BrokerClientException ex)
            {
                Line($"Could not ask Devolutions Agent about this attempt: {ex.Message}", LineType.Error);
                return new BrokerFailureDescription(
                    CoreTools.Translate("The policy could not be checked"),
                    CoreTools.Translate(
                        "UniGetUI did not run this attempt because it could not ask Devolutions Agent whether its policy allows it."));
            }

            if (!LetsItRunHere(decision))
            {
                Line(
                    $"Operation denied by policy: rule={decision.RuleId}, reason={decision.Reason}",
                    LineType.Error);
                return BrokerFailureDescriber.DescribeDenial(decision);
            }

            _policyCheckedRequest = key;
            _policyCheckedElevated = elevatedHere;
            _policyCheckedOverrides = overridesAsked;
            return null;
        }

        /// <summary>
        /// Why an install whose uninstall prerequisite removes the package first must not start,
        /// or null to let it: the Agent will not run the installation that would replace the
        /// package, which the uninstall would leave removed.
        /// </summary>
        private async Task<BrokerFailureDescription?> WhyTheAgentWillNotReinstallThisAsync()
        {
            BrokerDecisionInfo? decision = _agentDecision;
            if (decision is null)
            {
                try
                {
                    AgentRequestSnapshot agent = SnapshotAgentRequest();
                    if (agent.Error is not null)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(agent.Error);
                    decision = await EvaluateAsync(agent.Request!, agent.Elevated);
                }
                catch (BrokerRequestValidationException rejected)
                {
                    return new BrokerFailureDescription(
                        CoreTools.Translate("Devolutions Agent cannot run this installation"),
                        CoreTools.Translate(
                            "{0} was not uninstalled: Devolutions Agent cannot run the installation that would replace it. {1}",
                            Package.Name,
                            string.Join(" ", rejected.Issues)));
                }
                catch (Exception ex) when (ex is BrokerClientException or InvalidOperationException)
                {
                    Logger.Warn($"[AgentBroker] Could not ask the broker about reinstalling {Package.Id}: {ex.Message}");
                    return new BrokerFailureDescription(
                        CoreTools.Translate("Devolutions Agent could not be asked"),
                        CoreTools.Translate(
                            "{0} was not uninstalled: UniGetUI could not confirm that Devolutions Agent will run the installation that would replace it.",
                            Package.Name));
                }
            }

            if (decision.Decision == BrokerDecision.Allow)
                return null;

            BrokerFailureDescription denial = BrokerFailureDescriber.DescribeDenial(decision);
            return new BrokerFailureDescription(
                denial.Title,
                CoreTools.Translate(
                    "{0} was not uninstalled: Devolutions Agent will not run the installation that would replace it. {1}",
                    Package.Name,
                    denial.Message));
        }

        /// <summary>Whether a broker failure means it could not be reached in time, before anything was submitted.</summary>
        private static bool BrokerIsAway(BrokerClientException ex) =>
            ex.Kind is BrokerClientErrorKind.BrokerUnavailable or BrokerClientErrorKind.Timeout;

        /// <summary>
        /// Whether a package operation is eligible for broker routing. The manager must be
        /// mappable to a broker protocol manager, and virtual/local sources are excluded:
        /// the agent command builder always emits --source from the request, while the local
        /// path deliberately omits it for virtual sources (e.g. the Local PC source).
        /// </summary>
        private static bool IsBrokerEligible(IPackage package) =>
            Settings.Get(Settings.K.UseAgentBroker)
            && BrokerRequestBuilder.SupportsManager(package.Manager.Name)
            && !package.Source.IsVirtualManager;

        /// <summary>
        /// Raw process output streamed over the event channel of the current brokered
        /// run, in emission order. Null when no streamed output was captured (no event
        /// channel, or streaming failed); result parsers then receive an empty list.
        /// </summary>
        private List<string>? _brokerStreamedOutput;

        /// <summary>
        /// Perform the package operation through the Devolutions Agent broker.
        /// Sends the request over named pipe and interprets the response.
        /// </summary>
        private async Task<OperationVeredict> PerformBrokerOperation()
        {
            _brokerStreamedOutput = null;
            _unresolvedBrokerOperationId = null;
            _brokerOperationMayBeRunning = false;
            Line("Routing operation through Devolutions Agent broker...", LineType.Information);

            if (BrokerRequestBuilder.IsUnsupportedAllowClobberRetry(Package, CommandRole))
            {
                Line("The module conflicts with commands that are already installed; the broker cannot retry with -AllowClobber.", LineType.Error);
                return FailWith(new BrokerFailureDescription(
                    CoreTools.Translate("The module conflicts with installed commands"),
                    CoreTools.Translate(
                        "{0} provides commands that another installed module already provides. Installing it anyway requires the -AllowClobber option, which cannot be used through the Devolutions Agent.",
                        Package.Name)));
            }

            // Apply manager-specific elevation requirements (e.g. WinGet's detection of
            // machine-scope or elevation-requiring installers) before deciding the requested
            // elevation, mirroring the local execution path where this runs as part of
            // building the process parameters.
            bool requestElevated;
            lock (OverridesLock)
            {
                var ownBefore = Package.OverridenOptions;
                Package.Manager.OperationHelper.ApplyElevationRequirements(Package, Options, CommandRole);
                Package.Manager.OperationHelper.ApplyOperationOverrides(Package, Options, CommandRole);
                NoteOwnOverrides(ownBefore);
                // Under the lock: a probe of another operation sets and gives back overrides under it.
                requestElevated = RequiresAdminRights();
            }

            _ranElevated = requestElevated ? 1 : 0;
            using var client = CreateBrokerClient(requestElevated);

            // Check broker availability. The route was chosen before anything ran, so a broker
            // that went away since fails the operation instead of running it here without the
            // local kill/pre/post actions; retrying the operation looks at the broker again.
            if (!await client.IsAvailable(CancellationToken))
            {
                return await HandleBrokerUnavailable();
            }

            // Fetch the capabilities up front: the broker requires an authenticated client for
            // them, so this is where an unsigned or modified build is turned away. The client
            // caches the response for the request below.
            if (await ProbeBrokerCapabilities(client) is { } capabilitiesFailure)
            {
                return capabilitiesFailure;
            }

            // Resolve the install location the same way the local WinGet path does, so the
            // portable-install safeguard (registry-detected location) is not bypassed.
            string? effectiveInstallLocation = GetBrokerEffectiveInstallLocation();

            // Build the broker request.
            PackageOperationRequest request;
            try
            {
                lock (OverridesLock)
                    request = BrokerRequestBuilder.Build(Package, Options, CommandRole, effectiveInstallLocation);
            }
            catch (BrokerRequestValidationException ex)
            {
                foreach (string issue in ex.Issues)
                {
                    Line(issue, LineType.Error);
                }

                Logger.Warn($"[AgentBroker] Request for {Package.Id} not sent: {ex.Message}");
                return FailWith(BrokerFailureDescriber.DescribeValidation(ex.Issues));
            }
            catch (InvalidOperationException ex)
            {
                // A value that would be read as a command-line option or split into further
                // arguments; the broker would reject it as well.
                Line(ex.Message, LineType.Error);
                Logger.Warn($"[AgentBroker] Request for {Package.Id} not sent: {ex.Message}");
                return FailWith(BrokerFailureDescriber.DescribeValidation([ex.Message]));
            }

            Line($"Sending request to broker: {request.RequestId}", LineType.VerboseDetails);
            Line($"  Package: {request.Package.Id} ({request.Operation})", LineType.VerboseDetails);
            Line($"  Manager: {request.Manager}", LineType.VerboseDetails);
            Line($"  User: {GetEffectiveUser()}", LineType.VerboseDetails);
            Line($"  Elevation: {(requestElevated ? "Elevated" : "Standard")}", LineType.VerboseDetails);

            try
            {
                // Submit the operation explicitly (instead of ExecuteAndWait) so the
                // operation id is available for broker-side cancellation.
                _brokerOperationMayBeRunning = true;
                var execution = await client.Execute(request, CancellationToken);
                // Only a refusal says that no work started: an allowed request that names no
                // operation may still be running, and keeps its manager busy for the bounded wait.
                _brokerOperationMayBeRunning = execution.Decision.Decision == BrokerDecision.Allow;

                if (execution.Decision.Decision != BrokerDecision.Allow)
                {
                    Line(
                        $"Operation denied by policy: rule={execution.Decision.RuleId}, reason={execution.Decision.Reason}",
                        LineType.Error);
                    return FailWith(BrokerFailureDescriber.DescribeDenial(execution.Decision));
                }

                if (execution.Operation is null)
                {
                    Line("Broker allowed the operation but did not return an operation submission.", LineType.Error);
                    Metadata.FailureTitle = CoreTools.Translate("Operation failed via broker");
                    Metadata.FailureMessage = CoreTools.Translate(
                        "The broker accepted the request but did not report an operation to track.");
                    return OperationVeredict.Failure;
                }

                RanThroughAgent = true;
                // The command is the Agent's: the helper keeps what reading its result needs.
                lock (OverridesLock)
                    Package.Manager.OperationHelper.PrepareAgentAttempt(Package, Options, CommandRole);
                AgentRequestScope = request.Options.Scope switch
                {
                    BrokerScope.User => PackageScope.User,
                    BrokerScope.Machine => PackageScope.Machine,
                    _ => null,
                };
                string operationId = execution.Operation.OperationId;
                _unresolvedBrokerOperationId = operationId;
                _unresolvedBrokerOperationElevated = requestElevated;
                Line($"Broker accepted operation: {operationId}", LineType.VerboseDetails);

                // Bound the whole tracking phase (streaming or polling) so a broker that
                // never reports a terminal status cannot hang the operation forever.
                using var operationTimeout = new CancellationTokenSource(BrokerOperationTimeout);
                using var tracking = CancellationTokenSource.CreateLinkedTokenSource(
                    CancellationToken, operationTimeout.Token);
                try
                {
                    // Prefer live status/output streaming over the per-operation event channel
                    // when the broker advertises one; otherwise (or if streaming breaks) fall
                    // back to plain status polling without live output.
                    if (execution.Operation.EventChannel is not null)
                    {
                        OperationVeredict? streamed = await StreamBrokerOperationEvents(
                            client, execution, operationId, tracking.Token);
                        if (streamed is not null)
                        {
                            return streamed.Value;
                        }
                    }
                    else
                    {
                        Logger.Info("[AgentBroker] The broker did not advertise an event channel; using status polling without live output.");
                    }

                    BrokerStatusResponse status = await WaitForBrokerTerminalStatus(client, operationId, tracking.Token);
                    return await InterpretBrokerTerminalStatus(status);
                }
                catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
                {
                    return await CancelBrokerOperation(client, operationId);
                }
                catch (OperationCanceledException) when (operationTimeout.IsCancellationRequested)
                {
                    string timeoutMessage = CoreTools.Translate(
                        "The operation did not finish within the allotted time. It may still be running on the agent.");
                    Line($"Broker operation timed out after {BrokerOperationTimeout}.", LineType.Error);
                    Logger.Error($"[AgentBroker] Operation {operationId} did not reach a terminal status within {BrokerOperationTimeout}");
                    Metadata.FailureTitle = CoreTools.Translate("Operation failed via broker");
                    Metadata.FailureMessage = timeoutMessage;
                    return OperationVeredict.Failure;
                }
            }
            catch (OperationCanceledException)
            {
                Line("Broker operation was canceled.", LineType.Information);
                return OperationVeredict.Canceled;
            }
            catch (BrokerClientException ex) when (ex.Kind is BrokerClientErrorKind.BrokerUnavailable)
            {
                // The broker can stop between the availability probe and the request itself;
                // route this through the same unavailable handling as a failed probe.
                Logger.Error($"[AgentBroker] Broker became unavailable during the operation: {ex}");
                ForgetSubmissionThatStartedNoWork(ex);
                return await HandleBrokerUnavailable();
            }
            catch (BrokerClientException ex)
            {
                ForgetSubmissionThatStartedNoWork(ex);
                Line($"Broker operation failed: {ex.Message}", LineType.Error);
                Logger.Error($"[AgentBroker] Broker operation failed: {ex}");
                return FailWith(BrokerFailureDescriber.Describe(ex));
            }
        }

        /// <summary>
        /// A request sent to the Agent is assumed to run until something shows otherwise: a
        /// failure that proves the submission started no work clears that, as long as no
        /// operation id was returned (with one, only its terminal status does).
        /// </summary>
        private void ForgetSubmissionThatStartedNoWork(BrokerClientException ex)
        {
            if (_unresolvedBrokerOperationId is null && SubmissionStartedNoWork(ex))
                _brokerOperationMayBeRunning = false;
        }

        internal static bool SubmissionStartedNoWork(BrokerClientException ex) =>
            ex.NoWorkStarted
            // The broker answered with an error response: a rejection, which runs nothing.
            || ex.BrokerError is not null
            // Refused before any byte of the request was written.
            || ex.Kind is BrokerClientErrorKind.InvalidRequest
                or BrokerClientErrorKind.RequestTooLarge
                or BrokerClientErrorKind.UnsupportedCapability
                or BrokerClientErrorKind.ServerVerificationFailed;

        /// <summary>
        /// Fetches the broker capabilities before the request is built. Returns the failure
        /// veredict when the broker cannot be used, or null to continue.
        /// </summary>
        private async Task<OperationVeredict?> ProbeBrokerCapabilities(BrokerClient client)
        {
            try
            {
                await client.GetCapabilities(CancellationToken);
                return null;
            }
            catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
            {
                Line("Broker operation was canceled.", LineType.Information);
                return OperationVeredict.Canceled;
            }
            catch (BrokerClientException ex) when (BrokerFailureDescriber.DescribeCapabilitiesAccessFailure(ex) is { } accessFailure)
            {
                // The broker is running but does not accept this client: report it as
                // unavailable for this copy of UniGetUI, with the reason, instead of a
                // generic failure on the operation request.
                Line($"The agent broker did not accept this client: {ex.Message}", LineType.Error);
                Logger.Error($"[AgentBroker] Capabilities request was refused (HTTP {ex.StatusCode}, {ex.BrokerError?.Code}): {ex.Message}");
                FailWith(accessFailure);
                BrokerUnavailable?.Invoke(this, accessFailure);
                return OperationVeredict.Failure;
            }
            catch (BrokerClientException ex) when (ex.Kind is BrokerClientErrorKind.BrokerUnavailable)
            {
                Logger.Error($"[AgentBroker] Broker became unavailable while reading its capabilities: {ex}");
                return await HandleBrokerUnavailable();
            }
            catch (BrokerClientException ex)
            {
                Line($"Could not read the broker capabilities: {ex.Message}", LineType.Error);
                Logger.Error($"[AgentBroker] Capabilities request failed: {ex}");
                return FailWith(BrokerFailureDescriber.Describe(ex));
            }
        }

        /// <summary>
        /// The rule identifier the broker reports when no enabled rule matched the request and
        /// the policy's default decision applied.
        /// </summary>
        internal const string BrokerDefaultDecisionRuleId = "<default>";

        /// <summary>
        /// Test seam: substitutes the check of whether the current user could approve an
        /// elevation prompt. Always null in production.
        /// </summary>
        internal static Func<bool>? LocalElevationAvailability;

        private static bool IsDefaultDecision(BrokerDecisionInfo decision) =>
            string.Equals(decision.RuleId, BrokerDefaultDecisionRuleId, StringComparison.Ordinal);

        /// <summary>
        /// Whether an operation the broker will not run may run in this process instead. Only a
        /// user who can approve the elevation prompt qualifies: such a user could run the package
        /// manager as administrator anyway, so the broker is a convenience for them, not a
        /// boundary. A standard user keeps the broker's verdict, as does anyone when elevation
        /// is prohibited.
        /// </summary>
        private static bool CanRunLocallyInsteadOfBroker() =>
            !Settings.Get(Settings.K.ProhibitElevation)
            && (LocalElevationAvailability ?? CurrentUserCanApproveElevation)();

        /// <summary>
        /// Whether this attempt, run here, needs elevation. Builds the local command first, as
        /// the local route sees it, since some managers only then add what needs elevation
        /// (Scoop's global scope, WinGet's portable links).
        /// </summary>
        private bool LocalAttemptNeedsElevation() => LocalAttemptNeedsElevation(Options);

        private bool LocalAttemptNeedsElevation(InstallOptions options)
        {
            // Under the lock throughout: a probe of another operation sets and gives back
            // overrides under it.
            lock (OverridesLock)
            {
                if (RequiresAdminRights(options) || Package.Manager.Capabilities.ElevatesItself)
                    return true;

                // In the calling flow, which may be another run's: an uninstall checks the install
                // replacing it from its own run, whose route the helpers would otherwise read.
                using (OperationRoute.Use(false))
                {
                    var ownBefore = Package.OverridenOptions;
                    Package.Manager.OperationHelper.GetParameters(Package, options, CommandRole);
                    NoteOwnOverrides(ownBefore);
                }
                return RequiresAdminRights(options) || Package.Manager.Capabilities.ElevatesItself;
            }
        }

        /// <summary>
        /// Builds the local command only to see whether it needs elevation, and the request the
        /// policy is asked about for it while what building it changed (elevation, for one) still
        /// holds; then gives those changes back. The probe holds the package's overrides lock,
        /// which every helper call of an operation on this package that can change them, and every
        /// read of them that decides a run's privileges or baseline, also takes, so no one sees
        /// what it sets for a moment and what it gives back is its own change.
        /// </summary>
        private (bool NeedsElevation, LocalPolicyRequest Request) ProbeLocalAttempt()
        {
            lock (OverridesLock)
            {
                var before = Package.OverridenOptions;
                // Everything the probe changes is given back: none of it is this run's.
                var ownBefore = _ownOverrides?.Copy();
                // Helpers keep what an attempt they build commands for needs afterwards (WinGet's
                // installer trust); this command never runs, and another operation's might.
                using var probing = OperationRoute.BeginProbe();
                // The local route, whatever run the calling flow belongs to (see LocalAttemptNeedsElevation).
                using var local = OperationRoute.Use(false);
                try
                {
                    bool needsElevation = LocalAttemptNeedsElevation();
                    // With the overrides it was built from, read under the same lock: what the
                    // prepared command is compared against once the policy answered.
                    LocalPolicyRequest request = BuildLocalPolicyRequest() with { Overrides = PolicyRelevantOverrides(before) };
                    return (needsElevation, request);
                }
                finally
                {
                    // Also when building the command throws: no later attempt inherits the probe's state.
                    Package.OverridenOptions = GiveBackChangedOverrides(Package.OverridenOptions, before);
                    _ownOverrides = ownBefore;
                }
            }
        }

        /// <summary>The request the policy is asked about for running this attempt here, or why none can be built.</summary>
        private readonly record struct LocalPolicyRequest(
            PackageOperationRequest? Request,
            Exception? Error,
            IReadOnlyList<LocalCommandSource>? Sources = null,
            Func<CancellationToken, IReadOnlyList<LocalCommandSource>>? ListSources = null,
            IReadOnlyList<BrokerScope>? OtherScopes = null,
            IReadOnlyList<BrokerArchitecture>? OtherArchitectures = null,
            string? Overrides = null);

        /// <summary>
        /// Lists the sources a local request's command may use, which runs the package manager:
        /// only once the policy is to be asked, off the calling thread and within
        /// <see cref="SourceListingTimeout"/>. A list that cannot be read means the policy cannot
        /// be asked about the request.
        /// </summary>
        private async Task<LocalPolicyRequest> WithSourcesAsync(LocalPolicyRequest local)
        {
            if (local.Request is null || local.ListSources is not { } list)
                return local;
            // Cancelled once the listing is no longer waited for, which stops the process it runs.
            using var listing = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
            try
            {
                IReadOnlyList<LocalCommandSource> sources = await Task.Run(() => list(listing.Token), listing.Token)
                    .WaitAsync(SourceListingTimeout, CancellationToken);
                return local with { Sources = sources, ListSources = null };
            }
            catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                string reason = ex is TimeoutException
                    ? $"listing the sources of {Package.Manager.DisplayName} took longer than {SourceListingTimeout.TotalSeconds:0} seconds"
                    : ex.Message;
                Logger.Warn($"[AgentBroker] Could not list the sources {Package.Id} may be taken from: {reason}");
                return new LocalPolicyRequest(null, new InvalidOperationException(
                    $"The sources {Package.Manager.DisplayName} may take the package from could not be listed: {reason}", ex));
            }
            finally
            {
                listing.Cancel();
            }
        }

        /// <summary>The Agent's request for this operation and the elevation it is sent with, read together.</summary>
        private readonly record struct AgentRequestSnapshot(PackageOperationRequest? Request, Exception? Error, bool Elevated);

        /// <summary>
        /// Builds the Agent's request and reads its elevation under the overrides lock, so that
        /// neither sees what another operation's probe sets for a moment.
        /// </summary>
        private AgentRequestSnapshot SnapshotAgentRequest()
        {
            lock (OverridesLock)
            {
                bool elevated = RequiresAdminRights();
                // A program this retry would close by its process id, its executable being
                // unknown, is one the Agent cannot close: the request is not one it can take, so
                // the retry does not run here merely because the Agent is away.
                if (_lockingProcessesToClose.FirstOrDefault(process => process.ExecutableName.Length == 0) is { } unnamed)
                    return new(null, new BrokerRequestValidationException([CoreTools.Translate(
                        "UniGetUI would close {0}, whose executable it cannot tell, so the Devolutions Agent policy cannot be asked about closing it.",
                        unnamed.DisplayName)]), elevated);
                try
                {
                    return new(
                        BrokerRequestBuilder.Build(Package, WithPendingAgentKillActions(), CommandRole, GetBrokerEffectiveInstallLocation()),
                        null,
                        elevated);
                }
                catch (InvalidOperationException ex)
                {
                    return new(null, ex, elevated);
                }
            }
        }

        /// <summary>
        /// What the policy was asked about for a local request: the request, its elevation, and the
        /// sources its command may use, so that a source added since is asked about before it runs.
        /// </summary>
        private static string LocalKey(LocalPolicyRequest local, bool elevated) =>
            PolicyRequestKey(local.Request!, elevated)
            + (local.Sources is { } sources
                ? "\u001d" + string.Join('\u001e', sources.Select(source => source.Name + "\u001c" + source.Url))
                : "")
            + (local.OtherScopes is { } scopes ? "\u001b" + string.Join('\u001e', scopes) : "")
            + (local.OtherArchitectures is { } architectures ? "\u001a" + string.Join('\u001e', architectures) : "");

        private LocalPolicyRequest BuildLocalPolicyRequest()
        {
            try
            {
                PackageOperationRequest request = BuildPolicyRequest();
                UseLocalCommand(request, out LocalCommandShape? shape);
                return new LocalPolicyRequest(
                    request,
                    null,
                    ListSources: shape?.AnySourceOf,
                    OtherScopes: ScopesLeftToTheManager(request, shape),
                    OtherArchitectures: ArchitecturesLeftToTheManager(request, shape));
            }
            catch (Exception ex) when (ex is BrokerRequestValidationException or InvalidOperationException)
            {
                return new LocalPolicyRequest(null, ex);
            }
        }

        /// <summary>
        /// The scopes the policy is also asked about when the local command passes none: the
        /// package manager then picks one (Update-Module and Uninstall-Module act on whichever
        /// copy they find), so a rule against either must be asked. Null when it passes one, or
        /// when the request cannot name another (Pip's machine scope is sent as none).
        /// </summary>
        private static IReadOnlyList<BrokerScope>? ScopesLeftToTheManager(PackageOperationRequest request, LocalCommandShape? shape)
        {
            if (shape is not { PassesNoScope: true } and not { DropsArchitectureAndScope: true })
                return null;
            List<BrokerScope> scopes =
            [
                .. new[] { PackageScope.User, PackageScope.Machine }
                    .Select(scope => BrokerRequestBuilder.MapRequestScope(request.Manager, scope))
                    .OfType<BrokerScope>()
                    .Distinct(),
            ];
            return scopes.Count > 0 ? scopes : null;
        }

        /// <summary>
        /// The architectures the policy is also asked about when the local command of an install or
        /// update passes none: the package manager then picks the installer (WinGet, after its
        /// retry without architecture and scope, or when none is saved), so a rule against any it
        /// may pick must be asked (<see cref="LocalCommandShape.ArchitecturesItMayPick"/>: WinGet's
        /// neutral installers, Chocolatey's x86 and x64). Null when it passes one.
        /// </summary>
        private static IReadOnlyList<BrokerArchitecture>? ArchitecturesLeftToTheManager(
            PackageOperationRequest request, LocalCommandShape? shape)
        {
            if (shape is not { PassesNoArchitecture: true } and not { DropsArchitectureAndScope: true }
                || request.Operation is Devolutions.Now.Policy.Api.Operation.Uninstall
                || request.Package.Architecture is not null)
                return null;
            if (shape.ArchitecturesItMayPick is not { } picks)
                return [BrokerArchitecture.X86, BrokerArchitecture.X64, BrokerArchitecture.Arm64];
            List<BrokerArchitecture> architectures =
                [.. picks.Select(BrokerRequestBuilder.MapRequestArchitecture).OfType<BrokerArchitecture>().Distinct()];
            return architectures.Count > 0 ? architectures : null;
        }

        /// <summary>
        /// Asks the policy about a local request: as built, and, when its command may take the
        /// package from any configured source or leaves the scope or the architecture to the
        /// package manager, as if from each of those sources at each of those scopes and
        /// architectures. Returns the first decision that does not let it run here, else the last one.
        /// </summary>
        private async Task<BrokerDecisionInfo> EvaluateLocalAsync(BrokerClient client, LocalPolicyRequest local)
        {
            PackageOperationRequest request = local.Request!;
            BrokerDecisionInfo decision = (await client.Evaluate(request, CancellationToken)).Decision;
            if ((local.Sources is null && local.OtherScopes is null && local.OtherArchitectures is null)
                || !LetsItRunHere(decision))
                return decision;

            (string? Name, string? Url) named = (request.Source.Name, request.Source.Url);
            BrokerScope? passed = request.Options.Scope;
            bool sendsUrl = BrokerRequestValidator.ManagerAcceptsSourceUrl(request.Manager);
            List<(string? Name, string? Url)> sources =
                [named, .. (local.Sources ?? []).Select(source => ((string?)source.Name, sendsUrl ? source.Url : null))];
            List<BrokerScope?> scopes = [passed, .. (local.OtherScopes ?? []).Select(scope => (BrokerScope?)scope)];
            BrokerArchitecture? passedArchitecture = request.Package.Architecture;
            List<BrokerArchitecture?> architectures =
                [passedArchitecture, .. (local.OtherArchitectures ?? []).Select(architecture => (BrokerArchitecture?)architecture)];
            try
            {
                foreach (BrokerArchitecture? architecture in architectures)
                {
                    foreach (BrokerScope? scope in scopes)
                    {
                        foreach ((string? name, string? url) in sources)
                        {
                            // Asked above.
                            if (architecture == passedArchitecture && scope == passed
                                && name == named.Name && url == named.Url)
                                continue;
                            request.Package.Architecture = architecture;
                            request.Options.Scope = scope;
                            request.Source.Name = name;
                            request.Source.Url = url;
                            decision = (await client.Evaluate(request, CancellationToken)).Decision;
                            if (!LetsItRunHere(decision))
                                return decision;
                        }
                    }
                }
            }
            finally
            {
                (request.Source.Name, request.Source.Url) = named;
                request.Options.Scope = passed;
                request.Package.Architecture = passedArchitecture;
            }
            return decision;
        }

        private async Task<BrokerDecisionInfo> EvaluateLocalAsync(LocalPolicyRequest local, bool elevated)
        {
            using var client = CreateBrokerClient(elevated);
            await client.GetCapabilities(CancellationToken);
            return await EvaluateLocalAsync(client, local);
        }

        /// <summary><paramref name="current"/> with each field that differs from <paramref name="before"/> set back to it.</summary>
        private static OverridenInstallationOptions GiveBackChangedOverrides(
            OverridenInstallationOptions current,
            OverridenInstallationOptions before) => GiveBack(current, before, null);

        /// <summary>
        /// <paramref name="current"/> with the fields an operation's run changed from
        /// <paramref name="before"/> set back to it: only those that still hold what the run last
        /// left in them (<paramref name="own"/>), since one another operation on the package changed
        /// since is that one's, as is one the run never changed. A run that left nothing gives
        /// nothing back.
        /// </summary>
        internal static OverridenInstallationOptions GiveBackOwnChanges(
            OverridenInstallationOptions current,
            OverridenInstallationOptions before,
            OwnOverrides? own) =>
            own is not null ? GiveBack(current, before, own) : current;

        private static OverridenInstallationOptions GiveBack(
            OverridenInstallationOptions current,
            OverridenInstallationOptions before,
            OwnOverrides? own)
        {
            bool GivesBack<T>(string field, T now, T was, T left) =>
                !EqualityComparer<T>.Default.Equals(now, was)
                && (own is null || own.StillHolds(field, now, left));
            OverridenInstallationOptions mine = own?.Values ?? current;
            if (GivesBack(nameof(OverridenInstallationOptions.Scope), current.Scope, before.Scope, mine.Scope))
                current.Scope = before.Scope;
            if (GivesBack(nameof(OverridenInstallationOptions.RunAsAdministrator), current.RunAsAdministrator, before.RunAsAdministrator, mine.RunAsAdministrator))
                current.RunAsAdministrator = before.RunAsAdministrator;
            if (GivesBack(nameof(OverridenInstallationOptions.PowerShell_DoNotSetScopeParameter), current.PowerShell_DoNotSetScopeParameter, before.PowerShell_DoNotSetScopeParameter, mine.PowerShell_DoNotSetScopeParameter))
                current.PowerShell_DoNotSetScopeParameter = before.PowerShell_DoNotSetScopeParameter;
            if (GivesBack(nameof(OverridenInstallationOptions.PowerShell_AllowClobber), current.PowerShell_AllowClobber, before.PowerShell_AllowClobber, mine.PowerShell_AllowClobber))
                current.PowerShell_AllowClobber = before.PowerShell_AllowClobber;
            if (GivesBack(nameof(OverridenInstallationOptions.PowerShell_UpdateThroughInstall), current.PowerShell_UpdateThroughInstall, before.PowerShell_UpdateThroughInstall, mine.PowerShell_UpdateThroughInstall))
                current.PowerShell_UpdateThroughInstall = before.PowerShell_UpdateThroughInstall;
            if (GivesBack(nameof(OverridenInstallationOptions.WinGet_SpecifyVersion), current.WinGet_SpecifyVersion, before.WinGet_SpecifyVersion, mine.WinGet_SpecifyVersion))
                current.WinGet_SpecifyVersion = before.WinGet_SpecifyVersion;
            if (GivesBack(nameof(OverridenInstallationOptions.Pip_BreakSystemPackages), current.Pip_BreakSystemPackages, before.Pip_BreakSystemPackages, mine.Pip_BreakSystemPackages))
                current.Pip_BreakSystemPackages = before.Pip_BreakSystemPackages;
            if (GivesBack(nameof(OverridenInstallationOptions.Uv_PythonRequest), current.Uv_PythonRequest, before.Uv_PythonRequest, mine.Uv_PythonRequest))
                current.Uv_PythonRequest = before.Uv_PythonRequest;
            if (GivesBack(nameof(OverridenInstallationOptions.Uv_ManagedPython), current.Uv_ManagedPython, before.Uv_ManagedPython, mine.Uv_ManagedPython))
                current.Uv_ManagedPython = before.Uv_ManagedPython;
            if (GivesBack(nameof(OverridenInstallationOptions.Uv_NoPythonDownloads), current.Uv_NoPythonDownloads, before.Uv_NoPythonDownloads, mine.Uv_NoPythonDownloads))
                current.Uv_NoPythonDownloads = before.Uv_NoPythonDownloads;
            if (GivesBack(nameof(OverridenInstallationOptions.WinGet_DropArchAndScope), current.WinGet_DropArchAndScope, before.WinGet_DropArchAndScope, mine.WinGet_DropArchAndScope))
                current.WinGet_DropArchAndScope = before.WinGet_DropArchAndScope;
            if (GivesBack(nameof(OverridenInstallationOptions.WinGet_UseLocalIdentifier), current.WinGet_UseLocalIdentifier, before.WinGet_UseLocalIdentifier, mine.WinGet_UseLocalIdentifier))
                current.WinGet_UseLocalIdentifier = before.WinGet_UseLocalIdentifier;
            if (GivesBack(nameof(OverridenInstallationOptions.PinUpdateToNewVersion), current.PinUpdateToNewVersion, before.PinUpdateToNewVersion, mine.PinUpdateToNewVersion))
                current.PinUpdateToNewVersion = before.PinUpdateToNewVersion;
            return current;
        }

        private static bool CurrentUserCanApproveElevation() =>
            OperatingSystem.IsWindows()
            && (CoreTools.IsAdministrator() || TokenElevation.CanElevateAsCurrentAccount());

        private OperationVeredict FailWith(BrokerFailureDescription description)
        {
            Metadata.FailureTitle = description.Title;
            Metadata.FailureMessage = description.Message;
            return OperationVeredict.Failure;
        }

        /// <summary>
        /// Consumes the per-operation event channel advertised by the broker, emitting
        /// live stdout/stderr output and reacting to status-change hints. Returns the
        /// final operation veredict, or <c>null</c> when streaming could not be used and
        /// the caller should fall back to plain status polling. The supplied token combines
        /// user cancellation with the overall operation timeout; timeout-induced
        /// cancellations propagate to the caller as <see cref="OperationCanceledException"/>.
        /// </summary>
        private async Task<OperationVeredict?> StreamBrokerOperationEvents(
            BrokerClient client,
            BrokerExecutionResponse execution,
            string operationId,
            CancellationToken trackingToken)
        {
            BrokerOperationEventChannel channel;
            try
            {
                channel = await client.OpenEventChannel(execution, trackingToken);
            }
            catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
            {
                return await CancelBrokerOperation(client, operationId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Warn($"[AgentBroker] Could not open the operation event channel; falling back to status polling: {ex}");
                Line("Live output is not available for this operation; progress will be tracked via status polling.", LineType.Information);
                return null;
            }

            Line("Live output streaming enabled via broker event channel.", LineType.VerboseDetails);
            var capturedOutput = new List<string>();
            _brokerStreamedOutput = capturedOutput;
            var stdout = new StreamedOutputLineBuffer(this, LineType.Information, capturedOutput);
            var stderr = new StreamedOutputLineBuffer(this, LineType.StandardError, capturedOutput);

            await using (channel.ConfigureAwait(false))
            {
                try
                {
                    BrokerOperationStatus? lastReportedStatus = null;
                    await foreach (var frame in channel.ReadEvents(trackingToken))
                    {
                        switch (frame)
                        {
                            case BrokerEventFrame.Stdout frameData:
                                stdout.Append(frameData.Data);
                                break;
                            case BrokerEventFrame.Stderr frameData:
                                stderr.Append(frameData.Data);
                                break;
                            case BrokerEventFrame.StdoutOverflow overflow:
                                Line($"Warning: {overflow.BytesSkipped} bytes of process output were skipped by the broker.", LineType.Information);
                                break;
                            case BrokerEventFrame.StderrOverflow overflow:
                                Line($"Warning: {overflow.BytesSkipped} bytes of process error output were skipped by the broker.", LineType.Information);
                                break;
                            case BrokerEventFrame.StatusUpdated:
                                var updated = await client.QueryStatus(
                                    new OperationStatusQuery { OperationId = operationId },
                                    trackingToken);
                                if (updated.Status != lastReportedStatus)
                                {
                                    lastReportedStatus = updated.Status;
                                    Line($"Broker operation status: {updated.Status}", LineType.VerboseDetails);
                                }
                                break;
                                // Hello and Finish frames need no handling here: the channel
                                // validates the handshake, and Finish ends the enumeration.
                        }
                    }
                }
                catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
                {
                    return await CancelBrokerOperationWhileStreaming(client, channel, operationId, stdout, stderr);
                }
                catch (OperationCanceledException)
                {
                    // Operation-timeout cancellation: surface any buffered output before
                    // letting the caller report the timeout failure.
                    stdout.Flush();
                    stderr.Flush();
                    throw;
                }
                catch (Exception ex) when (ex is BrokerEventFrameException or IOException)
                {
                    // The frame stream is corrupt or the transport failed; the operation
                    // itself is still running on the broker. Fall back to status polling.
                    stdout.Flush();
                    stderr.Flush();
                    Logger.Warn($"[AgentBroker] The operation event channel failed mid-stream; falling back to status polling: {ex}");
                    Line("Live output streaming was interrupted; progress will be tracked via status polling.", LineType.Information);
                    return null;
                }

                stdout.Flush();
                stderr.Flush();
            }

            BrokerStatusResponse status;
            try
            {
                status = await QueryBrokerTerminalStatus(client, operationId, trackingToken);
            }
            catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
            {
                return await CancelBrokerOperation(client, operationId);
            }

            return await InterpretBrokerTerminalStatus(status);
        }

        /// <summary>
        /// Queries the broker for the operation status, and keeps polling until a
        /// terminal status is reported. Unlike <see cref="WaitForBrokerTerminalStatus"/>,
        /// the first query happens immediately (no initial delay).
        /// </summary>
        private static async Task<BrokerStatusResponse> QueryBrokerTerminalStatus(
            BrokerClient client,
            string operationId,
            CancellationToken cancellationToken)
        {
            var status = await client.QueryStatus(
                new OperationStatusQuery { OperationId = operationId },
                cancellationToken);

            if (status.Status is BrokerOperationStatus.Completed
                or BrokerOperationStatus.Failed
                or BrokerOperationStatus.Canceled)
            {
                return status;
            }

            return await WaitForBrokerTerminalStatus(client, operationId, cancellationToken);
        }

        /// <summary>
        /// Polls the broker until the operation reaches a terminal status
        /// (Completed, Failed or Canceled).
        /// </summary>
        private static async Task<BrokerStatusResponse> WaitForBrokerTerminalStatus(
            BrokerClient client,
            string operationId,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                await Task.Delay(BrokerStatusPollIntervalMs, cancellationToken);

                var status = await client.QueryStatus(
                    new OperationStatusQuery { OperationId = operationId },
                    cancellationToken);

                if (status.Status is BrokerOperationStatus.Completed
                    or BrokerOperationStatus.Failed
                    or BrokerOperationStatus.Canceled)
                {
                    return status;
                }
            }
        }

        /// <summary>
        /// Requests broker-side cancellation of a running operation, then waits (bounded)
        /// for the operation to reach a terminal status. The remote process may win the
        /// race and complete or fail before the cancel takes effect; in that case the
        /// terminal status is honored instead of reporting a cancellation.
        /// </summary>
        private async Task<OperationVeredict> CancelBrokerOperation(BrokerClient client, string operationId)
        {
            await RequestBrokerCancel(client, operationId);
            return await ConfirmBrokerCancellation(client, operationId);
        }

        /// <summary>
        /// Cancellation flow used while consuming the event channel: after asking the
        /// broker to cancel, keeps draining the channel (bounded) so the tail of the
        /// process output and the Finish frame are honored, then confirms the terminal
        /// status over the regular status endpoint. If draining fails, falls back to
        /// the plain poll-based confirmation.
        /// </summary>
        private async Task<OperationVeredict> CancelBrokerOperationWhileStreaming(
            BrokerClient client,
            BrokerOperationEventChannel channel,
            string operationId,
            StreamedOutputLineBuffer stdout,
            StreamedOutputLineBuffer stderr)
        {
            await RequestBrokerCancel(client, operationId);

            try
            {
                using var drainTimeout = new CancellationTokenSource(BrokerCancelConfirmTimeout);
                await foreach (var frame in channel.ReadEvents(drainTimeout.Token))
                {
                    switch (frame)
                    {
                        case BrokerEventFrame.Stdout frameData:
                            stdout.Append(frameData.Data);
                            break;
                        case BrokerEventFrame.Stderr frameData:
                            stderr.Append(frameData.Data);
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[AgentBroker] Could not drain the event channel of canceled operation {operationId}: {ex}");
            }
            finally
            {
                stdout.Flush();
                stderr.Flush();
            }

            return await ConfirmBrokerCancellation(client, operationId);
        }

        /// <summary>
        /// Best-effort broker-side cancel request, bounded by
        /// <see cref="BrokerCancelRequestTimeout"/>. Failures are logged but not
        /// surfaced: the cancel request is idempotent, and the operation may already
        /// have reached a terminal state.
        /// </summary>
        private async Task RequestBrokerCancel(BrokerClient client, string operationId)
        {
            Line("Cancellation requested; asking broker to cancel the remote operation...", LineType.Information);

            try
            {
                using var cancelTimeout = new CancellationTokenSource(BrokerCancelRequestTimeout);
                var cancelResponse = await client.Cancel(
                    new OperationCancelQuery { OperationId = operationId },
                    cancelTimeout.Token);
                Line($"Broker acknowledged cancel request: {cancelResponse.Status}", LineType.VerboseDetails);
            }
            catch (Exception ex)
            {
                Logger.Warn($"[AgentBroker] Cancel request for operation {operationId} failed: {ex}");
                Line("Broker cancel request failed; checking final operation status...", LineType.Information);
            }
        }

        /// <summary>
        /// Waits (bounded) for a canceled operation to reach a terminal status. The
        /// remote process may win the race and complete or fail before the cancel takes
        /// effect; in that case the terminal status is honored instead of reporting a
        /// cancellation.
        /// </summary>
        private async Task<OperationVeredict> ConfirmBrokerCancellation(BrokerClient client, string operationId)
        {
            try
            {
                using var confirmTimeout = new CancellationTokenSource(BrokerCancelConfirmTimeout);
                var status = await QueryBrokerTerminalStatus(client, operationId, confirmTimeout.Token);
                _brokerOperationMayBeRunning = false;

                if (status.Status is not BrokerOperationStatus.Canceled)
                {
                    // The remote process finished before the cancel took effect.
                    Line($"Broker operation finished before cancellation took effect: {status.Status}", LineType.Information);
                    return await InterpretBrokerTerminalStatus(status);
                }
            }
            catch (Exception ex)
            {
                // The user asked for cancellation; do not surface polling failures as errors.
                Logger.Warn($"[AgentBroker] Could not confirm terminal status of canceled operation {operationId}: {ex}");
            }

            Line("Broker operation was canceled.", LineType.Information);
            return OperationVeredict.Canceled;
        }

        /// <summary>
        /// Maps a terminal broker status response to an operation veredict, setting
        /// failure metadata where appropriate.
        /// </summary>
        private async Task<OperationVeredict> InterpretBrokerTerminalStatus(BrokerStatusResponse status)
        {
            _brokerOperationMayBeRunning = false;
            Line($"Broker status: {status.Status}, exitCode={status.ExitCode}", LineType.Information);
            if (!string.IsNullOrWhiteSpace(status.Message))
            {
                Line($"  Message: {status.Message}", LineType.Information);
            }

            if (status.Status is BrokerOperationStatus.Canceled)
            {
                Line("Broker operation was canceled.", LineType.Information);
                return OperationVeredict.Canceled;
            }

            if (status.Status is BrokerOperationStatus.Completed)
            {
                // Feed the process output streamed over the event channel (if any) to
                // the manager's result parser, like the local process path does. Only
                // real process output is passed; internal informational lines are not.
                var veredict = await GetProcessVeredict(status.ExitCode ?? -1, _brokerStreamedOutput ?? []);
                if (veredict is OperationVeredict.Success or OperationVeredict.RestartRequired)
                {
                    Line("Operation completed successfully via agent broker.", LineType.Information);
                }
                else if (!string.IsNullOrWhiteSpace(status.Message))
                {
                    Metadata.FailureMessage = status.Message;
                }

                return veredict;
            }

            // Operation failed — surface a user-visible error.
            string reason = string.IsNullOrWhiteSpace(status.Message)
                ? CoreTools.Translate(
                    "The package manager run by the Devolutions Agent reported an error (exit code {0}).",
                    status.ExitCode?.ToString() ?? "?")
                : status.Message;
            Line($"Operation failed via broker: {reason}", LineType.Error);
            Metadata.FailureTitle = CoreTools.Translate("Operation failed via broker");
            Metadata.FailureMessage = reason;
            return OperationVeredict.Failure;
        }

        /// <summary>
        /// Fails the operation because the agent broker is unreachable: brokered operations
        /// must not fall back to local execution, since policy evaluation and kill/pre/post
        /// actions are owned by the broker. Sets the failure metadata and raises
        /// <see cref="BrokerUnavailable"/> so the UI can notify the user.
        /// </summary>
        private async Task<OperationVeredict> HandleBrokerUnavailable()
        {
            Line("Agent broker is not available. The operation cannot continue.", LineType.Error);
            Logger.Error("[AgentBroker] Broker not available, aborting operation");
            BrokerUnreachableCause cause = await DiagnoseUnreachableBroker();
            Logger.Info($"[AgentBroker] Unreachable broker diagnosis: {cause}");
            BrokerFailureDescription failure = BrokerFailureDescriber.DescribeUnreachable(cause)
                ?? new BrokerFailureDescription(
                    CoreTools.Translate("Agent broker unavailable"),
                    CoreTools.Translate(
                        "The Devolutions Agent broker is not available. The operation cannot be performed. Please ensure the Devolutions Agent is installed and running."));
            Metadata.FailureTitle = failure.Title;
            Metadata.FailureMessage = failure.Message;
            BrokerUnavailable?.Invoke(this, failure);
            return OperationVeredict.Failure;
        }

        private async Task<BrokerUnreachableCause> DiagnoseUnreachableBroker()
        {
            Func<CancellationToken, Task<BrokerUnreachableCause>> diagnose =
                BrokerUnreachableDiagnosis
                ?? (BrokerTransportFactory is null
                    ? BrokerReachability.DiagnoseAsync
                    : _ => Task.FromResult(BrokerUnreachableCause.Unknown));
            try
            {
                return await diagnose(CancellationToken);
            }
            catch (Exception ex)
            {
                Logger.Warn($"[AgentBroker] Could not diagnose why the broker is unreachable: {ex}");
                return BrokerUnreachableCause.Unknown;
            }
        }

        /// <summary>
        /// Buffers streamed process output and emits it line by line through
        /// <see cref="AbstractOperation.Line"/>, mirroring the local process reader:
        /// LF-terminated text is emitted with the configured line type, while
        /// CR-terminated text (progress bars) is emitted as a progress indicator and
        /// promoted to a regular line when followed by a bare LF. Regular (non-progress)
        /// lines are also recorded in <paramref name="capturedOutput"/> so the manager's
        /// result parser receives only real process output.
        /// </summary>
        private sealed class StreamedOutputLineBuffer(
            PackageOperation owner,
            LineType lineType,
            List<string> capturedOutput)
        {
            private readonly StringBuilder _pending = new();
            private string? _lastLineBeforeLF;

            public void Append(string data)
            {
                ReadOnlySpan<char> remaining = data;
                while (!remaining.IsEmpty)
                {
                    int terminatorIndex = remaining.IndexOfAny('\r', '\n');
                    if (terminatorIndex < 0)
                    {
                        _pending.Append(remaining);
                        break;
                    }

                    _pending.Append(remaining[..terminatorIndex]);
                    char terminator = remaining[terminatorIndex];
                    remaining = remaining[(terminatorIndex + 1)..];

                    if (terminator == '\n')
                    {
                        if (_pending.Length == 0)
                        {
                            // A bare LF after a CR-terminated line (CRLF): promote the
                            // progress line to a regular line.
                            if (_lastLineBeforeLF is not null)
                            {
                                EmitLine(_lastLineBeforeLF);
                                _lastLineBeforeLF = null;
                            }

                            continue;
                        }

                        EmitLine(_pending.ToString());
                        _pending.Clear();
                        // New text arrived after the CR: the progress line was
                        // superseded and must not be promoted by a later bare LF.
                        _lastLineBeforeLF = null;
                    }
                    else
                    {
                        if (_pending.Length == 0)
                        {
                            continue;
                        }

                        _lastLineBeforeLF = _pending.ToString();
                        owner.Line(_lastLineBeforeLF, LineType.ProgressIndicator);
                        _pending.Clear();
                    }
                }
            }

            /// <summary>
            /// Emits any remaining partial line (e.g. output not terminated by a newline
            /// when the channel finished).
            /// </summary>
            public void Flush()
            {
                if (_pending.Length > 0)
                {
                    EmitLine(_pending.ToString());
                    _pending.Clear();
                }

                _lastLineBeforeLF = null;
            }

            private void EmitLine(string line)
            {
                owner.Line(line, lineType);
                capturedOutput.Add(line);
            }
        }

        /// <summary>
        /// Whether the Agent's capabilities cover this package's next update as it would send it
        /// (<see cref="BrokerRequestBuilder.CapabilitiesAccept"/>): its scope and architecture
        /// included, which the Agent checks before any policy. False when that request cannot be built.
        /// </summary>
        public static async Task<bool> AgentAcceptsNextUpdateAsync(
            IPackage package, InstallOptions options, CancellationToken cancellationToken)
        {
            PackageOperationRequest request;
            try
            {
                (request, _) = BuildNextUpdateRequest(package, options);
            }
            catch (BrokerRequestValidationException)
            {
                return false;
            }
            using var client = CreateBrokerClient(requestedElevation: false);
            return BrokerRequestBuilder.CapabilitiesAccept(await client.GetCapabilities(cancellationToken), request);
        }

        /// <summary>
        /// The request this package's next update would send: built as that update would, not
        /// with what a retry of the last run left in the overrides (WinGet's retry without scope
        /// and architecture omits the scope a rule may deny), and with what the manager changes
        /// in the options of every update (WinGet's architecture for a package named for one), on
        /// a copy.
        /// </summary>
        private static (PackageOperationRequest Request, InstallOptions Options) BuildNextUpdateRequest(
            IPackage package, InstallOptions options)
        {
            options = options.Copy();
            lock (OverridesLocks.GetValue(package, _ => new Lock()))
            {
                OverridenInstallationOptions before = package.OverridenOptions;
                try
                {
                    package.OverridenOptions = WithoutRetryState(before);
                    package.Manager.OperationHelper.ApplyOperationOverrides(package, options, OperationType.Update);
                    return (BrokerRequestBuilder.Build(
                        package,
                        options,
                        OperationType.Update,
                        GetBrokerInstallLocation(package, options, OperationType.Update)), options);
                }
                finally
                {
                    package.OverridenOptions = before;
                }
            }
        }

        /// <summary>The rule identifier the broker reports for a request it refused before evaluating any rule.</summary>
        internal const string BrokerValidationFailureRuleId = "<validation-failure>";

        /// <summary>The most versions <see cref="AgentPolicyDeniesElevatedUpdateAsync"/> asks about besides none.</summary>
        internal const int MaxVersionsAskedAbout = 16;

        /// <summary>
        /// Whether a rule of the Devolutions Agent policy explicitly denies updating this package
        /// elevated, as the request that update would send. Nothing runs: the Agent only evaluates
        /// it. The default decision does not count, since a rule allowing elevated updates outranks
        /// it. Throws when the request cannot be built or the Agent cannot be asked.
        /// </summary>
        /// <param name="versionsToAskAbout">
        /// Versions the next update might install that a rule limited to versions names (its exact
        /// versions, its range's bounds): a request without a version matches no such rule, so it
        /// is asked about with each of them too.
        /// </param>
        public static async Task<bool> AgentPolicyDeniesElevatedUpdateAsync(
            IPackage package,
            InstallOptions options,
            CancellationToken cancellationToken,
            IReadOnlyCollection<string>? versionsToAskAbout = null)
        {
            (PackageOperationRequest request, options) = BuildNextUpdateRequest(package, options);
            // A later update installs a later version, which is unknown: asked about with no
            // version, which a rule limited to versions never matches, and with each version such
            // a rule names, so that one denying, say, every 3.x release counts. A version this
            // package's request could not carry (another manager's syntax) cannot be its next one.
            string[] named =
            [
                .. (versionsToAskAbout ?? [])
                    .Where(version => !string.IsNullOrWhiteSpace(version))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(version => BrokerRequestValidator.CanNameVersion(package, version)),
            ];
            // Asking about only some of them could miss the one rule that denies the update.
            if (named.Length > MaxVersionsAskedAbout)
            {
                Logger.Warn($"[ElevatedUpdates] Too many versions limit Deny rules that may apply to {package.Id} ({named.Length}): its update is taken as denied");
                return true;
            }
            string?[] versions = [null, .. named];
            // An update that starts unelevated (Chocolatey) is retried elevated: both are asked.
            bool startsElevated = await AgentUpdateStartsElevatedAsync(package, options);
            bool[] elevations = startsElevated ? [true] : [false, true];
            foreach (bool elevated in elevations)
            {
                using var client = CreateBrokerClient(requestedElevation: elevated);
                await client.GetCapabilities(cancellationToken);
                foreach (string? version in versions)
                {
                    request.Package.Version = version;
                    BrokerDecisionInfo decision = (await client.Evaluate(request, cancellationToken)).Decision;
                    // A version the Agent refuses to read was only a sample: no rule decided it.
                    if (version is not null
                        && string.Equals(decision.RuleId, BrokerValidationFailureRuleId, StringComparison.Ordinal))
                        continue;
                    if (decision.Decision != BrokerDecision.Allow && !IsDefaultDecision(decision))
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Whether an update sent to the Agent starts elevated: as the saved options ask, or as the
        /// manager requires on the Agent's route (WinGet's machine-scope installers), but not for an
        /// elevation a run here learned (Chocolatey's retry after access was denied). The package's
        /// overrides are as they were afterwards.
        /// </summary>
        public static Task<bool> AgentUpdateStartsElevatedAsync(IPackage package, InstallOptions options) =>
            // In a flow of its own, so the Agent's route it sets reaches no caller.
            Task.Run(() =>
            {
                lock (OverridesLocks.GetValue(package, _ => new Lock()))
                {
                    OverridenInstallationOptions before = package.OverridenOptions;
                    try
                    {
                        package.OverridenOptions = WithoutRetryState(before);
                        OperationRoute.Begin().Value = true;
                        package.Manager.OperationHelper.ApplyElevationRequirements(package, options, OperationType.Update);
                        return BrokerRequestValidator.RequestsElevation(package, options);
                    }
                    finally
                    {
                        package.OverridenOptions = before;
                    }
                }
            });

        /// <summary>
        /// The overrides a fresh update sent to the Agent starts from: without what a retry of a run
        /// here learned (elevation, -AllowClobber, WinGet's local identifier and its retry without
        /// scope and architecture), as a run built for the Agent gives them back when it ends.
        /// </summary>
        private static OverridenInstallationOptions WithoutRetryState(OverridenInstallationOptions overrides)
        {
            overrides.RunAsAdministrator = null;
            overrides.PowerShell_AllowClobber = false;
            overrides.WinGet_UseLocalIdentifier = false;
            overrides.WinGet_DropArchAndScope = false;
            return overrides;
        }

        private static BrokerClient CreateBrokerClient(bool requestedElevation) =>
            BrokerClientFactory.Create(
                requestedElevation ? BrokerElevation.Elevated : BrokerElevation.Standard,
                BrokerTransportFactory?.Invoke());

        private static string GetEffectiveUser()
        {
            if (string.IsNullOrWhiteSpace(Environment.UserDomainName))
            {
                return Environment.UserName;
            }

            return $"{Environment.UserDomainName}\\{Environment.UserName}";
        }

        protected sealed override OperationStallPolicy? GetStallPolicy() =>
            Package.Manager.OperationHelper.GetStallPolicy(Package, CommandRole);

        protected sealed override Task<OperationVeredict> GetProcessVeredict(
            int ReturnCode,
            List<string> Output
        )
        {
            FailedBecauseApplicationRunning = false;
            LockingProcesses = [];
            _failedBecauseFileInUse = false;
            FailedBecauseUpdateNotSupported = false;
            FailureChangedPackage = false;
            WaitsForWindowsInstallerBeforeNextAttempt = false;
            FailedBecauseWindowsInstallerBusy = false;

            if (StalledOn is { } stall)
            {
                Metadata.FailureTitle = _genericFailureTitle;
                Metadata.FailureMessage = stall.Explanation;
                return Task.FromResult(OperationVeredict.Failure);
            }

            OperationVeredict veredict;
            lock (OverridesLock)
            {
                var ownBefore = Package.OverridenOptions;
                bool? specifiedVersion = Package.OverridenOptions.WinGet_SpecifyVersion;
                veredict = Package.Manager.OperationHelper.GetResult(
                    Package,
                    CommandRole,
                    Output,
                    ReturnCode,
                    Options
                );
                // An uninstall-previous step names the superseded version: retried without it,
                // it could select the copy the update just installed.
                if (KeepsLocalRoute && CommandRole is OperationType.Uninstall
                    && veredict is OperationVeredict.AutoRetry
                    && specifiedVersion is not false && Package.OverridenOptions.WinGet_SpecifyVersion is false)
                {
                    var overrides = Package.OverridenOptions;
                    overrides.WinGet_SpecifyVersion = specifiedVersion;
                    Package.OverridenOptions = overrides;
                    Line(
                        $"Version {Package.VersionString} of {Package.Id} cannot be found to uninstall it, and UniGetUI does not uninstall it without naming its version.",
                        LineType.Error);
                    veredict = OperationVeredict.Failure;
                }
                NoteOwnOverrides(ownBefore);
            }

            // The helper reads exit code 999 from the elevator as the prompt being dismissed.
            // On Unix, sudo and pkexec report a refused prompt in their own way.
            ElevationPromptDismissed = !RanThroughAgent
                && !CancellationToken.IsCancellationRequested
                && ((veredict is OperationVeredict.Canceled && ReturnCode is 999)
                    || ElevatorRefusedToRunTheCommand(ReturnCode));
#if WINDOWS
            if (Package.Manager is WinGet winget && winget.ReportedWindowsInstallerBusy(Output, ReturnCode))
            {
                if (veredict is OperationVeredict.AutoRetry && _windowsInstallerBusyRetries < MaxWindowsInstallerBusyRetries)
                {
                    _windowsInstallerBusyRetries++;
                    WaitsForWindowsInstallerBeforeNextAttempt = true;
                    Logger.Warn(
                        $"Another Windows Installer operation was in progress during the {CommandRole} of {Package.Id}; "
                        + $"retrying once it finishes (attempt {_windowsInstallerBusyRetries} of {MaxWindowsInstallerBusyRetries})"
                    );
                }
                else if (veredict is OperationVeredict.AutoRetry)
                {
                    veredict = OperationVeredict.Failure;
                }
                FailedBecauseWindowsInstallerBusy = veredict is OperationVeredict.Failure;
            }
            else
            {
                _windowsInstallerBusyRetries = 0;
            }
#endif
            Metadata.FailureTitle = _genericFailureTitle;
            Metadata.FailureMessage = _genericFailureMessage;
            if (veredict is OperationVeredict.Failure)
            {
                if (
                    Package.Manager.OperationHelper.GetFailureExplanation(
                        Package,
                        CommandRole,
                        Output,
                        ReturnCode,
                        Options
                    )
                    is { Length: > 0 } explanation
                )
                    Metadata.FailureMessage = explanation;
                FailureChangedPackage = Package.Manager.OperationHelper.FailedOperationChangedPackage(
                    Package,
                    CommandRole,
                    Output,
                    ReturnCode,
                    Options
                );
                if (CommandRole is OperationType.Update)
                {
                    ExplainNotApplicableUpdate(Output, ReturnCode);
                    FailedBecauseUpdateNotSupported =
                        Package.Manager.OperationHelper.UpdateWasRefusedByPublisher(Output, ReturnCode);
                }
                ExplainInstallerHashMismatch(ReturnCode);
                ExplainApplicationCurrentlyRunning(Output, ReturnCode);
                ExplainFileInUse(Output);
                ExplainLockingProcesses();
                if (!FailureChangedPackage)
                    ExplainUninstalledByTheReinstall();
            }

            return Task.FromResult(veredict);
        }

        // The programs were found after a run here; one through the Agent closes nothing locally.
        public static bool CanRetryClosingLockingApps(PackageOperation operation)
            => !operation.RanThroughAgent
               && operation.LockingProcesses.Any(process => process.CanBeClosed);

        public static bool CanRetryClosingRunningApp(PackageOperation operation)
        {
            if (!operation.FailedBecauseApplicationRunning)
                return false;
            return GetRunningCloseProcessNames(operation.Package).Count > 0;
        }

        internal static IReadOnlyList<string> GuessCloseProcessNames(IPackage package)
        {
            var names = new List<string>();
            AddProcessName(names, package.Name);
            int separator = package.Id.LastIndexOf('.');
            string idTail = separator >= 0 ? package.Id[(separator + 1)..] : package.Id;
            AddProcessName(names, idTail);
            return names;
        }

        /// <summary>Replaces the running-process lookup in tests, so none is closed.</summary>
        internal static Func<IPackage, IReadOnlyList<string>>? RunningCloseProcessNamesForTests;

        internal static IReadOnlyList<string> GetRunningCloseProcessNames(IPackage package)
        {
            if (RunningCloseProcessNamesForTests is { } forTests)
                return forTests(package);
            var running = new List<string>();
            foreach (var name in GuessCloseProcessNames(package))
            {
                if (HasRunningProcess(name))
                    running.Add(name);
            }
            return running;
        }

        private static void AddProcessName(List<string> names, string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return;
            string name = candidate.Trim();
            if (name.IndexOfAny([' ', '\\', '/', ':']) >= 0)
                return;
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                name = name[..^4];
            if (IsCurrentProcessName(name))
                return;
            if (names.Exists(existing => existing.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return;
            names.Add(name);
        }

        private static bool IsCurrentProcessName(string name)
        {
            using Process currentProcess = Process.GetCurrentProcess();
            return name.Equals(currentProcess.ProcessName, StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasRunningProcess(string name)
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                return processes.Length > 0;
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }
        }

        private void QueueCloseRunningAppAttempt()
        {
            // Where they are closed is known only once the retry's route is decided: by the Agent
            // (CloseLockingProcessesThroughAgent), or here (GetAttemptPreOperations).
            _closeRunningAppProcessNames = GetRunningCloseProcessNames(Package);
        }

        private void AddBrokerKillBeforeOperation(IReadOnlyList<string> names)
        {
            foreach (var processName in names)
            {
                if (
                    Options.KillBeforeOperation.Exists(existing =>
                        existing.Equals(processName, StringComparison.OrdinalIgnoreCase)
                    )
                )
                    continue;

                Options.KillBeforeOperation.Add(processName);
                _brokerKillBeforeOperationAdded.Add(processName);
            }
        }

        /// <summary>
        /// The options with the programs this retry closes through the Agent, which are added only
        /// once the route is decided: the request is checked with them, so one the Agent refuses
        /// (Cargo's kill actions) does not run here merely because the Agent is away.
        /// </summary>
        private InstallOptions WithPendingAgentKillActions()
        {
            string[] pending =
            [
                .. _lockingProcessesToClose
                    .Select(process => process.ExecutableName)
                    .Concat(_closeRunningAppProcessNames)
                    .Where(name => name.Length > 0
                        && !Options.KillBeforeOperation.Contains(name, StringComparer.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase),
            ];
            if (pending.Length == 0)
                return Options;
            InstallOptions options = Options.Copy();
            options.KillBeforeOperation = [.. options.KillBeforeOperation, .. pending];
            return options;
        }

        /// <summary>
        /// Programs the user chose to close for a retry (found locking the package's files after a
        /// run here, or running the app) are closed by the Agent, by executable name, when the
        /// retry goes through it.
        /// </summary>
        private void CloseLockingProcessesThroughAgent()
        {
            AddBrokerKillBeforeOperation(_closeRunningAppProcessNames);
            _closeRunningAppProcessNames = [];
            if (_lockingProcessesToClose.Count == 0)
                return;

            AddBrokerKillBeforeOperation([
                .. _lockingProcessesToClose
                    .Select(process => process.ExecutableName)
                    .Where(name => name.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase),
            ]);
            foreach (LockingProcess process in _lockingProcessesToClose.Where(process => process.ExecutableName.Length == 0))
                Logger.Warn($"[AgentBroker] {process.DisplayName} locks files of {Package.Id} but has no executable name the Agent can close");
        }

        private void ClearCloseRunningAppAttempt()
        {
            _closeRunningAppProcessNames = [];
            _lockingProcessesToClose = [];
            foreach (var processName in _brokerKillBeforeOperationAdded)
                Options.KillBeforeOperation.Remove(processName);
            _brokerKillBeforeOperationAdded.Clear();
        }

        protected override IReadOnlyList<InnerOperation> GetAttemptPreOperations()
        {
            var ops = new List<InnerOperation>(_closeRunningAppProcessNames.Count + 1);
            if (_builtForAgent && !RoutesThroughAgent)
            {
                // What the Agent would have run before the operation, in the same order.
                ops.AddRange(_localOnlyPreOperations);
                foreach (var processName in _brokerKillBeforeOperationAdded)
                {
                    ops.Add(
                        new InnerOperation(
                            new KillProcessOperation(processName, forceKill: true),
                            mustSucceed: false
                        )
                    );
                }
            }
            // Closed here only for a retry that runs here too.
            if (_lockingProcessesToClose.Count > 0 && !RoutesThroughAgent)
            {
                ops.Add(
                    new InnerOperation(
                        new CloseLockingProcessesOperation(_lockingProcessesToClose),
                        mustSucceed: false
                    )
                );
            }
            foreach (var processName in _closeRunningAppProcessNames)
            {
                ops.Add(
                    new InnerOperation(
                        new KillProcessOperation(processName, forceKill: true),
                        mustSucceed: false
                    )
                );
            }
            if (_uninstallBeforeReinstall is not null)
            {
                bool uninstalled =
                    _uninstallBeforeReinstall.Status is OperationStatus.Succeeded
                    || IsKnownToBeUninstalled(Package);
                _reinstallsThisAttempt = uninstalled || !RoutesThroughAgent;
                if (_reinstallsThisAttempt && !uninstalled)
                    ops.Add(new InnerOperation(_uninstallBeforeReinstall, mustSucceed: true));
            }
            return ops;
        }

        protected override IReadOnlyList<InnerOperation> GetRunPostOperations() =>
            _builtForAgent && !RoutesThroughAgent ? _localOnlyPostOperations : [];

        // An operation built for the local route that runs through the Agent (turned on since)
        // leaves its kill actions, pre/post commands and uninstall-previous to the Agent, whose
        // request carries them so that its policy is asked before any of them runs: their local
        // copies do not run, here or a second time. Prerequisites still do.
        private bool LeavesFixedActionsToAgent => !_builtForAgent && RoutesThroughAgent;

        protected override bool RunsFixedPreOperation(InnerOperation preOperation) =>
            !(LeavesFixedActionsToAgent
                && !ReferenceEquals(preOperation.Operation, _fixedPrerequisite)
                && preOperation.Operation is KillProcessOperation or PrePostOperation);

        protected override bool RunsFixedPostOperation(InnerOperation postOperation) =>
            !(RoutesThroughAgent && postOperation.Operation is PackageOperation { KeepsLocalRoute: true })
            && !(LeavesFixedActionsToAgent && postOperation.Operation is PrePostOperation);

        private void ExplainApplicationCurrentlyRunning(List<string> output, int returnCode)
        {
#if WINDOWS
            if (Package.Manager is not WinGet winget)
                return;
            if (!winget.ReportedApplicationCurrentlyRunning(returnCode))
                return;

            FailedBecauseApplicationRunning = true;
            Metadata.FailureMessage = CoreTools.Translate(
                "{package} is currently running. Close it and try again",
                new Dictionary<string, object?> { { "package", Package.Name } }
            );
#endif
        }

        private void ExplainUninstalledByTheReinstall()
        {
            UninstallPackageOperation? uninstall = Role is OperationType.Update
                ? _uninstallBeforeReinstall
                : _uninstallPrerequisite;
            if (CommandRole is not OperationType.Install || uninstall?.Status is not OperationStatus.Succeeded)
                return;

            string version = Options.Version.Length > 0 ? Options.Version
                : Package.IsUpgradable ? Package.NewVersionString
                : "";
            string uninstalled = version.Length > 0
                ? CoreTools.Translate(
                    "{package} was uninstalled so that version {version} could be installed, but the installation failed, so {package} is no longer installed. Retry, or install it again.",
                    new Dictionary<string, object?> { { "package", Package.Name }, { "version", version } }
                )
                : CoreTools.Translate(
                    "{package} was uninstalled so that it could be installed again, but the installation failed, so {package} is no longer installed. Retry, or install it again.",
                    new Dictionary<string, object?> { { "package", Package.Name } }
                );
            Metadata.FailureMessage =
                Metadata.FailureMessage == _genericFailureMessage
                    ? uninstalled
                    : $"{uninstalled} {Metadata.FailureMessage}";
        }

        private void ExplainFileInUse(List<string> output)
        {
            if (
                !output.Any(line =>
                    line.Contains("[WinError 32]", StringComparison.Ordinal)
                    || line.Contains("0x80073D02", StringComparison.OrdinalIgnoreCase)
                )
            )
            {
                return;
            }

            _failedBecauseFileInUse = true;
            Metadata.FailureMessage = CoreTools.Translate(
                "A file of {package} is in use by another program. Close any program that may be using it, then try again",
                new Dictionary<string, object?> { { "package", Package.Name } }
            );
        }

        private void ExplainLockingProcesses()
        {
            bool explainable =
                Metadata.FailureMessage == _genericFailureMessage
                || FailedBecauseApplicationRunning
                || _failedBecauseFileInUse;
            if (!explainable || !LockingProcessFinder.IsAvailable)
                return;

            string? installLocation;
            try
            {
                installLocation = Package.Manager.DetailsHelper.GetInstallLocation(Package);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not read the install location of {Package.Id} to find the programs using it");
                Logger.Warn(ex);
                return;
            }
            var lockingProcesses = LockingProcessFinder.FindInFolder(installLocation);
            if (lockingProcesses.Count == 0)
                return;

            Logger.Warn(
                $"The {CommandRole} of {Package.Id} failed while these programs were using files in \"{installLocation}\": "
                + string.Join(", ", lockingProcesses.Select(process => $"{process.DisplayName} (pid={process.ProcessId}, {process.Kind})"))
            );

            var closable = lockingProcesses.Where(process => process.CanBeClosed).ToArray();
            if (closable.Length == 0)
                return;

            LockingProcesses = closable;
            Metadata.FailureMessage = string.Join(
                "\n",
                CoreTools.Translate(
                    "{package} is in use by these programs:",
                    new Dictionary<string, object?> { { "package", Package.Name } }
                ),
                LockingProcessNames.BulletList(closable),
                CoreTools.Translate("Close them, then try again")
            );
        }

        private void ExplainNotApplicableUpdate(List<string> output, int returnCode)
        {
#if WINDOWS
            if (Package.Manager is not WinGet winget)
                return;

            if (!winget.ReportedUpdateNotApplicable(output, returnCode))
                return;

            if (winget.ReportedDifferentInstallTechnology(output))
            {
                Metadata.FailureMessage = CoreTools.Translate(
                    "The new version of {package} is installed differently from the one you have. Turn on \"Uninstall, then reinstall when updated\" for it in its installation options, then update it again",
                    new Dictionary<string, object?> { { "package", Package.Name } }
                );
                return;
            }

            if (winget.ReportedUnconfirmedUpgradeLookup(Package))
            {
                Metadata.FailureMessage = CoreTools.Translate(
                    "{package} could not be updated because its package source was busy or unreachable. Try again in a few minutes",
                    new Dictionary<string, object?> { { "package", Package.Name } }
                );
                return;
            }

            Metadata.FailureMessage = CoreTools.Translate(
                "{package} may already be up to date, or no installer matches this system",
                new Dictionary<string, object?> { { "package", Package.Name } }
            );
#endif
        }

        public static bool CanIgnoreUpdatesAfterFailure(PackageOperation operation) =>
            operation.FailedBecauseUpdateNotSupported;

        public static bool IsWorthRetryingInBulk(AbstractOperation operation) =>
            operation is not PackageOperation { FailedBecauseUpdateNotSupported: true };

        private void ExplainInstallerHashMismatch(int returnCode)
        {
#if WINDOWS
            if (Package.Manager is not WinGet winget)
                return;

            if (!winget.ReportedInstallerHashMismatch(returnCode))
                return;

            Metadata.FailureMessage = CoreTools.Translate(
                "The installer for {package} does not match the hash in its manifest",
                new Dictionary<string, object?> { { "package", Package.Name } }
            );

            Line(
                WillRunElevated && !winget.HonorsIntegrityCheckSkipWhenElevated
                    ? CoreTools.Translate(
                        "The package manifest is likely out of date. WinGet cannot skip this check while running as administrator."
                    )
                    : CoreTools.Translate(
                        "The package manifest is likely out of date. Skipping this check requires WinGet's InstallerHashOverride administrator setting."
                    ),
                LineType.Error
            );
#endif
        }

        private static bool IsWinGetManager(IPackageManager manager)
        {
#if WINDOWS
            return manager is WinGet;
#else
            return false;
#endif
        }

        /// <summary>
        /// Resolves the install location to send in a broker request, matching the local
        /// execution path: for WinGet updates this uses the portable-install safeguard
        /// (registry-detected location, saved value only under WinGetForceLocationOnUpdate);
        /// for installs (and non-WinGet updates) the configured custom location; for
        /// uninstalls nothing.
        /// </summary>
        private string? GetBrokerEffectiveInstallLocation() =>
            GetBrokerInstallLocation(Package, Options, CommandRole);

        /// <summary>
        /// The install location a brokered operation sends for the given package, options and role.
        /// Shared with the installation options dialog so that it checks the same value.
        /// </summary>
        public static string? GetBrokerInstallLocation(IPackage package, InstallOptions options, OperationType role)
        {
            switch (role)
            {
                case OperationType.Update:
#if WINDOWS
                    if (IsWinGetManager(package.Manager))
                    {
                        return WinGetPkgOperationHelper.GetEffectiveUpdateLocation(package, options);
                    }
#endif
                    goto case OperationType.Install;
                case OperationType.Install:
                    return string.IsNullOrWhiteSpace(options.CustomInstallLocation)
                        ? null
                        : options.CustomInstallLocation;
                default:
                    return null;
            }
        }

        protected async Task<IPackage> ResolveInstalledPackageSnapshotAsync(
            string fallbackVersion,
            bool preferFallbackVersionWhenMissing = false
        )
        {
            try
            {
                var installedMatches = await Task.Run(() =>
                    Package
                        .Manager.GetInstalledPackages()
                        .Where(candidate => candidate.IsSamePackageAs(Package))
                        .ToArray()
                );

                // Never adopt a copy installed in a different scope than the one this operation targets,
                // resolved with the same precedence the manager helpers use
                string? effectiveScope = Package.OverridenOptions.Scope ?? Options.InstallationScope;
                string? targetScope = string.IsNullOrWhiteSpace(effectiveScope)
                    ? null
                    : effectiveScope.ToLowerInvariant();

                // IsSamePackageAs keys on the display name, which can alias distinct canonical sources
                if (Package.Manager.Capabilities.InstalledPackagesKeepTheirSource)
                {
                    installedMatches = installedMatches
                        .Where(candidate => candidate.Source.Name == Package.Source.Name)
                        .ToArray();
                }
                if (targetScope is not null && Package.Manager.Capabilities.ReportsReliableInstalledScope)
                {
                    installedMatches = installedMatches
                        .Where(candidate =>
                            candidate.NormalizedReportedScope is null
                            || candidate.NormalizedReportedScope == targetScope)
                        .ToArray();
                }

                if (installedMatches.Length > 0)
                {
                    if (!string.IsNullOrWhiteSpace(fallbackVersion))
                    {
                        var exactMatches = installedMatches
                            .Where(candidate =>
                                candidate.VersionString.Equals(
                                    fallbackVersion,
                                    StringComparison.OrdinalIgnoreCase
                                ))
                            .ToArray();
                        if (exactMatches.Length > 0)
                        {
                            return SpansSeveralScopes(exactMatches)
                                ? CreateSyntheticInstalledPackage(fallbackVersion)
                                : exactMatches[0];
                        }

                        if (preferFallbackVersionWhenMissing)
                        {
                            return CreateSyntheticInstalledPackage(fallbackVersion);
                        }
                    }

                    // Without a known target scope, copies in several scopes cannot be told apart
                    if (SpansSeveralScopes(installedMatches))
                    {
                        return CreateSyntheticInstalledPackage(fallbackVersion);
                    }

                    return installedMatches
                        .OrderByDescending(candidate => candidate.NormalizedVersion)
                        .First();
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(
                    $"Could not resolve the installed snapshot for package {Package.Id}; falling back to synthetic state"
                );
                Logger.Warn(ex);
            }

            return CreateSyntheticInstalledPackage(fallbackVersion);
        }

        private static bool SpansSeveralScopes(IEnumerable<IPackage> packages) =>
            packages.Select(p => p.NormalizedReportedScope).Distinct().Count() > 1;

        private IPackage CreateSyntheticInstalledPackage(string version)
        {
            return new Package(
                Package.Name,
                Package.Id,
                version,
                Package.Source,
                Package.Manager,
                Package.OverridenOptions
            );
        }

        public override Task<Uri> GetOperationIcon()
        {
            return TaskRecycler<Uri>.RunOrAttachAsync(Package.GetIconUrl);
        }

        private static IReadOnlyList<InnerOperation> _getPreInstallOps(
            InstallOptions opts,
            OperationType role,
            bool brokered,
            AbstractOperation? preReq = null
        )
        {
            List<InnerOperation> l = new();
            if (preReq is not null)
                l.Add(
                    new(
                        preReq,
                        mustSucceed: true,
                        skipOnceSucceeded: role is OperationType.Install
                            && preReq is UninstallPackageOperation
                    )
                );

            // For brokered operations the kill/pre/post actions are owned by the broker:
            // they are carried in the broker request so that policy is evaluated before
            // anything runs, and must not also be executed locally.
            if (brokered)
                return l;

            foreach (var process in opts.KillBeforeOperation)
                l.Add(new InnerOperation(new KillProcessOperation(process), mustSucceed: true));

            if (role is OperationType.Install && opts.PreInstallCommand.Any())
                l.Add(
                    new(new PrePostOperation(opts.PreInstallCommand), opts.AbortOnPreInstallFail)
                );
            else if (role is OperationType.Update && opts.PreUpdateCommand.Any())
                l.Add(new(new PrePostOperation(opts.PreUpdateCommand), opts.AbortOnPreUpdateFail));
            else if (role is OperationType.Uninstall && opts.PreUninstallCommand.Any())
                l.Add(
                    new(
                        new PrePostOperation(opts.PreUninstallCommand),
                        opts.AbortOnPreUninstallFail
                    )
                );

            return l;
        }

        public static bool SupportsUninstallBeforeUpdate(IPackage package) =>
            SupportsUninstallBeforeUpdate(package, IsBrokerEligible(package));

        private static bool SupportsUninstallBeforeUpdate(IPackage package, bool brokered) =>
            package.Manager.Capabilities.CanUninstall
            && package.Manager.Capabilities.CanReinstallOnUpdate
            && (
                !package.Manager.Capabilities.ReinstallsOnUpdateOnlyGlobalPackages
                || package.OverridenOptions.Scope == PackageScope.Global
            )
            && !brokered;

        public static bool IsLeftOutOfBulkUpdates(IPackage package, InstallOptions options) =>
            package.RequiresReinstallToUpdate && !options.UninstallBeforeUpdate;

        public static async Task<IReadOnlyList<IPackage>> WithoutUpdatesLeftOutOfBulkAsync(
            IEnumerable<IPackage> packages
        )
        {
            List<IPackage> kept = [];
            foreach (IPackage package in packages)
            {
                if (
                    !package.RequiresReinstallToUpdate
                    || !IsLeftOutOfBulkUpdates(
                        package,
                        await InstallOptionsFactory.LoadApplicableAsync(package)
                    )
                )
                {
                    kept.Add(package);
                }
            }

            return kept;
        }

        protected override async Task<string?> RefusalBeforeStartAsync()
        {
            if (_uninstallPrerequisite is not null)
            {
                lock (OverridesLock)
                    _overridesBeforePrerequisite = Package.OverridenOptions;
            }

            if (RefusalBeforeStart() is { } refusal)
                return refusal;

            // Before the pre-operations, which depend on it.
            await ResolveRouteAsync();

            // The Agent closes programs by their executable: one chosen to close whose executable
            // is unknown would stay open, keep its files locked and fail the retry the same way.
            if (RoutesThroughAgent
                && _lockingProcessesToClose.FirstOrDefault(process => process.ExecutableName.Length == 0) is { } unnamed)
            {
                Metadata.FailureTitle = CoreTools.Translate("Operation failed via broker");
                Metadata.FailureMessage = CoreTools.Translate(
                    "{0} keeps files of {1} open, and UniGetUI cannot tell its executable, which Devolutions Agent needs to close it. Close {0} yourself, then try again.",
                    unnamed.DisplayName, Package.Name);
                return Metadata.FailureMessage;
            }

            // A step that keeps the local route, or a run that goes here instead of through the
            // Agent, runs its kill actions and pre-command before its first attempt: a policy
            // denial, or elevation this account cannot approve, stops it before them. What the
            // policy allowed may have changed while it was asked (another operation's overrides,
            // a source added). Each attempt is checked again.
            if (!RoutesThroughAgent
                && (_runsHereInsteadOfAgent || (KeepsLocalRoute && IsBrokerEligible(Package)))
                && await LocalAttemptRefusalAsync() is { } localRefusal)
            {
                Metadata.FailureTitle = localRefusal.Title;
                Metadata.FailureMessage = localRefusal.Message;
                return localRefusal.Message;
            }

            bool uninstallIsScheduled = Role is OperationType.Update
                ? _uninstallBeforeReinstall is { Status: not OperationStatus.Succeeded }
                    && !IsKnownToBeUninstalled(Package)
                : _uninstallPrerequisite is { Status: not OperationStatus.Succeeded };
            // Uninstalling first would leave the package removed if the Agent then refuses the
            // installation that replaces it.
            if (Role is OperationType.Install
                && _uninstallPrerequisite is { Status: not OperationStatus.Succeeded }
                && RoutesThroughAgent
                && await WhyTheAgentWillNotReinstallThisAsync() is { } agentRefusal)
            {
                Metadata.FailureTitle = agentRefusal.Title;
                Metadata.FailureMessage = agentRefusal.Message;
                return agentRefusal.Message;
            }

            // An install's uninstall prerequisite decides its own route and may run here, so the
            // install target is checked before it whichever way the install goes. An update that
            // reinstalls through the Agent leaves both steps to it.
            if (!uninstallIsScheduled || (Role is OperationType.Update && RoutesThroughAgent))
                return null;

            string? reinstallRefusal;
            try
            {
                reinstallRefusal = await GetReinstallCheck(Package, Options)
                    .WaitAsync(ReinstallCheckTimeout, CancellationToken);
            }
            catch (TimeoutException)
            {
                reinstallRefusal = CoreTools.Translate(
                    "{0} was not uninstalled: checking that it could be installed again afterwards took longer than {1} seconds. Try again later.",
                    Package.Name,
                    (int)Math.Ceiling(ReinstallCheckTimeout.TotalSeconds)
                );
            }

            if (reinstallRefusal is not null)
                Metadata.FailureMessage = reinstallRefusal;
            return reinstallRefusal;
        }

        internal static Task<string?> GetReinstallCheck(IPackage package, InstallOptions options)
        {
            string key = string.Join(
                '\u001f',
                package.Manager.Name,
                package.Source.Name,
                package.Id,
                package.RequiresReinstallToUpdate,
                package.OverridenOptions.Scope ?? "",
                options.Version,
                options.InstallationScope,
                options.Architecture,
                string.Join(' ', options.CustomParameters_Install)
            );
            var check = _reinstallChecks.GetOrAdd(
                key,
                _ => new Lazy<Task<string?>>(() =>
                    Task.Run(() => package.Manager.OperationHelper.GetReinstallRefusal(package, options))
                )
            );
            Task<string?> task = check.Value;
            _ = task.ContinueWith(
                _ => _reinstallChecks.TryRemove(new KeyValuePair<string, Lazy<Task<string?>>>(key, check)),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
            return task;
        }

        private string? RefusalBeforeStart()
        {
            if (Role is OperationType.Uninstall && !Package.Manager.Capabilities.CanUninstall)
                return CoreTools.Translate(
                    "{0} does not support uninstalling packages.",
                    Package.Manager.DisplayName
                );

            if (Package.Manager.Capabilities.ElevatesItself && Settings.Get(Settings.K.ProhibitElevation))
                return CoreTools.Translate(
                    "{0} asks for administrator rights on its own to finish this operation, and elevation is prohibited in UniGetUI's settings.",
                    Package.Manager.DisplayName
                );

            if (Role is not OperationType.Update)
                return null;

            if (_autoPinned && Package.NewerVersionIsInstalled())
                return CoreTools.Translate(
                    "{0} was not updated to {1}: a newer version is already installed. Reload the updates list.",
                    Package.Name,
                    Package.NewVersionString
                );

            if (!Options.SkipMajorUpdates || (!_autoPinned && UpdateVersionPin.HasHonoredExplicitVersion(Package, Options)))
                return null;

            if (Package.IsUpdateMajor())
                return CoreTools.Translate(
                    "{0} was not updated to {1}: major updates are skipped for this package. Reload the updates list to see an update within the installed major version, or turn off \"Skip major updates\" to install it.",
                    Package.Name,
                    Package.NewVersionString
                );

            if (!Package.IsUpgradable)
                return CoreTools.Translate(
                    "{0} was not updated: major updates are skipped for this package and the version to update to is unknown. Update it from the updates list, or request a specific version.",
                    Package.Name
                );

            if (Package.OverridenOptions.PinUpdateToNewVersion && !_autoPinned)
                return CoreTools.Translate(
                    "{0} was not updated to {1}: {2} cannot install that exact version right now. Reload the updates list.",
                    Package.Name,
                    Package.NewVersionString,
                    Package.Manager.DisplayName
                );

            return null;
        }

        private static bool IsKnownToBeUninstalled(IPackage package)
        {
            if (InstalledPackagesLoader.Instance is not { IsLoaded: true } installed)
                return false;
            if (package.Manager.LastInstalledListingFailed)
                return false;
            if (installed.GetEquivalentPackages(package).Count > 0)
                return false;
            Logger.Info(
                $"{package} is no longer installed; the update will install it without uninstalling it first"
            );
            return true;
        }

        private static bool ReinstallsOnUpdate(
            IPackage package,
            InstallOptions opts,
            OperationType role,
            bool brokered
        ) =>
            role is OperationType.Update
            && (opts.UninstallBeforeUpdate || package.RequiresReinstallToUpdate)
            && package.IsUpgradable
            && SupportsUninstallBeforeUpdate(package, brokered);

        private static InstallOptions PinReinstallVersion(IPackage package, InstallOptions opts)
        {
            var capabilities = package.Manager.Capabilities;
            var pinned = opts.Copy();
            pinned.CustomInstallLocation =
                GetBrokerInstallLocation(package, opts, OperationType.Update) ?? "";
            package.Manager.OperationHelper.ApplyOperationOverrides(
                package,
                pinned,
                OperationType.Update
            );
            if (
                pinned.Version.Length > 0
                && (
                    capabilities.SupportsCustomVersionsOnUpdate
                    || UpdateVersionPin.HasHonoredExplicitVersion(package, pinned)
                )
            )
                return pinned;
            pinned.Version =
                package.IsUpgradable && capabilities.SupportsCustomVersions
                    ? package.NewVersionString
                    : "";
            return pinned;
        }

        private static IReadOnlyList<InnerOperation> _getPostInstallOps(
            IPackage package,
            InstallOptions opts,
            OperationType role,
            bool brokered
        )
        {
            List<InnerOperation> l = new();

            // See _getPreInstallOps: brokered operations delegate post actions (including
            // uninstall-previous) to the broker via the request options.
            if (brokered)
                return l;

            if (role is OperationType.Install && opts.PostInstallCommand.Any())
                l.Add(new(new PrePostOperation(opts.PostInstallCommand), false));
            else if (role is OperationType.Update && opts.PostUpdateCommand.Any())
                l.Add(new(new PrePostOperation(opts.PostUpdateCommand), false));
            else if (role is OperationType.Uninstall && opts.PostUninstallCommand.Any())
                l.Add(new(new PrePostOperation(opts.PostUninstallCommand), false));

            static bool IsSupersededBy(IPackage installed, IPackage update) =>
                update.Manager.CompareVersions(installed.VersionString, update.NewVersionString)
                    is { } comparison
                    ? comparison < 0
                    : installed.NormalizedVersion < update.NormalizedNewVersion;

            if (role is OperationType.Update && opts.UninstallPreviousVersionsOnUpdate)
            {
                var capabilities = package.Manager.Capabilities;
                string? updatedScope =
                    capabilities.SupportsCustomScopes
                    && capabilities.SupportsCustomScopesOnUpdate
                    && opts.InstallationScope.Length > 0
                        ? opts.InstallationScope
                        : package.OverridenOptions.Scope;

                bool reinstalls = ReinstallsOnUpdate(package, opts, role, brokered);
                // A copy whose version is unknown cannot be told from the one the update installs,
                // and an uninstall of it cannot name the version it removes.
                var matches = InstalledPackagesLoader.Instance.Packages.Where(p =>
                    p.IsSamePackageAs(package)
                    && p.VersionString != "Unknown"
                    && !(reinstalls && p.VersionString == package.VersionString)
                    && (
                        string.IsNullOrEmpty(p.OverridenOptions.Scope)
                        || string.IsNullOrEmpty(updatedScope)
                        || p.OverridenOptions.Scope == updatedScope
                    )
                    && IsSupersededBy(p, package)
                );
                foreach (var match in matches)
                {
                    Logger.Info(
                        $"Queuing {match} version {match.VersionString} for automatic uninstall after update..."
                    );
                    l.Add(new(new UninstallPackageOperation(match, opts.Copy()) { KeepsLocalRoute = true }, false));
                }
            }

            return l;
        }
    }

    /*
     *
     *
     *
     * PER-OPERATION PACKAGE OPERATIONS
     *
     *
     *
     */
    public class InstallPackageOperation : PackageOperation
    {
        public InstallPackageOperation(
            IPackage package,
            InstallOptions options,
            bool IgnoreParallelInstalls = false,
            AbstractOperation? req = null
        )
            : base(package, options, OperationType.Install, IgnoreParallelInstalls, req) { }

        protected override async Task HandleFailure()
        {
            Package.SetTag(PackageTag.Failed);
            if (!FailureChangedPackage)
                return;

            try
            {
                bool explicitVersionRequested = !string.IsNullOrWhiteSpace(Options.Version);
                var installedPackage = await ResolveInstalledPackageSnapshotAsync(
                    explicitVersionRequested ? Options.Version : Package.VersionString,
                    preferFallbackVersionWhenMissing: explicitVersionRequested
                );
                await InstalledPackagesLoader.Instance.AddForeign(installedPackage);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not list {Package.Id} as installed after its failed install");
                Logger.Warn(ex);
            }
        }

        protected override async Task HandleSuccess()
        {
            Package.SetTag(PackageTag.AlreadyInstalled);

            if (Settings.Get(Settings.K.AskToDeleteNewDesktopShortcuts))
            {
                DesktopShortcutsDatabase.HandleNewShortcuts(DesktopShortcutsBeforeStart);
            }

            if (StartMenuShortcutsBeforeStart is not null)
            {
                StartMenuShortcutsDatabase.HandleNewShortcuts(
                    Package,
                    StartMenuShortcutsBeforeStart
                );
            }

            bool explicitVersionRequested = !string.IsNullOrWhiteSpace(Options.Version);
            var installedPackage = await ResolveInstalledPackageSnapshotAsync(
                explicitVersionRequested ? Options.Version : Package.VersionString,
                preferFallbackVersionWhenMissing: explicitVersionRequested
            );
            await InstalledPackagesLoader.Instance.AddForeign(installedPackage);
        }

        protected override void Initialize()
        {
            Metadata.OperationInformation =
                "Package install operation for Package="
                + Package.Id
                + " with Manager="
                + Package.Manager.Name
                + "\nInstallation options: "
                + Options.ToString()
                + "\nOverriden options: "
                + Package.OverridenOptions.ToString();

            Metadata.Title = CoreTools.Translate(
                "{package} Installation",
                new Dictionary<string, object?> { { "package", Package.Name } }
            );
            Metadata.Status = CoreTools.Translate("{0} is being installed", Package.Name);
            Metadata.SuccessTitle = CoreTools.Translate("Installation succeeded");
            Metadata.SuccessMessage = CoreTools.Translate(
                "{package} was installed successfully",
                new Dictionary<string, object?> { { "package", Package.Name } }
            );
            Metadata.FailureTitle = CoreTools.Translate(
                "Installation failed",
                new Dictionary<string, object?> { { "package", Package.Name } }
            );
            Metadata.FailureMessage = CoreTools.Translate(
                "{package} could not be installed",
                new Dictionary<string, object?> { { "package", Package.Name } }
            );

            if (Settings.Get(Settings.K.AskToDeleteNewDesktopShortcuts))
            {
                DesktopShortcutsBeforeStart = DesktopShortcutsDatabase.GetShortcutsOnDisk();
            }

            SnapshotStartMenuShortcutsOnStart();
        }
    }

    public class UpdatePackageOperation : PackageOperation
    {
        public UpdatePackageOperation(
            IPackage package,
            InstallOptions options,
            bool IgnoreParallelInstalls = false,
            AbstractOperation? req = null
        )
            : base(package, options, OperationType.Update, IgnoreParallelInstalls, req) { }

        public bool KeepUpdatesPaused { get; init; }

        protected override async Task HandleFailure()
        {
            Package.SetTag(PackageTag.Failed);
            if (!FailureChangedPackage)
                return;

            try
            {
                UpgradablePackagesLoader.Instance.Remove(Package);
                InstalledPackagesLoader.Instance.Remove(Package);
                var (targetVersion, explicitVersionRequested) = ResolveTargetVersion();
                var installedPackage = await ResolveInstalledPackageSnapshotAsync(
                    targetVersion,
                    preferFallbackVersionWhenMissing: explicitVersionRequested
                );
                await InstalledPackagesLoader.Instance.AddForeign(installedPackage);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not list {Package.Id} at its new version after its failed update");
                Logger.Warn(ex);
            }
        }

        private (string TargetVersion, bool ExplicitVersionRequested) ResolveTargetVersion()
        {
            string? honoredVersion = string.IsNullOrWhiteSpace(Options.Version)
                ? null
                : UpdateVersionPin.HonoredUpdateVersion(Package, Options);
            string targetVersion = honoredVersion is not null
                ? honoredVersion
                : string.IsNullOrWhiteSpace(Package.NewVersionString)
                    ? Package.VersionString
                    : Package.NewVersionString;
            return (targetVersion, honoredVersion is not null);
        }

        protected override async Task HandleSuccess()
        {
            Package.SetTag(PackageTag.Default);
            Package.GetAvailablePackage()?.SetTag(PackageTag.AlreadyInstalled);

            foreach (var p in Package.GetInstalledPackages())
                p.SetTag(PackageTag.Default);

            UpgradablePackagesLoader.Instance.Remove(Package);
            InstalledPackagesLoader.Instance.Remove(Package);

            var (targetVersion, explicitVersionRequested) = ResolveTargetVersion();
            IgnoredUpdatesDatabase.ForgetAvailableUpdate(Package, targetVersion);

            if (Settings.Get(Settings.K.AskToDeleteNewDesktopShortcuts))
            {
                DesktopShortcutsDatabase.HandleNewShortcuts(DesktopShortcutsBeforeStart);
            }

            if (StartMenuShortcutsBeforeStart is not null)
            {
                StartMenuShortcutsDatabase.HandleNewShortcuts(
                    Package,
                    StartMenuShortcutsBeforeStart
                );
            }

            var installedPackage = await ResolveInstalledPackageSnapshotAsync(
                targetVersion,
                preferFallbackVersionWhenMissing: explicitVersionRequested
            );
            await InstalledPackagesLoader.Instance.AddForeign(installedPackage);

            if (Package.Manager.Capabilities.UpdateUpgradesOtherPackages)
                await ReconcileOtherUpgradedPackagesAsync();

            if (
                !KeepUpdatesPaused
                && await Package.HasUpdatesIgnoredAsync()
                && await Package.GetIgnoredUpdatesVersionAsync() != "*"
            )
                await Package.RemoveFromIgnoredUpdatesAsync();
        }

        private async Task ReconcileOtherUpgradedPackagesAsync()
        {
            try
            {
                IPackageManager manager = Package.Manager;
                IReadOnlyList<IPackage> installed = await Task.Run(() =>
                    manager.GetInstalledPackages(out bool failed) is var packages && !failed ? packages : []
                );
                Dictionary<string, IPackage> installedById = installed
                    .GroupBy(package => package.Id)
                    .ToDictionary(group => group.Key, group => group.First());
                if (installedById.Count == 0)
                    return;

                foreach (IPackage update in UpgradablePackagesLoader.Instance.Packages.ToArray())
                {
                    if (
                        update.Manager == manager
                        && update.Id != Package.Id
                        && installedById.TryGetValue(update.Id, out IPackage? current)
                        && (
                            manager.CompareVersions(current.VersionString, update.NewVersionString) is >= 0
                            || current.VersionString == update.NewVersionString
                        )
                    )
                        UpgradablePackagesLoader.Instance.Remove(update);
                }

                foreach (IPackage stale in InstalledPackagesLoader.Instance.Packages.ToArray())
                {
                    if (
                        stale.Manager == manager
                        && stale.Id != Package.Id
                        && installedById.TryGetValue(stale.Id, out IPackage? current)
                        && current.VersionString != stale.VersionString
                    )
                    {
                        InstalledPackagesLoader.Instance.Remove(stale);
                        await InstalledPackagesLoader.Instance.AddForeign(current);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not refresh the other {Package.Manager.DisplayName} packages after updating {Package.Id}");
                Logger.Warn(ex);
            }
        }

        protected override void Initialize()
        {
            Metadata.OperationInformation =
                "Package update operation for Package="
                + Package.Id
                + " with Manager="
                + Package.Manager.Name
                + "\nUpdate options: "
                + Options.ToString()
                + "\nOverriden options: "
                + Package.OverridenOptions.ToString()
                + "\nVersion: "
                + Package.VersionString
                + " -> "
                + Package.NewVersionString;

            Metadata.Title = CoreTools.Translate(
                "{package} Update",
                new Dictionary<string, object?> { { "package", Package.Name } }
            );
            Metadata.Status = CoreTools.Translate(
                "{0} is being updated to version {1}",
                Package.Name,
                Package.NewVersionString
            );
            Metadata.SuccessTitle = CoreTools.Translate("Update succeeded");
            Metadata.SuccessMessage = CoreTools.Translate(
                "{package} was updated successfully",
                new Dictionary<string, object?> { { "package", Package.Name } }
            );
            Metadata.FailureTitle = CoreTools.Translate(
                "Update failed",
                new Dictionary<string, object?> { { "package", Package.Name } }
            );
            Metadata.FailureMessage = CoreTools.Translate(
                "{package} could not be updated",
                new Dictionary<string, object?> { { "package", Package.Name } }
            );

            if (Settings.Get(Settings.K.AskToDeleteNewDesktopShortcuts))
            {
                DesktopShortcutsBeforeStart = DesktopShortcutsDatabase.GetShortcutsOnDisk();
            }

            SnapshotStartMenuShortcutsOnStart();
        }
    }

    public class UninstallPackageOperation : PackageOperation
    {
        public UninstallPackageOperation(
            IPackage package,
            InstallOptions options,
            bool IgnoreParallelInstalls = false,
            AbstractOperation? req = null
        )
            : base(package, options, OperationType.Uninstall, IgnoreParallelInstalls, req) { }

        protected override Task HandleFailure()
        {
            Package.SetTag(PackageTag.Failed);
            return Task.CompletedTask;
        }

        protected override Task HandleSuccess()
        {
            if (IsReinstallStep)
            {
                if (InstalledPackagesLoader.Instance.GetEquivalentPackage(Package) is { } listed)
                    InstalledPackagesLoader.Instance.Remove(listed);
                return Task.CompletedTask;
            }

            Package.SetTag(PackageTag.Default);
            Package.GetAvailablePackage()?.SetTag(PackageTag.Default);
            UpgradablePackagesLoader.Instance.Remove(Package);
            InstalledPackagesLoader.Instance.Remove(Package);

            StartMenuShortcutsDatabase.CleanupForPackage(
                StartMenuShortcutsDatabase.GetIdForPackage(Package)
            );

            return Task.CompletedTask;
        }

        protected override void Initialize()
        {
            Metadata.OperationInformation =
                "Package uninstall operation for Package="
                + Package.Id
                + " with Manager="
                + Package.Manager.Name
                + "\nUninstall options: "
                + Options.ToString()
                + "\nOverriden options: "
                + Package.OverridenOptions.ToString();

            Metadata.Title = CoreTools.Translate(
                "{package} Uninstall",
                new Dictionary<string, object?> { { "package", Package.Name } }
            );
            Metadata.Status = CoreTools.Translate("{0} is being uninstalled", Package.Name);
            Metadata.SuccessTitle = CoreTools.Translate("Uninstall succeeded");
            Metadata.SuccessMessage = CoreTools.Translate(
                "{package} was uninstalled successfully",
                new Dictionary<string, object?> { { "package", Package.Name } }
            );
            Metadata.FailureTitle = CoreTools.Translate(
                "Uninstall failed",
                new Dictionary<string, object?> { { "package", Package.Name } }
            );
            Metadata.FailureMessage = CoreTools.Translate(
                "{package} could not be uninstalled",
                new Dictionary<string, object?> { { "package", Package.Name } }
            );
        }
    }
}
