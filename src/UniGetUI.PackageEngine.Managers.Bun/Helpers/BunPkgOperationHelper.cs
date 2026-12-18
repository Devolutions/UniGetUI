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
    // may be shared with every user: it is asked about at every scope. So is a local project
    // (without --global, around the profile) that is not the user's, or whose node_modules is not.
    public override LocalCommandShape? DescribeLocalCommand(
        IPackage package,
        InstallOptions options,
        OperationType operation) =>
        DescribeLocalCommand(package, options, operation, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>The command as it runs for the user whose profile is <paramref name="profile"/>.</summary>
    internal LocalCommandShape DescribeLocalCommand(
        IPackage package,
        InstallOptions options,
        OperationType operation,
        string profile)
    {
        string version = operation switch
        {
            OperationType.Install => ResolveRequestedVersion(package, options),
            OperationType.Update => package.NewVersionString,
            _ => "",
        };
        bool global = (package.OverridenOptions.Scope ?? options.InstallationScope) is not PackageScope.Local;
        bool shared = global
            ? !GlobalDirIsTheUsers(profile, [ActiveGlobalConfigFile(profile, Environment.GetEnvironmentVariable)])
            : !LocalProjectIsTheUsers(profile, profile);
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
    /// Whether the project Bun uses without --global, run from <paramref name="workingFolder"/>,
    /// is known to be the user's: Bun takes the nearest folder up from there that holds a
    /// package.json, else the working folder itself, and it and its node_modules must be inside
    /// <paramref name="profile"/>, reached through no link.
    /// </summary>
    internal static bool LocalProjectIsTheUsers(string workingFolder, string profile)
    {
        try
        {
            for (string? folder = Path.GetFullPath(workingFolder); folder is not null; folder = Path.GetDirectoryName(folder))
            {
                if (File.Exists(Path.Join(folder, "package.json")))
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

    /// <summary>
    /// Whether every global folder Bun may use is known to be the user's, inside
    /// <paramref name="profile"/>: the package folder and its node_modules, where packages go, the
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
        if (!LocalCommandShape.IsProjectInFolder(Bun.GetGlobalPackagesDirectory(profile, getEnvironmentVariable), profile)
            || !LocalCommandShape.IsInFolder(Bun.GetGlobalBinDirectory(profile, getEnvironmentVariable), profile))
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

            // A Unicode escape can spell either key, or a parent folder in a value, where the
            // patterns below do not see it: a file that holds one is not read.
            if (HasUnicodeEscape(text))
                return false;

            // A mention in a comment or in a string that is a value sets nothing.
            if (TomlKeysOnly(text) is not var (withoutComments, keysOnly))
                return false;

            // Every mention of either key must be one read with its value: anything else (a
            // multi-line string) leaves the folder unknown.
            var read = new HashSet<int>();
            foreach (Match setting in GlobalDirSetting().Matches(withoutComments))
            {
                if (keysOnly[setting.Groups["key"].Index] != withoutComments[setting.Groups["key"].Index])
                    continue;
                read.Add(setting.Groups["key"].Index);
                string? value = setting.Groups["basic"].Success
                    ? DecodeBasicString(setting.Groups["basic"].Value)
                    : setting.Groups["literal"].Success ? setting.Groups["literal"].Value : null;
                if (value is { Length: > 1 } && value[0] == '~' && value[1] is '/' or '\\')
                    value = Path.Join(profile, value[2..]);
                // globalDir holds packages in its node_modules; globalBinDir holds links itself.
                if (value is null || !Path.IsPathFullyQualified(value)
                    || !(setting.Groups["key"].Value.Contains("Bin", StringComparison.Ordinal)
                        ? LocalCommandShape.IsInFolder(value, profile)
                        : LocalCommandShape.IsProjectInFolder(value, profile)))
                    return false;
            }
            foreach (Match mention in GlobalDirMention().Matches(keysOnly))
            {
                if (!read.Contains(mention.Index))
                    return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Whether a TOML document holds a Unicode escape (backslash, then u or U) in a basic string,
    /// single-line or multi-line, quoted keys included. Literal strings and comments hold no
    /// escapes. A string left open counts as one, since what follows it cannot be read.
    /// </summary>
    internal static bool HasUnicodeEscape(string text)
    {
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '#')
            {
                int end = text.IndexOf('\n', i);
                i = end < 0 ? text.Length : end + 1;
            }
            else if (c == '\'')
            {
                string delimiter = string.CompareOrdinal(text, i, "'''", 0, 3) == 0 ? "'''" : "'";
                int end = text.IndexOf(delimiter, i + delimiter.Length, StringComparison.Ordinal);
                if (end < 0)
                    return true;
                i = end + delimiter.Length;
                // A multi-line string may end in one or two quotes of its own, right before its
                // closing delimiter: '''a'''' closes after its fourth quote.
                if (delimiter.Length == 3)
                    i = PastTrailingQuotes(text, i, '\'');
            }
            else if (c == '"')
            {
                bool multiLine = string.CompareOrdinal(text, i, "\"\"\"", 0, 3) == 0;
                i += multiLine ? 3 : 1;
                while (true)
                {
                    if (i >= text.Length || (!multiLine && text[i] == '\n'))
                        return true;
                    if (text[i] == '\\')
                    {
                        if (i + 1 < text.Length && text[i + 1] is 'u' or 'U')
                            return true;
                        i += 2;
                    }
                    else if (multiLine ? string.CompareOrdinal(text, i, "\"\"\"", 0, 3) == 0 : text[i] == '"')
                    {
                        i += multiLine ? 3 : 1;
                        if (multiLine)
                            i = PastTrailingQuotes(text, i, '"');
                        break;
                    }
                    else
                    {
                        i++;
                    }
                }
            }
            else
            {
                i++;
            }
        }
        return false;
    }

    /// <summary>
    /// A TOML document without its comments, and without its comments and the strings that are
    /// not keys, each character replaced by a space so that positions are kept. A string is a key
    /// when a '=' or '.' follows it, a '.' precedes it, or it is in a table header. Null when a
    /// string is left open.
    /// </summary>
    internal static (string WithoutComments, string KeysOnly)? TomlKeysOnly(string text)
    {
        char[] withoutComments = text.ToCharArray();
        char[] keysOnly = text.ToCharArray();
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '#')
            {
                int end = text.IndexOf('\n', i);
                end = end < 0 ? text.Length : end;
                Array.Fill(withoutComments, ' ', i, end - i);
                Array.Fill(keysOnly, ' ', i, end - i);
                i = end;
            }
            else if (c is '"' or '\'')
            {
                int end = TomlStringEnd(text, i);
                if (end < 0)
                    return null;
                if (!IsTomlKey(text, i, end))
                    Array.Fill(keysOnly, ' ', i, end - i);
                i = end;
            }
            else
            {
                i++;
            }
        }
        return (new string(withoutComments), new string(keysOnly));
    }

    // Where the string starting at start ends, past its closing delimiter, or -1 when it is left open.
    private static int TomlStringEnd(string text, int start)
    {
        char quote = text[start];
        string triple = new(quote, 3);
        bool multiLine = string.CompareOrdinal(text, start, triple, 0, 3) == 0;
        int i = start + (multiLine ? 3 : 1);
        while (i < text.Length)
        {
            if (!multiLine && text[i] == '\n')
                return -1;
            if (quote == '"' && text[i] == '\\')
            {
                i += 2;
                continue;
            }
            if (multiLine ? string.CompareOrdinal(text, i, triple, 0, 3) == 0 : text[i] == quote)
                return multiLine ? PastTrailingQuotes(text, i + 3, quote) : i + 1;
            i++;
        }
        return -1;
    }

    private static bool IsTomlKey(string text, int start, int end)
    {
        int after = end;
        while (after < text.Length && text[after] is ' ' or '\t')
            after++;
        if (after < text.Length && text[after] is '=' or '.')
            return true;
        int before = start - 1;
        while (before >= 0 && text[before] is ' ' or '\t')
            before--;
        if (before >= 0 && text[before] == '.')
            return true;
        // A table header: the line starts with '[' and holds no '=' before the string.
        int lineStart = text.LastIndexOf('\n', Math.Max(start - 1, 0)) + 1;
        string line = text[lineStart..start].TrimStart();
        return line.StartsWith('[') && !line.Contains('=');
    }

    // Up to two more quotes right after a multi-line string's closing delimiter are still its own.
    private static int PastTrailingQuotes(string text, int i, char quote)
    {
        for (int extra = 0; extra < 2 && i < text.Length && text[i] == quote; extra++)
            i++;
        return i;
    }

    /// <summary>
    /// The value of a single-line TOML basic string, its escapes decoded, or null for an escape
    /// this does not read (Unicode escapes are refused before).
    /// </summary>
    internal static string? DecodeBasicString(string escaped)
    {
        var decoded = new System.Text.StringBuilder(escaped.Length);
        for (int i = 0; i < escaped.Length; i++)
        {
            if (escaped[i] != '\\')
            {
                decoded.Append(escaped[i]);
                continue;
            }
            if (++i >= escaped.Length)
                return null;
            char? unescaped = escaped[i] switch
            {
                '\\' => '\\',
                '"' => '"',
                'b' => '\b',
                't' => '\t',
                'n' => '\n',
                'f' => '\f',
                'r' => '\r',
                _ => null,
            };
            if (unescaped is null)
                return null;
            decoded.Append(unescaped.Value);
        }
        return decoded.ToString();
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
