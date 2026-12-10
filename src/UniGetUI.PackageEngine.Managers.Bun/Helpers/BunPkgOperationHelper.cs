using System.Text.RegularExpressions;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Managers.BunManager;

internal sealed partial class BunPkgOperationHelper : BasePkgOperationHelper
{
    // An install pins the requested or listed version, an update the listed new one. Bun runs
    // for the current user whether or not it passes --global: user scope, the only one the Agent
    // runs Bun at. A global package or executable folder outside the user's profile
    // (BUN_INSTALL_GLOBAL_DIR, BUN_INSTALL_BIN, BUN_INSTALL, or the global bunfig.toml's globalDir
    // and globalBinDir), reached through a link, or named in a bunfig.toml that cannot be read,
    // may be shared with every user: it is asked about at every scope.
    public override LocalCommandShape? DescribeLocalCommand(
        IPackage package,
        InstallOptions options,
        OperationType operation)
    {
        string version = operation switch
        {
            OperationType.Install => ResolveRequestedVersion(package, options),
            OperationType.Update => package.NewVersionString,
            _ => "",
        };
        bool global = (package.OverridenOptions.Scope ?? options.InstallationScope) is not PackageScope.Local;
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        bool shared = global && !GlobalDirIsTheUsers(profile, [ActiveGlobalConfigFile(profile, Environment.GetEnvironmentVariable)]);
        return new LocalCommandShape
        {
            Version = version.Length > 0 ? version : null,
            Scope = shared ? null : PackageScope.User,
            PassesNoScope = shared,
        };
    }

    /// <summary>
    /// The global bunfig.toml Bun reads globalDir and globalBinDir from: the one in
    /// XDG_CONFIG_HOME when that is a full path, instead of the one in the profile. A project's
    /// bunfig.toml does not set them.
    /// </summary>
    internal static string ActiveGlobalConfigFile(string profile, Func<string, string?> getEnvironmentVariable) =>
        getEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } xdg && Path.IsPathFullyQualified(xdg)
            ? Path.Join(xdg, ".bunfig.toml")
            : Path.Join(profile, ".bunfig.toml");

    /// <summary>
    /// Whether every global folder Bun may use is known to be the user's: the package and the
    /// executable folders its environment names, and each globalDir and globalBinDir its
    /// configuration files set. A setting whose value cannot be read (not a quoted string, or
    /// written in a way this does not read), which is not a full path, or a file that cannot be
    /// read, is not.
    /// </summary>
    internal static bool GlobalDirIsTheUsers(
        string profile,
        IEnumerable<string> configFiles,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        getEnvironmentVariable ??= Environment.GetEnvironmentVariable;
        if (!LocalCommandShape.IsInUserProfile(Bun.GetGlobalPackagesDirectory(profile, getEnvironmentVariable))
            || !LocalCommandShape.IsInUserProfile(Bun.GetGlobalBinDirectory(profile, getEnvironmentVariable)))
            return false;

        foreach (string file in configFiles)
        {
            string text;
            try
            {
                if (!File.Exists(file))
                    continue;
                text = File.ReadAllText(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }

            // Every mention of either key must be one read with its value: anything else (a
            // quoted key with an escape, a multi-line string) leaves the folder unknown.
            var read = new HashSet<int>();
            foreach (Match setting in GlobalDirSetting().Matches(text))
            {
                read.Add(setting.Groups["key"].Index);
                string? value = setting.Groups["basic"].Success
                    ? setting.Groups["basic"].Value.Replace("\\\\", "\\").Replace("\\\"", "\"")
                    : setting.Groups["literal"].Success ? setting.Groups["literal"].Value : null;
                if (value is { Length: > 1 } && value[0] == '~' && value[1] is '/' or '\\')
                    value = Path.Join(profile, value[2..]);
                if (value is null || !Path.IsPathFullyQualified(value) || !LocalCommandShape.IsInUserProfile(value))
                    return false;
            }
            foreach (Match mention in GlobalDirMention().Matches(text))
            {
                if (!read.Contains(mention.Index))
                    return false;
            }
        }
        return true;
    }

    // install.globalDir and install.globalBinDir, bare or quoted, as a key under [install], a
    // dotted key or an inline table. A value that is not a quoted string leaves both groups empty.
    [GeneratedRegex("""(?<quote>["']?)(?<key>globalDir|globalBinDir)\k<quote>\s*=\s*(?:"(?<basic>(?:[^"\\]|\\.)*)"|'(?<literal>[^']*)')?""")]
    private static partial Regex GlobalDirSetting();

    [GeneratedRegex("globalDir|globalBinDir")]
    private static partial Regex GlobalDirMention();

    public BunPkgOperationHelper(Bun manager) : base(manager) { }

    protected override IReadOnlyList<string> _getOperationParameters(IPackage package,
        InstallOptions options, OperationType operation)
    {
        // Bun is called directly (not through PowerShell), so we do NOT use quotes.
        // Quotes would be passed literally to bun.exe, which doesn't understand them.
        // Unlike Npm which goes through PowerShell on Windows, Bun always executes directly.

        List<string> parameters = operation switch
        {
            OperationType.Install =>
            [
                Manager.Properties.InstallVerb,
                BuildSpec(package.Id, ResolveRequestedVersion(package, options)),
            ],
            OperationType.Update =>
            [
                Manager.Properties.UpdateVerb,
                BuildSpec(package.Id, package.NewVersionString),
            ],
            OperationType.Uninstall => [Manager.Properties.UninstallVerb, RequireInertId(package.Id)],
            _ => throw new InvalidDataException("Invalid package operation")
        };

        string effectiveScope = package.OverridenOptions.Scope ?? options.InstallationScope;
        if (effectiveScope is not PackageScope.Local)
            parameters.Add("--global");

        parameters.AddRange(operation switch
        {
            OperationType.Update => options.CustomParameters_Update,
            OperationType.Uninstall => options.CustomParameters_Uninstall,
            _ => options.CustomParameters_Install,
        });

        return parameters;
    }

    private static string RequireInertId(string id)
    {
        if (!CoreTools.IsCommandLineInertValue(id))
            throw new InvalidOperationException(
                $"Refusing to build a Bun command line for the package identifier \"{id}\": it contains characters that would split it into separate arguments."
            );

        return id;
    }

    /// <summary>
    /// The version to install: the requested one, or the package's own when it has a real version.
    /// An unpinned imported package has none, and bun then installs the latest.
    /// </summary>
    private static string ResolveRequestedVersion(IPackage package, InstallOptions options) =>
        options.Version.Length > 0 ? options.Version
        : package.HasConcreteVersion ? package.VersionString
        : "";

    // A version is appended only when there is one; bun installs the latest when none is given.
    // A version that is present but unusable is refused rather than dropped, so a request for a
    // specific version never quietly turns into a request for the latest.
    private static string BuildSpec(string id, string version)
    {
        if (version.Length > 0 && !CoreTools.IsValidPackageVersion(version))
            throw new InvalidOperationException(
                $"Refusing to build a Bun command line for package version \"{version}\": it is not a valid package version."
            );

        string spec = version.Length > 0 ? $"{id}@{version}" : id;

        if (!CoreTools.IsCommandLineInertValue(spec))
            throw new InvalidOperationException(
                $"Refusing to build a Bun command line for the package specifier \"{spec}\": it contains characters that would split it into separate arguments."
            );

        return spec;
    }

    protected override OperationVeredict _getOperationResult(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode)
    {
        if (returnCode != 0)
            return OperationVeredict.Failure;

        return BlockedPostinstalls(operation, processOutput) ? OperationVeredict.Failure : OperationVeredict.Success;
    }

    public override string? GetFailureExplanation(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode,
        InstallOptions? options = null
    )
    {
        if (returnCode != 0 || !BlockedPostinstalls(operation, processOutput))
            return null;

        return CoreTools.Translate(
            "Bun installed {0}, but blocked some of its postinstall scripts, so it may not work. List them with the bun pm command shown in the output, trust them, then install {0} again.",
            package.Name
        );
    }

    public override bool FailedOperationChangedPackage(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode,
        InstallOptions? options = null
    ) => returnCode == 0 && BlockedPostinstalls(operation, processOutput);

    [GeneratedRegex(@"^Blocked \d+ postinstalls?\b", RegexOptions.IgnoreCase)]
    private static partial Regex BlockedPostinstallsPattern();

    private static bool BlockedPostinstalls(OperationType operation, IReadOnlyList<string> processOutput) =>
        operation is not OperationType.Uninstall
        && processOutput.Any(line => BlockedPostinstallsPattern().IsMatch(line.Trim()));
}
