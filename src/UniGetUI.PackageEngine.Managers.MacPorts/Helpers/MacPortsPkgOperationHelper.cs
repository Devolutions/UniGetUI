using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Managers.MacPortsManager;

internal sealed class MacPortsPkgOperationHelper : BasePkgOperationHelper
{
    public MacPortsPkgOperationHelper(MacPorts manager)
        : base(manager) { }

    // MacPorts installs into a root-owned prefix (/opt/local), so every change runs through sudo.
    public override void ApplyElevationRequirements(
        IPackage package,
        InstallOptions options,
        OperationType operation)
        => package.OverridenOptions.RunAsAdministrator = true;

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package,
        InstallOptions options,
        OperationType operation)
    {
        // GetParameters passes a copy of the options for updates, so this goes on the package.
        ApplyElevationRequirements(package, options, operation);

        // An upgrade leaves the old version installed but inactive: -u removes it (this port only),
        // and "<port> and installed" uninstalls every version, which a bare name refuses to do.
        List<string> parameters = operation switch
        {
            OperationType.Install => ["-N", Manager.Properties.InstallVerb, package.Id],
            OperationType.Update => ["-N", "-u", Manager.Properties.UpdateVerb, package.Id],
            OperationType.Uninstall => ["-N", Manager.Properties.UninstallVerb, package.Id, "and", "installed"],
            _ => throw new InvalidDataException("Invalid package operation"),
        };

        parameters.AddRange(
            operation switch
            {
                OperationType.Update => options.CustomParameters_Update,
                OperationType.Uninstall => options.CustomParameters_Uninstall,
                _ => options.CustomParameters_Install,
            });

        return parameters;
    }

    protected override OperationVeredict _getOperationResult(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode)
    {
        return returnCode == 0 ? OperationVeredict.Success : OperationVeredict.Failure;
    }
}
