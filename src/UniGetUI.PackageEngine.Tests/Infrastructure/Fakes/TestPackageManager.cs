using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.ManagerClasses.Classes;
using UniGetUI.PackageEngine.ManagerClasses.Manager;
using UniGetUI.PackageEngine.PackageClasses;

namespace UniGetUI.PackageEngine.Tests.Infrastructure.Fakes;

public sealed class TestPackageManager : PackageManager
{
    private bool _installerUrlFollowsPackageVersion;
    private bool _commandLineIsShellInterpreted;
    private IReadOnlyList<string> _operationCallArgs = [];
    private Func<string, IReadOnlyList<Package>> _findPackages = _ => [];
    private Func<IReadOnlyList<Package>> _getAvailableUpdates = static () => [];
    private Func<IReadOnlyList<Package>> _getInstalledPackages = static () => [];
    private IReadOnlyList<string> _candidateExecutableFiles;

    public TestPackageManager(string name = "TestManager", string? displayName = null)
    {
        ManagerHealthStore.TestPathOverride ??= Path.Combine(
            AppContext.BaseDirectory,
            "ManagerHealth.test.json"
        );
        Capabilities = new ManagerCapabilities
        {
            CanRunAsAdmin = true,
            CanSkipIntegrityChecks = true,
            CanRunInteractively = true,
            CanRemoveDataOnUninstall = true,
            CanDownloadInstaller = true,
            CanUninstallPreviousVersionsAfterUpdate = true,
            CanReinstallOnUpdate = true,
            CanListDependencies = true,
            SupportsCustomVersions = true,
            SupportsCustomArchitectures = true,
            SupportsCustomScopes = true,
            SupportsPreRelease = true,
            SupportsCustomLocations = true,
            SupportsCustomSources = true,
            SupportsCustomPackageIcons = true,
            SupportsCustomPackageScreenshots = true,
            SupportsProxy = ProxySupport.Yes,
            SupportsProxyAuth = true,
            Sources = new SourceCapabilities
            {
                KnowsPackageCount = true,
                KnowsUpdateDate = true,
            },
        };

        Properties = new ManagerProperties
        {
            Name = name,
            DisplayName = displayName ?? name,
            Description = "Package-engine test harness manager",
            ExecutableFriendlyName = $"{name}.exe",
            InstallVerb = "install",
            UpdateVerb = "update",
            UninstallVerb = "uninstall",
            ColorIconId = "package_mask",
            IconId = (IconType)'\uE8FD',
        };

        var defaultSource = new ManagerSource(this, "default", new Uri("https://example.test/default"));
        var properties = Properties;
        properties.DefaultSource = defaultSource;
        properties.KnownSources = [defaultSource];
        Properties = properties;

        TestDetailsHelper = new TestPackageDetailsHelper(this);
        TestOperationHelper = new TestPackageOperationHelper(this);
        TestSourcesHelper = new TestSourceHelper(this);

        DetailsHelper = TestDetailsHelper;
        OperationHelper = TestOperationHelper;
        SourcesHelper = TestSourcesHelper;

        _candidateExecutableFiles = [$"C:\\test-tools\\{name}.exe"];
    }

    public TestPackageDetailsHelper TestDetailsHelper { get; }

    public TestPackageOperationHelper TestOperationHelper { get; }

    public TestSourceHelper TestSourcesHelper { get; }

    public bool ExecutableFound { get; set; } = true;

    public string ExecutablePath { get; set; } = "C:\\test-tools\\manager.exe";

    public string ExecutableArguments { get; set; } = "";

    public string LoadedVersion { get; set; } = "1.0.0-test";

    public Exception? VersionLoadFailure { get; set; }

    public Exception? ExecutableLookupFailure { get; set; }

    public int AttemptFastRepairCalls { get; private set; }

    public int RefreshPackageIndexesCalls { get; private set; }

    public bool RefreshUpdatesOnlyCatalogues { get; set; }

    protected override bool IndexRefreshUpdatesOnlyCatalogues => RefreshUpdatesOnlyCatalogues;

    public string? LastQuery { get; private set; }

    public CancellationToken CurrentListingCancellation => ListingCancellationToken;

    public TimeSpan ListingTimeout { get; set; } = TimeSpan.FromSeconds(60);

    protected override TimeSpan ListingTaskTimeout => ListingTimeout;

    public void SetFindPackages(Func<string, IReadOnlyList<Package>> findPackages)
    {
        _findPackages = findPackages;
    }

    internal void SetOperationHelper(IPackageOperationHelper helper)
    {
        OperationHelper = helper;
    }

    public void SetAvailableUpdates(Func<IReadOnlyList<Package>> getAvailableUpdates)
    {
        _getAvailableUpdates = getAvailableUpdates;
    }

    public void SetInstalledPackages(Func<IReadOnlyList<Package>> getInstalledPackages)
    {
        _getInstalledPackages = getInstalledPackages;
    }

    public bool ExpectsInstalled { get; set; }

    public override bool ExpectsInstalledPackages => ExpectsInstalled;

    public TimeSpan MaintenanceTimeout { get; set; } = TimeSpan.FromMinutes(15);

    protected override TimeSpan MaintenanceCommandTimeout => MaintenanceTimeout;

    public Task RunMaintenanceCommandForTestAsync(string fileName, string arguments) =>
        RunMaintenanceCommandAsync(fileName, arguments);

    public bool? CanUpdateToExactVersionOverride { get; set; }

    public override bool CanUpdateToExactVersion => CanUpdateToExactVersionOverride ?? base.CanUpdateToExactVersion;

    public Func<IPackage, string, bool?>? UpdateTargetEligibility { get; set; }

    protected override bool? IsEligibleUpdateTarget(IPackage update, string version) =>
        UpdateTargetEligibility is { } eligibility
            ? eligibility(update, version)
            : base.IsEligibleUpdateTarget(update, version);

    public Action<IDictionary<string, string?>>? ProcessEnvironment { get; set; }

    public override void PrepareProcessEnvironment(IDictionary<string, string?> environment) =>
        ProcessEnvironment?.Invoke(environment);

    public override bool InstallerUrlFollowsPackageVersion => _installerUrlFollowsPackageVersion;

    public override bool CommandLineIsShellInterpreted => _commandLineIsShellInterpreted;

    public void SetCommandLineIsShellInterpreted(bool shellInterpreted)
    {
        _commandLineIsShellInterpreted = shellInterpreted;
    }

    public void SetOperationCallArgs(params string[] operationCallArgs)
    {
        _operationCallArgs = operationCallArgs;
        Status.OperationCallArgs = operationCallArgs;
    }

    protected override IReadOnlyList<string> _getOperationCallArgs(
        string executablePath,
        string callArguments
    ) => _operationCallArgs;

    public void SetInstallerUrlFollowsPackageVersion(bool followsPackageVersion)
    {
        _installerUrlFollowsPackageVersion = followsPackageVersion;
    }

    public void SetCandidateExecutableFiles(params string[] candidateExecutableFiles)
    {
        _candidateExecutableFiles = candidateExecutableFiles;
    }

    public void SetKnownSources(IEnumerable<IManagerSource> sources)
    {
        var sourceArray = sources.ToArray();
        if (sourceArray.Length == 0)
        {
            sourceArray = [DefaultSource];
        }

        TestSourcesHelper.SetSources(sourceArray);

        var properties = Properties;
        properties.KnownSources = sourceArray;
        Properties = properties;
    }

    protected override void _loadManagerExecutableFile(
        out bool found,
        out string path,
        out string callArguments
    )
    {
        if (ExecutableLookupFailure is not null)
        {
            throw ExecutableLookupFailure;
        }

        found = ExecutableFound;
        path = ExecutablePath;
        callArguments = ExecutableArguments;
    }

    protected override void _loadManagerVersion(out string version)
    {
        if (VersionLoadFailure is not null)
        {
            throw VersionLoadFailure;
        }

        version = LoadedVersion;
    }

    protected override IReadOnlyList<Package> FindPackages_UnSafe(string query)
    {
        LastQuery = query;
        return _findPackages(query);
    }

    protected override IReadOnlyList<Package> GetAvailableUpdates_UnSafe()
    {
        return _getAvailableUpdates();
    }

    protected override IReadOnlyList<Package> GetInstalledPackages_UnSafe()
    {
        return _getInstalledPackages();
    }

    public override IReadOnlyList<string> FindCandidateExecutableFiles()
    {
        return _candidateExecutableFiles;
    }

    public override void AttemptFastRepair()
    {
        AttemptFastRepairCalls++;
    }

    public override void RefreshPackageIndexes()
    {
        RefreshPackageIndexesCalls++;
    }
}
