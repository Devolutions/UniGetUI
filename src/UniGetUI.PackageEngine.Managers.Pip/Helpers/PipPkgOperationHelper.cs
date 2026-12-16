using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Managers.PipManager;

internal sealed class PipPkgOperationHelper : BasePkgOperationHelper
{
    public PipPkgOperationHelper(Pip manager)
        : base(manager) { }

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

            if (
                package.OverridenOptions.Scope == PackageScope.User
                || (
                    package.OverridenOptions.Scope is null
                    && options.InstallationScope == PackageScope.User
                )
            )
                parameters.Add("--user");
        }

        if (package.OverridenOptions.Pip_BreakSystemPackages)
            parameters.Add("--break-system-packages");

        // #5935 — the recovery pip itself hints at for a corrupted install: a
        // dist-info without a RECORD file makes every uninstall (and hence every
        // update) fail with uninstall-no-record-file until --ignore-installed
        // reinstalls the package over the broken record. `pip uninstall` has no
        // such flag, so it is only ever added to install/update operations.
        if (operation is not OperationType.Uninstall && package.OverridenOptions.Pip_IgnoreInstalled)
            parameters.Add("--ignore-installed");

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

        // #5935 — two pip processes racing on the same package (possible before
        // #5489 made pip operations sequential) can leave a `*.dist-info` folder
        // without a RECORD file. Every later update then aborts while pip tries
        // to uninstall that broken record. Retry once with --ignore-installed,
        // the recovery pip prints in its own hint for this failure; if the flag
        // is already set the failure is something else and must surface.
        if (
            operation is not OperationType.Uninstall
            && !package.OverridenOptions.Pip_IgnoreInstalled
            && output_string.Contains("no RECORD file was found", StringComparison.OrdinalIgnoreCase)
        )
        {
            package.OverridenOptions.Pip_IgnoreInstalled = true;
            return OperationVeredict.AutoRetry;
        }

        return OperationVeredict.Failure;
    }
}
