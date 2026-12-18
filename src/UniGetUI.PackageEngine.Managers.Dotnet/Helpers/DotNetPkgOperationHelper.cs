using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Serializable;
using Architecture = UniGetUI.PackageEngine.Enums.Architecture;

namespace UniGetUI.PackageEngine.Managers.DotNetManager;

internal sealed class DotNetPkgOperationHelper : BasePkgOperationHelper
{
    public DotNetPkgOperationHelper(DotNet manager)
        : base(manager) { }

    // dotnet tool install and update read every enabled feed of the NuGet configuration: the
    // policy is asked about each configured source. Without --arch, dotnet picks the host's.
    // Every verb runs for the current user: --global installs into the tools folder of the
    // user's .NET home (DOTNET_CLI_HOME, else the profile), and a local tool goes into the tool
    // manifest dotnet finds from its working folder, the profile, up. A tool path, global tools
    // folder or manifest not known to be the user's (outside the profile, or reached through a
    // link) may be shared with every user, and is asked about at every scope. User scope is the
    // only one the Agent runs .NET tools at, whatever is saved.
    public override LocalCommandShape? DescribeLocalCommand(
        IPackage package,
        InstallOptions options,
        OperationType operation)
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        bool sharedToolPath = options.CustomInstallLocation.Length > 0
            ? !LocalCommandShape.IsInUserProfile(options.CustomInstallLocation)
            : PassesGlobal(package, options)
                ? !LocalCommandShape.IsInFolder(GlobalToolsFolder(profile, GetEnvironmentVariable), profile)
                : !LocalManifestCheck(profile, profile);
        return operation is OperationType.Uninstall
            ? new LocalCommandShape
            {
                Scope = sharedToolPath ? null : PackageScope.User,
                PassesNoScope = sharedToolPath,
                InstallLocation = options.CustomInstallLocation.Length > 0 ? options.CustomInstallLocation : null,
            }
            : new LocalCommandShape
            {
                AnySourceOf = token => ListSources(Manager, token),
                PassesNoArchitecture = ArchArgument(options.Architecture) is null,
                Scope = sharedToolPath ? null : PackageScope.User,
                PassesNoScope = sharedToolPath,
            };
    }

    /// <summary>Reads the environment; tests replace it.</summary>
    internal static Func<string, string?> GetEnvironmentVariable { get; set; } = Environment.GetEnvironmentVariable;

    /// <summary>The folder `dotnet tool install --global` installs into: .dotnet/tools under DOTNET_CLI_HOME, else the profile.</summary>
    internal static string GlobalToolsFolder(string profile, Func<string, string?> getEnvironmentVariable)
    {
        string? home = getEnvironmentVariable("DOTNET_CLI_HOME");
        return Path.Join(string.IsNullOrWhiteSpace(home) ? profile : home, ".dotnet", "tools");
    }

    /// <summary>Checks the local tool manifest (<see cref="LocalManifestIsTheUsers"/>); tests replace it.</summary>
    internal static Func<string, string, bool> LocalManifestCheck { get; set; } = LocalManifestIsTheUsers;

    /// <summary>
    /// Whether every tool manifest a local tool command run from <paramref name="workingFolder"/>
    /// may use is known to be the user's: dotnet looks for dotnet-tools.json, or
    /// .config/dotnet-tools.json, from there up, and goes on past one that does not list the tool
    /// (an update or an uninstall) until a manifest marked <c>"isRoot": true</c>; with none, an
    /// install creates one there. Each must be inside <paramref name="profile"/>, reached through
    /// no link, or the command is not known to change only the user's tools.
    /// </summary>
    internal static bool LocalManifestIsTheUsers(string workingFolder, string profile)
    {
        bool found = false;
        try
        {
            for (string? folder = Path.GetFullPath(workingFolder); folder is not null; folder = Path.GetDirectoryName(folder))
            {
                bool root = false;
                foreach (string manifest in (string[])[Path.Join(folder, "dotnet-tools.json"), Path.Join(folder, ".config", "dotnet-tools.json")])
                {
                    if (!File.Exists(manifest))
                        continue;
                    found = true;
                    if (!LocalCommandShape.IsInFolder(manifest, profile))
                        return false;
                    root |= IsRootManifest(manifest);
                }
                if (root)
                    return true;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
            or IOException or UnauthorizedAccessException)
        {
            return false;
        }
        // With none, an install creates one in the working folder, at either place: neither may
        // be reached through a link, such as a .config folder that is a junction to a shared one.
        return found
            || (LocalCommandShape.IsInFolder(workingFolder, profile)
                && LocalCommandShape.IsInFolder(Path.Join(workingFolder, "dotnet-tools.json"), profile)
                && LocalCommandShape.IsInFolder(Path.Join(workingFolder, ".config", "dotnet-tools.json"), profile));
    }

    /// <summary>Whether a tool manifest stops dotnet from looking further up. One that cannot be read does not.</summary>
    private static bool IsRootManifest(string manifest)
    {
        try
        {
            using var stream = File.OpenRead(manifest);
            using var document = System.Text.Json.JsonDocument.Parse(stream, new System.Text.Json.JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
            });
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && document.RootElement.TryGetProperty("isRoot", out var isRoot)
                && isRoot.ValueKind == System.Text.Json.JsonValueKind.True;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool PassesGlobal(IPackage package, InstallOptions options)
    {
        string? requestedScope =
            package.OverridenOptions.Scope
            ?? (options.InstallationScope.Length > 0 ? options.InstallationScope : null);
        return options.CustomInstallLocation == "" && requestedScope != PackageScope.Local;
    }

    private static string? ArchArgument(string? architecture) => architecture switch
    {
        Architecture.x86 or Architecture.x64 or Architecture.arm32 or Architecture.arm64 => architecture,
        _ => null,
    };

    /// <summary>Lists the enabled feeds of the NuGet configuration; tests replace it.</summary>
    internal static Func<IPackageManager, CancellationToken, IReadOnlyList<LocalCommandSource>> ListSources { get; set; } =
        (manager, token) => ((DotNetSourceHelper)manager.SourcesHelper).ListConfiguredSources(token);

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
            package.Id,
        ];

        bool usesCustomToolPath = options.CustomInstallLocation != "";
        if (usesCustomToolPath)
            parameters.AddRange(["--tool-path", CoreTools.EscapeCommandLineArgument(options.CustomInstallLocation)]);

        if (PassesGlobal(package, options))
            parameters.Add("--global");

        if (operation is OperationType.Install or OperationType.Update)
        {
            if (ArchArgument(options.Architecture) is { } architecture)
                parameters.AddRange(["--arch", architecture]);
        }

        if (operation is OperationType.Install or OperationType.Update)
        {
            if (options.Version != "")
            {
                parameters.AddRange(
                    ["--version", CoreTools.EscapeCommandLineArgument(options.Version)]
                );
            }
        }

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
    )
    {
        if (returnCode is not 0 && package.OverridenOptions.Scope is not PackageScope.Global)
        {
            package.OverridenOptions.Scope = PackageScope.Global;
            return OperationVeredict.AutoRetry;
        }

        return returnCode is 0 ? OperationVeredict.Success : OperationVeredict.Failure;
    }
}
