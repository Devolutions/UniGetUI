using System.Diagnostics;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Classes.Manager.ManagerHelpers;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.ManagerClasses.Classes;
using UniGetUI.PackageEngine.ManagerClasses.Manager;
using UniGetUI.PackageEngine.PackageClasses;

namespace UniGetUI.PackageEngine.Managers.MacPortsManager;

public class MacPorts : PackageManager
{
    internal const string DefaultExecutablePath = "/opt/local/bin/port";

    public override bool ExpectsInstalledPackages => false;

    public override int? CompareVersions(string versionA, string versionB) =>
        MacPortsVersion.Compare(versionA, versionB);

    public MacPorts()
    {
        Dependencies = [];

        Capabilities = new ManagerCapabilities
        {
            CanRunAsAdmin = true,
            CanListDependencies = true,
            CanListVersions = false,
            SupportsCustomVersionsOnUpdate = false,
            SupportsCustomSources = false,
            // port takes a lock on its registry, so a second install would only wait for the first.
            SerializesOperations = true,
            SupportsProxy = ProxySupport.No,
            SupportsProxyAuth = false,
            KnowsPackageReleaseDate = PackageReleaseDateSupport.No,
        };

        var source = new ManagerSource(this, "macports", new Uri("https://ports.macports.org/"));
        Properties = new ManagerProperties
        {
            Id = "macports",
            Name = "MacPorts",
            SetupGuide = "PACKAGE_MANAGERS.md#macports",
            Description = CoreTools.Translate(
                "An open-source package manager for macOS that builds software from source or installs prebuilt archives.<br>Contains: <b>Ports</b>"
            ),
            IconId = IconType.Package,
            ColorIconId = "macports_color",
            ExecutableFriendlyName = "port",
            InstallVerb = "install",
            UpdateVerb = "upgrade",
            UninstallVerb = "uninstall",
            DefaultSource = source,
            KnownSources = [source],
        };

        DetailsHelper = new MacPortsPkgDetailsHelper(this);
        OperationHelper = new MacPortsPkgOperationHelper(this);
    }

    public override IReadOnlyList<string> FindCandidateExecutableFiles()
    {
        if (!OperatingSystem.IsMacOS())
            return [];

        var candidates = new List<string>(CoreTools.WhichMultiple("port"));
        if (File.Exists(DefaultExecutablePath) && !candidates.Contains(DefaultExecutablePath))
            candidates.Add(DefaultExecutablePath);
        return candidates;
    }

    protected override void _loadManagerExecutableFile(out bool found, out string path, out string callArguments)
    {
        (found, path) = GetExecutableFile();
        callArguments = "";
    }

    protected override void _loadManagerVersion(out string version)
    {
        var (output, _, _) = RunPort(LoggableTaskType.OtherTask, "-q", "version");
        version = MacPortsOutput.ParseVersion(string.Join('\n', output));
    }

    // `port selfupdate` needs root, so the ports tree is synced on request rather than before
    // every update check: an automatic refresh would ask for a password each time.
    protected override IEnumerable<ManagerMaintenanceAction> GetExtraMaintenanceActions()
    {
        if (CoreData.ElevatorPath.Length == 0)
            yield break;

        yield return new ManagerMaintenanceAction
        {
            Id = "selfupdate",
            Title = CoreTools.Translate("Sync ports"),
            Description = CoreTools.Translate(
                "Update MacPorts and its list of ports with port selfupdate, so new versions show up as updates."
            ),
            RequiresElevation = true,
            ReloadsManager = false,
            RunAsync = () => RunMaintenanceCommandAsync(
                CoreData.ElevatorPath,
                $"{CoreData.ElevatorArgs} \"{Status.ExecutablePath}\" selfupdate".TrimStart()
            ),
        };
    }

    protected override IReadOnlyList<Package> FindPackages_UnSafe(string query)
    {
        // No -q: quiet search prints bare names, without the version.
        // A search without matches exits 0, so another exit code means the PortIndex could not be read.
        var (output, error, exitCode) = RunPort(LoggableTaskType.FindPackages, "search", "--name", "--line", "--", query);
        ReportIfListingFailed(exitCode, error);
        return MacPortsOutput.RankSearchResults(query, MacPortsOutput.ParseSearch(output))
            .Select(port => new Package(CoreTools.FormatAsName(port.Name), port.Name, port.Version, Properties.DefaultSource!, this))
            .ToList();
    }

    protected override IReadOnlyList<Package> GetInstalledPackages_UnSafe()
    {
        var (output, error, exitCode) = RunPort(LoggableTaskType.ListInstalledPackages, "-q", "installed");
        ReportIfListingFailed(exitCode, error);
        return MacPortsOutput.ParseInstalled(output)
            .Select(port => new Package(CoreTools.FormatAsName(port.Name), port.Name, port.Version, Properties.DefaultSource!, this))
            .ToList();
    }

    protected override IReadOnlyList<Package> GetAvailableUpdates_UnSafe()
    {
        var (output, error, exitCode) = RunPort(LoggableTaskType.ListUpdates, "-q", "outdated");
        ReportIfListingFailed(exitCode, error);
        return MacPortsOutput.ParseOutdated(output)
            .Select(port => new Package(
                CoreTools.FormatAsName(port.Name),
                port.Name,
                port.InstalledVersion,
                port.NewVersion,
                Properties.DefaultSource!,
                this))
            .ToList();
    }

    internal (List<string> Output, string Error, int ExitCode) RunPort(LoggableTaskType task, params string[] arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = Status.ExecutablePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };
        foreach (string argument in arguments)
            process.StartInfo.ArgumentList.Add(argument);

        IProcessTaskLogger logger = TaskLogger.CreateNew(task, process);
        process.Start();
        Task<string> error = process.StandardError.ReadToEndAsync();

        List<string> output = [];
        string? line;
        while ((line = process.StandardOutput.ReadLine()) is not null)
        {
            logger.AddToStdOut(line);
            output.Add(line);
        }

        logger.AddToStdErr(error.Result);
        process.WaitForExit();
        logger.Close(process.ExitCode);
        return (output, error.Result, process.ExitCode);
    }

    private void ReportIfListingFailed(int exitCode, string error)
    {
        if (exitCode == 0)
            return;

        var failure = new InvalidOperationException(
            $"{Name} exited with code {exitCode} while listing packages: {error.Trim()}"
        );
        Logger.Warn(failure.Message);
        PackageListingScope.ReportIncomplete(failure);
    }
}
