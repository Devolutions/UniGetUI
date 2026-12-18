using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Managers.VcpkgManager;

internal sealed class VcpkgPkgOperationHelper : BasePkgOperationHelper
{
    public VcpkgPkgOperationHelper(Vcpkg manager)
        : base(manager) { }

    // Every verb changes the vcpkg root, which the Agent knows only as the current user's: user
    // scope, the only one it runs vcpkg at. A root outside the user's profile (C:\vcpkg, for one),
    // reached through a link, whose installed folder is a link, or that is not found, may be shared
    // with every user: it is asked about at every scope.
    public override LocalCommandShape? DescribeLocalCommand(
        IPackage package,
        InstallOptions options,
        OperationType operation)
    {
        var (found, root) = FindRoot();
        bool usersRoot = found && RootIsTheUsers(root, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        return new LocalCommandShape
        {
            Scope = usersRoot ? PackageScope.User : null,
            PassesNoScope = !usersRoot,
        };
    }

    /// <summary>Finds the vcpkg root the commands change; tests replace it.</summary>
    internal static Func<Tuple<bool, string>> FindRoot { get; set; } = Vcpkg.GetVcpkgRoot;

    /// <summary>Whether a vcpkg root, and the installed folder its packages go to, are inside <paramref name="profile"/>, reached through no link.</summary>
    internal static bool RootIsTheUsers(string root, string profile) =>
        LocalCommandShape.IsInFolder(root, profile)
        && LocalCommandShape.IsInFolder(Path.Join(root, "installed"), profile);

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package,
        InstallOptions options,
        OperationType operation
    )
    {
        List<string> parameters = operation switch
        {
            OperationType.Install => [Manager.Properties.InstallVerb, package.Id],
            OperationType.Update => [Manager.Properties.UpdateVerb, package.Id, "--no-dry-run"],
            OperationType.Uninstall => [Manager.Properties.UninstallVerb, package.Id, "--recurse"],
            _ => throw new InvalidDataException("Invalid package operation"),
        };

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
        return returnCode == 0 ? OperationVeredict.Success : OperationVeredict.Failure;
    }
}
