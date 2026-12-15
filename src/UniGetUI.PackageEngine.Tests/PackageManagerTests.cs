using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.SettingsEngine.SecureSettings;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Classes.Manager.Providers;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.ManagerClasses.Classes;
using UniGetUI.PackageEngine.ManagerClasses.Manager;
#if WINDOWS
using UniGetUI.PackageEngine.Managers.WingetManager;
#endif
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;
using UniGetUI.PackageEngine.Tests.Infrastructure.Fakes;
using UniGetUI.PackageOperations;

namespace UniGetUI.PackageEngine.Tests;

public sealed class PackageManagerTests : IDisposable
{
    private readonly string _testRoot;

    public PackageManagerTests()
    {
        _testRoot = Path.Combine(
            AppContext.BaseDirectory,
            nameof(PackageManagerTests),
            Guid.NewGuid().ToString("N")
        );
        var secureSettingsRoot = Path.Combine(_testRoot, "SecureSettings");

        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        SecureSettings.TEST_SecureSettingsRootOverride = secureSettingsRoot;

        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        Directory.CreateDirectory(secureSettingsRoot);

        Settings.ResetSettings();
        Settings.SetDictionary(Settings.K.DisabledManagers, new Dictionary<string, bool>());
        Settings.SetDictionary(Settings.K.ManagerPaths, new Dictionary<string, string>());
        SecureSettings.ApplyForUser(
            Environment.UserName,
            SecureSettings.ResolveKey(SecureSettings.K.AllowCustomManagerPaths),
            false
        );
    }

    public void Dispose()
    {
        Settings.SetDictionary(Settings.K.DisabledManagers, new Dictionary<string, bool>());
        Settings.SetDictionary(Settings.K.ManagerPaths, new Dictionary<string, string>());
        SecureSettings.ApplyForUser(
            Environment.UserName,
            SecureSettings.ResolveKey(SecureSettings.K.AllowCustomManagerPaths),
            false
        );

        CoreData.TEST_DataDirectoryOverride = null;
        SecureSettings.TEST_SecureSettingsRootOverride = null;

        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, true);
        }
    }

    [Fact]
    public void InitializeDisabledManagerSkipsLoadingAndStaysNotReady()
    {
        var manager = CreateManager();
        Settings.SetDictionaryItem<string, bool>(Settings.K.DisabledManagers, manager.Name, true);

        manager.Initialize();

        Assert.False(manager.IsEnabled());
        Assert.False(manager.IsReady());
        Assert.False(manager.Status.Found);
        Assert.Equal(string.Empty, manager.Status.ExecutablePath);
        Assert.Equal(
            CoreTools.Translate("{0} is disabled", manager.DisplayName),
            manager.Status.Version
        );
    }

    [Fact]
    public void InitializeEnabledManagerWithoutExecutableStaysNotReady()
    {
        var manager = CreateManager();
        manager.ExecutableFound = false;
        manager.ExecutablePath = CreateExecutable("missing-manager.exe");
        Settings.SetDictionaryItem<string, bool>(Settings.K.DisabledManagers, manager.Name, false);

        manager.Initialize();

        Assert.True(manager.IsEnabled());
        Assert.False(manager.IsReady());
        Assert.False(manager.Status.Found);
        Assert.True(manager.Status.Probed);
        Assert.Equal(manager.ExecutablePath, manager.Status.ExecutablePath);
        Assert.Equal(
            CoreTools.Translate("{pm} was not found!").Replace("{pm}", manager.DisplayName).Trim('!'),
            manager.Status.Version
        );

        // A later lookup that throws leaves absence unproven again.
        manager.ExecutableLookupFailure = new IOException("lookup failed");
        manager.Initialize();
        Assert.False(manager.Status.Found);
        Assert.False(manager.Status.Probed);
    }

    [Fact]
    public void FirstInitializeDisablesManagerWhoseExecutableIsMissing()
    {
        var manager = CreateManager();
        manager.ExecutableFound = false;
        manager.ExecutablePath = CreateExecutable("never-installed-manager.exe");

        manager.Initialize();

        Assert.False(manager.IsEnabled());
        Assert.False(manager.IsReady());
        Assert.False(manager.Status.Found);
        Assert.True(Settings.GetDictionaryItem<string, bool>(Settings.K.DisabledManagers, manager.Name));
        Assert.Equal(
            CoreTools.Translate("{0} is disabled", manager.DisplayName),
            manager.Status.Version
        );
    }

    [Fact]
    public void FirstInitializeKeepsFoundManagerEnabledAfterItsExecutableDisappears()
    {
        var manager = CreateManager();
        manager.ExecutablePath = CreateExecutable("installed-manager.exe");

        manager.Initialize();

        Assert.True(manager.IsReady());
        Assert.True(Settings.DictionaryContainsKey<string, bool>(Settings.K.DisabledManagers, manager.Name));
        Assert.False(Settings.GetDictionaryItem<string, bool>(Settings.K.DisabledManagers, manager.Name));

        manager.ExecutableFound = false;
        manager.Initialize();

        Assert.True(manager.IsEnabled());
        Assert.False(manager.IsReady());
        Assert.False(manager.Status.Found);
    }

    [Fact]
    public void FirstInitializeDisablesOnlyMissingManagersWhenInitializedConcurrently()
    {
        var managers = Enumerable.Range(0, 16).Select(i =>
        {
            var manager = CreateManager();
            manager.ExecutableFound = i % 2 == 0;
            manager.ExecutablePath = CreateExecutable($"{manager.Name}.exe");
            return manager;
        }).ToList();

        Parallel.ForEach(managers, manager => manager.Initialize());

        foreach (var manager in managers)
        {
            Assert.True(Settings.DictionaryContainsKey<string, bool>(Settings.K.DisabledManagers, manager.Name));
            Assert.Equal(manager.ExecutableFound, manager.IsEnabled());
            Assert.Equal(manager.ExecutableFound, manager.IsReady());
        }
    }

    [Fact]
    public void InitializeEnabledManagerWithExecutableBecomesReady()
    {
        var manager = CreateManager();
        manager.ExecutablePath = CreateExecutable("ready-manager.exe");
        manager.LoadedVersion = "9.9.9-test";

        manager.Initialize();

        Assert.True(manager.IsEnabled());
        Assert.True(manager.IsReady());
        Assert.True(manager.Status.Found);
        Assert.Equal(manager.ExecutablePath, manager.Status.ExecutablePath);
        Assert.Equal("9.9.9-test", manager.Status.Version);
    }

    [Fact]
    public void InitializeEnabledManagerThatCannotBeStartedIsFoundButNotReady()
    {
        var manager = CreateManager();
        manager.ExecutablePath = CreateExecutable("unstartable-manager.exe");
        manager.VersionLoadFailure = new Win32Exception(
            unchecked((int)0xC0EA0001),
            "No applicable app licenses found"
        );

        manager.Initialize();

        Assert.True(manager.IsEnabled());
        Assert.True(manager.Status.Found);
        Assert.False(manager.IsReady());
    }

    [Fact]
    public void IsReadyTracksEnablementChangesAfterInitialization()
    {
        var manager = CreateManager();
        manager.ExecutablePath = CreateExecutable("toggle-manager.exe");

        Assert.True(manager.IsEnabled());
        Assert.False(manager.IsReady());

        manager.Initialize();

        Assert.True(manager.IsReady());

        Settings.SetDictionaryItem<string, bool>(Settings.K.DisabledManagers, manager.Name, true);

        Assert.False(manager.IsEnabled());
        Assert.False(manager.IsReady());

        Settings.SetDictionaryItem<string, bool>(Settings.K.DisabledManagers, manager.Name, false);

        Assert.True(manager.IsEnabled());
        Assert.True(manager.IsReady());
    }

    [Fact]
    public void GetExecutableFileReturnsFalseWhenNoCandidatesExist()
    {
        var manager = CreateManager();
        manager.SetCandidateExecutableFiles();

        var executable = manager.GetExecutableFile();

        Assert.False(executable.Item1);
        Assert.Equal(string.Empty, executable.Item2);
    }

    [Fact]
    public void GetExecutableFileUsesSavedPathWhenNoCandidatesExistAndCustomPathsAreEnabled()
    {
        var manager = CreateManager();
        var customPath = CreateExecutable("custom-only.exe");
        manager.SetCandidateExecutableFiles();
        EnableCustomManagerPaths();
        Settings.SetDictionaryItem<string, string>(Settings.K.ManagerPaths, manager.Name, customPath);

        var executable = manager.GetExecutableFile();

        Assert.True(executable.Item1);
        Assert.Equal(customPath, executable.Item2);
    }

    [Fact]
    public void GetExecutableFileIgnoresSavedPathWhenCustomPathsAreDisabled()
    {
        var manager = CreateManager();
        var first = CreateExecutable("candidate-a.exe");
        var second = CreateExecutable("candidate-b.exe");
        manager.SetCandidateExecutableFiles(first, second);
        Settings.SetDictionaryItem<string, string>(Settings.K.ManagerPaths, manager.Name, second);

        var executable = manager.GetExecutableFile();

        Assert.True(executable.Item1);
        Assert.Equal(first, executable.Item2);
    }

    [Fact]
    public void GetExecutableFileUsesSavedCandidateWhenCustomPathsAreEnabled()
    {
        var manager = CreateManager();
        var first = CreateExecutable("enabled-a.exe");
        var second = CreateExecutable("enabled-b.exe");
        manager.SetCandidateExecutableFiles(first, second);
        EnableCustomManagerPaths();
        Settings.SetDictionaryItem<string, string>(Settings.K.ManagerPaths, manager.Name, second);

        var executable = manager.GetExecutableFile();

        Assert.True(executable.Item1);
        Assert.Equal(second, executable.Item2);
    }

    [Fact]
    public void GetExecutableFileFallsBackWhenSavedPathDoesNotExist()
    {
        var manager = CreateManager();
        var first = CreateExecutable("fallback-a.exe");
        var second = CreateExecutable("fallback-b.exe");
        manager.SetCandidateExecutableFiles(first, second);
        EnableCustomManagerPaths();
        Settings.SetDictionaryItem<string, string>(
            Settings.K.ManagerPaths,
            manager.Name,
            Path.Combine(_testRoot, "missing.exe")
        );

        var executable = manager.GetExecutableFile();

        Assert.True(executable.Item1);
        Assert.Equal(first, executable.Item2);
    }

    [Fact]
    public void GetExecutableFileUsesSavedPathWhenSavedPathIsNotACandidate()
    {
        var manager = CreateManager();
        var first = CreateExecutable("outside-a.exe");
        var second = CreateExecutable("outside-b.exe");
        var outsideCandidateList = CreateExecutable("outside-c.exe");
        manager.SetCandidateExecutableFiles(first, second);
        EnableCustomManagerPaths();
        Settings.SetDictionaryItem<string, string>(
            Settings.K.ManagerPaths,
            manager.Name,
            outsideCandidateList
        );

        var executable = manager.GetExecutableFile();

        Assert.True(executable.Item1);
        Assert.Equal(outsideCandidateList, executable.Item2);
    }

    [Fact]
    public void FindPackagesReturnsEmptyWhenManagerIsNotReady()
    {
        var manager = CreateManager();

        var packages = manager.FindPackages("tool");

        Assert.Empty(packages);
        Assert.Null(manager.LastQuery);
        Assert.Equal(0, manager.AttemptFastRepairCalls);
    }

    [Fact]
    public void FindPackagesRetriesOnceAfterFailure()
    {
        var manager = CreateReadyManager();
        var attempts = 0;
        manager.SetFindPackages(query =>
        {
            attempts++;
            return attempts == 1
                ? throw new InvalidOperationException("search failed")
                : [CreatePackage(manager, "Contoso.Search", "Contoso Search")];
        });

        var packages = manager.FindPackages("Contoso");

        var package = Assert.Single(packages);
        Assert.Equal("Contoso.Search", package.Id);
        Assert.Equal("Contoso", manager.LastQuery);
        Assert.Equal(1, manager.AttemptFastRepairCalls);
    }

    [Fact]
    public void ListingCancellationIsNotCancellableOutsideAListing()
    {
        var manager = CreateReadyManager();

        Assert.False(manager.CurrentListingCancellation.CanBeCanceled);
    }

    [Fact]
    public void StopRunningListingsCancelsTheRunningSearch()
    {
        var manager = CreateReadyManager();
        using var started = new ManualResetEventSlim();
        CancellationToken observed = default;
        manager.SetFindPackages(_ =>
        {
            observed = manager.CurrentListingCancellation;
            started.Set();
            observed.WaitHandle.WaitOne(TimeSpan.FromSeconds(30));
            observed.ThrowIfCancellationRequested();
            return [CreatePackage(manager, "Contoso.Search", "Contoso Search")];
        });

        Task<IReadOnlyList<IPackage>> search = Task.Run(() => manager.FindPackages("Contoso"));
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        manager.StopRunningListings();

        Assert.True(search.Wait(TimeSpan.FromSeconds(10)));
        Assert.True(observed.IsCancellationRequested);
        Assert.Empty(search.Result);
        Assert.Equal(0, manager.AttemptFastRepairCalls);
    }

    [Fact]
    public void ListingTimeoutCancelsTheAbandonedSearch()
    {
        var manager = CreateReadyManager();
        manager.ListingTimeout = TimeSpan.FromMilliseconds(200);
        ConcurrentQueue<CancellationToken> observed = new();
        using var finished = new CountdownEvent(2);
        manager.SetFindPackages(_ =>
        {
            CancellationToken token = manager.CurrentListingCancellation;
            observed.Enqueue(token);
            try
            {
                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(30));
                token.ThrowIfCancellationRequested();
                return [CreatePackage(manager, "Contoso.Search", "Contoso Search")];
            }
            finally
            {
                finished.Signal();
            }
        });

        var packages = manager.FindPackages("Contoso");

        Assert.Empty(packages);
        Assert.Equal(1, manager.AttemptFastRepairCalls);
        Assert.True(finished.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, observed.Count);
        Assert.All(observed, token => Assert.True(token.IsCancellationRequested));
    }

    [Fact]
    public void EachListingGetsItsOwnCancellation()
    {
        var manager = CreateReadyManager();
        List<CancellationToken> observed = [];
        manager.SetFindPackages(_ =>
        {
            observed.Add(manager.CurrentListingCancellation);
            return [];
        });

        manager.FindPackages("first");
        manager.FindPackages("second");

        Assert.Equal(2, observed.Count);
        Assert.All(observed, token => Assert.True(token.CanBeCanceled));
        Assert.All(observed, token => Assert.False(token.IsCancellationRequested));
        Assert.NotEqual(observed[0], observed[1]);
    }

    [Fact]
    public void GetAvailableUpdatesRetriesOnceWithoutRefreshingIndexesAgain()
    {
        var manager = CreateReadyManager();
        var attempts = 0;
        manager.SetAvailableUpdates(() =>
        {
            attempts++;
            return attempts == 1
                ? throw new InvalidOperationException("updates failed")
                : [CreatePackage(manager, "Contoso.Update", "Contoso Update", "1.0.0", "2.0.0")];
        });

        var packages = manager.GetAvailableUpdates();

        var package = Assert.Single(packages);
        Assert.Equal("Contoso.Update", package.Id);
        Assert.Equal(1, manager.AttemptFastRepairCalls);
        Assert.Equal(1, manager.RefreshPackageIndexesCalls);
    }

    [Fact]
    public void GetInstalledPackagesReturnsEmptyAfterSecondFailure()
    {
        var manager = CreateReadyManager();
        manager.SetInstalledPackages(() => throw new InvalidOperationException("installed failed"));

        var packages = manager.GetInstalledPackages();

        Assert.Empty(packages);
        Assert.Equal(1, manager.AttemptFastRepairCalls);
    }

    [Fact]
    public void ListingOnlyScopeRefreshesCatalogueOnlyIndexesButNeverRepairs()
    {
        var manager = CreateReadyManager();
        manager.RefreshUpdatesOnlyCatalogues = true;
        manager.SetInstalledPackages(() => throw new InvalidOperationException("installed failed"));
        manager.SetAvailableUpdates(() => throw new InvalidOperationException("updates failed"));

        using (PackageListingScope.EnterListingOnly())
        {
            Assert.Empty(manager.GetInstalledPackages(out bool installedFailed));
            Assert.Empty(manager.GetAvailableUpdates(out bool updatesFailed));
            Assert.True(installedFailed);
            Assert.True(updatesFailed);
        }

        Assert.Equal(0, manager.AttemptFastRepairCalls);
        Assert.Equal(1, manager.RefreshPackageIndexesCalls);
        Assert.False(PackageListingScope.IsListingOnly);
    }

    [Fact]
    public void ListingOnlyScopeSkipsAnIndexRefreshThatUpdatesMoreThanACatalogue()
    {
        var manager = CreateReadyManager();
        manager.SetAvailableUpdates(() => []);

        using (PackageListingScope.EnterListingOnly())
            Assert.Empty(manager.GetAvailableUpdates());
        Assert.Equal(0, manager.RefreshPackageIndexesCalls);

        manager.GetAvailableUpdates();
        Assert.Equal(1, manager.RefreshPackageIndexesCalls);
    }

    [Fact]
    public void NormalListingsKeepPartialRowsWithoutRepairButReportTheirOwnFailure()
    {
        var manager = CreateReadyManager();
        int calls = 0;
        var row = CreatePackage(manager, "Contoso.Partial", "Contoso Partial");
        IReadOnlyList<Package> ListPartial()
        {
            calls++;
            PackageListingScope.ReportIncomplete(new InvalidOperationException("one source failed"));
            return [row];
        }
        manager.SetInstalledPackages(ListPartial);
        manager.SetAvailableUpdates(ListPartial);
        manager.SetFindPackages(_ => ListPartial());

        Assert.Same(row, Assert.Single(manager.GetInstalledPackages(out bool installedFailed)));
        Assert.Same(row, Assert.Single(manager.GetAvailableUpdates(out bool updatesFailed)));
        Assert.Same(row, Assert.Single(manager.FindPackages("partial", out bool searchFailed)));

        Assert.True(installedFailed);
        Assert.True(updatesFailed);
        Assert.True(searchFailed);
        Assert.True(manager.LastInstalledListingFailed);
        Assert.True(manager.LastUpdatesListingFailed);
        Assert.Equal(3, calls);
        Assert.Equal(0, manager.AttemptFastRepairCalls);

        manager.SetInstalledPackages(() => [row]);
        Assert.Single(manager.GetInstalledPackages(out bool completeFailed));
        Assert.False(completeFailed);
    }

    [Fact]
    public void ListingOnlyRejectsPartialRowsWithoutRepair()
    {
        var manager = CreateReadyManager();
        int calls = 0;
        manager.SetInstalledPackages(() =>
        {
            calls++;
            PackageListingScope.ReportIncomplete(new InvalidOperationException("one source failed"));
            return [CreatePackage(manager, "Contoso.Partial", "Contoso Partial")];
        });

        using (PackageListingScope.EnterListingOnly())
        {
            Assert.Empty(manager.GetInstalledPackages(out bool failed));
            Assert.True(failed);
        }
        Assert.Equal(1, calls);
        Assert.Equal(0, manager.AttemptFastRepairCalls);
    }

    [Fact]
    public void EachListingCallReportsItsOwnFailure()
    {
        var manager = CreateReadyManager();
        int calls = 0;
        manager.SetInstalledPackages(() =>
            Interlocked.Increment(ref calls) <= 2 ? throw new InvalidOperationException("installed failed") : []);

        manager.GetInstalledPackages(out bool firstFailed);
        manager.GetInstalledPackages(out bool secondFailed);

        Assert.True(firstFailed);
        Assert.False(secondFailed);
        Assert.False(manager.LastInstalledListingFailed);
    }

    [Fact]
    public void FailedSearchIsReportedAndRecorded()
    {
        var manager = CreateReadyManager();
        manager.SetFindPackages(_ => throw new InvalidOperationException("search is down"));

        var packages = manager.FindPackages("tool", out bool failed);

        Assert.Empty(packages);
        Assert.True(failed);
        var search = manager.GetHealthRecord().Search;
        Assert.Equal(1, search.ConsecutiveFailures);
        Assert.Contains("search is down", search.LastFailureReason);
        Assert.NotNull(search.LastFastRepairUtc);
        Assert.Null(search.LastSuccessUtc);
    }

    [Fact]
    public void SearchWithoutMatchesIsNotAFailure()
    {
        var manager = CreateReadyManager();

        var packages = manager.FindPackages("tool", out bool failed);

        Assert.Empty(packages);
        Assert.False(failed);
        var search = manager.GetHealthRecord().Search;
        Assert.Equal(0, search.ConsecutiveFailures);
        Assert.NotNull(search.LastSuccessUtc);
        Assert.Equal(0, search.LastPackageCount);
        Assert.Single(search.RecentDurationsMs);
    }

    [Fact]
    public void ListingOnANotReadyManagerIsNotRecorded()
    {
        var manager = CreateManager();

        manager.FindPackages("tool", out bool failed);
        manager.GetInstalledPackages();

        Assert.False(failed);
        var record = manager.GetHealthRecord();
        Assert.Null(record.Search.LastSuccessUtc);
        Assert.Null(record.Installed.LastFailureUtc);
    }

    [Fact]
    public void ListingRecoveredByFastRepairCountsAsSuccess()
    {
        var manager = CreateReadyManager();
        var attempts = 0;
        manager.SetAvailableUpdates(() =>
        {
            attempts++;
            return attempts == 1
                ? throw new InvalidOperationException("updates failed")
                : [CreatePackage(manager, "Contoso.Update", "Contoso Update", "1.0.0", "2.0.0")];
        });

        manager.GetAvailableUpdates();

        var updates = manager.GetHealthRecord().Updates;
        Assert.Equal(0, updates.ConsecutiveFailures);
        Assert.Equal(1, updates.LastPackageCount);
        Assert.Contains("updates failed", updates.LastFastRepairReason);
        Assert.False(manager.LastUpdatesListingFailed);
    }

    [Fact]
    public void ConsecutiveFailuresAccumulateAndResetOnSuccess()
    {
        var manager = CreateReadyManager();
        var fail = true;
        manager.SetInstalledPackages(() =>
            fail ? throw new TimeoutException("too slow") : [CreatePackage(manager, "Contoso.App", "Contoso App")]
        );

        manager.GetInstalledPackages();
        manager.GetInstalledPackages();
        var failing = manager.GetHealthRecord().Installed;
        Assert.Equal(2, failing.ConsecutiveFailures);
        Assert.True(failing.LastFailureWasTimeout);
        Assert.True(manager.LastInstalledListingFailed);

        fail = false;
        manager.GetInstalledPackages();
        var recovered = manager.GetHealthRecord().Installed;
        Assert.Equal(0, recovered.ConsecutiveFailures);
        Assert.NotNull(recovered.LastFailureUtc);
        Assert.Equal(1, recovered.LastPackageCount);
    }

    [Fact]
    public void HealthRecordSurvivesARestart()
    {
        var manager = CreateReadyManager();
        manager.SetInstalledPackages(() => throw new InvalidOperationException("broken"));
        manager.GetInstalledPackages();

        ManagerHealthStore.Flush();
        ManagerHealthStore.ResetForTests();

        var installed = manager.GetHealthRecord().Installed;
        Assert.Equal(1, installed.ConsecutiveFailures);
        Assert.Contains("broken", installed.LastFailureReason);
    }

    [Fact]
    public void RepeatedFailuresNeedAttention()
    {
        var manager = CreateReadyManager();
        manager.SetAvailableUpdates(() => throw new InvalidOperationException("down"));

        manager.GetAvailableUpdates();
        var once = ManagerHealthEvaluator.Evaluate(manager);
        Assert.Equal(ManagerHealthState.Failing, once.State);
        Assert.False(once.NeedsAttention);

        manager.GetAvailableUpdates();
        var twice = ManagerHealthEvaluator.Evaluate(manager);
        Assert.True(twice.NeedsAttention);
        Assert.Equal(ManagerListingKind.Updates, twice.FailingListing);
        Assert.Equal(2, twice.ConsecutiveFailures);
    }

    [Fact]
    public void AMultiLineFailureIsDescribedOnOneShortLine()
    {
        var manager = CreateReadyManager();
        string error =
            "PowerShell exited with code 1 while listing packages: Get-Command : The term 'Get-InstalledModule' is\r\n"
            + "not recognized as the name of a cmdlet, function, script file, or\r\noperable program.\r\n"
            + "At line:1 char:9\r\n+ $null = Get-Command Get-InstalledModule -ErrorAction Stop\r\n"
            + "+         ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~\r\n"
            + "    + CategoryInfo          : ObjectNotFound: (Get-InstalledModule:String) [Get-Command]";
        manager.SetInstalledPackages(() => throw new InvalidOperationException(error));

        manager.GetInstalledPackages();

        var report = ManagerHealthEvaluator.Evaluate(manager);
        string description = ManagerHealthEvaluator.Describe(report);
        Assert.DoesNotContain('\n', description);
        Assert.DoesNotContain("InvalidOperationException", description);
        Assert.Contains("PowerShell exited with code 1 while listing packages", description);
        Assert.EndsWith("…", description);
        Assert.InRange(
            ManagerHealthEvaluator.SummarizeReason(report.Reason).Length,
            ManagerHealthEvaluator.MaxSummarizedReasonLength - 10,
            ManagerHealthEvaluator.MaxSummarizedReasonLength
        );
        Assert.Contains("CategoryInfo", manager.GetHealthRecord().Installed.LastFailureReason);
    }

    [Theory]
    [InlineData("TimeoutException: Task took too long", "Task took too long")]
    [InlineData("Could not reach it: TimeoutException", "Could not reach it: TimeoutException")]
    [InlineData("  short\r\n  reason  ", "short reason")]
    public void ReasonSummariesDropOnlyALeadingExceptionType(string reason, string expected)
    {
        Assert.Equal(expected, ManagerHealthEvaluator.SummarizeReason(reason));
    }

    [Fact]
    public void RepeatedIncompleteListingsAreAWarningThatNeverNeedsAttention()
    {
        var manager = CreateReadyManager();
        var row = CreatePackage(manager, "Contoso.Partial", "Contoso Partial");
        manager.SetAvailableUpdates(() =>
        {
            PackageListingScope.ReportSourceUnavailable("Contoso", "the source Contoso could not be reached");
            return [row];
        });

        for (int i = 0; i < 3; i++)
        {
            Assert.Single(manager.GetAvailableUpdates(out bool failed));
            Assert.True(failed);
        }

        var report = ManagerHealthEvaluator.Evaluate(manager);
        Assert.Equal(ManagerHealthState.Incomplete, report.State);
        Assert.False(report.NeedsAttention);
        Assert.Equal(ManagerListingKind.Updates, report.FailingListing);
        Assert.Equal("the source Contoso could not be reached", report.Reason);
        Assert.Equal(0, report.ConsecutiveFailures);
        Assert.Contains("could only be listed partially", ManagerHealthEvaluator.Describe(report));

        var updates = manager.GetHealthRecord().Updates;
        Assert.Equal(0, updates.ConsecutiveFailures);
        Assert.Null(updates.LastFailureUtc);
        Assert.Null(updates.LastSuccessUtc);
        Assert.NotNull(updates.LastIncompleteUtc);
    }

    [Fact]
    public void AnIncompleteListingNotCausedByAnUnreachableSourceIsStillAFailure()
    {
        var manager = CreateReadyManager();
        var row = CreatePackage(manager, "Contoso.Partial", "Contoso Partial");
        manager.SetAvailableUpdates(() =>
        {
            PackageListingScope.ReportIncomplete(new InvalidOperationException("exited with code 100"));
            return [row];
        });

        manager.GetAvailableUpdates();
        manager.GetAvailableUpdates();

        var report = ManagerHealthEvaluator.Evaluate(manager);
        Assert.Equal(ManagerHealthState.Failing, report.State);
        Assert.True(report.NeedsAttention);
        Assert.Equal(2, report.ConsecutiveFailures);
        Assert.Contains("exited with code 100", report.Reason);
        Assert.Null(manager.GetHealthRecord().Updates.LastIncompleteUtc);
    }

    [Fact]
    public void AnUnreachableSourceDoesNotHideAnotherIncompleteFailure()
    {
        var manager = CreateReadyManager();
        manager.SetAvailableUpdates(() =>
        {
            PackageListingScope.ReportSourceUnavailable("Contoso", "one source down");
            PackageListingScope.ReportIncomplete(new InvalidDataException("unparseable row"));
            return [];
        });

        manager.GetAvailableUpdates();

        var updates = manager.GetHealthRecord().Updates;
        Assert.Equal(1, updates.ConsecutiveFailures);
        Assert.Contains("unparseable row", updates.LastFailureReason);
        Assert.Equal(ManagerHealthState.Failing, ManagerHealthEvaluator.Evaluate(manager).State);
    }

    [Fact]
    public void ACompleteListingClearsTheIncompleteState()
    {
        var manager = CreateReadyManager();
        var row = CreatePackage(manager, "Contoso.Partial", "Contoso Partial");
        manager.SetAvailableUpdates(() =>
        {
            PackageListingScope.ReportSourceUnavailable("Contoso", "one source down");
            return [row];
        });
        manager.GetAvailableUpdates();

        manager.SetAvailableUpdates(() => [row]);
        manager.GetAvailableUpdates();

        var updates = manager.GetHealthRecord().Updates;
        Assert.Null(updates.LastIncompleteUtc);
        Assert.Null(updates.LastIncompleteReason);
        Assert.Equal(1, updates.LastPackageCount);
        Assert.Equal(ManagerHealthState.Healthy, ManagerHealthEvaluator.Evaluate(manager).State);
    }

    [Fact]
    public void AnIncompleteListingEndsAFailureStreak()
    {
        var manager = CreateReadyManager();
        manager.SetAvailableUpdates(() => throw new InvalidOperationException("down"));
        manager.GetAvailableUpdates();
        Assert.Equal(1, manager.GetHealthRecord().Updates.ConsecutiveFailures);

        manager.SetAvailableUpdates(() =>
        {
            PackageListingScope.ReportSourceUnavailable("Contoso", "one source down");
            return [];
        });
        manager.GetAvailableUpdates();

        var updates = manager.GetHealthRecord().Updates;
        Assert.Equal(0, updates.ConsecutiveFailures);
        Assert.Null(updates.FailureStreakStartUtc);
        Assert.Equal(ManagerHealthState.Incomplete, ManagerHealthEvaluator.Evaluate(manager).State);
    }

    [Fact]
    public void ARealFailureOutranksAnIncompleteListing()
    {
        var manager = CreateReadyManager();
        manager.SetInstalledPackages(() =>
        {
            PackageListingScope.ReportSourceUnavailable("Contoso", "one source down");
            return [];
        });
        manager.SetAvailableUpdates(() => throw new InvalidOperationException("down"));

        manager.GetInstalledPackages();
        manager.GetAvailableUpdates();
        manager.GetAvailableUpdates();

        var report = ManagerHealthEvaluator.Evaluate(manager);
        Assert.Equal(ManagerHealthState.Failing, report.State);
        Assert.Equal(ManagerListingKind.Updates, report.FailingListing);
        Assert.True(report.NeedsAttention);
    }

    [Fact]
    public void AListingOnlyScanThatStopsAtAnIncompleteSourceIsRecordedAsIncomplete()
    {
        var manager = CreateReadyManager();
        manager.SetInstalledPackages(() =>
        {
            PackageListingScope.ReportSourceUnavailable("Contoso", "one source down");
            return [CreatePackage(manager, "Contoso.Partial", "Contoso Partial")];
        });

        using (PackageListingScope.EnterListingOnly())
        {
            Assert.Empty(manager.GetInstalledPackages(out bool failed));
            Assert.True(failed);
        }

        var installed = manager.GetHealthRecord().Installed;
        Assert.Equal(0, installed.ConsecutiveFailures);
        Assert.Equal("one source down", installed.LastIncompleteReason);
        Assert.Equal(ManagerHealthState.Incomplete, ManagerHealthEvaluator.Evaluate(manager).State);
    }

    [Fact]
    public void AListingThatThrowsIsStillAFailureEvenIfItWasIncomplete()
    {
        var manager = CreateReadyManager();
        manager.SetAvailableUpdates(() =>
        {
            PackageListingScope.ReportSourceUnavailable("Contoso", "one source down");
            throw new InvalidOperationException("crashed");
        });

        manager.GetAvailableUpdates();

        var updates = manager.GetHealthRecord().Updates;
        Assert.Equal(1, updates.ConsecutiveFailures);
        Assert.Contains("crashed", updates.LastFailureReason);
        Assert.Equal(ManagerHealthState.Failing, ManagerHealthEvaluator.Evaluate(manager).State);
    }

    [Fact]
    public void AFailureFromAnEarlierSessionDoesNotAskForAttentionUntilItRecurs()
    {
        var manager = CreateReadyManager();
        manager.SetAvailableUpdates(() => throw new InvalidOperationException("down"));
        DateTime earlier = DateTime.UtcNow - TimeSpan.FromHours(3);
        DateTime sessionStart = earlier + TimeSpan.FromHours(1);

        using (ManagerHealthStore.UseClock(() => earlier))
        {
            manager.GetAvailableUpdates();
            manager.GetAvailableUpdates();
        }

        Assert.True(ManagerHealthEvaluator.Evaluate(manager).NeedsAttention);
        Assert.Single(ManagerHealthEvaluator.ManagersNeedingAttention([manager]));
        Assert.Empty(ManagerHealthEvaluator.ManagersNeedingAttention([manager], sessionStart));

        using (ManagerHealthStore.UseClock(() => sessionStart + TimeSpan.FromMinutes(1)))
            manager.GetAvailableUpdates();

        Assert.Single(ManagerHealthEvaluator.ManagersNeedingAttention([manager], sessionStart));
    }

    [Fact]
    public void AnOlderLongerStreakDoesNotHideAFailureSeenThisSession()
    {
        var manager = CreateReadyManager();
        manager.SetAvailableUpdates(() => throw new InvalidOperationException("updates down"));
        manager.SetFindPackages(_ => throw new InvalidOperationException("search down"));
        DateTime earlier = DateTime.UtcNow - TimeSpan.FromHours(3);
        DateTime sessionStart = earlier + TimeSpan.FromHours(1);

        using (ManagerHealthStore.UseClock(() => earlier))
        {
            for (int i = 0; i < 5; i++)
                manager.GetAvailableUpdates();
        }

        using (ManagerHealthStore.UseClock(() => sessionStart + TimeSpan.FromMinutes(1)))
        {
            manager.FindPackages("tool");
            manager.FindPackages("tool");
        }

        Assert.Equal(ManagerListingKind.Updates, ManagerHealthEvaluator.Evaluate(manager).FailingListing);
        var report = Assert.Single(ManagerHealthEvaluator.ManagersNeedingAttention([manager], sessionStart));
        Assert.Equal(ManagerListingKind.Search, report.FailingListing);
        Assert.Contains("search down", report.Reason);
    }

    [Fact]
    public void AnIncompleteInstalledListingEndsAMalfunctionUntilTheNextCompleteOne()
    {
        var manager = CreateReadyManager();
        manager.ExpectsInstalled = true;
        var row = CreatePackage(manager, "Contoso.Partial", "Contoso Partial");
        manager.GetInstalledPackages();
        var emptySuccess = manager.GetHealthRecord().Installed.LastSuccessUtc;
        Assert.Equal(ManagerHealthState.Malfunctioning, ManagerHealthEvaluator.Evaluate(manager).State);

        manager.SetInstalledPackages(() =>
        {
            PackageListingScope.ReportSourceUnavailable("Contoso", "one source down");
            return [row];
        });
        manager.GetInstalledPackages();

        var report = ManagerHealthEvaluator.Evaluate(manager);
        Assert.Equal(ManagerHealthState.Incomplete, report.State);
        Assert.False(report.NeedsAttention);
        Assert.Empty(ManagerHealthEvaluator.ManagersNeedingAttention([manager]));
        var installed = manager.GetHealthRecord().Installed;
        Assert.Equal(emptySuccess, installed.LastSuccessUtc);
        Assert.Equal(0, installed.LastPackageCount);

        manager.SetInstalledPackages(() => [row]);
        manager.GetInstalledPackages();
        Assert.Equal(ManagerHealthState.Healthy, ManagerHealthEvaluator.Evaluate(manager).State);
    }

    [Fact]
    public void AnEarlierSessionsMalfunctionDoesNotAskForAttentionUntilItIsSeenAgain()
    {
        var manager = CreateReadyManager();
        manager.ExpectsInstalled = true;
        DateTime earlier = DateTime.UtcNow - TimeSpan.FromHours(3);
        DateTime sessionStart = earlier + TimeSpan.FromHours(1);

        using (ManagerHealthStore.UseClock(() => earlier))
            manager.GetInstalledPackages();

        Assert.Empty(ManagerHealthEvaluator.ManagersNeedingAttention([manager], sessionStart));

        using (ManagerHealthStore.UseClock(() => sessionStart + TimeSpan.FromMinutes(1)))
            manager.GetInstalledPackages();

        Assert.Single(ManagerHealthEvaluator.ManagersNeedingAttention([manager], sessionStart));
    }

    [Fact]
    public void EmptyInstalledListIsAMalfunctionOnlyWhenTheManagerExpectsPackages()
    {
        var expecting = CreateReadyManager();
        expecting.ExpectsInstalled = true;
        var other = CreateReadyManager();

        expecting.GetInstalledPackages();
        other.GetInstalledPackages();

        var report = ManagerHealthEvaluator.Evaluate(expecting);
        Assert.Equal(ManagerHealthState.Malfunctioning, report.State);
        Assert.True(report.NeedsAttention);
        Assert.Equal(ManagerHealthState.Healthy, ManagerHealthEvaluator.Evaluate(other).State);
    }

    [Fact]
    public void ASingleInstalledListingFailureNeedsAttentionWhenTheManagerExpectsPackages()
    {
        var manager = CreateReadyManager();
        manager.ExpectsInstalled = true;
        manager.SetInstalledPackages(() => throw new InvalidOperationException("broken"));

        manager.GetInstalledPackages();

        var report = ManagerHealthEvaluator.Evaluate(manager);
        Assert.Equal(ManagerHealthState.Failing, report.State);
        Assert.True(report.NeedsAttention);
    }

#if WINDOWS
    [Fact]
    public void AWinGetSearchRecoveredWithoutItsOnlineCatalogsIsIncompleteNotFailing()
    {
        var manager = CreateReadyManager();
        manager.ExpectsInstalled = true;
        var row = CreatePackage(manager, "Contoso.Tool", "Contoso Tool");
        manager.SetInstalledPackages(() =>
        {
            bool found = NativeWinGetHelper.FindWithFallbacks(
                ["msstore", "winget"],
                static catalog => catalog == "msstore",
                static catalog => catalog,
                static selected => !selected.Contains("msstore"),
                static result => result
            );
            Assert.True(found);
            return [row];
        });

        Assert.Single(manager.GetInstalledPackages());

        var installed = manager.GetHealthRecord().Installed;
        Assert.Equal(0, installed.ConsecutiveFailures);
        Assert.Null(installed.LastFailureUtc);
        Assert.Equal("the WinGet source msstore was left out after a failed search", installed.LastIncompleteReason);
        var report = ManagerHealthEvaluator.Evaluate(manager);
        Assert.Equal(ManagerHealthState.Incomplete, report.State);
        Assert.False(report.NeedsAttention);
    }

    [Fact]
    public void AWinGetSearchRecoveredOnlyFromTheInstalledCatalogIsStillAFailure()
    {
        var manager = CreateReadyManager();
        manager.ExpectsInstalled = true;
        var row = CreatePackage(manager, "Contoso.Tool", "Contoso Tool");
        manager.SetInstalledPackages(() =>
        {
            bool found = NativeWinGetHelper.FindWithFallbacks(
                ["msstore", "winget"],
                static catalog => catalog == "msstore",
                static catalog => catalog,
                static selected => selected.Count == 0,
                static result => result
            );
            Assert.True(found);
            return [row];
        });

        Assert.Single(manager.GetInstalledPackages());

        var installed = manager.GetHealthRecord().Installed;
        Assert.Equal(1, installed.ConsecutiveFailures);
        Assert.Contains("omitted its source catalogs", installed.LastFailureReason);
        Assert.Null(installed.LastIncompleteUtc);
        var report = ManagerHealthEvaluator.Evaluate(manager);
        Assert.Equal(ManagerHealthState.Failing, report.State);
        Assert.True(report.NeedsAttention);
    }
#endif

    [Fact]
    public void AnInstalledListingReportsWhyItFailed()
    {
        var manager = CreateReadyManager();
        manager.ExpectsInstalled = true;
        manager.SetInstalledPackages(() => throw new InvalidOperationException("wrapped", new TimeoutException("slow")));
        manager.ListInstalledPackages(out ListingFailureKind failure);
        Assert.Equal(ListingFailureKind.TimedOut, failure);

        // A retry that fails differently after a timed-out first attempt still timed out.
        int attempts = 0;
        manager.SetInstalledPackages(() =>
            ++attempts == 1 ? throw new TimeoutException("slow") : throw new InvalidOperationException("broken"));
        manager.ListInstalledPackages(out failure);
        Assert.Equal(ListingFailureKind.TimedOut, failure);

        manager.SetInstalledPackages(() => throw new InvalidOperationException("broken"));
        manager.ListInstalledPackages(out failure);
        Assert.Equal(ListingFailureKind.Failed, failure);

        // The health record keeps the timeout behind an unavailable source, and so does this.
        manager.SetInstalledPackages(() =>
        {
            PackageListingScope.ReportSourceUnavailable("catalog", "unreachable");
            PackageListingScope.ReportIncomplete(new TimeoutException("slow"));
            return [];
        });
        manager.ListInstalledPackages(out failure);
        Assert.Equal(ListingFailureKind.TimedOut, failure);
        Assert.True(manager.GetHealthRecord().Installed.LastFailureWasTimeout);

        manager.SetInstalledPackages(() => []);
        manager.ListInstalledPackages(out failure);
        Assert.Equal(ListingFailureKind.None, failure);

        var unready = CreateManager();
        Assert.False(unready.IsReady());
        unready.ListInstalledPackages(out failure);
        Assert.Equal(ListingFailureKind.NotRun, failure);
        Assert.True(unready.LastInstalledListingFailed);
    }

    [Fact]
    public void ASingleInstalledListingTimeoutDoesNotNeedAttention()
    {
        var manager = CreateReadyManager();
        manager.ExpectsInstalled = true;
        manager.SetInstalledPackages(() => throw new TimeoutException("slow"));

        manager.GetInstalledPackages();
        var once = ManagerHealthEvaluator.Evaluate(manager);
        Assert.Equal(ManagerHealthState.Failing, once.State);
        Assert.True(manager.GetHealthRecord().Installed.LastFailureWasTimeout);
        Assert.False(once.NeedsAttention);

        manager.GetInstalledPackages();
        var twice = ManagerHealthEvaluator.Evaluate(manager);
        Assert.True(twice.NeedsAttention);
        Assert.Equal(2, twice.ConsecutiveFailures);
    }

    [Fact]
    public void ATimeoutStreakIsExcusedOnceAnotherListingSucceeds()
    {
        var manager = CreateReadyManager();
        manager.ExpectsInstalled = true;
        manager.SetInstalledPackages(() => throw new TimeoutException("slow"));
        DateTime start = DateTime.UtcNow - TimeSpan.FromHours(3);

        using (ManagerHealthStore.UseClock(() => start))
            manager.GetInstalledPackages();
        using (ManagerHealthStore.UseClock(() => start + TimeSpan.FromHours(1)))
            manager.GetAvailableUpdates();
        using (ManagerHealthStore.UseClock(() => start + TimeSpan.FromHours(2)))
            manager.GetInstalledPackages();

        var installed = manager.GetHealthRecord().Installed;
        Assert.Equal(2, installed.ConsecutiveFailures);
        Assert.Equal(start, installed.FailureStreakStartUtc);
        var report = ManagerHealthEvaluator.Evaluate(manager);
        Assert.Equal(ManagerHealthState.Failing, report.State);
        Assert.False(report.NeedsAttention);
    }

    [Fact]
    public void ARecordWithoutAStreakStartKeepsItsEarlierFailure()
    {
        var manager = CreateReadyManager();
        manager.ExpectsInstalled = true;
        manager.SetInstalledPackages(() => throw new TimeoutException("slow"));
        DateTime start = DateTime.UtcNow - TimeSpan.FromHours(3);

        using (ManagerHealthStore.UseClock(() => start))
            manager.GetInstalledPackages();
        ManagerHealthStore.Flush();

        string path = ManagerHealthStore.TestPathOverride!;
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        root[manager.Name]!["Installed"]!.AsObject().Remove("FailureStreakStartUtc");
        File.WriteAllText(path, root.ToJsonString());
        ManagerHealthStore.ResetForTests();
        Assert.Null(manager.GetHealthRecord().Installed.FailureStreakStartUtc);

        using (ManagerHealthStore.UseClock(() => start + TimeSpan.FromHours(1)))
            manager.GetAvailableUpdates();
        using (ManagerHealthStore.UseClock(() => start + TimeSpan.FromHours(2)))
            manager.GetInstalledPackages();

        var installed = manager.GetHealthRecord().Installed;
        Assert.Equal(2, installed.ConsecutiveFailures);
        Assert.Equal(start, installed.FailureStreakStartUtc);
        Assert.False(ManagerHealthEvaluator.Evaluate(manager).NeedsAttention);
    }

    [Fact]
    public void ASuccessClearsTheFailureStreakStart()
    {
        var manager = CreateReadyManager();
        bool fail = true;
        manager.SetInstalledPackages(() => fail ? throw new TimeoutException("slow") : []);

        manager.GetInstalledPackages();
        Assert.NotNull(manager.GetHealthRecord().Installed.FailureStreakStartUtc);

        fail = false;
        manager.GetInstalledPackages();
        Assert.Null(manager.GetHealthRecord().Installed.FailureStreakStartUtc);
    }

    [Fact]
    public void AHardFailureAfterATimeoutNeedsAttention()
    {
        var manager = CreateReadyManager();
        manager.ExpectsInstalled = true;
        Exception next = new TimeoutException("slow");
        manager.SetInstalledPackages(() => throw next);

        manager.GetInstalledPackages();
        next = new InvalidOperationException("broken");
        manager.GetInstalledPackages();

        var report = ManagerHealthEvaluator.Evaluate(manager);
        Assert.False(manager.GetHealthRecord().Installed.LastFailureWasTimeout);
        Assert.True(report.NeedsAttention);
    }

    [Fact]
    public void ATimeoutAfterAHardFailureStillNeedsAttention()
    {
        var manager = CreateReadyManager();
        manager.ExpectsInstalled = true;
        Exception next = new InvalidOperationException("broken");
        manager.SetInstalledPackages(() => throw next);

        manager.GetInstalledPackages();
        next = new TimeoutException("slow");
        manager.GetInstalledPackages();

        var report = ManagerHealthEvaluator.Evaluate(manager);
        Assert.True(manager.GetHealthRecord().Installed.LastFailureWasTimeout);
        Assert.Equal(2, report.ConsecutiveFailures);
        Assert.True(report.NeedsAttention);
    }

    [Fact]
    public void ARetryThatFailsAfterATimeoutCountsAsATimeout()
    {
        var manager = CreateReadyManager();
        manager.ExpectsInstalled = true;
        int attempts = 0;
        manager.SetInstalledPackages(() =>
            ++attempts == 1
                ? throw new TimeoutException("slow")
                : throw new InvalidOperationException("WinGet: Failed to connect to composite catalog.")
        );

        manager.GetInstalledPackages();

        var installed = manager.GetHealthRecord().Installed;
        Assert.Equal(2, attempts);
        Assert.Contains("composite catalog", installed.LastFailureReason);
        Assert.True(installed.LastFailureWasTimeout);
        Assert.False(ManagerHealthEvaluator.Evaluate(manager).NeedsAttention);
    }

    [Fact]
    public void OldTimeoutStreaksDoNotNeedAttention()
    {
        var manager = CreateReadyManager();
        manager.ExpectsInstalled = true;
        manager.SetInstalledPackages(() => throw new TimeoutException("slow"));
        using (ManagerHealthStore.UseClock(() => DateTime.UtcNow - TimeSpan.FromDays(3)))
        {
            manager.GetInstalledPackages();
            manager.GetInstalledPackages();
        }

        var report = ManagerHealthEvaluator.Evaluate(manager);
        Assert.Equal(2, report.ConsecutiveFailures);
        Assert.False(report.NeedsAttention);
    }

    [Fact]
    public void ATimeoutDoesNotNeedAttentionWithTheWinGetDetectorDisabled()
    {
        var winget = new PackageManagerBuilder().WithName("WinGet").Build(initialize: false);
        winget.ExecutablePath = CreateExecutable("winget-test.exe");
        winget.Initialize();
        winget.ExpectsInstalled = true;
        winget.SetInstalledPackages(() => throw new TimeoutException("slow"));
        Settings.Set(Settings.K.DisableWinGetMalfunctionDetector, true);
        try
        {
            winget.GetInstalledPackages();
            Assert.False(ManagerHealthEvaluator.Evaluate(winget).NeedsAttention);

            winget.GetInstalledPackages();
            Assert.True(ManagerHealthEvaluator.Evaluate(winget).NeedsAttention);
        }
        finally
        {
            Settings.Set(Settings.K.DisableWinGetMalfunctionDetector, false);
        }
    }

    public static TheoryData<string, bool> TimeoutFailures =>
        new()
        {
            { "timeout", true },
            { "http-timeout", true },
            { "rpc-timeout", true },
            { "win32-timeout", true },
            { "wait-timeout", true },
            { "winhttp-timeout", true },
            { "socket-timeout", true },
            { "win32-exception-timeout", true },
            { "wrapped-winrt-timeout", true },
            { "stopped", false },
            { "com-failure", false },
            { "socket-refused", false },
            { "invalid", false },
        };

    [Theory]
    [MemberData(nameof(TimeoutFailures))]
    public void TimeoutsAreRecognisedWhateverTheirExceptionType(string kind, bool isTimeout)
    {
        Exception failure = kind switch
        {
            "timeout" => new TimeoutException("slow"),
            "http-timeout" => new TaskCanceledException("request", new TimeoutException("slow")),
            "rpc-timeout" => new System.Runtime.InteropServices.COMException("rpc", unchecked((int)0x8001011F)),
            "win32-timeout" => new System.Runtime.InteropServices.COMException("timeout", unchecked((int)0x800705B4)),
            "wait-timeout" => new System.Runtime.InteropServices.COMException("wait", unchecked((int)0x80070102)),
            "winhttp-timeout" => new System.Runtime.InteropServices.COMException("winhttp", unchecked((int)0x80072EE2)),
            "socket-timeout" => new HttpRequestException(
                "connect",
                new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.TimedOut)
            ),
            "win32-exception-timeout" => new Win32Exception(1460),
            "wrapped-winrt-timeout" => new InvalidOperationException(
                "WinGet could not list installed packages: InternalError, 0x80072EE2",
                new Exception("winrt") { HResult = unchecked((int)0x80072EE2) }
            ),
            "stopped" => new OperationCanceledException("stopped"),
            "com-failure" => new System.Runtime.InteropServices.COMException("failure", unchecked((int)0x80004005)),
            "socket-refused" => new HttpRequestException(
                "connect",
                new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused)
            ),
            _ => new InvalidOperationException("broken"),
        };
        var manager = CreateReadyManager();
        manager.SetInstalledPackages(() => throw failure);

        manager.GetInstalledPackages();

        Assert.Equal(isTimeout, manager.GetHealthRecord().Installed.LastFailureWasTimeout);
    }

    [Fact]
    public void WinGetMalfunctionDetectorSettingStillSilencesWinGet()
    {
        var winget = new PackageManagerBuilder().WithName("WinGet").Build(initialize: false);
        winget.ExecutablePath = CreateExecutable("winget-test.exe");
        winget.Initialize();
        winget.ExpectsInstalled = true;
        Settings.Set(Settings.K.DisableWinGetMalfunctionDetector, true);
        try
        {
            winget.GetInstalledPackages();

            Assert.NotEqual(
                ManagerHealthState.Malfunctioning,
                ManagerHealthEvaluator.Evaluate(winget).State
            );
        }
        finally
        {
            Settings.Set(Settings.K.DisableWinGetMalfunctionDetector, false);
        }
    }

    [Fact]
    public void EveryManagerOffersReloadAndStopStuckListings()
    {
        var actions = CreateReadyManager().GetMaintenanceActions();

        Assert.Contains(actions, action => action.Id == "reload" && !action.RequiresConfirmation);
        Assert.Contains(actions, action => action.Id == "stop-stuck-listings" && action.RequiresConfirmation);
    }

    [Fact]
    public async Task StopRunningListingsKillsAHungListingProcess()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var manager = CreateReadyManager();
        using var started = new ManualResetEventSlim();
        manager.SetFindPackages(_ =>
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "ping.exe"),
                    Arguments = "-n 120 127.0.0.1",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                },
            };
            manager.TaskLogger.CreateNew(LoggableTaskType.FindPackages, process);
            process.Start();
            started.Set();
            process.WaitForExit();
            return [];
        });

        var search = Task.Run(() => manager.FindPackages("tool"));
        Assert.True(started.Wait(TimeSpan.FromSeconds(20)));

        Assert.Equal(1, manager.StopRunningListings());
        await search.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(0, manager.AttemptFastRepairCalls);
        var listing = manager.GetHealthRecord().Search;
        Assert.Equal(1, listing.ConsecutiveFailures);
        Assert.Null(listing.LastSuccessUtc);
        Assert.Contains("stopped", listing.LastFailureReason);
    }

    [Fact]
    public async Task StoppedListingThatThrowsIsNotRetried()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var manager = CreateReadyManager();
        using var started = new ManualResetEventSlim();
        int attempts = 0;
        manager.SetInstalledPackages(() =>
        {
            attempts++;
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "ping.exe"),
                    Arguments = "-n 120 127.0.0.1",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                },
            };
            manager.TaskLogger.CreateNew(LoggableTaskType.ListInstalledPackages, process);
            process.Start();
            started.Set();
            process.WaitForExit();
            throw new InvalidOperationException($"The listing process exited with {process.ExitCode}");
        });

        var listing = Task.Run(manager.GetInstalledPackages);
        Assert.True(started.Wait(TimeSpan.FromSeconds(20)));

        Assert.Equal(1, manager.StopRunningListings());
        await listing.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(1, attempts);
        Assert.Equal(0, manager.AttemptFastRepairCalls);
        Assert.True(manager.LastInstalledListingFailed);
        Assert.Equal(1, manager.GetHealthRecord().Installed.ConsecutiveFailures);
    }

    [Fact]
    public void ANewerSingleFailureDoesNotHideALongerStreak()
    {
        var manager = CreateReadyManager();
        manager.SetAvailableUpdates(() => throw new InvalidOperationException("updates down"));
        manager.SetFindPackages(_ => throw new InvalidOperationException("search down"));

        manager.GetAvailableUpdates();
        manager.GetAvailableUpdates();
        manager.FindPackages("tool");

        var report = ManagerHealthEvaluator.Evaluate(manager);
        Assert.True(report.NeedsAttention);
        Assert.Equal(ManagerListingKind.Updates, report.FailingListing);
        Assert.Equal(2, report.ConsecutiveFailures);
    }

    [Fact]
    public void OldFailuresAreShownButDoNotNeedAttention()
    {
        var manager = CreateReadyManager();
        manager.SetFindPackages(_ => throw new InvalidOperationException("search down"));
        using (ManagerHealthStore.UseClock(() => DateTime.UtcNow - TimeSpan.FromDays(3)))
        {
            manager.FindPackages("tool");
            manager.FindPackages("tool");
        }

        var report = ManagerHealthEvaluator.Evaluate(manager);
        Assert.Equal(ManagerHealthState.Failing, report.State);
        Assert.Equal(2, report.ConsecutiveFailures);
        Assert.False(report.NeedsAttention);
    }

    [Fact]
    public void ManagerIsLoadingUntilInitialized()
    {
        var manager = CreateManager();
        Assert.Equal(ManagerHealthState.Loading, ManagerHealthEvaluator.Evaluate(manager).State);

        manager.ExecutablePath = CreateExecutable($"{manager.Name}.exe");
        manager.Initialize();

        Assert.Equal(ManagerHealthState.Unknown, ManagerHealthEvaluator.Evaluate(manager).State);
    }

    [Fact]
    public async Task MaintenanceCommandWithoutExecutableFailsClearly()
    {
        var manager = CreateReadyManager();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.RunMaintenanceCommandForTestAsync("", "cache clean")
        );

        Assert.Contains("could not be found on this system", error.Message);
    }

    [Fact]
    public async Task HungMaintenanceCommandTimesOut()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var manager = CreateReadyManager();
        manager.MaintenanceTimeout = TimeSpan.FromSeconds(1);

        await Assert.ThrowsAsync<TimeoutException>(() =>
            manager
                .RunMaintenanceCommandForTestAsync(
                    Path.Combine(Environment.SystemDirectory, "ping.exe"),
                    "-n 120 127.0.0.1"
                )
                .WaitAsync(TimeSpan.FromSeconds(30))
        );
    }

    [Fact]
    public async Task StopRunningListingsAlsoStopsMaintenanceCommands()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var manager = CreateReadyManager();
        var command = manager.RunMaintenanceCommandForTestAsync(
            Path.Combine(Environment.SystemDirectory, "ping.exe"),
            "-n 120 127.0.0.1"
        );

        int killed = 0;
        for (int attempt = 0; attempt < 100 && killed == 0; attempt++)
        {
            await Task.Delay(100);
            killed = manager.StopRunningListings();
        }

        Assert.Equal(1, killed);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            command.WaitAsync(TimeSpan.FromSeconds(30))
        );
    }

    [Fact]
    public void FailureReasonKeepsHostsWhenAtSignIsInTheQuery()
    {
        var manager = CreateReadyManager();
        manager.SetInstalledPackages(() =>
            throw new InvalidOperationException("404 from https://feed.example.test?owner=dev@corp.test")
        );

        manager.GetInstalledPackages();

        Assert.Contains(
            "https://feed.example.test?owner=dev@corp.test",
            manager.GetHealthRecord().Installed.LastFailureReason
        );
    }

    [Fact]
    public void FailureReasonHidesUrlCredentials()
    {
        var manager = CreateReadyManager();
        manager.SetInstalledPackages(() =>
            throw new InvalidOperationException("401 from https://builder:s3cret@feed.example.test/v3/index.json")
        );

        manager.GetInstalledPackages();

        var reason = manager.GetHealthRecord().Installed.LastFailureReason;
        Assert.DoesNotContain("s3cret", reason);
        Assert.Contains("https://****@feed.example.test/v3/index.json", reason);
    }

    [Fact]
    public void MalfunctionIsNotHiddenByANonUrgentFailure()
    {
        var manager = CreateReadyManager();
        manager.ExpectsInstalled = true;
        manager.SetFindPackages(_ => throw new InvalidOperationException("search down"));

        manager.GetInstalledPackages();
        manager.FindPackages("tool");

        var report = ManagerHealthEvaluator.Evaluate(manager);
        Assert.Equal(ManagerHealthState.Malfunctioning, report.State);
        Assert.True(report.NeedsAttention);
    }

    [Fact]
    public void FinishingInitializationRaisesHealthChanged()
    {
        var manager = CreateManager();
        manager.ExecutablePath = CreateExecutable($"{manager.Name}.exe");
        var raised = new List<string>();
        void Observe(object? sender, string name) => raised.Add(name);
        ManagerHealthStore.HealthChanged += Observe;
        try
        {
            manager.Initialize();
        }
        finally
        {
            ManagerHealthStore.HealthChanged -= Observe;
        }

        Assert.Contains(manager.Name, raised);
    }

    [Fact]
    public async Task MaintenanceTimeoutCoversOutputHeldByAChildProcess()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var manager = CreateReadyManager();
        manager.MaintenanceTimeout = TimeSpan.FromSeconds(2);

        await Assert.ThrowsAsync<TimeoutException>(() =>
            manager
                .RunMaintenanceCommandForTestAsync(
                    Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    "/c start /b ping -n 60 127.0.0.1"
                )
                .WaitAsync(TimeSpan.FromSeconds(30))
        );
    }

    [Fact]
    public void AttemptFastRepairReloadsManagerWhenCachedExecutableMovesToNewPath()
    {
        var oldExe = CreateExecutable("pwsh-7.6.exe");
        var newExe = CreateExecutable("pwsh-7.7.exe");
        var manager = new RelocatablePackageManager($"Relocatable-{Guid.NewGuid():N}", [oldExe])
        {
            LoadedVersion = "PowerShell 7.6.0",
        };
        manager.Initialize();
        Assert.Equal(oldExe, manager.Status.ExecutablePath);
        Assert.Equal([oldExe], manager.Status.OperationCallArgs);

        File.Delete(oldExe);
        manager.Candidates = [newExe];
        manager.LoadedVersion = "PowerShell 7.7.0";

        var packages = manager.GetInstalledPackages(out bool failed);

        Assert.False(failed);
        Assert.Single(packages);
        Assert.Equal(newExe, manager.Status.ExecutablePath);
        Assert.Equal("PowerShell 7.7.0", manager.Status.Version);
        Assert.Equal([newExe], manager.Status.OperationCallArgs);
        Assert.Equal(ManagerHealthState.Healthy, ManagerHealthEvaluator.Evaluate(manager).State);
    }

    [Fact]
    public void AttemptFastRepairFallsBackToCandidateWhenSavedCustomPathDisappears()
    {
        var oldExe = CreateExecutable("saved-old.exe");
        var newExe = CreateExecutable("candidate-new.exe");
        var manager = new RelocatablePackageManager($"SavedRelocatable-{Guid.NewGuid():N}", [oldExe]);
        EnableCustomManagerPaths();
        Settings.SetDictionaryItem<string, string>(Settings.K.ManagerPaths, manager.Name, oldExe);
        manager.Initialize();
        Assert.Equal(oldExe, manager.Status.ExecutablePath);

        File.Delete(oldExe);
        manager.Candidates = [newExe];

        var packages = manager.GetInstalledPackages(out bool failed);

        Assert.False(failed);
        Assert.Single(packages);
        Assert.Equal(newExe, manager.Status.ExecutablePath);
    }

    [Fact]
    public void AttemptFastRepairMarksManagerNotFoundWhenExecutableIsRemovedWithoutReplacement()
    {
        var oldExe = CreateExecutable("removed.exe");
        var manager = new RelocatablePackageManager($"Removed-{Guid.NewGuid():N}", [oldExe]);
        manager.Initialize();
        Assert.True(manager.IsReady());

        File.Delete(oldExe);
        manager.Candidates = [];

        var packages = manager.GetInstalledPackages(out bool failed);

        Assert.True(failed);
        Assert.Empty(packages);
        Assert.False(manager.IsReady());
        Assert.False(manager.Status.Found);
        Assert.Equal(ManagerHealthState.NotFound, ManagerHealthEvaluator.Evaluate(manager).State);
    }

    [Fact]
    public void AttemptFastRepairDoesNotReloadWhenCachedExecutableStillExists()
    {
        var existingExe = CreateExecutable("still-here.exe");
        var manager = new RelocatablePackageManager($"Existing-{Guid.NewGuid():N}", [existingExe])
        {
            AlwaysFailInstalledListing = true,
        };
        manager.Initialize();
        Assert.Equal(1, manager.LoadExecutableCalls);

        var packages = manager.GetInstalledPackages(out bool failed);

        Assert.True(failed);
        Assert.Empty(packages);
        Assert.Equal(1, manager.LoadExecutableCalls);
    }

    [Fact]
    public void SourceAndDetailsHelpersRetryAfterReloadingMissingExecutable()
    {
        var firstExe = CreateExecutable("helper-1.exe");
        var secondExe = CreateExecutable("helper-2.exe");
        var thirdExe = CreateExecutable("helper-3.exe");
        var manager = new RelocatablePackageManager($"Helpers-{Guid.NewGuid():N}", [firstExe]);
        manager.Initialize();

        File.Delete(firstExe);
        manager.Candidates = [secondExe];
        var sources = ((BaseSourceHelper)manager.SourcesHelper)._getSources();
        Assert.Single(sources);
        Assert.Equal(secondExe, manager.Status.ExecutablePath);

        File.Delete(secondExe);
        manager.Candidates = [thirdExe];
        var package = new Package("Contoso Module", "Contoso.Module", "1.0.0", manager.DefaultSource, manager);
        var versions = manager.DetailsHelper.GetVersions(package);
        Assert.Equal(["1.0.0"], versions);
        Assert.Equal(thirdExe, manager.Status.ExecutablePath);
    }

    [Fact]
    public async Task PackageAndSourceOperationsReloadMissingExecutableBeforeLaunching()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var firstExe = CreateExecutable("op-old.exe");
        var manager = new RelocatablePackageManager($"OpRelocatable-{Guid.NewGuid():N}", [firstExe])
        {
            CallArguments = "",
            UseEmptyOperationCallArgs = true,
            OperationParameters = ["/c", "exit", "0"],
            SourceParameters = ["/c", "exit", "0"],
        };
        manager.Initialize();
        Assert.Equal(firstExe, manager.Status.ExecutablePath);

        File.Delete(firstExe);
        manager.Candidates = [cmdExe];

        var package = new Package("Contoso", "Contoso", "1.0.0", manager.DefaultSource, manager);
        using var installOp = new InstallPackageOperation(
            package,
            new InstallOptions(),
            IgnoreParallelInstalls: true
        );
        await installOp.MainThread();

        Assert.Equal(OperationStatus.Succeeded, installOp.Status);
        Assert.Equal(cmdExe, manager.Status.ExecutablePath);

        var secondExe = CreateExecutable("source-op-old.exe");
        manager.Candidates = [secondExe];
        manager.Initialize();
        Assert.Equal(secondExe, manager.Status.ExecutablePath);

        File.Delete(secondExe);
        manager.Candidates = [cmdExe];

        using var sourceOp = new AddSourceOperation(manager.DefaultSource);
        await sourceOp.MainThread();

        Assert.Equal(OperationStatus.Succeeded, sourceOp.Status);
        Assert.Equal(cmdExe, manager.Status.ExecutablePath);
    }

    private sealed class RelocatablePackageManager : PackageManager
    {
        public IReadOnlyList<string> Candidates { get; set; }
        public string LoadedVersion { get; set; } = "1.0.0";
        public string CallArguments { get; set; } = "-NoProfile";
        public bool UseEmptyOperationCallArgs { get; set; }
        public string[] OperationParameters { get; set; } = [];
        public string[] SourceParameters { get; set; } = [];
        public int LoadExecutableCalls { get; private set; }
        public bool AlwaysFailInstalledListing { get; set; }

        public RelocatablePackageManager(string name, IReadOnlyList<string> candidates)
        {
            ManagerHealthStore.TestPathOverride ??= Path.Combine(
                AppContext.BaseDirectory,
                "ManagerHealth.test.json"
            );
            Candidates = candidates;
            Capabilities = new ManagerCapabilities
            {
                SupportsCustomVersions = true,
                SupportsCustomSources = true,
            };
            Properties = new ManagerProperties
            {
                Name = name,
                DisplayName = name,
                Description = "Relocatable test manager",
                ExecutableFriendlyName = $"{name}.exe",
                InstallVerb = "install",
                UpdateVerb = "update",
                UninstallVerb = "uninstall",
            };
            var defaultSource = new ManagerSource(this, "default", new Uri("https://example.test/default"));
            var properties = Properties;
            properties.DefaultSource = defaultSource;
            properties.KnownSources = [defaultSource];
            Properties = properties;

            SourcesHelper = new RelocatableSourceHelper(this);
            DetailsHelper = new RelocatableDetailsHelper(this);
            OperationHelper = new RelocatableOperationHelper(this);
        }

        public override IReadOnlyList<string> FindCandidateExecutableFiles() => Candidates;

        protected override void _loadManagerExecutableFile(
            out bool found,
            out string path,
            out string callArguments
        )
        {
            LoadExecutableCalls++;
            (found, path) = GetExecutableFile();
            callArguments = CallArguments;
        }

        protected override IReadOnlyList<string> _getOperationCallArgs(
            string executablePath,
            string callArguments
        ) => UseEmptyOperationCallArgs ? [] : [executablePath];

        protected override void _loadManagerVersion(out string version)
        {
            version = LoadedVersion;
        }

        protected override IReadOnlyList<Package> FindPackages_UnSafe(string query) => [];

        protected override IReadOnlyList<Package> GetAvailableUpdates_UnSafe() => [];

        protected override IReadOnlyList<Package> GetInstalledPackages_UnSafe()
        {
            if (AlwaysFailInstalledListing)
                throw new InvalidOperationException("transient error");

            if (!File.Exists(Status.ExecutablePath))
                throw new Win32Exception(2, "The system cannot find the file specified.");

            return [new Package("Contoso", "Contoso", "1.0.0", DefaultSource, this)];
        }

        private sealed class RelocatableSourceHelper(RelocatablePackageManager manager)
            : BaseSourceHelper(manager)
        {
            public override string[] GetAddSourceParameters(IManagerSource source) => manager.SourceParameters;
            public override string[] GetRemoveSourceParameters(IManagerSource source) => manager.SourceParameters;
            protected override OperationVeredict _getAddSourceOperationVeredict(IManagerSource source, int ReturnCode, string[] Output) => OperationVeredict.Success;
            protected override OperationVeredict _getRemoveSourceOperationVeredict(IManagerSource source, int ReturnCode, string[] Output) => OperationVeredict.Success;

            protected override IReadOnlyList<IManagerSource> GetSources_UnSafe()
            {
                if (!File.Exists(Manager.Status.ExecutablePath))
                    throw new Win32Exception(2, "The system cannot find the file specified.");

                return [Manager.DefaultSource];
            }
        }

        private sealed class RelocatableDetailsHelper(RelocatablePackageManager manager)
            : BasePkgDetailsHelper(manager)
        {
            protected override void GetDetails_UnSafe(IPackageDetails details)
            {
                if (!File.Exists(Manager.Status.ExecutablePath))
                    throw new Win32Exception(2, "The system cannot find the file specified.");
            }

            protected override IReadOnlyList<string> GetInstallableVersions_UnSafe(IPackage package)
            {
                if (!File.Exists(Manager.Status.ExecutablePath))
                    throw new Win32Exception(2, "The system cannot find the file specified.");

                return ["1.0.0"];
            }

            protected override UniGetUI.Core.IconEngine.CacheableIcon? GetIcon_UnSafe(IPackage package) => null;
            protected override IReadOnlyList<Uri> GetScreenshots_UnSafe(IPackage package) => [];
            protected override string? GetInstallLocation_UnSafe(IPackage package) => null;
        }

        private sealed class RelocatableOperationHelper(RelocatablePackageManager manager)
            : BasePkgOperationHelper(manager)
        {
            protected override IReadOnlyList<string> _getOperationParameters(
                IPackage package,
                InstallOptions options,
                OperationType operation
            ) => manager.OperationParameters;

            protected override OperationVeredict _getOperationResult(
                IPackage package,
                OperationType operation,
                IReadOnlyList<string> processOutput,
                int returnCode
            ) => returnCode == 0 ? OperationVeredict.Success : OperationVeredict.Failure;
        }
    }

    private static TestPackageManager CreateManager()
    {
        return new PackageManagerBuilder()
            .WithName($"TestManager-{Guid.NewGuid():N}")
            .WithDisplayName("Test Manager")
            .Build(initialize: false);
    }

    private TestPackageManager CreateReadyManager()
    {
        var manager = CreateManager();
        manager.ExecutablePath = CreateExecutable($"{manager.Name}.exe");
        manager.Initialize();
        Assert.True(manager.IsReady());
        return manager;
    }

    private static void EnableCustomManagerPaths()
    {
        Assert.Equal(
            0,
            SecureSettings.ApplyForUser(
                Environment.UserName,
                SecureSettings.ResolveKey(SecureSettings.K.AllowCustomManagerPaths),
                true
            )
        );
    }

    private string CreateExecutable(string fileName)
    {
        var path = Path.Combine(_testRoot, "Executables", fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Empty);
        return path;
    }

    private static Package CreatePackage(
        TestPackageManager manager,
        string id,
        string name,
        string version = "1.0.0",
        string? newVersion = null
    )
    {
        var builder = new PackageBuilder().WithManager(manager).WithId(id).WithName(name).WithVersion(version);
        return newVersion is null ? builder.Build() : builder.WithNewVersion(newVersion).Build();
    }
}
