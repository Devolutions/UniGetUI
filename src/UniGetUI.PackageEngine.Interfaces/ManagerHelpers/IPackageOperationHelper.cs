using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Interfaces.ManagerProviders
{
    /// <summary>
    /// Handled the process of installing and uninstalling packages
    /// </summary>
    public interface IPackageOperationHelper
    {
        /// <summary>
        /// Returns the list of arguments that need to be passed to the Package Manager executable so
        /// that the requested operation is performed over the given package, with its corresponding
        /// installation options.
        /// </summary>
        public IReadOnlyList<string> GetParameters(
            IPackage package,
            InstallOptions options,
            OperationType operation
        );

        /// <summary>
        /// Like <see cref="GetParameters"/>, but for a command line that has to stand on its own
        /// rather than be launched by UniGetUI: the install-options preview, the manual-install
        /// action and the exported install script. Managers whose normal launch path relies on a
        /// wrapper for part of the operation put that part back into the parameters here.
        /// </summary>
        public IReadOnlyList<string> GetStandaloneParameters(
            IPackage package,
            InstallOptions options,
            OperationType operation
        );

        /// <summary>
        /// Returns the veredict of the given package operation, given the package, the operation type,
        /// the corresponding output and the return code.
        /// </summary>
        public OperationVeredict GetResult(
            IPackage package,
            OperationType operation,
            IReadOnlyList<string> processOutput,
            int returnCode,
            InstallOptions? options = null
        );

        /// <summary>
        /// Applies manager-specific elevation requirements for the given operation, e.g. by
        /// setting <c>package.OverridenOptions.RunAsAdministrator</c> when the package's
        /// installer is known to require elevation. Called before the operation runs, on
        /// both the local execution path and the agent-broker path, so that elevation is
        /// requested consistently regardless of how the operation is executed.
        /// </summary>
        public void ApplyElevationRequirements(
            IPackage package,
            InstallOptions options,
            OperationType operation
        );

        public bool AppliesElevationRequirementsWhenQueued => false;

        public void ApplyOperationOverrides(
            IPackage package,
            InstallOptions options,
            OperationType operation
        );

        public string? GetFailureExplanation(
            IPackage package,
            OperationType operation,
            IReadOnlyList<string> processOutput,
            int returnCode,
            InstallOptions? options = null
        );

        public bool FailedOperationChangedPackage(
            IPackage package,
            OperationType operation,
            IReadOnlyList<string> processOutput,
            int returnCode,
            InstallOptions? options = null
        );

        public OperationStallPolicy? GetStallPolicy(IPackage package, OperationType operation) => null;

        public string? GetReinstallRefusal(IPackage package, InstallOptions options);

        public bool UpdateWasRefusedByPublisher(IReadOnlyList<string> processOutput, int returnCode);

        /// <summary>
        /// Lets the dialog ask the manager's helper for the installed and downloadable Python
        /// interpreters when the manager capability SupportsCustomPythonInterpreters is set.
        /// Managers that do not offer the choice return an empty list.
        /// </summary>
        public IReadOnlyList<PythonInterpreterChoice> ListPythonInterpreters();

        /// <summary>
        /// Returns the Python interpreter options this manager used the last time it installed
        /// or upgraded the package, or null when it keeps no record. The install-options dialog
        /// starts from these when the saved options do not choose an interpreter, so saving
        /// without touching the Python section keeps the interpreter the tool runs on.
        /// </summary>
        public PythonInterpreterOptions? GetLastUsedPythonOptions(IPackage package) => null;

        /// <summary>
        /// What the command this helper builds would select that differs from the package and
        /// options as they stand: the identifier, version and scope it passes, and arguments it
        /// adds on its own. A policy check of an operation that runs here is asked about this
        /// command rather than about the package. Null when the command selects nothing else.
        /// </summary>
        public LocalCommandShape? DescribeLocalCommand(
            IPackage package,
            InstallOptions options,
            OperationType operation
        ) => null;

        /// <summary>
        /// The scope of the copy the operation's command acted on, which the operation history
        /// records so that a revert acts on that copy. The package's own scope unless the command
        /// passes another one.
        /// </summary>
        public string? OperatedScope(IPackage package, InstallOptions options, OperationType operation) =>
            package.OverridenOptions.Scope;

        /// <summary>
        /// <paramref name="customParameters"/> without the arguments that choose a scope, for a
        /// command that must act at a scope chosen elsewhere: a history revert, at the scope it
        /// recorded. Unchanged for a manager whose custom arguments the command does not read a
        /// scope from.
        /// </summary>
        public IReadOnlyList<string> WithoutScopeArguments(IReadOnlyList<string> customParameters) =>
            customParameters;

        /// <summary>
        /// Called once the Devolutions Agent accepted an attempt, whose command is not built here:
        /// keeps what the attempt's result needs, as building the command does for an attempt run
        /// here (WinGet's installer trust). Never called for a request that was only evaluated.
        /// </summary>
        public void PrepareAgentAttempt(IPackage package, InstallOptions options, OperationType operation) { }
    }

    /// <summary>What a locally built command selects; see <see cref="IPackageOperationHelper.DescribeLocalCommand"/>.</summary>
    public sealed record LocalCommandShape
    {
        /// <summary>The identifier the command selects, when it is not the package's.</summary>
        public string? PackageId { get; init; }

        /// <summary>The version the command pins, when the helper picks one itself.</summary>
        public string? Version { get; init; }

        /// <summary>The scope the command passes (a <see cref="PackageScope"/> value), when it passes one.</summary>
        public string? Scope { get; init; }

        /// <summary>
        /// The folder the command passes as its install location, when the request it is asked
        /// about names none: an uninstall's .NET tool path or Cargo root.
        /// </summary>
        public string? InstallLocation { get; init; }

        /// <summary>Whether the command passes neither a scope nor an architecture.</summary>
        public bool DropsArchitectureAndScope { get; init; }

        /// <summary>Whether the command passes no scope, leaving the package manager to choose one.</summary>
        public bool PassesNoScope { get; init; }

        /// <summary>Whether the command passes no architecture, leaving the package manager to choose one.</summary>
        public bool PassesNoArchitecture { get; init; }

        /// <summary>
        /// The architectures the package manager may pick when the command passes none, as
        /// <see cref="Architecture"/> values or "neutral". Null for x86, x64 and arm64.
        /// </summary>
        public IReadOnlyList<string>? ArchitecturesItMayPick { get; init; }

        /// <summary>
        /// The sources the command may take the package from, when it may take it from any
        /// configured one rather than the one the package names: the policy is then asked about
        /// each of them. Lists them from the package manager's own configuration, which can take
        /// a while, so it is called only when the policy is asked, off the UI thread, and again
        /// for every attempt, so that a source added since is asked about too. It throws when
        /// that configuration cannot be read, rather than leaving a source out, and stops, with
        /// any process it started, once the token is cancelled (the listing took too long).
        /// </summary>
        public Func<CancellationToken, IReadOnlyList<LocalCommandSource>>? AnySourceOf { get; init; }

        /// <summary>Arguments the command adds on its own, beyond the custom ones in the options.</summary>
        public IReadOnlyList<string> AddedArguments { get; init; } = [];

        /// <summary>
        /// Whether <paramref name="path"/> is known to be in the current user's profile folder:
        /// inside it, and reached through no link (symbolic link or junction), the profile folder
        /// itself included, since a link can lead to a folder every user shares.
        /// </summary>
        public static bool IsInUserProfile(string path) =>
            IsInFolder(path, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        /// <summary>
        /// Whether <paramref name="path"/> is inside <paramref name="folder"/> and reached through
        /// no link, <paramref name="folder"/> and every folder above it included: a profile reached
        /// through a junction (C:\Profiles) may lead to a folder every user shares. Components that
        /// do not exist yet hold no link.
        /// A path with a parent-directory component is not known to be: normalizing it would drop
        /// the link before it (<c>profile/link/..</c>), which the program given the path follows.
        /// Nor is a relative one: the package manager resolves it against its own working folder,
        /// not this process's.
        /// </summary>
        public static bool IsInFolder(string path, string folder)
        {
            if (folder.Length == 0 || path.Length == 0 || HasParentComponent(path) || !Path.IsPathFullyQualified(path))
                return false;
            try
            {
                string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
                StringComparison comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                if (!full.Equals(root, comparison)
                    && !full.StartsWith(root + Path.DirectorySeparatorChar, comparison)
                    && !full.StartsWith(root + Path.AltDirectorySeparatorChar, comparison))
                    return false;

                for (string? current = full; current is not null; current = Path.GetDirectoryName(current))
                {
                    if (IsLink(current))
                        return false;
                }
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                or PathTooLongException or IOException or UnauthorizedAccessException)
            {
                // A path that cannot be read is not known to be the user's.
                return false;
            }
        }

        /// <summary>
        /// Whether a Node project folder and the node_modules folder its packages go to are both
        /// inside <paramref name="folder"/>, reached through no link: node_modules may be a link
        /// to a folder every user shares.
        /// </summary>
        public static bool IsProjectInFolder(string project, string folder) =>
            IsInFolder(project, folder) && IsInFolder(Path.Join(project, "node_modules"), folder);

        /// <summary>
        /// Whether a Node project and every workspace root above it that npm or Bun may write to
        /// instead (its lockfile and package store) are inside <paramref name="folder"/>, reached
        /// through no link. A package.json above the project that declares workspaces, or that
        /// cannot be read, is taken for such a root.
        /// </summary>
        public static bool IsProjectWithWorkspaceRootInFolder(string project, string folder)
        {
            if (!IsProjectInFolder(project, folder))
                return false;
            try
            {
                for (string? parent = Path.GetDirectoryName(Path.GetFullPath(project)); parent is not null; parent = Path.GetDirectoryName(parent))
                {
                    string manifest = Path.Join(parent, "package.json");
                    if (File.Exists(manifest) && DeclaresWorkspaces(manifest) && !IsProjectInFolder(parent, folder))
                        return false;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
                or IOException or UnauthorizedAccessException)
            {
                return false;
            }
            return true;
        }

        // Read as JSON, so that an escaped property name counts; one that cannot be read, or is
        // not an object, is taken for a workspace root.
        private static bool DeclaresWorkspaces(string manifest)
        {
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(
                    File.ReadAllText(manifest),
                    new System.Text.Json.JsonDocumentOptions
                    {
                        CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                        AllowTrailingCommas = true,
                    });
                return document.RootElement.ValueKind is not System.Text.Json.JsonValueKind.Object
                    || document.RootElement.TryGetProperty("workspaces", out _);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                return true;
            }
        }

        private static bool HasParentComponent(string path) =>
            path.Split(['/', '\\']).Any(component => component == "..");

        private static bool IsLink(string path)
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return false;
            }
            // Cloud placeholders (OneDrive) are reparse points too, but no link.
            return (attributes & FileAttributes.ReparsePoint) != 0
                && new DirectoryInfo(path).LinkTarget is not null;
        }
    }

    /// <summary>A source a package manager's command may take a package from, as its configuration names it.</summary>
    public readonly record struct LocalCommandSource(string Name, string? Url);
}
