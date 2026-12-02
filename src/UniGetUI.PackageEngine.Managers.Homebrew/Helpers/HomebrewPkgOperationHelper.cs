using System.Collections.Concurrent;
using System.Diagnostics;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Managers.HomebrewManager;

internal sealed class HomebrewPkgOperationHelper : BasePkgOperationHelper, IManagedPackageOperationHelper
{
    private static readonly TimeSpan UpdateBatchLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan BatchCollectionWindow = TimeSpan.FromMilliseconds(250);
    private readonly Homebrew _homebrew;
    private readonly object _updateBatchesLock = new();
    private readonly Dictionary<IPackage, UpdateBatch> _updateBatches = new(ReferenceEqualityComparer.Instance);

    public HomebrewPkgOperationHelper(Homebrew manager)
        : base(manager)
    {
        _homebrew = manager;
    }

    public IReadOnlySet<IPackage> RegisterUpdateBatches(
        IReadOnlyList<(IPackage Package, InstallOptions Options)> updates
    )
    {
        HashSet<IPackage> registered = new(ReferenceEqualityComparer.Instance);
        if (!OperatingSystem.IsMacOS())
            return registered;

        List<List<(IPackage Package, InstallOptions Options)>> groups = [];
        foreach (var update in updates)
        {
            if (
                !ReferenceEquals(update.Package.Manager, _homebrew)
                || update.Options.KillBeforeOperation.Count > 0
                || update.Options.PreUpdateCommand.Length > 0
                || update.Options.PostUpdateCommand.Length > 0
                || update.Options.UninstallBeforeUpdate
                || update.Package.RequiresReinstallToUpdate
                || update.Options.UninstallPreviousVersionsOnUpdate
            )
                continue;

            List<(IPackage Package, InstallOptions Options)>? matchingGroup = groups.FirstOrDefault(group =>
                group[0].Package.Source.Name == update.Package.Source.Name
                && group[0].Options.CustomParameters_Update.SequenceEqual(update.Options.CustomParameters_Update)
            );
            if (matchingGroup is null)
                groups.Add([update]);
            else
                matchingGroup.Add(update);
        }

        lock (_updateBatchesLock)
        {
            foreach (var group in groups.Where(group => group.Count > 1))
            {
                List<(IPackage Package, InstallOptions Options)> available = group
                    .Where(update => !_updateBatches.ContainsKey(update.Package))
                    .ToList();
                if (available.Count < 2)
                    continue;

                var batch = new UpdateBatch(this, available);
                foreach (var update in available)
                {
                    _updateBatches.Add(update.Package, batch);
                    registered.Add(update.Package);
                }
            }
        }

        return registered;
    }

    public async Task<OperationVeredict?> TryPerformAsync(
        IPackage package,
        InstallOptions options,
        OperationType operation,
        Action<string> log,
        Action<OperationProgress> progress,
        CancellationToken cancellationToken
    )
    {
        if (operation is not OperationType.Update || !OperatingSystem.IsMacOS())
            return null;

        UpdateBatch? batch;
        lock (_updateBatchesLock)
        {
            if (!_updateBatches.TryGetValue(package, out batch))
                return null;
        }

        BatchAttempt run;
        try
        {
            run = await batch.RunAsync(package, options, log, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ConsumeUpdateBatchEntry(batch, package);
            return OperationVeredict.Canceled;
        }
        catch
        {
            ForgetUpdateBatch(batch);
            throw;
        }

        if (!run.Handled)
            return null;

        ConsumeUpdateBatchEntry(batch, package);
        return cancellationToken.IsCancellationRequested
            ? OperationVeredict.Canceled
            : run.Result.Verdicts[package];
    }

    private async Task<BatchResult> RunUpdateBatchAsync(
        IReadOnlyList<BatchMember> members,
        IReadOnlyList<(IPackage Package, InstallOptions Options)> updates,
        CancellationToken cancellationToken
    )
    {
        if (_homebrew.IsReady())
            _homebrew.TryReloadMissingExecutable();

        ProcessStartInfo startInfo = _homebrew.MakeBrewStartInfo(BuildBatchUpdateArguments(updates));
        HomebrewAskpass.Apply(
            startInfo.Environment,
            string.Join(", ", updates.Select(update => update.Package.Name))
        );

        using var process = new Process { StartInfo = startInfo };
        var output = new ConcurrentQueue<string>();
        void Log(string line)
        {
            output.Enqueue(line);
            foreach (BatchMember member in members)
                member.Log(line);
        }

        async Task ReadOutputAsync(StreamReader reader)
        {
            while (await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
                Log(line);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            Dictionary<IPackage, OperationVeredict> canceledVerdicts = new(ReferenceEqualityComparer.Instance);
            foreach (var update in updates)
                canceledVerdicts.Add(update.Package, OperationVeredict.Canceled);
            return new BatchResult(canceledVerdicts, []);
        }

        if (!process.Start())
            throw new InvalidOperationException("The Homebrew update process did not start.");
        Task stdout = ReadOutputAsync(process.StandardOutput);
        Task stderr = ReadOutputAsync(process.StandardError);

        bool canceled = false;
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            canceled = true;
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                }
            }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        List<string> lines = [.. output];
        Dictionary<IPackage, OperationVeredict> verdicts = new(ReferenceEqualityComparer.Instance);
        if (canceled)
        {
            foreach (var update in updates)
                verdicts.Add(update.Package, OperationVeredict.Canceled);
        }
        else if (process.ExitCode == 0)
        {
            foreach (var update in updates)
                verdicts.Add(update.Package, OperationVeredict.Success);
        }
        else
        {
            try
            {
                IReadOnlySet<(string Source, string Id)> stillOutdated = _homebrew.GetCurrentlyOutdatedPackages();
                foreach (var update in updates)
                {
                    verdicts.Add(
                        update.Package,
                        stillOutdated.Contains((update.Package.Source.Name, update.Package.Id))
                            ? OperationVeredict.Failure
                            : OperationVeredict.Success
                    );
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("Could not verify individual Homebrew update results after a failed batch.");
                Logger.Warn(ex);
                foreach (var update in updates)
                    verdicts.Add(update.Package, OperationVeredict.Failure);
            }
        }

        return new BatchResult(verdicts, lines);
    }

    internal static IReadOnlyList<string> BuildBatchUpdateArguments(
        IReadOnlyList<(IPackage Package, InstallOptions Options)> updates
    ) =>
        [
            "upgrade",
            updates[0].Package.Source.Name == "Homebrew Cask" ? "--cask" : "--formula",
            .. updates.Select(update => update.Package.Id),
            .. updates[0].Options.CustomParameters_Update,
        ];

    private void ConsumeUpdateBatchEntry(UpdateBatch batch, IPackage package)
    {
        lock (_updateBatchesLock)
        {
            if (_updateBatches.TryGetValue(package, out UpdateBatch? current) && ReferenceEquals(current, batch))
                _updateBatches.Remove(package);

            if (batch.Consume(package))
                batch.Dispose();
        }
    }

    private void ExpireUpdateBatch(UpdateBatch batch)
    {
        if (!batch.TryExpire())
            return;

        ForgetUpdateBatch(batch);
    }

    private void ForgetUpdateBatch(UpdateBatch batch)
    {
        lock (_updateBatchesLock)
        {
            foreach (var update in batch.Updates)
            {
                if (_updateBatches.TryGetValue(update.Package, out UpdateBatch? current) && ReferenceEquals(current, batch))
                    _updateBatches.Remove(update.Package);
            }

            batch.Dispose();
        }
    }

    private void RemoveUnstartedUpdateBatchEntries(
        UpdateBatch batch,
        IReadOnlySet<IPackage> activePackages
    )
    {
        lock (_updateBatchesLock)
        {
            foreach (var update in batch.Updates)
            {
                if (
                    !activePackages.Contains(update.Package)
                    && _updateBatches.TryGetValue(update.Package, out UpdateBatch? current)
                    && ReferenceEquals(current, batch)
                )
                    _updateBatches.Remove(update.Package);
            }
        }
    }

    private sealed class UpdateBatch : IDisposable
    {
        private readonly HomebrewPkgOperationHelper _owner;
        private readonly HashSet<IPackage> _remaining;
        private readonly object _runLock = new();
        private readonly Timer _expirationTimer;
        private readonly TaskCompletionSource<BatchResult> _completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly CancellationTokenSource _cancellation = new();
        private readonly Dictionary<IPackage, BatchMember> _ready = new(ReferenceEqualityComparer.Instance);
        private readonly List<CancellationTokenRegistration> _cancellationRegistrations = [];
        private Timer? _collectionTimer;
        private IReadOnlyList<BatchMember> _activeMembers = [];
        private bool _started;

        internal IReadOnlyList<(IPackage Package, InstallOptions Options)> Updates { get; }

        internal UpdateBatch(
            HomebrewPkgOperationHelper owner,
            IReadOnlyList<(IPackage Package, InstallOptions Options)> updates
        )
        {
            _owner = owner;
            Updates = updates;
            _remaining = new HashSet<IPackage>(updates.Select(update => update.Package), ReferenceEqualityComparer.Instance);
            _expirationTimer = new Timer(
                _ => _owner.ExpireUpdateBatch(this),
                null,
                UpdateBatchLifetime,
                Timeout.InfiniteTimeSpan
            );
        }

        internal async Task<BatchAttempt> RunAsync(
            IPackage package,
            InstallOptions options,
            Action<string> log,
            CancellationToken cancellationToken
        )
        {
            bool startImmediately = false;
            bool handled;
            lock (_runLock)
            {
                if (_started)
                {
                    handled = _activeMembers.Any(member => ReferenceEquals(member.Package, package));
                }
                else if (cancellationToken.IsCancellationRequested)
                {
                    handled = true;
                }
                else if (!_remaining.Contains(package))
                {
                    handled = false;
                }
                else
                {
                    handled = true;
                    _ready.TryAdd(package, new BatchMember(package, options, log, cancellationToken));
                    _collectionTimer ??= new Timer(
                        _ => Start(),
                        null,
                        BatchCollectionWindow,
                        Timeout.InfiniteTimeSpan
                    );
                    startImmediately = _ready.Count == Updates.Count;
                }
            }

            if (!handled)
                return new BatchAttempt(BatchResult.Empty, false);
            if (startImmediately)
                Start();

            BatchResult result = cancellationToken.IsCancellationRequested
                ? BatchResult.ForPackage(package, OperationVeredict.Canceled)
                : await _completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new BatchAttempt(result, true);
        }

        private void Start()
        {
            List<BatchMember> active;
            lock (_runLock)
            {
                if (_started)
                    return;

                _started = true;
                _expirationTimer.Dispose();
                _collectionTimer?.Dispose();
                active = _ready.Values.Where(member => !member.CancellationToken.IsCancellationRequested).ToList();
                _activeMembers = active;
                foreach (BatchMember member in active)
                    _cancellationRegistrations.Add(member.CancellationToken.Register(CancelIfAllMembersCanceled));
            }

            HashSet<IPackage> activePackages = new(
                active.Select(member => member.Package),
                ReferenceEqualityComparer.Instance
            );
            _owner.RemoveUnstartedUpdateBatchEntries(this, activePackages);

            if (active.Count == 0)
            {
                _completion.TrySetResult(BatchResult.Empty);
                return;
            }

            IReadOnlyList<(IPackage Package, InstallOptions Options)> updates = active
                .Select(member => (member.Package, member.Options))
                .ToArray();
            _ = RunAndCompleteAsync(active, updates);
        }

        internal bool Consume(IPackage package)
        {
            _remaining.Remove(package);
            return _remaining.Count == 0;
        }

        internal bool TryExpire()
        {
            lock (_runLock)
            {
                if (_started)
                    return false;

                _started = true;
                _expirationTimer.Dispose();
                _collectionTimer?.Dispose();
                _cancellation.Cancel();
                _completion.TrySetResult(BatchResult.Empty);
                return true;
            }
        }

        private void CancelIfAllMembersCanceled()
        {
            bool cancel;
            lock (_runLock)
                cancel = _started
                    && _activeMembers.Count > 0
                    && _activeMembers.All(member => member.CancellationToken.IsCancellationRequested);

            if (cancel)
                _cancellation.Cancel();
        }

        private async Task RunAndCompleteAsync(
            IReadOnlyList<BatchMember> members,
            IReadOnlyList<(IPackage Package, InstallOptions Options)> updates
        )
        {
            try
            {
                BatchResult result = await _owner.RunUpdateBatchAsync(
                    members,
                    updates,
                    _cancellation.Token
                ).ConfigureAwait(false);
                _completion.TrySetResult(result);
            }
            catch (Exception ex)
            {
                _completion.TrySetException(ex);
            }
        }

        public void Dispose()
        {
            _expirationTimer.Dispose();
            _collectionTimer?.Dispose();
            CancellationTokenRegistration[] registrations;
            lock (_runLock)
            {
                registrations = [.. _cancellationRegistrations];
                _cancellationRegistrations.Clear();
            }
            foreach (CancellationTokenRegistration registration in registrations)
                registration.Dispose();
        }
    }

    private sealed record BatchMember(
        IPackage Package,
        InstallOptions Options,
        Action<string> Log,
        CancellationToken CancellationToken
    );

    private sealed record BatchAttempt(BatchResult Result, bool Handled);

    private sealed record BatchResult(
        IReadOnlyDictionary<IPackage, OperationVeredict> Verdicts,
        IReadOnlyList<string> Output
    )
    {
        internal static BatchResult Empty { get; } = new(
            new Dictionary<IPackage, OperationVeredict>(ReferenceEqualityComparer.Instance),
            []
        );

        internal static BatchResult ForPackage(IPackage package, OperationVeredict verdict) => new(
            new Dictionary<IPackage, OperationVeredict>(ReferenceEqualityComparer.Instance)
            {
                [package] = verdict,
            },
            []
        );
    }

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package,
        InstallOptions options,
        OperationType operation)
    {
        List<string> parameters =
        [
            operation switch
            {
                OperationType.Install   => Manager.Properties.InstallVerb,
                OperationType.Update    => Manager.Properties.UpdateVerb,
                OperationType.Uninstall => Manager.Properties.UninstallVerb,
                _ => throw new InvalidDataException("Invalid package operation"),
            },
        ];

        parameters.Add(package.Source.Name == "Homebrew Cask" ? "--cask" : "--formula");

        parameters.Add(package.Id);

        // Custom parameters
        parameters.AddRange(
            operation switch
            {
                OperationType.Update => options.CustomParameters_Update,
                OperationType.Uninstall => options.CustomParameters_Uninstall,
                _ => options.CustomParameters_Install,
            });

        return parameters;
    }

    protected override OperationVeredict _getOperationResult(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode)
    {
        string output = string.Join("\n", processOutput);

        // Homebrew prints "Error:" for failures
        if (returnCode != 0 || output.Contains("Error:"))
            return OperationVeredict.Failure;

        return OperationVeredict.Success;
    }

    public override string? GetFailureExplanation(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode,
        InstallOptions? options = null
    )
    {
        if (GetSudoFailureExplanation(processOutput) is { } sudoExplanation)
            return sudoExplanation;

        if (
            package.Source.Name == "Homebrew Cask"
            && processOutput.Any(line =>
                line.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
            )
        )
        {
            return CoreTools.Translate(
                "macOS denied Homebrew permission to change this app. In System Settings > Privacy & Security > App Management, allow UniGetUI to update or delete other applications, then retry. If UniGetUI is already allowed, review the operation output for the specific file or permission that was denied."
            );
        }

        return null;
    }

    // brew runs sudo itself (casks that change apps or files they cannot write), and sudo reports
    // why it got no password on stderr.
    private static string? GetSudoFailureExplanation(IReadOnlyList<string> processOutput)
    {
        bool Printed(string text) =>
            processOutput.Any(line => line.Contains(text, StringComparison.OrdinalIgnoreCase));

        if (Printed("is not in the sudoers file") || Printed("is not allowed to run sudo"))
        {
            return CoreTools.Translate(
                "Homebrew needs administrator rights to finish this operation, and this macOS account is not an administrator. Sign in with an administrator account, or ask an administrator to run it."
            );
        }

        if (Printed("incorrect password attempt"))
        {
            return CoreTools.Translate(
                "Homebrew needs administrator rights to finish this operation, and macOS did not accept the password. Retry and enter the password you use to sign in to this Mac."
            );
        }

        if (
            !Printed("sudo: a password is required")
            && !Printed("sudo: a terminal is required")
            && !Printed("sudo: no password was provided")
        )
        {
            return null;
        }

        if (Settings.Get(Settings.K.ProhibitElevation))
        {
            return CoreTools.Translate(
                "{0} asks for administrator rights on its own to finish this operation, and elevation is prohibited in UniGetUI's settings.",
                "Homebrew"
            );
        }

        return CoreTools.Translate(
            "Homebrew needs your administrator password to finish this operation, and none was entered. Retry and enter your password when UniGetUI asks for it."
        );
    }
}
