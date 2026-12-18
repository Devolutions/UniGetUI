using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Classes.Packages.Classes;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.ManagerClasses.Classes;
using UniGetUI.PackageEngine.ManagerClasses.Manager;
using UniGetUI.PackageEngine.Managers.MicrosoftStoreManager.Internal;
using UniGetUI.PackageEngine.PackageClasses;

namespace UniGetUI.PackageEngine.Managers.MicrosoftStoreManager;

public sealed partial class MicrosoftStore : PackageManager, IPackagePriceProvider
{
    public const string ManagerId = "msstore";

    /// <summary>Product ID of Microsoft Store itself (<c>store.exe</c> lives inside this package).</summary>
    internal const string StoreProductId = "9WZDNCRFJBMP";

    /// <summary>Package family name of Microsoft Store itself.</summary>
    internal const string StorePackageFamilyName = "Microsoft.WindowsStore_8wekyb3d8bbwe";

    // AppX Deployment Service registers the updated Store package with
    // ForceTargetApplicationShutdownOption, which terminates store.exe itself (typically
    // STATUS_CONTROL_C_EXIT, 0xC000013A) right before committing the new version to the AppModel
    // repository.
    internal const int StatusControlCExit = unchecked((int)0xC000013A);
    internal const int DbgTerminateProcess = unchecked((int)0x40010004);
    internal const int ErrorProcessAborted = 1067;

    /// <summary>
    /// Offered as the new version of an update whose version <c>store updates</c> does not report.
    /// It has no digits, so it never reads as a major update and never compares as older than the
    /// installed version. It is never stored as a skipped version: every later update of the app
    /// would carry it too, so skipping one would hide them all (see <see cref="StoreUpdatePackage"/>).
    /// </summary>
    internal const string UnknownNewVersion = "Latest";

    /// <summary>How long skipping an update of unknown version pauses that app's updates.</summary>
    internal const int UnknownVersionSkipDays = 30;

    private const string StoreExecutableName = "store.exe";

    /// <summary>
    /// Opt-in: <c>store.exe</c> ships with the Store app on almost every Windows 11 machine, and most
    /// of what it lists WinGet lists too, so it must not turn itself on for existing users.
    /// </summary>
    protected override bool IsEnabledByDefault => false;

    /// <summary>How long a details, icon or screenshot lookup may run <c>store.exe</c>.</summary>
    internal static readonly TimeSpan InteractiveCommandTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How long an uninstall may run <c>Remove-AppxPackage</c>.</summary>
    internal static readonly TimeSpan UninstallTimeout = TimeSpan.FromMinutes(10);

    /// <summary>How long a <c>store installed</c> listing is reused by update checks and uninstalls.</summary>
    internal static readonly TimeSpan InstalledSnapshotLifetime = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long one manager waits for the other's listing, when that listing is running, before
    /// deciding which of them shows an app both list. Past it, nothing is hidden.
    /// </summary>
    internal static TimeSpan PeerListingWait { get; set; } = TimeSpan.FromSeconds(30);

    // Installed Microsoft Store entries whose Product ID is unknown use their display name, so
    // identifiers may legitimately contain spaces and are quoted on the command line by
    // MicrosoftStorePkgOperationHelper.
    public override bool IdentifiersAreQuotedOnCommandLine => true;

    public override bool ExpectsInstalledPackages => false;

    // A timed-out listing is retried after AttemptFastRepair, which this manager has none of:
    // the retry would only run the same store.exe command again.
    protected override bool RetryListingTasksOnTimeout => false;

    private readonly Lock _snapshotLock = new();
    private volatile StoreInstalledSnapshot? _snapshot;
    private DateTime _snapshotTakenAt;

    internal MicrosoftStoreCatalog Catalog { get; } = new();

    /// <summary>Installed MSIX packages: local icons, MSIX identity and uninstall targets.</summary>
    internal InstalledAppxIndex InstalledAppx { get; } = new();

    /// <summary>Product IDs, update targets and search metadata learned for Store apps.</summary>
    internal StoreIdentityMap Identities { get; } = new();

    /// <summary>
    /// WinGet's latest installed rows, waiting up to the given time while WinGet is listing them;
    /// null when WinGet is not ready, has not listed them, or its listing failed.
    /// </summary>
    public Func<TimeSpan, IReadOnlyList<IPackage>?> WinGetInstalledRows { get; set; } = _ => null;

    /// <summary>WinGet's latest update rows, under the same terms as <see cref="WinGetInstalledRows"/>.</summary>
    public Func<TimeSpan, IReadOnlyList<IPackage>?> WinGetUpdateRows { get; set; } = _ => null;

    /// <summary>
    /// The Microsoft Store Product ID of an app WinGet lists by its local <c>MSIX\...</c>
    /// identifier, from the remembered identities or the Store catalog; null when the catalog has
    /// none (or cannot be reached). Wired into WinGet by the Package Engine, so such apps are shown
    /// under their Product ID rather than the raw local identifier.
    /// </summary>
    public string? ResolveWinGetMsixProductId(string wingetId)
    {
        if (MsixFamilyName(wingetId) is not { } familyName)
            return null;

        if (Identities.ProductIdForFamily(familyName) is { } productId)
            return productId;

        productId = Catalog.LookupProductId(familyName, ListingCancellationToken);
        if (productId is not null)
            Identities.RememberFamily(familyName, productId);

        return productId;
    }

    internal Func<LoggableTaskType, string[], (List<string> Output, string Error, int ExitCode)>? RunCommandOverride
    {
        get;
        set;
    }

    /// <summary>Removes an MSIX package for the current user. Replaceable for tests.</summary>
    internal Func<string, Action<string>, CancellationToken, int> RemoveAppxPackage { get; set; } = RunRemoveAppxPackage;

    /// <summary>Clock for the installed snapshot. Replaceable for tests.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>
    /// How long to wait for AppX registration to commit the new Microsoft Store package after
    /// Windows terminates <c>store.exe</c> during a self-update.
    /// </summary>
    internal TimeSpan SelfUpdateRegistrationTimeout { get; set; } = TimeSpan.FromSeconds(15);

    internal TimeSpan SelfUpdatePollInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Delay hook for self-update registration polling. Replaceable for tests.</summary>
    internal Action<TimeSpan> Sleep { get; set; } = Thread.Sleep;

    internal string? ExecutablePathOverride { get; set; }

    public MicrosoftStore()
    {
        Dependencies = [];

        Capabilities = new ManagerCapabilities
        {
            CanRunAsAdmin = false,
            CanSkipIntegrityChecks = false,
            CanRunInteractively = false,
            // store.exe has no uninstall command: UniGetUI removes the app's MSIX package itself
            // (Remove-AppxPackage), so an MSIX app it shows in place of WinGet stays removable.
            CanUninstall = true,
            CanReinstallOnUpdate = false,
            CanDownloadInstaller = false,
            CanListVersions = false,
            SupportsCustomVersions = false,
            SupportsCustomVersionsOnUpdate = false,
            SupportsCustomSources = false,
            SupportsCustomScopes = false,
            SupportsCustomArchitectures = false,
            SupportsCustomLocations = false,
            SupportsCustomPackageIcons = true,
            SupportsCustomPackageScreenshots = true,
            SupportsReleaseNotes = true,
            // Microsoft Store Install Service serializes installs and updates.
            SerializesOperations = true,
            Sources = new SourceCapabilities
            {
                KnowsPackageCount = false,
                KnowsUpdateDate = false,
                CanBeEdited = false,
            },
            SupportsProxy = ProxySupport.No,
            SupportsProxyAuth = false,
            KnowsPackageReleaseDate = PackageReleaseDateSupport.No,
        };

        var source = new ManagerSource(this, "Microsoft Store", new Uri("https://apps.microsoft.com/"));
        Properties = new ManagerProperties
        {
            Id = ManagerId,
            Name = "MicrosoftStore",
            DisplayName = "Microsoft Store",
            SetupGuide = "PACKAGE_MANAGERS.md#microsoft-store",
            Description = CoreTools.Translate(
                "Microsoft's official app store for Windows, managed through the native Microsoft Store CLI (store.exe).<br>Contains: <b>Microsoft Store apps and games</b>"
            ),
            IconId = IconType.MsStore,
            ColorIconId = "package_color",
            ExecutableFriendlyName = "store",
            InstallVerb = "install",
            UpdateVerb = "update",
            UninstallVerb = "uninstall",
            DefaultSource = source,
            KnownSources = [source],
        };

        DetailsHelper = new MicrosoftStorePkgDetailsHelper(this);
        OperationHelper = new MicrosoftStorePkgOperationHelper(this);
    }

    public override IReadOnlyList<string> FindCandidateExecutableFiles()
    {
        if (!OperatingSystem.IsWindows())
            return [];

        List<string> candidates = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (string path in CoreTools.WhichMultiple(StoreExecutableName))
        {
            if (seen.Add(path))
                candidates.Add(path);
        }

        string windowsAppsPath = Path.Join(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "WindowsApps",
            StoreExecutableName
        );
        if (File.Exists(windowsAppsPath) && seen.Add(windowsAppsPath))
            candidates.Add(windowsAppsPath);

        return candidates;
    }

    protected override void _loadManagerExecutableFile(out bool found, out string path, out string callArguments)
    {
        if (ExecutablePathOverride is { Length: > 0 } overridePath)
        {
            found = true;
            path = overridePath;
            callArguments = "";
            return;
        }

        (found, path) = GetExecutableFile();
        callArguments = "";
    }

    protected override void _loadManagerVersion(out string version)
    {
        StoreCommandResult result = RunStore(LoggableTaskType.OtherTask, InteractiveCommandTimeout, "--version");
        version = MicrosoftStoreOutput.ParseVersion(string.Join('\n', result.Output));
    }

    protected override IReadOnlyList<Package> FindPackages_UnSafe(string query)
    {
        string trimmedQuery = query.Trim();
        if (trimmedQuery.Length == 0)
            return [];

        // The Store reports no version before an app is installed; "Unknown" is left for a row
        // store.exe could not describe at all.
        string notYetKnown = CoreTools.Translate("Available once installed");

        if (StoreProductIds.IsProductId(trimmedQuery))
        {
            Package? exact = TryResolveExactProduct(trimmedQuery, notYetKnown);
            if (exact is not null)
                return [exact];
        }

        StoreCommandResult result = RunStore(LoggableTaskType.FindPackages, null, "search", trimmedQuery);
        ReportIfListingFailed(result, "searching");

        List<Package> packages = [];

        foreach (StoreSearchItem item in MicrosoftStoreOutput.ParseSearch(result.Output))
        {
            Identities.RememberSearchResult(item);
            packages.Add(
                new Package(
                    item.Name,
                    item.ProductId,
                    notYetKnown,
                    Properties.DefaultSource!,
                    this
                )
            );
        }

        return packages;
    }

    private Package? TryResolveExactProduct(string productId, string notYetKnown)
    {
        StoreCommandResult show = RunStore(LoggableTaskType.FindPackages, InteractiveCommandTimeout, "show", productId);
        StoreProductDetails? shown = show.Succeeded ? MicrosoftStoreOutput.ParseShow(show.Output) : null;

        if (shown is not null && shown.Name is { Length: > 0 })
        {
            string resolvedId = StoreProductIds.IsProductId(shown.ProductId) ? shown.ProductId!.Trim() : productId;
            Identities.RememberSearchResult(
                new StoreSearchItem(
                    Name: shown.Name,
                    ProductId: resolvedId,
                    Publisher: shown.Publisher ?? "",
                    Categories: string.Join(", ", shown.Categories),
                    Price: shown.Price ?? ""
                )
            );
            if (MicrosoftStoreCatalog.IsPackageFamilyName(shown.Pfn))
            {
                Identities.RememberFamily(shown.Pfn, resolvedId);
                Identities.Save();
                RememberUpdateTarget(resolvedId, shown.Pfn!);
            }

            return new Package(shown.Name, resolvedId, notYetKnown, Properties.DefaultSource!, this);
        }

        StoreCatalogRecord? catalogRecord = Catalog.Get(productId);
        if (catalogRecord is not null && catalogRecord.Title is { Length: > 0 })
        {
            string resolvedId = StoreProductIds.IsProductId(catalogRecord.ProductId)
                ? catalogRecord.ProductId
                : productId;
            Identities.RememberSearchResult(
                new StoreSearchItem(
                    Name: catalogRecord.Title,
                    ProductId: resolvedId,
                    Publisher: catalogRecord.Publisher ?? "",
                    Categories: "",
                    Price: ""
                )
            );
            if (catalogRecord.Pfn is { Length: > 0 })
            {
                Identities.RememberFamily(catalogRecord.Pfn, resolvedId);
                RememberUpdateTarget(resolvedId, catalogRecord.Pfn);
            }

            return new Package(catalogRecord.Title, resolvedId, CoreTools.Translate("Unknown"), Properties.DefaultSource!, this);
        }

        return null;
    }

    protected override IReadOnlyList<Package> GetInstalledPackages_UnSafe()
    {
        StoreInstalledSnapshot snapshot = GetInstalledSnapshot(refresh: true);
        ReportIfSnapshotFailed(snapshot);

        IReadOnlyList<IPackage>? wingetRows = snapshot.Apps.Count > 0 ? PeerRows(WinGetInstalledRows) : null;

        List<Package> packages = new(snapshot.Apps.Count);
        foreach (StoreInstalledApp app in snapshot.Apps)
        {
            if (IsListedByWinGet(app, wingetRows))
                continue;

            packages.Add(
                new Package(app.Item.Name, app.PackageId, app.Item.Version, Properties.DefaultSource!, this)
            );
        }

        return packages;
    }

    protected override IReadOnlyList<Package> GetAvailableUpdates_UnSafe()
    {
        // `store updates` names apps the way `store installed` does, and its table may carry a
        // single version column, so the installed versions and identities come from the installed
        // listing, loaded here if the Installed page has not loaded it yet.
        StoreInstalledSnapshot snapshot = GetInstalledSnapshot(refresh: false);

        StoreCommandResult result = RunStore(LoggableTaskType.ListUpdates, null, "updates");
        ReportIfListingFailed(result, "checking for updates");

        IReadOnlyList<StoreUpdateItem> items = MicrosoftStoreOutput.ParseUpdates(result.Output);
        if (items.Count == 0)
            return [];

        string unknownVersion = CoreTools.Translate("Unknown");
        IReadOnlyList<IPackage>? wingetUpdates = PeerRows(WinGetUpdateRows);

        List<Package> updates = new(items.Count);
        foreach (StoreUpdateItem item in items)
        {
            // An update WinGet already offers stays WinGet's; any other Store update is offered
            // here, even for an app the Installed page shows under WinGet. The update row is
            // compared too, for when `store installed` failed or does not name the app the same.
            StoreInstalledApp? installed = snapshot.Find(item.UpdateId, item.Name);
            if (
                (installed is not null && IsListedByWinGet(installed, wingetUpdates))
                || IsOfferedByWinGet(item, wingetUpdates)
            )
            {
                continue;
            }

            string packageId =
                installed?.PackageId
                ?? (StoreProductIds.IsProductId(item.UpdateId) ? item.UpdateId!.Trim().ToUpperInvariant() : null)
                ?? item.UpdateId
                ?? item.Name;

            // An explicit update id is exactly what `store update` takes; otherwise use the
            // installed app's own update target.
            string updateTarget =
                item.UpdateId is { Length: > 0 } explicitTarget
                    ? explicitTarget
                    : installed?.UpdateTarget ?? item.Name;
            RememberUpdateTarget(packageId, updateTarget);

            (string installedVersion, string newVersion) = ResolveUpdateVersions(
                item,
                installed?.Item,
                unknownVersion
            );

            updates.Add(
                new StoreUpdatePackage(item.Name, packageId, installedVersion, newVersion, Properties.DefaultSource!, this)
            );
        }

        return updates;
    }

    /// <summary>
    /// The apps <c>store installed</c> lists, with their MSIX package and Product ID when known.
    /// Shared by the Installed list, update resolution and uninstalls; concurrent
    /// callers wait for one <c>store installed</c> run.
    /// </summary>
    /// <param name="refresh">Run <c>store installed</c> even when a recent listing is kept.</param>
    /// <param name="resolveProductIds">
    /// Ask the Store catalog for the Product IDs of MSIX apps the identity map does not know. It
    /// is asked after the lock is released, so a slow or unreachable catalog only holds up the
    /// callers that need those ids, and the current listing's cancellation stops it.
    /// </param>
    internal StoreInstalledSnapshot GetInstalledSnapshot(bool refresh, bool resolveProductIds = true)
    {
        StoreInstalledSnapshot snapshot;
        lock (_snapshotLock)
        {
            DateTime now = UtcNow();
            // A failed listing is not reused: the next caller tries `store installed` again.
            if (
                !refresh
                && _snapshot is { Succeeded: true } cached
                && now - _snapshotTakenAt < InstalledSnapshotLifetime
            )
            {
                snapshot = cached;
            }
            else
            {
                snapshot = BuildInstalledSnapshot();
                _snapshot = snapshot;
                _snapshotTakenAt = UtcNow();
            }
        }

        return resolveProductIds ? ResolveMissingProductIds(snapshot) : snapshot;
    }

    /// <summary>
    /// Looks up the Product IDs of the snapshot's MSIX apps that have none, and returns the snapshot
    /// with them, which also replaces the kept one; the same snapshot when none was found. Lookups
    /// the catalog has answered recently, found or not, cost nothing, so callers sharing a snapshot
    /// share its lookups.
    /// </summary>
    private StoreInstalledSnapshot ResolveMissingProductIds(StoreInstalledSnapshot snapshot)
    {
        List<string> families = snapshot
            .Apps.Where(app => app.ProductId is null && app.Msix is not null)
            .Select(app => app.Msix!.FamilyName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (families.Count == 0)
            return snapshot;

        CancellationToken cancellationToken = ListingCancellationToken;
        try
        {
            Parallel.ForEach(
                families,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = MicrosoftStoreCatalog.MaxConcurrentDownloads,
                    CancellationToken = cancellationToken,
                },
                family =>
                {
                    if (Catalog.LookupProductId(family, cancellationToken) is { } productId)
                        Identities.RememberFamily(family, productId);
                }
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The listing was canceled: keep what was found so far.
        }

        // The identity map now holds what was found, here or by a concurrent caller.
        bool changed = false;
        var apps = new StoreInstalledApp[snapshot.Apps.Count];
        for (int i = 0; i < apps.Length; i++)
        {
            StoreInstalledApp app = snapshot.Apps[i];
            apps[i] = app.ProductId is null && app.Msix is not null ? ResolveInstalledApp(app.Item, app.Msix) : app;
            changed |= apps[i].ProductId is not null && !ReferenceEquals(apps[i], app);
        }

        if (!changed)
            return snapshot;

        Identities.Save();
        RememberResolvedIdentities(apps);
        var resolved = new StoreInstalledSnapshot(apps, null);
        lock (_snapshotLock)
        {
            if (ReferenceEquals(_snapshot, snapshot))
                _snapshot = resolved;
        }

        return resolved;
    }

    /// <summary>The last installed snapshot, without running <c>store installed</c>.</summary>
    internal StoreInstalledSnapshot? PeekInstalledSnapshot() => _snapshot;

    internal void InvalidateInstalledSnapshot()
    {
        lock (_snapshotLock)
            _snapshot = null;
    }

    private StoreInstalledSnapshot BuildInstalledSnapshot()
    {
        StoreCommandResult result = RunStore(LoggableTaskType.ListInstalledPackages, null, "installed");
        if (!result.Succeeded)
            return StoreInstalledSnapshot.CreateFailed(result.FailureMessage!);

        IReadOnlyList<StoreInstalledItem> items = MicrosoftStoreOutput.ParseInstalled(result.Output);
        InstalledAppx.Invalidate();

        // Only what is known locally: the catalog is asked later, outside the snapshot lock.
        var apps = new StoreInstalledApp[items.Count];
        for (int i = 0; i < items.Count; i++)
            apps[i] = ResolveInstalledApp(items[i], FindMsixPackage(items[i]));

        Identities.Save();
        RememberResolvedIdentities(apps);
        return new StoreInstalledSnapshot(apps, null);
    }

    private void RememberResolvedIdentities(IEnumerable<StoreInstalledApp> apps)
    {
        foreach (StoreInstalledApp app in apps)
        {
            RememberUpdateTarget(app.PackageId, app.UpdateTarget);
            if (!string.Equals(app.PackageId, app.Item.Id, StringComparison.Ordinal))
                MoveIgnoredUpdates(app.Item.Id, app.PackageId);
        }
    }

    private InstalledAppxPackage? FindMsixPackage(StoreInstalledItem item)
    {
        // An MSIX Store app's display name and version match its registered package; a Win32
        // Store app (Discord, OBS Studio, ...) has none, and the version check keeps an unrelated
        // MSIX package with the same display name from being taken for it.
        InstalledAppxPackage? msix = InstalledAppx.Find([], item.Name, item.Version);
        return msix is not null && string.Equals(msix.Version, item.Version, StringComparison.OrdinalIgnoreCase)
            ? msix
            : null;
    }

    /// <summary>Resolves an app's identity from what is known locally; never asks the catalog.</summary>
    private StoreInstalledApp ResolveInstalledApp(StoreInstalledItem item, InstalledAppxPackage? msix)
    {
        string? productId = StoreProductIds.IsProductId(item.Id) ? item.Id.Trim().ToUpperInvariant() : null;
        if (productId is null && msix is not null)
            productId = Identities.ProductIdForFamily(msix.FamilyName);

        productId ??= msix is null ? Identities.ProductIdForName(item.Name) : null;

        string packageId = productId ?? item.Id;
        string updateTarget =
            msix?.FamilyName
            // `store update` accepts a Win32 product's id, but not an MSIX one's.
            ?? (productId is not null && StoreProductIds.IsWin32ProductId(productId) ? productId : null)
            ?? item.Name;

        return new StoreInstalledApp(item, packageId, productId, msix, updateTarget);
    }

    /// <summary>
    /// Keeps a skipped update skipped when an installed app's identifier changes from its display
    /// name to its Product ID, which happens once, the first time the Product ID is resolved.
    /// </summary>
    private void MoveIgnoredUpdates(string oldId, string newId)
    {
        try
        {
            string prefix = Properties.Name.ToLower() + "\\";
            string oldKey = prefix + oldId;
            if (IgnoredUpdatesDatabase.GetIgnoredVersion(oldKey) is not { Length: > 0 } version)
                return;

            string newKey = prefix + newId;
            if (IgnoredUpdatesDatabase.GetIgnoredVersion(newKey) is not { Length: > 0 })
                IgnoredUpdatesDatabase.Add(newKey, version);
            IgnoredUpdatesDatabase.Remove(oldKey);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not move the ignored updates of {oldId} to {newId}: {ex.Message}");
        }
    }

    // ---- Apps both WinGet and this manager list ------------------------------------------------
    //
    // `winget install -s msstore` hands the install to the Store's own installer, so Windows cannot
    // tell which tool installed a Store app, and both managers list it: WinGet as an `MSIX\<full
    // name>` row or under a manifest of its own sources with the same name and version (MSIX apps),
    // or under its Product ID (Win32 apps). WinGet comes first: an app it lists is shown there, so
    // it keeps WinGet's uninstall, and this manager shows only the apps WinGet does not list. An
    // update is offered here unless WinGet offers one for the same app. This manager decides from
    // WinGet's latest listing, waiting for it while it runs; when WinGet is not ready, has not
    // listed, or failed, nothing is hidden.

    /// <summary>Whether WinGet lists this installed app, so this manager leaves it out.</summary>
    private static bool IsListedByWinGet(StoreInstalledApp app, IReadOnlyList<IPackage>? wingetRows)
    {
        if (wingetRows is null)
            return false;

        foreach (IPackage row in wingetRows)
        {
            if (IsSameApp(app, row))
                return true;
        }

        return false;
    }

    /// <summary>Whether WinGet offers this Store update, judged from the update row alone.</summary>
    private static bool IsOfferedByWinGet(StoreUpdateItem item, IReadOnlyList<IPackage>? wingetUpdates)
    {
        if (wingetUpdates is null)
            return false;

        foreach (IPackage row in wingetUpdates)
        {
            if (IsSameUpdate(item, row))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Whether a WinGet update row is this Store update: by package family name or Product ID when
    /// both name one, else by display name and a version the two rows share.
    /// </summary>
    internal static bool IsSameUpdate(StoreUpdateItem item, IPackage wingetRow)
    {
        string id = wingetRow.Id.Trim();
        string? target = item.UpdateId?.Trim();

        if (MsixFamilyName(id) is { } familyName && MicrosoftStoreCatalog.IsPackageFamilyName(target))
            return string.Equals(familyName, target, StringComparison.OrdinalIgnoreCase);

        if (StoreProductIds.IsProductId(id) && StoreProductIds.IsProductId(target))
            return string.Equals(id, target, StringComparison.OrdinalIgnoreCase);

        bool sharesAVersion = ((string?[])[item.CurrentVersion, item.NewVersion]).Any(version =>
            version?.Trim() is { Length: > 0 } v
            && (
                string.Equals(v, wingetRow.VersionString.Trim(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(v, wingetRow.NewVersionString.Trim(), StringComparison.OrdinalIgnoreCase)
            )
        );
        if (!sharesAVersion)
            return false;

        string storeName = InstalledAppxIndex.NormalizeName(item.Name);
        return (storeName.Length > 0 && storeName == InstalledAppxIndex.NormalizeName(wingetRow.Name))
            || NamesMatch(item.Name, wingetRow.Name);
    }

    private static IReadOnlyList<IPackage>? PeerRows(Func<TimeSpan, IReadOnlyList<IPackage>?> rows)
    {
        try
        {
            return rows(PeerListingWait);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not read WinGet's listing to compare it with the Microsoft Store's: {ex.Message}");
            return null;
        }
    }

    private static string? MsixFamilyName(string wingetId)
    {
        if (!wingetId.StartsWith(@"MSIX\", StringComparison.OrdinalIgnoreCase))
            return null;

        string familyName = new InstalledAppxPackage(wingetId[5..].Trim(), "", "").FamilyName;
        return MicrosoftStoreCatalog.IsPackageFamilyName(familyName) ? familyName : null;
    }

    /// <summary>
    /// Whether a WinGet row is this installed app: by package family name or Product ID when the
    /// app's is known, else by version and display name. WinGet names Win32 Store apps a little
    /// differently ("CrystalDiskInfo 9.9.5", "HWiNFO® 64"), so one name may extend the other.
    /// </summary>
    internal static bool IsSameApp(StoreInstalledApp app, IPackage wingetRow)
    {
        string id = wingetRow.Id.Trim();
        if (MsixFamilyName(id) is { } familyName)
        {
            if (app.Msix is not null)
                return string.Equals(app.Msix.FamilyName, familyName, StringComparison.OrdinalIgnoreCase);

            return SameVersion(app, wingetRow) && SameName(app, wingetRow);
        }

        // WinGet may also list a Store app under a manifest of its own sources
        // (Microsoft.WindowsTerminal for Windows Terminal), with the same name and version.
        if (!StoreProductIds.IsProductId(id))
            return SameVersion(app, wingetRow) && SameName(app, wingetRow);

        if (app.ProductId is not null)
            return string.Equals(app.ProductId, id, StringComparison.OrdinalIgnoreCase);

        // An MSIX app's Product ID is resolved from its family name whenever the catalog knows it,
        // so a name match is only trusted for an app without an MSIX package.
        return app.Msix is null && SameVersion(app, wingetRow) && NamesMatch(app.Item.Name, wingetRow.Name);
    }

    private static bool SameVersion(StoreInstalledApp app, IPackage wingetRow) =>
        app.Item.Version.Trim().Length > 0
        && string.Equals(app.Item.Version.Trim(), wingetRow.VersionString.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool SameName(StoreInstalledApp app, IPackage wingetRow) =>
        InstalledAppxIndex.NormalizeName(app.Item.Name) is { Length: > 0 } name
        && name == InstalledAppxIndex.NormalizeName(wingetRow.Name);

    private static bool NamesMatch(string storeName, string wingetName)
    {
        string a = LettersAndDigits(storeName);
        string b = LettersAndDigits(wingetName);
        if (a.Length < 3 || b.Length < 3)
            return false;

        return a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal);
    }

    private static string LettersAndDigits(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (char.IsLetterOrDigit(c))
                builder.Append(char.ToLowerInvariant(c));
        }

        return builder.ToString();
    }

    /// <summary>
    /// Uninstalls a Store app by removing its MSIX package for the current user. A Win32 Store
    /// app has no package to remove, so the operation fails with an explanation instead. Throws
    /// <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> fires.
    /// </summary>
    internal OperationVeredict UninstallPackage(IPackage package, Action<string> log, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StoreInstalledApp? app = FindInstalledApp(package, allowListing: true);
        InstalledAppx.Invalidate();

        string? familyName = app?.Msix?.FamilyName;
        if (familyName is null && MicrosoftStoreCatalog.IsPackageFamilyName(GetUpdateTarget(package)))
            familyName = GetUpdateTarget(package);

        InstalledAppxPackage? msix = familyName is null ? null : InstalledAppx.Find([familyName], null, null);
        if (msix is null)
        {
            log(
                $"{package.Name} is not installed as an MSIX package, and the Microsoft Store CLI cannot uninstall it. "
                    + "Uninstall it from Windows Settings > Apps."
            );
            return OperationVeredict.Failure;
        }

        log($"Removing {msix.FullName} for the current user (Remove-AppxPackage)");
        int exitCode = RemoveAppxPackage(msix.FullName, log, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (exitCode != 0)
        {
            log($"Remove-AppxPackage exited with code {exitCode}");
            return OperationVeredict.Failure;
        }

        InvalidateInstalledSnapshot();
        InstalledAppx.Invalidate();
        return OperationVeredict.Success;
    }

    [GeneratedRegex(@"^[A-Za-z0-9.\-_~]+$")]
    private static partial Regex PackageFullNameRegex();

    /// <summary>
    /// Runs <c>Remove-AppxPackage</c>; the process (and its children) is killed when
    /// <paramref name="cancellationToken"/> fires or <see cref="UninstallTimeout"/> passes.
    /// </summary>
    internal static int RunRemoveAppxPackage(string packageFullName, Action<string> log, CancellationToken cancellationToken) =>
        RunRemoveAppxPackage(
            packageFullName,
            log,
            cancellationToken,
            Path.Join(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            $"Remove-AppxPackage -Package '{packageFullName}' -ErrorAction Stop"
        );

    /// <summary>The same, with the program and command replaceable so tests need not remove a package.</summary>
    internal static int RunRemoveAppxPackage(
        string packageFullName,
        Action<string> log,
        CancellationToken cancellationToken,
        string powershell,
        string command
    )
    {
        if (!PackageFullNameRegex().IsMatch(packageFullName))
            throw new InvalidOperationException($"Refusing to remove the package \"{packageFullName}\": it is not a package full name.");

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = powershell,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };
        foreach (
            string argument in (string[])
                [
                    "-NoProfile",
                    "-NonInteractive",
                    "-Command",
                    command,
                ]
        )
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                log(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                log(e.Data);
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        bool finished;
        using (cancellationToken.Register(() => KillQuietly(process)))
            finished = process.WaitForExit(UninstallTimeout);

        if (cancellationToken.IsCancellationRequested)
        {
            process.WaitForExit();
            log("Remove-AppxPackage was stopped because the operation was canceled.");
            return -1;
        }

        if (!finished)
        {
            KillQuietly(process);
            process.WaitForExit();
            log($"Remove-AppxPackage did not finish within {UninstallTimeout.TotalMinutes} minutes.");
            return -1;
        }

        process.WaitForExit();
        return process.ExitCode;
    }

    /// <summary>
    /// Runs <c>store.exe</c>. A positive <paramref name="timeout"/> kills it (and its children)
    /// when it runs longer; listings are bounded by the manager's own listing timeout instead.
    /// </summary>
    internal StoreCommandResult RunStore(LoggableTaskType task, TimeSpan? timeout, params string[] arguments)
    {
        if (RunCommandOverride is { } overrideRunner)
        {
            var (overrideOutput, overrideError, overrideExitCode) = overrideRunner(task, arguments);
            return new StoreCommandResult(overrideOutput, overrideError, overrideExitCode, TimedOut: false);
        }

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = Status.ExecutablePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // `store updates` ends by asking "Would you like to install the N Store update(s)
                // now? [y/n] (y)", and --apply false does not stop it. Started from a windowless
                // app, store.exe gets a hidden console and waits there until the listing times
                // out. With input redirected and closed it knows it cannot ask, prints "Failed to
                // read input in non-interactive mode." and exits without installing anything.
                RedirectStandardInput = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            },
        };
        foreach (string argument in arguments)
            process.StartInfo.ArgumentList.Add(argument);

        IProcessTaskLogger logger = TaskLogger.CreateNew(task, process);
        process.Start();
        process.StandardInput.Close();

        using var timeoutSource = timeout is { } limit ? new CancellationTokenSource(limit) : null;
        using var stopSource = CancellationTokenSource.CreateLinkedTokenSource(
            ListingCancellationToken,
            timeoutSource?.Token ?? CancellationToken.None
        );
        using CancellationTokenRegistration stopRegistration = stopSource.Token.Register(() => KillQuietly(process));

        Task<string> errorTask = process.StandardError.ReadToEndAsync();
        List<string> output = [];
        string? line;
        while ((line = process.StandardOutput.ReadLine()) is not null)
        {
            logger.AddToStdOut(line);
            output.Add(line);
        }

        string error = errorTask.Result;
        if (error.Length > 0)
            logger.AddToStdErr(error);

        process.WaitForExit();
        bool timedOut = timeoutSource?.IsCancellationRequested == true;
        if (timedOut)
            logger.AddToStdErr($"store.exe did not finish within {timeout!.Value.TotalSeconds} seconds and was stopped.");
        logger.Close(process.ExitCode);
        return new StoreCommandResult(output, error, process.ExitCode, timedOut);
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
        }
    }

    internal bool HasUpdateTarget(string packageId) => Identities.TryGetUpdateTarget(packageId, out _);

    /// <summary>
    /// What <c>store update</c> and <c>store show</c> take for a package: its package family name
    /// when it is an MSIX app (an MSIX product's Product ID is refused by <c>store update</c>),
    /// else its Win32 Product ID or display name.
    /// </summary>
    internal string GetUpdateTarget(IPackage package)
    {
        if (Identities.TryGetUpdateTarget(package.Id, out string? target))
            return target;

        if (
            StoreProductIds.IsProductId(package.Id)
            && !StoreProductIds.IsWin32ProductId(package.Id)
            && Catalog.Peek(package.Id)?.Pfn is { Length: > 0 } catalogPfn
        )
        {
            return catalogPfn;
        }

        return package.Id;
    }

    internal void RememberUpdateTarget(string packageId, string target) =>
        Identities.RememberUpdateTarget(packageId, target);

    /// <summary>
    /// Whether <paramref name="package"/> is Microsoft Store itself, whose MSIX package contains
    /// <c>store.exe</c>.
    /// </summary>
    internal bool IsSelfPackage(IPackage package) =>
        IsSelfIdentifier(package.Id) || IsSelfIdentifier(GetUpdateTarget(package));

    private static bool IsSelfIdentifier(string? value) =>
        value?.Trim() is { Length: > 0 } trimmed
        && (
            trimmed.Equals(StoreProductId, StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals(StorePackageFamilyName, StringComparison.OrdinalIgnoreCase)
        );

    /// <summary>
    /// Confirms whether a non-zero exit from <c>store.exe update</c> on Microsoft Store itself was
    /// caused by Windows shutting down <c>store.exe</c> to finish registering the updated Store
    /// package. Waits briefly for AppX registration to commit the newer version in the AppModel
    /// repository before reporting success, so callers and subsequent <c>store.exe</c> runs see
    /// the updated package.
    /// </summary>
    internal bool ConfirmSelfUpdateAfterTermination(
        IPackage package,
        IReadOnlyList<string> processOutput,
        int returnCode
    )
    {
        if (!IsSelfPackage(package))
            return false;

        if (
            MicrosoftStoreOutput.EvaluateOperationOutput(OperationType.Update, processOutput, returnCode: 0)
            != OperationVeredict.Success
        )
        {
            return false;
        }

        if (!TryResolveSelfUpdateBaselineVersion(package, out Version? baseline))
            return false;

        if (TryDetectNewerSelfVersion(baseline, out string? updatedVersion))
        {
            LogConfirmedSelfUpdate(baseline, updatedVersion, returnCode);
            return true;
        }

        if (!ShouldWaitForSelfUpdateRegistration(processOutput, returnCode))
            return false;

        DateTime deadline = UtcNow() + SelfUpdateRegistrationTimeout;
        int maxPolls =
            SelfUpdatePollInterval > TimeSpan.Zero
                ? (int)Math.Ceiling(SelfUpdateRegistrationTimeout / SelfUpdatePollInterval)
                : 0;

        for (int poll = 0; poll < maxPolls && UtcNow() < deadline; poll++)
        {
            Sleep(SelfUpdatePollInterval);
            if (TryDetectNewerSelfVersion(baseline, out updatedVersion))
            {
                LogConfirmedSelfUpdate(baseline, updatedVersion, returnCode);
                return true;
            }
        }

        return false;
    }

    private static bool ShouldWaitForSelfUpdateRegistration(IReadOnlyList<string> processOutput, int returnCode) =>
        returnCode is StatusControlCExit or DbgTerminateProcess or ErrorProcessAborted
        || MicrosoftStoreOutput.MentionsUpdateProgress(processOutput);

    private bool TryResolveSelfUpdateBaselineVersion(IPackage package, [NotNullWhen(true)] out Version? baseline)
    {
        if (TryParseMsixVersion(package.VersionString, out baseline))
            return true;

        string? snapshotVersion = PeekInstalledSnapshot()?.FindByFamilyName(StorePackageFamilyName)?.Item.Version;
        return TryParseMsixVersion(snapshotVersion, out baseline);
    }

    private bool TryDetectNewerSelfVersion(Version baseline, [NotNullWhen(true)] out string? updatedVersion)
    {
        InstalledAppx.Invalidate();
        InstalledAppxPackage? current = InstalledAppx.Find([StorePackageFamilyName], null, null);
        if (
            current is not null
            && TryParseMsixVersion(current.Version, out Version? installed)
            && installed > baseline
        )
        {
            InvalidateInstalledSnapshot();
            updatedVersion = current.Version;
            return true;
        }

        updatedVersion = null;
        return false;
    }

    private static bool TryParseMsixVersion(string? value, [NotNullWhen(true)] out Version? parsed)
    {
        if (value?.Trim() is { Length: > 0 } trimmed && Version.TryParse(trimmed, out Version? raw))
        {
            parsed = new Version(raw.Major, raw.Minor, Math.Max(raw.Build, 0), Math.Max(raw.Revision, 0));
            return true;
        }

        parsed = null;
        return false;
    }

    private static void LogConfirmedSelfUpdate(Version baseline, string updatedVersion, int returnCode) =>
        Logger.Info(
            $"Microsoft Store updated itself from {baseline} to {updatedVersion} "
                + $"(store.exe exited with 0x{returnCode:X} when Windows terminated it to register the update)."
        );

    /// <summary>Finds the Product ID of a package without running anything.</summary>
    internal bool TryGetProductId(IPackage package, out string productId)
    {
        string? resolved =
            (StoreProductIds.IsProductId(package.Id) ? package.Id.Trim() : null)
            ?? FindInstalledApp(package, allowListing: false)?.ProductId
            ?? Identities.ProductIdForName(package.Name)
            ?? (
                Identities.TryGetUpdateTarget(package.Id, out string? target)
                    ? (StoreProductIds.IsProductId(target) ? target : Identities.ProductIdForFamily(target))
                    : null
            );

        productId = resolved ?? "";
        return resolved is not null;
    }

    internal bool TryGetInstalledMetadata(IPackage package, out StoreInstalledItem? item)
    {
        item = FindInstalledApp(package, allowListing: false)?.Item;
        return item is not null;
    }

    internal bool TryGetSearchMetadata(IPackage package, out StoreSearchItem? item) =>
        Identities.TryGetSearchResult(package.Id, out item);

    public PackagePrice? GetListPrice(IPackage package)
    {
        if (!TryGetSearchMetadata(package, out StoreSearchItem? item) || item is null)
            return null;

        if (MicrosoftStoreOutput.IsFreePrice(item.Price))
            return new PackagePrice(CoreTools.Translate("Free"), 0m);

        return item.PaidLabel is { } label
            ? new PackagePrice(label, MicrosoftStoreOutput.ParsePriceAmount(item.Price))
            : null;
    }

    private StoreInstalledApp? FindInstalledApp(IPackage package, bool allowListing)
    {
        // An uninstall needs the app's MSIX package, not its Product ID: it does not wait for the
        // catalog, and the app is still found by name while its Product ID is being looked up.
        StoreInstalledSnapshot? snapshot = allowListing
            ? GetInstalledSnapshot(refresh: false, resolveProductIds: false)
            : PeekInstalledSnapshot();
        return snapshot?.FindByPackageId(package.Id) ?? snapshot?.Find(null, package.Name);
    }

    private (string InstalledVersion, string NewVersion) ResolveUpdateVersions(
        StoreUpdateItem item,
        StoreInstalledItem? installed,
        string unknownVersion
    )
    {
        if (item.CurrentVersion is { Length: > 0 } current && item.NewVersion is { Length: > 0 } target)
            return (current, target);

        string? installedVersion = installed is { Version: { Length: > 0 } v } && v != "Unknown" ? v : null;

        if (item.NewVersion is { Length: > 0 } explicitNew)
            return (installedVersion ?? unknownVersion, explicitNew);

        if (item.CurrentVersion is { Length: > 0 } singleVersion)
        {
            // A single version column: it is the new version when it is newer than what is
            // installed; otherwise the new version is unknown.
            if (installedVersion is not null && CompareVersions(installedVersion, singleVersion) is < 0)
                return (installedVersion, singleVersion);

            return (installedVersion ?? singleVersion, UnknownNewVersion);
        }

        return (installedVersion ?? unknownVersion, UnknownNewVersion);
    }

    private void ReportIfSnapshotFailed(StoreInstalledSnapshot snapshot)
    {
        if (snapshot.FailureMessage is { } message)
            ReportListingFailure($"{DisplayName} could not list installed apps: {message}");
    }

    private void ReportIfListingFailed(StoreCommandResult result, string activity)
    {
        if (result.FailureMessage is { } message)
            ReportListingFailure($"{DisplayName} failed while {activity}: {message}");
    }

    private static void ReportListingFailure(string message)
    {
        var failure = new InvalidOperationException(message);
        Logger.Warn(failure.Message);
        PackageListingScope.ReportIncomplete(failure);
    }
}

/// <summary>
/// The outcome of one <c>store.exe</c> run. <c>store.exe</c> exits with 0 even when it fails, so
/// a run also counts as failed when it prints an error line (<see cref="MicrosoftStoreOutput.IsErrorLine"/>).
/// </summary>
internal sealed record StoreCommandResult(IReadOnlyList<string> Output, string Error, int ExitCode, bool TimedOut)
{
    public string? FailureMessage { get; } = DescribeFailure(Output, Error, ExitCode, TimedOut);

    public bool Succeeded => FailureMessage is null;

    internal static string? DescribeFailure(IReadOnlyList<string> output, string error, int exitCode, bool timedOut)
    {
        if (timedOut)
            return "store.exe did not finish in time";

        string? errorLine =
            MicrosoftStoreOutput.FindErrorMessage(output) ?? MicrosoftStoreOutput.FindErrorMessage(error.Split('\n'));
        if (exitCode != 0)
            return errorLine is null ? $"store.exe exited with code {exitCode}" : $"{errorLine} (exit code {exitCode})";

        return errorLine;
    }
}

/// <summary>
/// An update the Microsoft Store offers. When its new version is unknown, "Skip this version" has
/// no version to record, so it pauses the app's updates for
/// <see cref="MicrosoftStore.UnknownVersionSkipDays"/> days instead, as "Pause updates" would.
/// </summary>
internal sealed class StoreUpdatePackage(
    string name,
    string id,
    string installedVersion,
    string newVersion,
    IManagerSource source,
    IPackageManager manager
) : Package(name, id, installedVersion, newVersion, source, manager)
{
    public override Task AddToIgnoredUpdatesAsync(string version = "*") =>
        base.AddToIgnoredUpdatesAsync(
            version == MicrosoftStore.UnknownNewVersion
                ? "<" + new IgnoredUpdatesDatabase.PauseTime { Days = MicrosoftStore.UnknownVersionSkipDays }.GetDateFromNow()
                : version
        );
}

/// <summary>Microsoft Store Product IDs, as shown by <c>store search</c> and on apps.microsoft.com.</summary>
internal static partial class StoreProductIds
{
    // MSIX products: 9 + 11 characters (9WZDNCRFHVN5). Older games: B + 11 characters, with a
    // digit (BX03760D0QGN, seen in `store search minecraft`). Win32 products: XP + 12 characters
    // (XPDC2RH70K22MN). Microsoft 365 subscriptions: CFQ7TT + 6 (CFQ7TTBZZCMC). Ordinary search
    // words rarely fit these shapes; the digit keeps 12-letter words starting with B out.
    [GeneratedRegex(@"^(?:9[A-Z0-9]{11}|B(?=[A-Z]*[0-9])[A-Z0-9]{11}|XP[A-Z0-9]{12}|CFQ7TT[A-Z0-9]{6})$", RegexOptions.IgnoreCase)]
    private static partial Regex ProductIdRegex();

    internal static bool IsProductId(string? value) =>
        value is { Length: > 0 } && ProductIdRegex().IsMatch(value.Trim());

    internal static bool IsWin32ProductId(string? value) =>
        IsProductId(value) && value!.Trim().StartsWith("XP", StringComparison.OrdinalIgnoreCase);
}

/// <summary>An app from <c>store installed</c>, with the identity UniGetUI resolved for it.</summary>
internal sealed record StoreInstalledApp(
    StoreInstalledItem Item,
    string PackageId,
    string? ProductId,
    InstalledAppxPackage? Msix,
    string UpdateTarget
);

internal sealed class StoreInstalledSnapshot
{
    private readonly Dictionary<string, StoreInstalledApp> _byPackageId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, StoreInstalledApp> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StoreInstalledApp> _byFamilyName = new(StringComparer.OrdinalIgnoreCase);

    public StoreInstalledSnapshot(IReadOnlyList<StoreInstalledApp> apps, string? failureMessage)
    {
        Apps = apps;
        FailureMessage = failureMessage;
        foreach (StoreInstalledApp app in apps)
        {
            _byPackageId.TryAdd(app.PackageId, app);
            _byPackageId.TryAdd(app.Item.Id, app);
            string name = InstalledAppxIndex.NormalizeName(app.Item.Name);
            if (name.Length > 0)
                _byName.TryAdd(name, app);
            if (app.Msix?.FamilyName is { Length: > 0 } family)
                _byFamilyName.TryAdd(family, app);
        }
    }

    public static StoreInstalledSnapshot CreateFailed(string message) => new([], message);

    public IReadOnlyList<StoreInstalledApp> Apps { get; }

    public string? FailureMessage { get; }

    public bool Succeeded => FailureMessage is null;

    public StoreInstalledApp? FindByPackageId(string? id) =>
        id is { Length: > 0 } && _byPackageId.TryGetValue(id.Trim(), out var app) ? app : null;

    public StoreInstalledApp? FindByFamilyName(string? familyName) =>
        familyName is { Length: > 0 } && _byFamilyName.TryGetValue(familyName.Trim(), out var app) ? app : null;

    /// <summary>Finds an app by an id (Product ID, package family name or listed id), else by display name.</summary>
    public StoreInstalledApp? Find(string? id, string? name)
    {
        if ((FindByPackageId(id) ?? FindByFamilyName(id)) is { } byId)
            return byId;

        string key = InstalledAppxIndex.NormalizeName(name);
        return key.Length > 0 && _byName.TryGetValue(key, out var byName) ? byName : null;
    }
}

/// <summary>
/// What UniGetUI has learned about Store apps' identities. Product IDs found for a package family
/// name (from the Store catalog) or for a Win32 app's display name (from <c>store show</c>) are
/// kept on disk, so an installed app keeps the same identifier, and its ignored-update and bundle
/// entries keep matching, in later sessions and while offline. Update targets and search metadata
/// only live for the session.
/// </summary>
/// <remarks>
/// Each line is <c>key, Product ID, last-used date</c>, tab-separated. The date moves forward at
/// most once a day per entry, so a listing does not rewrite the file each time; past
/// <see cref="MaxPersistedEntries"/>, the entries unused for longest are the ones dropped.
/// </remarks>
internal sealed class StoreIdentityMap
{
    private const string FileName = "MicrosoftStoreProductIds.txt";
    private const string FamilyPrefix = "pfn:";
    private const string NamePrefix = "name:";
    private const string DateFormat = "yyyy-MM-dd";
    internal const int MaxPersistedEntries = 4096;

    private readonly ConcurrentDictionary<string, string> _productIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateOnly> _lastUsed = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _updateTargets = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, StoreSearchItem> _searchResults = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _fileLock = new();
    private bool _loaded;
    private bool _dirty;

    /// <summary>Where the product IDs are kept. Replaceable for tests; null disables persistence.</summary>
    internal Func<string?> FilePath { get; set; } = () => Path.Join(CoreData.UniGetUICacheDirectory_Data, FileName);

    /// <summary>Clock for the last-used dates. Replaceable for tests.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    internal string? ProductIdForFamily(string? familyName) =>
        familyName is { Length: > 0 } ? Get(FamilyPrefix + familyName.Trim()) : null;

    internal string? ProductIdForName(string? name)
    {
        string key = InstalledAppxIndex.NormalizeName(name);
        return key.Length > 0 ? Get(NamePrefix + key) : null;
    }

    internal void RememberFamily(string? familyName, string productId)
    {
        if (MicrosoftStoreCatalog.IsPackageFamilyName(familyName) && StoreProductIds.IsProductId(productId))
            Set(FamilyPrefix + familyName!.Trim(), productId.Trim().ToUpperInvariant());
    }

    /// <summary>
    /// Records what <c>store show</c> reported for a product: its package family name, or, for a
    /// Win32 product (which has none), its display name.
    /// </summary>
    internal void RememberShownProduct(string? name, string? productId, string? familyName)
    {
        if (!StoreProductIds.IsProductId(productId))
            return;

        if (MicrosoftStoreCatalog.IsPackageFamilyName(familyName))
        {
            RememberFamily(familyName, productId!);
            return;
        }

        string key = InstalledAppxIndex.NormalizeName(name);
        if (key.Length > 0)
            Set(NamePrefix + key, productId!.Trim().ToUpperInvariant());
    }

    internal void RememberUpdateTarget(string packageId, string target)
    {
        if (!string.IsNullOrWhiteSpace(packageId) && !string.IsNullOrWhiteSpace(target))
            _updateTargets[packageId.Trim()] = target.Trim();
    }

    internal bool TryGetUpdateTarget(string packageId, out string target)
    {
        if (_updateTargets.TryGetValue(packageId.Trim(), out string? found) && found.Length > 0)
        {
            target = found;
            return true;
        }

        target = "";
        return false;
    }

    internal void RememberSearchResult(StoreSearchItem item)
    {
        if (StoreProductIds.IsProductId(item.ProductId))
            _searchResults[item.ProductId.Trim()] = item;
    }

    internal bool TryGetSearchResult(string productId, out StoreSearchItem? item) =>
        _searchResults.TryGetValue(productId.Trim(), out item);

    private string? Get(string key)
    {
        EnsureLoaded();
        if (!_productIds.TryGetValue(key, out string? value))
            return null;

        Touch(key);
        return value;
    }

    private void Set(string key, string productId)
    {
        EnsureLoaded();
        if (_productIds.TryGetValue(key, out string? existing) && existing == productId)
        {
            Touch(key);
            return;
        }

        _productIds[key] = productId;
        _lastUsed[key] = Today();
        lock (_fileLock)
            _dirty = true;
    }

    private void Touch(string key)
    {
        DateOnly today = Today();
        if (_lastUsed.TryGetValue(key, out DateOnly lastUsed) && lastUsed >= today)
            return;

        _lastUsed[key] = today;
        lock (_fileLock)
            _dirty = true;
    }

    private DateOnly Today() => DateOnly.FromDateTime(UtcNow());

    private void EnsureLoaded()
    {
        lock (_fileLock)
        {
            if (_loaded)
                return;
            _loaded = true;

            try
            {
                if (FilePath() is not { } path || !File.Exists(path))
                    return;

                foreach (string line in File.ReadLines(path))
                {
                    string[] fields = line.Split('\t');
                    if (fields.Length < 2 || fields[0].Length == 0)
                        continue;

                    string key = fields[0];
                    string productId = fields[1].Trim();
                    if (
                        StoreProductIds.IsProductId(productId)
                        && (key.StartsWith(FamilyPrefix, StringComparison.Ordinal) || key.StartsWith(NamePrefix, StringComparison.Ordinal))
                        && _productIds.TryAdd(key, productId)
                    )
                    {
                        // An entry without a readable date counts as the least recently used.
                        _lastUsed[key] =
                            fields.Length > 2
                            && DateOnly.TryParseExact(
                                fields[2].Trim(),
                                DateFormat,
                                CultureInfo.InvariantCulture,
                                DateTimeStyles.None,
                                out DateOnly lastUsed
                            )
                                ? lastUsed
                                : DateOnly.MinValue;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warn($"Could not read the Microsoft Store product ID cache: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Writes the product IDs to disk if any were learned or used since the last save. A failed
    /// write leaves them pending, so the next save tries again.
    /// </summary>
    internal void Save()
    {
        lock (_fileLock)
        {
            if (!_dirty)
                return;

            try
            {
                if (FilePath() is not { } path)
                {
                    _dirty = false;
                    return;
                }

                // Most recently used first; on a tie, a package family's entry outlives a display
                // name's, since an MSIX app's identifier depends on it. Written in key order.
                var kept = _productIds
                    .Select(pair => (pair.Key, pair.Value, LastUsed: _lastUsed.GetValueOrDefault(pair.Key, DateOnly.MinValue)))
                    .OrderByDescending(entry => entry.LastUsed)
                    .ThenBy(entry => entry.Key.StartsWith(FamilyPrefix, StringComparison.Ordinal) ? 0 : 1)
                    .ThenBy(entry => entry.Key, StringComparer.Ordinal)
                    .Take(MaxPersistedEntries)
                    .OrderBy(entry => entry.Key, StringComparer.Ordinal);

                var builder = new StringBuilder();
                foreach (var entry in kept)
                {
                    builder
                        .Append(entry.Key)
                        .Append('\t')
                        .Append(entry.Value)
                        .Append('\t')
                        .Append(entry.LastUsed.ToString(DateFormat, CultureInfo.InvariantCulture))
                        .Append('\n');
                }

                string temporary = path + ".tmp";
                File.WriteAllText(temporary, builder.ToString());
                File.Move(temporary, path, overwrite: true);
                _dirty = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warn($"Could not save the Microsoft Store product ID cache: {ex.Message}");
            }
        }
    }
}
