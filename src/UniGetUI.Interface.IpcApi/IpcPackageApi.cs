using System.Collections.Concurrent;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine;
using UniGetUI.PackageEngine.Classes.Packages.Classes;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.Operations.Reboot;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageOperations;

namespace UniGetUI.Interface;

public sealed class IpcPackageInfo
{
    public string Name { get; set; } = "";
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    public string NewVersion { get; set; } = "";
    public string Source { get; set; } = "";
    public string Manager { get; set; } = "";

    /// <summary>The scope the manager reported for this installation; null when unknown.</summary>
    public string? ReportedScope { get; set; }
    public bool IsUpgradable { get; set; }
    public bool SystemRestartPending { get; set; }

    /// <summary>Sent to the Devolutions Agent only; see <see cref="IPackage.InstalledEntry"/>.</summary>
    internal InstalledEntry? InstalledEntry { get; set; }

    /// <summary>Sent to the Devolutions Agent only; see <see cref="IPackage.InstallLocation"/>.</summary>
    internal string? InstallLocation { get; set; }
}

public sealed class IpcPackageActionRequest
{
    public string PackageId { get; set; } = "";
    public string? ManagerName { get; set; }
    public string? PackageSource { get; set; }
    public string? Version { get; set; }
    public string? Scope { get; set; }
    public bool? PreRelease { get; set; }
    public bool? Elevated { get; set; }
    public bool? Interactive { get; set; }
    public bool? SkipHash { get; set; }
    public bool? RemoveData { get; set; }
    public bool? WaitForCompletion { get; set; }
    public string? Architecture { get; set; }
    public string? InstallLocation { get; set; }
    public string? OutputPath { get; set; }
}

public sealed class IpcPackageOperationResult
{
    public string Status { get; set; } = "success";
    public string Command { get; set; } = "";
    public string OperationId { get; set; } = "";
    public string OperationStatus { get; set; } = "";
    public bool Completed { get; set; } = true;
    public string? Message { get; set; }
    public IpcPackageInfo? Package { get; set; }
    public string? OutputPath { get; set; }
    public IReadOnlyList<string> Output { get; set; } = [];
}

public sealed class IpcPackageBulkOperationResult
{
    public string Status { get; set; } = "success";
    public string Command { get; set; } = "";
    public bool Completed { get; set; }
    public string? Message { get; set; }
    public int QueuedCount { get; set; }
    public int SucceededCount { get; set; }
    public int FailedCount { get; set; }
    public IReadOnlyList<IpcPackageOperationResult> Results { get; set; } = [];
}

public sealed class IpcPackageDependencyInfo
{
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public bool Mandatory { get; set; }
}

public sealed class IpcPackageDetailsInfo
{
    public string Name { get; set; } = "";
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    public string NewVersion { get; set; } = "";
    public string Source { get; set; } = "";
    public string Manager { get; set; } = "";
    public string Description { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string Author { get; set; } = "";
    public string HomepageUrl { get; set; } = "";
    public string License { get; set; } = "";
    public string LicenseUrl { get; set; } = "";
    public string InstallerUrl { get; set; } = "";
    public string InstallerHash { get; set; } = "";
    public string InstallerType { get; set; } = "";
    public long InstallerSize { get; set; }
    public string ManifestUrl { get; set; } = "";
    public string UpdateDate { get; set; } = "";
    public string ReleaseNotes { get; set; } = "";
    public string ReleaseNotesUrl { get; set; } = "";
    public string IconUrl { get; set; } = "";
    public string InstallLocation { get; set; } = "";
    public string? IgnoredVersion { get; set; }
    public IReadOnlyList<string> Tags { get; set; } = [];
    public IReadOnlyList<string> Versions { get; set; } = [];
    public IReadOnlyList<string> Screenshots { get; set; } = [];
    public IReadOnlyList<IpcPackageDependencyInfo> Dependencies { get; set; } = [];
}

public sealed class IpcIgnoredUpdateInfo
{
    public string IgnoredId { get; set; } = "";
    public string Manager { get; set; } = "";
    public string PackageId { get; set; } = "";
    public string Version { get; set; } = "";
    public bool IgnoreAllVersions { get; set; }
    public bool IsPauseUntilDate { get; set; }
    public string PauseUntil { get; set; } = "";
}

internal enum IpcPackageLookupMode
{
    Search,
    Installed,
    Upgradable,
    InstalledOrUpgradable,
    Any,
}

public static class IpcPackageApi
{
    private static readonly IpcSnapshotRefresher SnapshotRefresher = CreateSnapshotRefresher();

    private static IpcSnapshotRefresher CreateSnapshotRefresher()
    {
        var refresher = new IpcSnapshotRefresher(AbstractOperation.IsIdle, RefreshPackageSnapshotsAsync);
        AbstractOperation.QueueDrained += (_, _) => refresher.StartIfIdle();
        AbstractOperation.BecameIdle += (_, _) => refresher.StartIfIdle();
        return refresher;
    }

    internal static Task WaitForPendingSnapshotRefreshAsync() => SnapshotRefresher.WaitForPendingAsync();

    internal static async Task WaitForUpdateListAsync()
    {
        await SnapshotRefresher.WaitForPendingAsync();
        if (UpgradablePackagesLoader.Instance is { } loader)
            await loader.WaitForCurrentLoadAsync();
    }

    public static IReadOnlyList<IpcPackageInfo> SearchPackages(
        string query,
        string? managerName = null,
        int maxResults = 50
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);

        maxResults = Math.Clamp(maxResults, 1, 500);

        string safeQuery = CoreTools.EnsureSafeQueryString(query);
        if (safeQuery.Length is 0)
            return [];

        var pendingRestartKeys = PendingRebootStore.GetPendingKeys();
        return GetManagers(managerName)
            .SelectMany(manager => manager.FindPackages(safeQuery))
            .DistinctBy(GetPackageIdentity)
            .Select(package => ToIpcPackageInfo(package, pendingRestartKeys))
            .OrderBy(package => package.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(package => package.Id, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToArray();
    }

    public static IReadOnlyList<IpcPackageInfo> ListInstalledPackages(string? managerName = null)
    {
        var pendingRestartKeys = PendingRebootStore.GetPendingKeys();
        return GetInstalledPackagesSnapshot(managerName)
            .DistinctBy(GetInstalledPackageIdentity)
            .Select(package => ToIpcPackageInfo(package, pendingRestartKeys))
            .OrderBy(package => package.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(package => package.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<IpcPackageInfo> ListUpgradablePackages(string? managerName = null) =>
        ListUpgradablePackages(managerName, listingOnly: false);

    private static IReadOnlyList<IpcPackageInfo> ListUpgradablePackages(
        string? managerName,
        bool listingOnly
    )
    {
        var pendingRestartKeys = PendingRebootStore.GetPendingKeys();
        return GetUpgradablePackagesSnapshot(managerName, listingOnly)
            .DistinctBy(GetPackageIdentity)
            .Select(package => ToIpcPackageInfo(package, pendingRestartKeys))
            .OrderBy(package => package.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(package => package.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static async Task<IReadOnlyList<IpcPackageInfo>> RefreshUpgradablePackagesAsync(
        string? managerName = null
    )
    {
        if (UpgradablePackagesLoader.Instance is { } loader)
        {
            await loader.WaitForCurrentLoadAsync();
            await loader.ReloadPackagesListingOnly();
        }

        return ListUpgradablePackages(managerName, listingOnly: true);
    }

    public static Task<IpcPackageOperationResult> InstallPackageAsync(
        IpcPackageActionRequest request
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        var package = FindSearchResult(request);
        return ExecuteOperationAsync(
            "install-package",
            package,
            request,
            (pkg, options) => new InstallPackageOperation(pkg, options)
        );
    }

    public static async Task<IpcPackageOperationResult> UpdatePackageAsync(
        IpcPackageActionRequest request
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        var package = ResolveUpdatePackageForMutation(request);
        if (
            package.IsUpgradable
            && string.IsNullOrWhiteSpace(request.Version)
            && UpgradablePackagesLoader.Instance is { } loader
        )
        {
            var effectiveOptions = await InstallOptionsFactory.LoadApplicableAsync(package);
            ApplyRequestOptions(effectiveOptions, request);
            package =
                await loader.ResolveSkippedMajorUpdateAsync(package, effectiveOptions)
                ?? throw new InvalidOperationException(
                    $"No update of {package.Id} is available within its installed major version, and major updates are skipped for it."
                );
        }

        return await ExecuteOperationAsync(
            "update-package",
            package,
            request,
            (pkg, options) => new UpdatePackageOperation(pkg, options)
        );
    }

    /// <summary>
    /// Queues an update for every available update, or for those of one manager, and returns the
    /// operations it started. Sessions with a window queue them through the window instead, so
    /// they show in its operations list; this is what a headless session uses.
    /// </summary>
    public static async Task<IReadOnlyList<AbstractOperation>> QueueAllUpdatesAsync(
        string? managerName = null
    )
    {
        List<AbstractOperation> operations = [];
        foreach (var listed in await GetUpdatesToApplyAsync(managerName))
        {
            var package = UpgradablePackagesLoader.Instance is { } loader
                ? await loader.ResolveSkippedMajorUpdateAsync(listed)
                : listed;
            if (package is null)
            {
                continue;
            }

            var options = await InstallOptionsFactory.LoadApplicableAsync(package);
            if (PackageOperation.HasPendingOperation(package, OperationType.Update))
            {
                continue;
            }

            if (PackageOperation.IsLeftOutOfBulkUpdates(package, options))
            {
                continue;
            }

            var operation = new UpdatePackageOperation(package, options);
            IpcOperationApi.Track(operation);
            _ = Task.Run(() => RunTrackedOperationAsync(operation));
            operations.Add(operation);
        }

        return operations;
    }

    internal static IpcPackageBulkOperationResult CreateQueuedBulkResult(
        string command,
        IReadOnlyList<AbstractOperation> operations
    )
    {
        var results = operations
            .OfType<PackageOperation>()
            .Select(operation =>
                CreateOperationResult(command, operation.Package, operation, completed: false)
            )
            .ToArray();

        return new IpcPackageBulkOperationResult
        {
            Command = command,
            Completed = results.Length == 0,
            Message = results.Length == 0
                ? "No updates are available."
                : "The updates were queued for background execution.",
            QueuedCount = results.Length,
            Results = results,
        };
    }

    // Reads the update list the app shows, never the managers' raw lists: only the loader applies
    // ignored updates, skipped minor updates and the minimum update age.
    private static async Task<IReadOnlyList<IPackage>> GetUpdatesToApplyAsync(string? managerName)
    {
        var loader = UpgradablePackagesLoader.Instance
            ?? throw new InvalidOperationException(
                "The current UniGetUI session has not loaded its package updates."
            );

        await SnapshotRefresher.WaitForPendingAsync();
        if (loader.IsLoading)
        {
            await loader.WaitForCurrentLoadAsync();
        }
        else if (!loader.IsLoaded)
        {
            await loader.ReloadPackages();
        }

        return loader.Packages
            .Where(package => MatchesManager(package.Manager, managerName))
            .ToArray();
    }

    public static Task<IpcPackageOperationResult> UninstallPackageAsync(
        IpcPackageActionRequest request
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        var package = ResolveInstalledPackageForMutation(request);
        return ExecuteOperationAsync(
            "uninstall-package",
            package,
            request,
            (pkg, options) => new UninstallPackageOperation(pkg, options)
        );
    }

    public static async Task<IpcPackageOperationResult> DownloadPackageAsync(
        IpcPackageActionRequest request
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        var package = FindAnyPackage(request);
        if (!package.Manager.Capabilities.CanDownloadInstaller)
        {
            throw new InvalidOperationException(
                $"The manager \"{IpcManagerSettingsApi.GetPublicManagerId(package.Manager)}\" does not support installer downloads."
            );
        }

        string outputPath = request.OutputPath ?? "";
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            outputPath = InstallerDownloadLocation.ResolveExistingDirectory();
            if (!Directory.Exists(outputPath))
            {
                throw new InvalidOperationException(
                    "The outputPath parameter is required when downloading a package: the "
                        + $"configured download location \"{outputPath}\" could not be created."
                );
            }
        }

        var operation = new DownloadOperation(package, outputPath);
        string operationId = IpcOperationApi.Track(operation);

        if (request.WaitForCompletion == false)
        {
            _ = Task.Run(() => RunTrackedOperationAsync(operation));
            return CreateOperationResult(
                "download-package",
                package,
                operation,
                operation.DownloadLocation,
                completed: false,
                operationId: operationId
            );
        }

        await RunTrackedOperationAsync(operation);

        return CreateOperationResult(
            "download-package",
            package,
            operation,
            operation.DownloadLocation,
            operationId: operationId
        );
    }

    public static Task<IpcPackageOperationResult> ReinstallPackageAsync(
        IpcPackageActionRequest request
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        var package = ResolveInstalledPackageForMutation(request);
        return ExecuteOperationAsync(
            "reinstall-package",
            package,
            request,
            (pkg, options) => new InstallPackageOperation(pkg, options)
        );
    }

    public static async Task<IpcPackageOperationResult> UninstallThenReinstallPackageAsync(
        IpcPackageActionRequest request
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        var package = ResolveInstalledPackageForMutation(request);
        var options = await InstallOptionsFactory.LoadApplicableAsync(package);
        ApplyRequestOptions(options, request);

        var uninstallOperation = new UninstallPackageOperation(package, options);
        var installOperation = new InstallPackageOperation(
            package,
            options,
            req: uninstallOperation
        );
        string operationId = IpcOperationApi.Track(installOperation);

        if (request.WaitForCompletion == false)
        {
            _ = Task.Run(() => RunTrackedOperationAsync(installOperation));
            return CreateOperationResult(
                "uninstall-then-reinstall-package",
                package,
                installOperation,
                completed: false,
                operationId: operationId
            );
        }

        await RunTrackedOperationAsync(installOperation);

        return CreateOperationResult(
            "uninstall-then-reinstall-package",
            package,
            installOperation,
            operationId: operationId
        );
    }

    public static async Task<IpcPackageDetailsInfo> GetPackageDetailsAsync(
        IpcPackageActionRequest request
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        var package = FindAnyPackage(request);
        await package.Details.Load();

        return new IpcPackageDetailsInfo
        {
            Name = package.Name,
            Id = package.Id,
            Version = package.VersionString,
            NewVersion = package.IsUpgradable ? package.NewVersionString : "",
            Source = package.Source.AsString_DisplayName,
            Manager = IpcManagerSettingsApi.GetPublicManagerId(package.Manager),
            Description = package.Details.Description ?? "",
            Publisher = package.Details.Publisher ?? "",
            Author = package.Details.Author ?? "",
            HomepageUrl = package.Details.HomepageUrl?.ToString() ?? "",
            License = package.Details.License ?? "",
            LicenseUrl = package.Details.LicenseUrl?.ToString() ?? "",
            InstallerUrl = package.Details.InstallerUrl?.ToString() ?? "",
            InstallerHash = package.Details.InstallerHash ?? "",
            InstallerType = package.Details.InstallerType ?? "",
            InstallerSize = package.Details.InstallerSize,
            ManifestUrl = package.Details.ManifestUrl?.ToString() ?? "",
            UpdateDate = package.Details.UpdateDate ?? "",
            ReleaseNotes = package.Details.ReleaseNotes ?? "",
            ReleaseNotesUrl = package.Details.ReleaseNotesUrl?.ToString() ?? "",
            IconUrl = package.GetIconUrl().ToString(),
            InstallLocation = package.Manager.DetailsHelper.GetInstallLocation(package) ?? "",
            IgnoredVersion = await package.GetIgnoredUpdatesVersionAsync(),
            Tags = package.Details.Tags.Where(tag => !string.IsNullOrWhiteSpace(tag)).ToArray(),
            Versions = package.Manager.DetailsHelper.GetVersions(package),
            Screenshots = package
                .GetScreenshots()
                .Select(screenshot => screenshot.ToString())
                .ToArray(),
            Dependencies = package.Details.Dependencies
                .Select(dependency => new IpcPackageDependencyInfo
                {
                    Name = dependency.Name,
                    Version = dependency.Version,
                    Mandatory = dependency.Mandatory,
                })
            .ToArray(),
        };
    }

    public static IPackage ResolvePackage(IpcPackageActionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return FindAnyPackage(request);
    }

    /// <summary>
    /// Finds the package a manager search returns for the exact id (and source, when given),
    /// as the Discover page would show it. Unlike <see cref="ResolvePackage"/> it never loads
    /// the installed or upgradable lists first, so it stays quick on a cold start.
    /// </summary>
    public static IPackage FindCatalogPackage(IpcPackageActionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return FindSearchResult(request);
    }

    public static IReadOnlyList<string> GetPackageVersions(IpcPackageActionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var package = FindAnyPackage(request);
        return package.Manager.DetailsHelper.GetVersions(package);
    }

    public static IReadOnlyList<IpcIgnoredUpdateInfo> ListIgnoredUpdates()
    {
        return IgnoredUpdatesDatabase.GetDatabase()
            .Select(entry =>
            {
                string[] parts = entry.Key.Split('\\', 2);
                string version = entry.Value;

                return new IpcIgnoredUpdateInfo
                {
                    IgnoredId = entry.Key,
                    Manager = parts.Length > 0
                        ? IpcManagerSettingsApi.GetPublicManagerId(parts[0])
                        : "",
                    PackageId = parts.Length > 1 ? parts[1] : "",
                    Version = version,
                    IgnoreAllVersions = version == "*",
                    IsPauseUntilDate = version.StartsWith("<", StringComparison.Ordinal),
                    PauseUntil = version.StartsWith("<", StringComparison.Ordinal)
                        ? version[1..]
                        : "",
                };
            })
            .OrderBy(entry => entry.Manager, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.PackageId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static async Task<IpcCommandResult> IgnorePackageUpdateAsync(
        IpcPackageActionRequest request
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        var package = FindPackageForStateMutation(request);
        await package.AddToIgnoredUpdatesAsync(
            string.IsNullOrWhiteSpace(request.Version) ? "*" : request.Version
        );
        await RefreshUpgradablePackagesSnapshotAsync();

        return new IpcCommandResult
        {
            Command = "ignore-package",
            Message = $"Ignored updates for {package.Id}.",
        };
    }

    public static async Task<IpcCommandResult> RemoveIgnoredUpdateAsync(
        IpcPackageActionRequest request
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        var package = TryFindPackageForStateMutation(request);
        if (package is not null)
        {
            await package.RemoveFromIgnoredUpdatesAsync();
        }
        else
        {
            var manager = GetManagers(request.ManagerName).FirstOrDefault()
                ?? throw new InvalidOperationException(
                    "The manager parameter is required when removing an ignored update for a package that is not currently discoverable."
                );
            IgnoredUpdatesDatabase.Remove($"{manager.Properties.Name.ToLowerInvariant()}\\{request.PackageId}");
        }

        await RefreshUpgradablePackagesSnapshotAsync();
        return IpcCommandResult.Success("unignore-package");
    }

    private static async Task<IpcPackageOperationResult> ExecuteOperationAsync(
        string command,
        IPackage package,
        IpcPackageActionRequest request,
        Func<IPackage, InstallOptions, AbstractOperation> operationFactory
    )
    {
        var options = await InstallOptionsFactory.LoadApplicableAsync(package);
        ApplyRequestOptions(options, request);

        var operation = operationFactory(package, options);
        string operationId = IpcOperationApi.Track(operation);

        if (request.WaitForCompletion == false)
        {
            _ = Task.Run(() => RunTrackedOperationAsync(operation));
            return CreateOperationResult(
                command,
                package,
                operation,
                completed: false,
                operationId: operationId
            );
        }

        await RunTrackedOperationAsync(operation);

        return CreateOperationResult(command, package, operation, operationId: operationId);
    }

    private static async Task RunTrackedOperationAsync(AbstractOperation operation)
    {
        try
        {
            await operation.MainThread();
            if (operation is not DownloadOperation)
                SnapshotRefresher.Request();
        }
        finally
        {
            operation.Dispose();
        }
    }

    // The installed loader keeps multiple versions, so a downgrade or reinstall leaves the old entry cached.
    private static async Task RefreshPackageSnapshotsAsync()
    {
        await ReloadAfterCurrentLoadAsync(InstalledPackagesLoader.Instance);
        await RefreshUpgradablePackagesSnapshotAsync();
    }

    private static void ApplyRequestOptions(
        InstallOptions options,
        IpcPackageActionRequest request
    )
    {
        if (!string.IsNullOrWhiteSpace(request.Version))
        {
            options.Version = request.Version;
            options.VersionIsExplicit = true;
        }

        if (!string.IsNullOrWhiteSpace(request.Scope))
        {
            options.InstallationScope = ScopeForOptions(request.Scope);
        }

        if (request.PreRelease.HasValue)
        {
            options.PreRelease = request.PreRelease.Value;
        }

        if (request.Elevated.HasValue)
        {
            options.RunAsAdministrator = request.Elevated.Value;
        }

        if (request.Interactive.HasValue)
        {
            options.InteractiveInstallation = request.Interactive.Value;
        }

        if (request.SkipHash.HasValue)
        {
            options.SkipHashCheck = request.SkipHash.Value;
        }

        if (request.RemoveData.HasValue)
        {
            options.RemoveDataOnUninstall = request.RemoveData.Value;
        }

        if (!string.IsNullOrWhiteSpace(request.Architecture))
        {
            options.Architecture = request.Architecture;
        }

        if (!string.IsNullOrWhiteSpace(request.InstallLocation))
        {
            options.CustomInstallLocation = request.InstallLocation;
        }
    }

    internal static void ApplyRequestedOptions(
        InstallOptions options,
        IpcPackageActionRequest request
    )
    {
        ApplyRequestOptions(options, request);
    }

    internal static IPackage ResolvePackage(
        IpcPackageActionRequest request,
        IpcPackageLookupMode lookupMode = IpcPackageLookupMode.Any
    )
    {
        return lookupMode switch
        {
            IpcPackageLookupMode.Search => FindSearchResult(request),
            IpcPackageLookupMode.Installed => FindInstalledPackage(request),
            IpcPackageLookupMode.Upgradable => FindUpgradablePackage(request),
            IpcPackageLookupMode.InstalledOrUpgradable => FindUpgradablePackageOrInstalledPackage(
                request
            ),
            _ => FindAnyPackage(request),
        };
    }

    internal static IpcPackageInfo CreateIpcPackageInfo(IPackage package)
    {
        return ToIpcPackageInfo(package);
    }

    internal static IpcPackageOperationResult CreateOperationResult(
        string command,
        IPackage package,
        AbstractOperation operation,
        string? outputPath = null,
        bool completed = true,
        string? operationId = null
    )
    {
        return new IpcPackageOperationResult
        {
            Status = completed && operation.Status != OperationStatus.Succeeded ? "error" : "success",
            Command = command,
            OperationId = operationId ?? operation.Metadata.Identifier,
            OperationStatus = operation.Status.ToString().ToLowerInvariant(),
            Completed = completed,
            Message = operation.Status switch
            {
                _ when !completed => "The operation was queued for background execution.",
                OperationStatus.Succeeded => null,
                OperationStatus.Canceled => "The operation was canceled.",
                _ => operation.GetOutput().LastOrDefault().Item1,
            },
            Package = ToIpcPackageInfo(package),
            OutputPath = outputPath,
            Output = operation.GetOutput().Select(line => line.Item1).ToArray(),
        };
    }

    private static IPackage FindSearchResult(IpcPackageActionRequest request)
    {
        foreach (var manager in GetManagers(request.ManagerName))
        {
            var package = manager.FindPackages(request.PackageId).FirstOrDefault(candidate =>
                MatchesIdentity(candidate, request)
            );
            if (package is not null)
            {
                return package;
            }
        }

        throw new InvalidOperationException(
            $"No package matching id \"{request.PackageId}\" was found."
        );
    }

    private static IPackage FindAnyPackage(IpcPackageActionRequest request)
    {
        return TryFindPackageForStateMutation(request)
            ?? FindSearchResult(request);
    }

    // Used by destructive operations: the installed copy is chosen by the reported scope, and
    // several scope copies without a deciding scope fail rather than being guessed.
    internal static IPackage ResolveInstalledPackageForMutation(IpcPackageActionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var installed = GetInstalledPackagesSnapshot(request.ManagerName)
            .Where(candidate => MatchesIdentity(candidate, request))
            .ToArray();
        if (installed.Length == 0)
        {
            throw new InvalidOperationException(
                $"No installed package matching id \"{request.PackageId}\" was found."
            );
        }

        return SelectCopy(installed, NormalizeRequestedScope(request), request.PackageId);
    }

    // The upgradable loader may collapse scopes; do not use ambiguous update metadata.
    internal static IPackage ResolveUpdatePackageForMutation(IpcPackageActionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        string? requestedScope = NormalizeRequestedScope(request);
        var allInstalled = GetInstalledPackagesSnapshot(request.ManagerName)
            .Where(candidate => MatchesIdentity(candidate, request))
            .ToArray();
        var allUpgradable = GetUpgradablePackagesSnapshot(request.ManagerName)
            .Where(candidate => MatchesIdentity(candidate, request))
            .ToArray();
        if (allInstalled.Length == 0 && allUpgradable.Length == 0)
        {
            throw new InvalidOperationException(
                $"No installed package matching id \"{request.PackageId}\" was found."
            );
        }

        // When only one manager has an update, it is the one to update, whatever else has the id.
        var manager = SingleManager(
            allUpgradable.Length > 0 ? allUpgradable : allInstalled,
            request.PackageId
        );
        var installed = allInstalled.Where(p => p.Manager == manager).ToArray();
        var upgradable = allUpgradable.Where(p => p.Manager == manager).ToArray();
        IPackage? installedCopy = installed.Length > 0
            ? SelectCopy(installed, requestedScope, request.PackageId)
            : null;

        string? target = requestedScope ?? installedCopy?.NormalizedReportedScope;
        bool installedScopesAreUnique =
            installed.Length > 0
            && installed.Select(p => p.NormalizedReportedScope).Distinct().Count() == 1;

        bool placeholderLabels = installedScopesAreUnique && !ReportsReliableScope(installed[0]);

        var usable = target is null || placeholderLabels
            ? upgradable
            : upgradable
                .Where(p =>
                    p.NormalizedReportedScope == target
                    || (p.NormalizedReportedScope is null && installedScopesAreUnique)
                )
                .ToArray();

        if (usable.Length > 0)
        {
            return SelectCopy(usable, target, request.PackageId);
        }

        if (upgradable.Length > 0)
        {
            throw new InvalidOperationException(
                $"An update of \"{request.PackageId}\" is available, but it cannot be tied to the "
                    + (requestedScope is null ? "installed" : $"\"{requestedScope}\"")
                    + " scope; specify the scope of an installation that reports the update."
            );
        }

        return installedCopy
            ?? throw new InvalidOperationException(
                $"No installed package matching id \"{request.PackageId}\" was found."
            );
    }

    // The literal request aliases "Global" and "Local" mean machine and user. Other values are
    // lowercased and trimmed for comparison only; ApplyRequestOptions keeps them as requested.
    private static string? CanonicalScope(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope))
        {
            return null;
        }

        string lowered = scope.Trim().ToLowerInvariant();
        return lowered switch
        {
            "global" or PackageScope.Machine => PackageScope.Machine,
            "local" or PackageScope.User => PackageScope.User,
            _ => lowered,
        };
    }

    private static string ScopeForOptions(string scope) =>
        CanonicalScope(scope) is { } canonical
        && (canonical == PackageScope.Machine || canonical == PackageScope.User)
            ? canonical
            : scope;

    private static string? NormalizeRequestedScope(IpcPackageActionRequest request) =>
        CanonicalScope(request.Scope);

    // A manager whose rows carry a placeholder scope label (Pip labels every row machine wherever
    // the package lives) cannot have that label contradict a request.
    private static bool ReportsReliableScope(IPackage package) =>
        package.Manager.Capabilities.ReportsReliableInstalledScope;

    private static IPackageManager SingleManager(IReadOnlyList<IPackage> candidates, string packageId)
    {
        var managers = candidates.Select(p => p.Manager).Distinct().ToArray();
        return managers.Length == 1
            ? managers[0]
            : throw new InvalidOperationException(
                $"\"{packageId}\" is installed by more than one package manager; specify the manager to use."
            );
    }

    // Scope copies are told apart only within one manager and canonical source.
    private static IPackage SelectCopy(
        IReadOnlyList<IPackage> candidates,
        string? scope,
        string packageId
    )
    {
        SingleManager(candidates, packageId);
        if (
            candidates.Select(p => p.Source.Name).Distinct(StringComparer.Ordinal).Skip(1).Any()
            && candidates.Select(p => p.NormalizedReportedScope).Distinct().Skip(1).Any()
        )
        {
            throw new InvalidOperationException(
                $"\"{packageId}\" is installed from more than one source; specify the source to use."
            );
        }

        return SelectScopedCopy(candidates, scope, packageId);
    }

    private static IPackage SelectScopedCopy(
        IReadOnlyList<IPackage> candidates,
        string? scope,
        string packageId
    )
    {
        // When every copy reports one scope, the request only conflicts with a reliably known
        // label; unknown and placeholder labels cannot contradict it.
        if (candidates.Select(p => p.NormalizedReportedScope).Distinct().Count() <= 1)
        {
            if (
                scope is null
                || candidates[0].NormalizedReportedScope is null
                || candidates[0].NormalizedReportedScope == scope
                || !ReportsReliableScope(candidates[0])
            )
            {
                return candidates[0];
            }

            throw new InvalidOperationException(
                $"No installation of \"{packageId}\" in the \"{scope}\" scope was found."
            );
        }

        if (scope is not null)
        {
            var matching = candidates.Where(p => p.NormalizedReportedScope == scope).ToArray();
            if (matching.Length > 0)
            {
                return matching[0];
            }

            throw new InvalidOperationException(
                $"No installation of \"{packageId}\" in the \"{scope}\" scope was found."
            );
        }

        throw new InvalidOperationException(
            $"\"{packageId}\" is installed in more than one scope; specify the scope to use."
        );
    }

    private static IPackage FindInstalledPackage(IpcPackageActionRequest request)
    {
        var package = GetInstalledPackagesSnapshot(request.ManagerName).FirstOrDefault(candidate =>
            MatchesIdentity(candidate, request)
        );
        if (package is not null)
        {
            return package;
        }

        throw new InvalidOperationException(
            $"No installed package matching id \"{request.PackageId}\" was found."
        );
    }

    private static IPackage FindUpgradablePackage(IpcPackageActionRequest request)
    {
        var package = GetUpgradablePackagesSnapshot(request.ManagerName).FirstOrDefault(candidate =>
            MatchesIdentity(candidate, request)
        );
        if (package is not null)
        {
            return package;
        }

        throw new InvalidOperationException(
            $"No upgradable package matching id \"{request.PackageId}\" was found."
        );
    }

    private static IPackage FindUpgradablePackageOrInstalledPackage(
        IpcPackageActionRequest request
    )
    {
        try
        {
            return FindUpgradablePackage(request);
        }
        catch (InvalidOperationException)
        {
            return FindInstalledPackage(request);
        }
    }

    private static IPackage FindPackageForStateMutation(IpcPackageActionRequest request)
    {
        return TryFindPackageForStateMutation(request)
            ?? throw new InvalidOperationException(
                $"No package matching id \"{request.PackageId}\" was found."
            );
    }

    private static IPackage? TryFindPackageForStateMutation(IpcPackageActionRequest request)
    {
        try
        {
            return FindUpgradablePackageOrInstalledPackage(request);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static IReadOnlyList<IPackage> GetInstalledPackagesSnapshot(string? managerName)
    {
        var loaderPackages = GetLoaderPackages(
            InstalledPackagesLoader.Instance,
            managerName,
            loader => loader.ReloadPackages()
        );
        if (loaderPackages.Count > 0)
        {
            return loaderPackages;
        }

        return GetManagers(managerName).SelectMany(manager => manager.GetInstalledPackages()).ToArray();
    }

    private static Task RefreshUpgradablePackagesSnapshotAsync()
        => ReloadAfterCurrentLoadAsync(UpgradablePackagesLoader.Instance);

    // A load that started before the package change returns stale data, so reload after it ends.
    private static async Task ReloadAfterCurrentLoadAsync(AbstractPackageLoader? loader)
    {
        if (loader is null)
        {
            return;
        }

        await loader.WaitForCurrentLoadAsync();
        await loader.ReloadPackages();
    }

    private static IReadOnlyList<IPackage> GetUpgradablePackagesSnapshot(
        string? managerName,
        bool listingOnly = false
    ) =>
        GetUpgradablePackagesSnapshot(
            UpgradablePackagesLoader.Instance,
            managerName,
            GetManagers,
            listingOnly
        );

    internal static IReadOnlyList<IPackage> GetUpgradablePackagesSnapshot(
        AbstractPackageLoader? loader,
        string? managerName,
        Func<string?, IReadOnlyList<IPackageManager>> getManagers,
        bool listingOnly = false
    )
    {
        Func<AbstractPackageLoader, Task> reload = listingOnly
            ? loader => loader.ReloadPackagesListingOnly()
            : loader => loader.ReloadPackages();
        long generation = loader?.LoadGeneration ?? 0;
        var loaderPackages = GetLoaderPackages(loader, managerName, reload);
        for (
            int attempt = 0;
            attempt < 3
                && loaderPackages.Count == 0
                && loader is not null
                && (loader.IsLoading || loader.LoadGeneration != generation);
            attempt++
        )
        {
            generation = loader.LoadGeneration;
            loaderPackages = GetLoaderPackages(loader, managerName, reload);
        }

        if (loaderPackages.Count > 0)
        {
            return loaderPackages;
        }

        var missing = ManagersMissingFromLastScan(loader?.LastCompletedScan, getManagers(managerName));
        using (listingOnly ? PackageListingScope.EnterListingOnly() : null)
        {
            return missing.SelectMany(manager => manager.GetAvailableUpdates()).ToArray();
        }
    }

    internal static IReadOnlyList<IPackageManager> ManagersMissingFromLastScan(
        CompletedPackageScan? scan,
        IReadOnlyList<IPackageManager> managers
    )
    {
        if (scan is null)
        {
            return managers;
        }

        return managers
            .Where(manager =>
                (
                    !scan.SucceededManagers.Contains(manager)
                    && scan.FailedManagers?.ContainsKey(manager) != true
                )
                || (
                    ReinitializedAtLoadGeneration.TryGetValue(manager, out long reinitialized)
                    && scan.StartGeneration <= reinitialized
                )
            )
            .ToArray();
    }

    private static readonly ConcurrentDictionary<IPackageManager, long> ReinitializedAtLoadGeneration = new();

    internal static void ForgetLastScanOf(IPackageManager manager)
    {
        if (UpgradablePackagesLoader.Instance is { } loader)
        {
            ReinitializedAtLoadGeneration[manager] = loader.LoadGeneration;
        }
    }

    private static IReadOnlyList<IPackage> GetLoaderPackages(
        AbstractPackageLoader? loader,
        string? managerName,
        Func<AbstractPackageLoader, Task> reload
    )
    {
        if (loader is null)
        {
            return [];
        }

        // A reload clears the list first; reading it during the reload returns an empty or partial list.
        SnapshotRefresher.WaitForPendingAsync().GetAwaiter().GetResult();
        loader.WaitForCurrentLoadAsync().GetAwaiter().GetResult();

        if (loader.Packages.Count > 0)
        {
            return loader.Packages.Where(package => MatchesManager(package.Manager, managerName)).ToArray();
        }

        if (!loader.IsLoaded && !loader.IsLoading)
        {
            reload(loader).GetAwaiter().GetResult();
        }

        return loader.Packages.Where(package => MatchesManager(package.Manager, managerName)).ToArray();
    }

    private static IReadOnlyList<IPackageManager> GetManagers(string? managerName)
    {
        var managers = PEInterface.Managers
            .Where(manager => manager.IsEnabled() && manager.IsReady())
            .Where(manager => MatchesManager(manager, managerName))
            .ToArray();

        if (managers.Length == 0)
        {
            if (string.IsNullOrWhiteSpace(managerName))
            {
                throw new InvalidOperationException("No ready package managers are available.");
            }

            throw new InvalidOperationException(
                $"No ready package manager matching \"{managerName}\" is available."
            );
        }

        return managers;
    }

    private static bool MatchesManager(IPackageManager manager, string? requestedManager)
    {
        return IpcManagerSettingsApi.MatchesManagerId(manager, requestedManager);
    }

    private static bool MatchesIdentity(IPackage package, IpcPackageActionRequest request)
    {
        if (!package.Id.Equals(request.PackageId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(request.PackageSource)
            || package.Source.Name.Equals(request.PackageSource, StringComparison.OrdinalIgnoreCase)
            || package.Source.AsString_DisplayName.Equals(
                request.PackageSource,
                StringComparison.OrdinalIgnoreCase
            );
    }

    internal static (string Manager, string Source, string Id, string Version, string NewVersion, string? Scope) GetInstalledPackageIdentity(
        IPackage package
    ) => (
        package.Manager.Id,
        package.Source.Name,
        package.Id,
        package.VersionString,
        package.NewVersionString,
        package.NormalizedReportedScope
    );

    internal static string GetPackageIdentity(IPackage package)
    {
        return $"{package.Manager.Id}|{package.Source.Name}|{package.Id}|{package.VersionString}|{package.NewVersionString}";
    }

    private static IpcPackageInfo ToIpcPackageInfo(IPackage package)
        => ToIpcPackageInfo(package, null);

    internal static IpcPackageInfo ToIpcPackageInfo(
        IPackage package,
        IReadOnlySet<string>? pendingRestartKeys
    )
    {
        return new IpcPackageInfo
        {
            Name = package.Name,
            Id = package.Id,
            Version = package.VersionString,
            NewVersion = package.IsUpgradable ? package.NewVersionString : "",
            Source = package.Source.AsString_DisplayName,
            Manager = IpcManagerSettingsApi.GetPublicManagerId(package.Manager),
            ReportedScope = string.IsNullOrWhiteSpace(package.ReportedScope) ? null : package.ReportedScope,
            IsUpgradable = package.IsUpgradable,
            SystemRestartPending = pendingRestartKeys is null
                ? PendingRebootStore.IsPending(package.Manager.Id, package.Id)
                : pendingRestartKeys.Contains(
                    PendingRebootStore.KeyFor(package.Manager.Id, package.Id)),
        };
    }
}
