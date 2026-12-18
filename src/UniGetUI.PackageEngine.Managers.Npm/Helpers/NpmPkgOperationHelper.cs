using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Managers.NpmManager;

internal sealed class NpmPkgOperationHelper : BasePkgOperationHelper
{
    // An install pins the requested or listed version, an update the listed new one. npm runs
    // for the current user: user scope, the only one the Agent runs npm at, when the folder it
    // installs into is known to be the user's. Its global prefix (--global) comes from npm's
    // configuration, which may name a folder every user shares, writable or not; with
    // --no-global, passed so that npm's own global setting cannot turn it on, it uses the
    // project around its working folder, the profile, which may be one in a parent folder.
    // Either is then asked about at every scope.
    public override LocalCommandShape? DescribeLocalCommand(
        IPackage package,
        InstallOptions options,
        OperationType operation)
    {
        bool shared = IsGlobal(package, options) is true
            || !LocalProjectIsTheUsers(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        // An alias uninstall selects the alias's local name, not the aliased id.
        if (operation is OperationType.Uninstall)
        {
            string localName = ResolveLocalName(package.Id);
            return new LocalCommandShape
            {
                PackageId = localName != package.Id ? localName : null,
                Scope = shared ? null : PackageScope.User,
                PassesNoScope = shared,
            };
        }

        string version = operation switch
        {
            OperationType.Install => ResolveRequestedVersion(package, options),
            OperationType.Update => package.NewVersionString,
            _ => "",
        };
        return new LocalCommandShape
        {
            Version = version.Length > 0 ? version : null,
            Scope = shared ? null : PackageScope.User,
            PassesNoScope = shared,
        };
    }

    /// <summary>
    /// Whether the project npm uses without --global, run from <paramref name="workingFolder"/>,
    /// is known to be the user's: npm takes the nearest folder up from there that holds a
    /// package.json or node_modules, else the working folder itself, and it must be inside
    /// <paramref name="profile"/>, reached through no link, and so must its node_modules, where
    /// packages go.
    /// </summary>
    internal static bool LocalProjectIsTheUsers(string workingFolder, string profile)
    {
        try
        {
            for (string? folder = Path.GetFullPath(workingFolder); folder is not null; folder = Path.GetDirectoryName(folder))
            {
                if (File.Exists(Path.Join(folder, "package.json")) || Directory.Exists(Path.Join(folder, "node_modules")))
                    return LocalCommandShape.IsProjectWithWorkspaceRootInFolder(folder, profile);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
            or IOException or UnauthorizedAccessException)
        {
            return false;
        }
        return LocalCommandShape.IsProjectWithWorkspaceRootInFolder(workingFolder, profile);
    }

    public NpmPkgOperationHelper(Npm manager)
        : base(manager) { }

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package,
        InstallOptions options,
        OperationType operation
    )
    {
        List<string> parameters = operation switch
        {
            OperationType.Install =>
            [
                Manager.Properties.InstallVerb,
                ResolveInstallSpec(package.Id, ResolveRequestedVersion(package, options)),
            ],
            OperationType.Update =>
            [
                Manager.Properties.UpdateVerb,
                ResolveInstallSpec(package.Id, package.NewVersionString),
            ],
            OperationType.Uninstall => [Manager.Properties.UninstallVerb, ResolveLocalName(package.Id)],
            _ => throw new InvalidDataException("Invalid package operation"),
        };

        // npm's configuration (npm_config_global, an npmrc) can turn global mode on: a local
        // operation says so, so that it runs where it was checked.
        parameters.Add(IsGlobal(package, options) is true ? "--global" : "--no-global");

        if (options.PreRelease)
            parameters.AddRange(["--include", "dev"]);

        IReadOnlyList<string> customParameters = operation switch
        {
            OperationType.Update => options.CustomParameters_Update,
            OperationType.Uninstall => options.CustomParameters_Uninstall,
            _ => options.CustomParameters_Install,
        };

        if (
            operation is not OperationType.Uninstall
            && SilencesWarnings(customParameters)
            && !customParameters.Any(p => p.StartsWith("--strict-allow-scripts", StringComparison.OrdinalIgnoreCase))
        )
            parameters.Add("--strict-allow-scripts");

        parameters.AddRange(customParameters);

        return parameters;
    }

    private static bool? IsGlobal(IPackage package, InstallOptions? options) =>
        package.OverridenOptions.Scope is { } scope ? scope == PackageScope.Global
        : options is null ? null
        : options.InstallationScope == PackageScope.Global;

    private static bool SilencesWarnings(IReadOnlyList<string> customParameters)
    {
        for (int i = 0; i < customParameters.Count; i++)
        {
            string parameter = customParameters[i];
            if (parameter is "-s" or "--silent")
                return true;

            string? level = null;
            if (parameter.StartsWith("--loglevel=", StringComparison.OrdinalIgnoreCase))
                level = parameter["--loglevel=".Length..];
            else if (parameter.Equals("--loglevel", StringComparison.OrdinalIgnoreCase) && i + 1 < customParameters.Count)
                level = customParameters[i + 1];

            if (level is not null && (level.Equals("silent", StringComparison.OrdinalIgnoreCase) || level.Equals("error", StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        return false;
    }

    /// <summary>
    /// npm-aliased dependencies (package.json entries like "eslint-v9": "npm:eslint@^9.x")
    /// are reported by `npm outdated --json` / `npm list --json` with a package id shaped
    /// like "eslint-v9:eslint@^9.x" -- the local alias name, a literal colon, then the raw
    /// alias target specifier (see Npm.ParseAvailableUpdatesOutput / ParseInstalledPackagesOutput,
    /// which pass that id straight through as package.Id). Real npm package names can never
    /// contain a colon, so its presence in package.Id unambiguously identifies an alias.
    /// </summary>
    private static bool TryParseAlias(string id, out string localName, out string targetName)
    {
        int colonIndex = id.IndexOf(':');
        if (colonIndex <= 0)
        {
            localName = id;
            targetName = "";
            return false;
        }

        localName = id[..colonIndex];
        string targetSpec = id[(colonIndex + 1)..];
        int atIndex = targetSpec.LastIndexOf('@');
        targetName = atIndex > 0 ? targetSpec[..atIndex] : targetSpec;
        return true;
    }

    private static string ResolveLocalName(string id) =>
        TryParseAlias(id, out string localName, out _) ? localName : id;

    /// <summary>
    /// Builds the npm install/update specifier for a package, preserving alias syntax
    /// ("localName@npm:targetName@version") for aliased dependencies instead of treating
    /// package.Id as a literal, directly-installable package name.
    /// </summary>
    /// <summary>
    /// The version to install: the requested one, or the package's own when it has a real version.
    /// An unpinned imported package has none, and npm then installs the latest.
    /// </summary>
    private static string ResolveRequestedVersion(IPackage package, InstallOptions options) =>
        options.Version.Length > 0 ? options.Version
        : package.HasConcreteVersion ? package.VersionString
        : "";

    // A version is appended only when there is one; npm installs the latest when none is given.
    // A version that is present but unusable is refused rather than dropped, so a request for a
    // specific version never quietly turns into a request for the latest. A dist-tag such as
    // "next" or "beta" is a usable version and is passed through.
    private string ResolveInstallSpec(string id, string version)
    {
        if (version.Length > 0 && !CoreTools.IsValidPackageVersion(version))
            throw new InvalidOperationException(
                $"Refusing to build an {Manager.Name} command line for package version \"{version}\": it is not a valid package version."
            );

        bool aliased = TryParseAlias(id, out string localName, out string targetName);
        string suffix = version.Length > 0 ? $"@{version}" : "";

        return aliased ? $"{localName}@npm:{targetName}{suffix}" : $"{id}{suffix}";
    }

    internal static Func<string> LocalProjectSearchStart = () =>
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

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
        if (returnCode != 0)
            return OperationVeredict.Failure;

        return BlockedScriptsOf(package, operation, processOutput, options) is null
            ? OperationVeredict.Success
            : OperationVeredict.Failure;
    }

    public override string? GetFailureExplanation(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode,
        InstallOptions? options = null
    )
    {
        if (returnCode != 0 || BlockedScriptsOf(package, operation, processOutput, options) is not { } blocked)
            return null;

        return blocked.Count > 0
            ? CoreTools.Translate(
                "npm installed {0}, but did not run the install scripts of {1}, so it may not work. Allow them with the npm command shown in the output, then install {0} again.",
                package.Name,
                string.Join(", ", blocked.Select(p => p.Name).Distinct())
            )
            : CoreTools.Translate(
                "npm installed {0}, but did not run some of its install scripts, so it may not work. Allow them with the npm command shown in the output, then install {0} again.",
                package.Name
            );
    }

    public override bool FailedOperationChangedPackage(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode,
        InstallOptions? options = null
    ) => returnCode == 0 && BlockedScriptsOf(package, operation, processOutput, options) is not null;

    private static IReadOnlyList<BlockedInstallScript>? BlockedScriptsOf(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        InstallOptions? options
    )
    {
        if (operation is OperationType.Uninstall)
            return null;

        if (NpmBlockedInstallScripts.Read(processOutput) is not { } report)
            return null;

        if (report.Packages.Count == 0 || IsGlobal(package, options) is not false)
            return report.Packages;

        var closure = NpmBlockedInstallScripts.DependencyClosure(
            NpmBlockedInstallScripts.FindLocalProjectRoot(LocalProjectSearchStart()),
            ResolveLocalName(package.Id)
        );
        if (closure is null)
            return report.Packages;

        var affecting = report
            .Packages.Where(p =>
                closure.Contains(p) || (p.Version.Length == 0 && closure.Any(c => c.Name == p.Name))
            )
            .ToList();
        return affecting.Count > 0 ? affecting : null;
    }
}
