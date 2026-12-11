using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Serializable;
using Architecture = UniGetUI.PackageEngine.Enums.Architecture;

namespace UniGetUI.PackageEngine.Managers.ScoopManager;

internal sealed class ScoopPkgOperationHelper : BasePkgOperationHelper
{
    public ScoopPkgOperationHelper(Scoop manager)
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

        string spec = Scoop.GetPackageSpec(package);
        if (operation is OperationType.Install && options.Version.Length > 0)
            spec = Scoop.RequireSafePackageSpec($"{spec}@{options.Version}");
        parameters.Add(spec);

        if (operation is OperationType.Update && ((Scoop)Manager).IsPinnedInstall(package))
            parameters.Add("--force");

        if (
            package.OverridenOptions.Scope == PackageScope.Global
            || (
                package.OverridenOptions.Scope is null
                && options.InstallationScope == PackageScope.Global
            )
        )
        {
            // Scoop requires admin rights to install global packages
            package.OverridenOptions.RunAsAdministrator = true;
            parameters.Add("--global");
        }

        parameters.AddRange(
            operation switch
            {
                OperationType.Update => options.CustomParameters_Update,
                OperationType.Uninstall => options.CustomParameters_Uninstall,
                _ => options.CustomParameters_Install,
            }
        );

        if (operation is OperationType.Uninstall)
        {
            if (options.RemoveDataOnUninstall)
                parameters.Add("--purge");
        }
        else
        {
            if (options.SkipHashCheck)
                parameters.Add("--skip-hash-check");
        }

        if (operation is OperationType.Install)
        {
            parameters.AddRange(
                options.Architecture switch
                {
                    Architecture.x64 => ["--arch", "64bit"],
                    Architecture.x86 => ["--arch", "32bit"],
                    Architecture.arm64 => ["--arch", "arm64"],
                    _ => [],
                }
            );
        }

        return parameters;
    }

    protected override OperationVeredict _getOperationResult(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode
    )
    {
        string output_string = string.Join("\n", processOutput);
        if (
            package.OverridenOptions.Scope != PackageScope.Global
            && output_string.Contains("Try again with the --global (or -g) flag instead")
        )
        {
            package.OverridenOptions.Scope = PackageScope.Global;
            package.OverridenOptions.RunAsAdministrator = true;
            return OperationVeredict.AutoRetry;
        }

        if (
            package.OverridenOptions.RunAsAdministrator != true
            && (
                output_string.Contains("requires admin rights")
                || output_string.Contains("requires administrator rights")
                || output_string.Contains("you need admin rights to install global apps")
            )
        )
        {
            package.OverridenOptions.RunAsAdministrator = true;
            return OperationVeredict.AutoRetry;
        }

        // Scoop can't resolve shims through the fresh 'current' junction in some contexts; an elevated (trusted) junction fixes it, so retry as admin unless elevation is disabled. See #4892
        if (
            package.OverridenOptions.RunAsAdministrator != true
            && returnCode is not 0
            && !Settings.Get(Settings.K.ProhibitElevation)
            && output_string.Contains("Can't shim")
        )
        {
            package.OverridenOptions.RunAsAdministrator = true;
            return OperationVeredict.AutoRetry;
        }

        if (returnCode is not 0)
            return OperationVeredict.Failure;

        if (operation is not OperationType.Uninstall && InstalledPastEveryError(processOutput, package.Id))
            return OperationVeredict.Success;

        if (output_string.Contains("ERROR"))
            return OperationVeredict.Failure;

        return OperationVeredict.Success;
    }

    private static bool InstalledPastEveryError(IReadOnlyList<string> processOutput, string packageId)
    {
        if (!processOutput.Any(line => ReportsInstalled(line, packageId)))
            return false;

        for (int i = 0; i < processOutput.Count; i++)
        {
            if (!processOutput[i].Contains("ERROR"))
                continue;

            string? app = FirstQuotedName(processOutput[i]);
            if (app is null)
                continue;

            if (!processOutput.Skip(i + 1).Any(line => ReportsInstalled(line, app)))
                return false;
        }

        return true;
    }

    private static string? FirstQuotedName(string line)
    {
        int start = line.IndexOf('\'');
        if (start < 0)
            return null;

        int end = line.IndexOf('\'', start + 1);
        return end > start + 1 ? line[(start + 1)..end] : null;
    }

    private static bool ReportsInstalled(string line, string appName)
    {
        string trimmed = line.Trim();
        return trimmed.StartsWith($"'{appName}' (", StringComparison.OrdinalIgnoreCase)
            && trimmed.EndsWith(") was installed successfully!", StringComparison.Ordinal);
    }
}
