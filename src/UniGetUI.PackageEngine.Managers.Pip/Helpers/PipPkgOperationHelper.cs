using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Managers.PipManager;

internal sealed class PipPkgOperationHelper : BasePkgOperationHelper
{
    // The retry after externally-managed-environment adds --break-system-packages. pip
    // uninstall takes no --user: it removes the copy it finds, whatever the saved scope. An
    // install or update without --user leaves the scope to pip, which falls back to the user
    // site when the system one cannot be written.
    public override LocalCommandShape? DescribeLocalCommand(
        IPackage package,
        InstallOptions options,
        OperationType operation)
    {
        bool passesNoScope = operation is OperationType.Uninstall || !PassesUser(package, options);
        if (!passesNoScope && !package.OverridenOptions.Pip_BreakSystemPackages)
            return null;
        return new LocalCommandShape
        {
            PassesNoScope = passesNoScope,
            AddedArguments = package.OverridenOptions.Pip_BreakSystemPackages ? ["--break-system-packages"] : [],
        };
    }

    public PipPkgOperationHelper(Pip manager)
        : base(manager) { }

    private static bool PassesUser(IPackage package, InstallOptions options) =>
        package.OverridenOptions.Scope == PackageScope.User
        || (package.OverridenOptions.Scope is null && options.InstallationScope == PackageScope.User);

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
        parameters.AddRange([
            options.Version.Any()
                ? CoreTools.EscapeCommandLineArgument($"{package.Id}=={options.Version}")
                : package.Id,
            "--no-input",
            "--no-color",
            "--no-cache",
        ]);

        if (operation is OperationType.Uninstall)
        {
            parameters.Add("--yes");
        }
        else
        {
            if (options.PreRelease)
                parameters.Add("--pre");

            if (PassesUser(package, options))
                parameters.Add("--user");
        }

        if (package.OverridenOptions.Pip_BreakSystemPackages)
            parameters.Add("--break-system-packages");

        parameters.Add(Pip.GetProxyArgument());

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
        if (returnCode == 0)
        {
            return OperationVeredict.Success;
        }

        string output_string = string.Join("\n", processOutput);

        if (output_string.Contains("externally-managed-environment"))
        {
            if (!package.OverridenOptions.Pip_BreakSystemPackages)
            {
                package.OverridenOptions.Pip_BreakSystemPackages = true;
                return OperationVeredict.AutoRetry;
            }

            if (
                operation is not OperationType.Update
                && package.OverridenOptions.Scope != PackageScope.User
            )
            {
                package.OverridenOptions.Scope = PackageScope.User;
                return OperationVeredict.AutoRetry;
            }
        }

        if (
            operation is not OperationType.Update
            && output_string.Contains("--user")
            && !output_string.Contains("[WinError 32]")
            && package.OverridenOptions.Scope != PackageScope.User
        )
        {
            package.OverridenOptions.Scope = PackageScope.User;
            return OperationVeredict.AutoRetry;
        }

        return OperationVeredict.Failure;
    }
}
