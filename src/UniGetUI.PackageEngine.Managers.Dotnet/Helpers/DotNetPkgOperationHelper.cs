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
    // Every verb passes --global, the machine scope here, unless a local tool or a tool path is
    // asked for: the scope is the command's, not only the one saved.
    public override LocalCommandShape? DescribeLocalCommand(
        IPackage package,
        InstallOptions options,
        OperationType operation) =>
        operation is OperationType.Uninstall
            ? new LocalCommandShape { Scope = CommandScope(package, options) }
            : new LocalCommandShape
            {
                AnySourceOf = token => ListSources(Manager, token),
                PassesNoArchitecture = ArchArgument(options.Architecture) is null,
                Scope = CommandScope(package, options),
            };

    /// <summary>The scope the command passes: machine for --global, user for a local tool, none for a tool path.</summary>
    private static string? CommandScope(IPackage package, InstallOptions options)
    {
        if (options.CustomInstallLocation != "")
            return null;
        return PassesGlobal(package, options) ? PackageScope.Machine : PackageScope.User;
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
