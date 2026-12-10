using System.Text.RegularExpressions;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Structs;
using Architecture = UniGetUI.PackageEngine.Enums.Architecture;

namespace UniGetUI.PackageEngine.Managers.ChocolateyManager;

internal sealed partial class ChocolateyPkgOperationHelper : BasePkgOperationHelper
{
    [GeneratedRegex(@"\bupgraded (\d+)/\d+ packages", RegexOptions.IgnoreCase)]
    private static partial Regex UpgradeSummary();

    [GeneratedRegex(@"^\s*(\S+) v(\S+) is the latest version available", RegexOptions.IgnoreCase)]
    private static partial Regex LatestVersionAvailable();

    private enum NoOpUpdate
    {
        None,
        AlreadyCurrent,
        NotUpgraded,
    }

    private static bool UpgradedNothing(IReadOnlyList<string> processOutput)
    {
        for (int i = processOutput.Count - 1; i >= 0; i--)
        {
            Match match = UpgradeSummary().Match(processOutput[i]);
            if (match.Success)
                return int.TryParse(match.Groups[1].Value, out int upgraded) && upgraded == 0;
        }

        return false;
    }

    private static string? LatestAvailableVersion(IPackage package, IReadOnlyList<string> processOutput)
    {
        for (int i = processOutput.Count - 1; i >= 0; i--)
        {
            Match match = LatestVersionAvailable().Match(processOutput[i]);
            if (match.Success && match.Groups[1].Value.Equals(package.Id, StringComparison.OrdinalIgnoreCase))
                return match.Groups[2].Value;
        }

        return null;
    }

    private static string? UpdateTarget(IPackage package, InstallOptions? options)
    {
        if (options?.WithoutSavedVersion().Version is { Length: > 0 } requested)
            return requested;

        return package.IsUpgradable && package.NewVersionString.Length > 0 ? package.NewVersionString : null;
    }

    private static bool Reaches(IPackage package, string latest, string target) =>
        package.Manager.CompareVersions(latest, target) is int comparison
            ? comparison >= 0
            : latest.Equals(target, StringComparison.OrdinalIgnoreCase);

    private static NoOpUpdate ClassifyNoOpUpdate(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode,
        InstallOptions? options
    )
    {
        if (returnCode is not 0 || operation is not OperationType.Update || !UpgradedNothing(processOutput))
            return NoOpUpdate.None;

        if (LatestAvailableVersion(package, processOutput) is not { } latest)
            return NoOpUpdate.NotUpgraded;

        return UpdateTarget(package, options) is not { } target || Reaches(package, latest, target)
            ? NoOpUpdate.AlreadyCurrent
            : NoOpUpdate.NotUpgraded;
    }

    public ChocolateyPkgOperationHelper(Chocolatey manager)
        : base(manager) { }

    // choco install and upgrade search every configured source unless told, and an installed package's source is not recorded: the policy is asked about each configured source.
    // Without --forcex86, choco picks the package's x64 or x86 installer itself; it has no arm64 one to ask about.
    // Every verb acts on software installed for every user, and machine is the only scope the Agent runs Chocolatey at.
    public override LocalCommandShape? DescribeLocalCommand(
        IPackage package,
        InstallOptions options,
        OperationType operation) =>
        operation is OperationType.Uninstall
            ? new LocalCommandShape { Scope = PackageScope.Machine }
            : new LocalCommandShape
            {
                AnySourceOf = token => ListSources(Manager, token),
                PassesNoArchitecture = options.Architecture != Architecture.x86,
                ArchitecturesItMayPick = [Architecture.x86, Architecture.x64],
                Scope = PackageScope.Machine,
            };

    /// <summary>Lists the configured sources, as choco reports them; tests replace it.</summary>
    internal static Func<IPackageManager, CancellationToken, IReadOnlyList<LocalCommandSource>> ListSources { get; set; } =
        (manager, token) => ((ChocolateySourceHelper)manager.SourcesHelper).ListConfiguredSources(token);

    internal static Func<IPackageManager, string?> FindChocolateyRoot { get; set; } =
        manager =>
            Chocolatey.RootFolder(
                manager.Status?.ExecutablePath,
                Environment.GetEnvironmentVariable("ChocolateyInstall")
            );

    internal static Func<string, bool> CanWriteTo { get; set; } = ProbeWriteAccess;

    internal static Func<bool> ProcessIsElevated { get; set; } = CoreTools.IsAdministrator;

    public override bool AppliesElevationRequirementsWhenQueued => true;

    public override void ApplyElevationRequirements(
        IPackage package,
        InstallOptions options,
        OperationType operation
    )
    {
        if (
            package.OverridenOptions.RunAsAdministrator is not null
            || options.RunAsAdministrator
            || Settings.Get(Settings.K.ProhibitElevation)
            // The route of the running operation, which differs from the setting when an operation
            // the Devolutions Agent will not take runs here instead.
            || (OperationRoute.ThroughAgent
                ?? (Settings.Get(Settings.K.UseAgentBroker) && !package.Source.IsVirtualManager))
        )
            return;

        try
        {
            if (ProcessIsElevated() || FindChocolateyRoot(Manager) is not { } root)
                return;

            string folder = Directory.Exists($@"{root}\lib") ? $@"{root}\lib" : $@"{root}\";
            if (!Directory.Exists(folder) || CanWriteTo(folder))
                return;

            Logger.Info(
                $"Chocolatey cannot write to {folder} without administrator rights; "
                    + $"running the {operation} of {package.Id} elevated"
            );
            package.OverridenOptions.RunAsAdministrator = true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not check whether Chocolatey needs administrator rights: {ex.Message}");
        }
    }

    internal static bool ProbeWriteAccess(string folder)
    {
        try
        {
            using FileStream probe = new(
                Path.Join(folder, $".unigetui-write-probe-{Guid.NewGuid():N}.tmp"),
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                1,
                FileOptions.DeleteOnClose
            );
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package,
        InstallOptions options,
        OperationType operation,
        bool standalone
    )
    {
        if (!standalone)
            ApplyElevationRequirements(package, options, operation);

        return _getOperationParameters(package, options, operation);
    }

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package,
        InstallOptions options,
        OperationType operation
    )
    {
        List<string> parameters =
        [
            operation switch
            {
                OperationType.Install => Manager.Properties.InstallVerb,
                OperationType.Update => Manager.Properties.UpdateVerb,
                OperationType.Uninstall => Manager.Properties.UninstallVerb,
                _ => throw new InvalidDataException("Invalid package operation"),
            },
        ];
        parameters.AddRange([package.Id, "-y"]);

        if (options.InteractiveInstallation)
            parameters.Add("--notsilent");

        if (operation is OperationType.Install or OperationType.Update)
        {
            parameters.Add("--no-progress");

            if (options.Architecture == Architecture.x86)
                parameters.Add("--forcex86");

            if (options.PreRelease)
                parameters.Add("--prerelease");

            if (options.SkipHashCheck)
                parameters.AddRange(["--ignore-checksums", "--force"]);

            if (options.Version != "")
                parameters.AddRange(
                    [
                        CoreTools.EscapeCommandLineArgument($"--version={options.Version}"),
                        "--allow-downgrade",
                    ]
                );
        }

        parameters.Add(Chocolatey.GetProxyArgument());

        parameters.AddRange(
            operation switch
            {
                OperationType.Update => options.CustomParameters_Update,
                OperationType.Uninstall => options.CustomParameters_Uninstall,
                _ => options.CustomParameters_Install,
            }
        );

        return parameters;
    }

    protected override OperationVeredict _getOperationResult(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode
    ) => _getOperationResult(package, operation, processOutput, returnCode, null);

    protected override OperationVeredict _getOperationResult(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode,
        InstallOptions? options
    )
    {
        if (returnCode is 3010 or 1641)
        {
            return OperationVeredict.RestartRequired;
        }

        switch (ClassifyNoOpUpdate(package, operation, processOutput, returnCode, options))
        {
            case NoOpUpdate.AlreadyCurrent:
                return OperationVeredict.Success;
            case NoOpUpdate.NotUpgraded:
                return OperationVeredict.Failure;
        }

        if (returnCode is 1614 or 1605 or 0)
        {
            return OperationVeredict.Success;
        }

        string output_string = string.Join("\n", processOutput);
        if (
            package.OverridenOptions.RunAsAdministrator != true
            && !Settings.Get(Settings.K.ProhibitElevation)
            && (
                output_string.Contains("Run as administrator")
                || output_string.Contains("The requested operation requires elevation")
                || output_string.Contains("Access to the path")
                || output_string.Contains("Access denied")
                || output_string.Contains("is denied")
                || output_string.Contains(
                    "WARNING: Unable to create shortcut. Error captured was Unable to save shortcut"
                )
                || output_string.Contains("access denied")
                || output_string.Contains("requires Administrative permissions")
                || output_string.Contains("run from elevated prompt")
            )
        )
        {
            package.OverridenOptions.RunAsAdministrator = true;
            return OperationVeredict.AutoRetry;
        }

        return OperationVeredict.Failure;
    }

    public override string? GetFailureExplanation(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode,
        InstallOptions? options = null
    )
    {
        if (ClassifyNoOpUpdate(package, operation, processOutput, returnCode, options) is not NoOpUpdate.NotUpgraded)
            return null;

        return LatestAvailableVersion(package, processOutput) is { } latest
            ? CoreTools.Translate(
                "Chocolatey did not update {0}: version {1} is the newest one its sources offer",
                package.Name,
                latest
            )
            : CoreTools.Translate(
                "Chocolatey did not update {0}. The package may be pinned, or its sources may offer no newer version",
                package.Name
            );
    }
}
