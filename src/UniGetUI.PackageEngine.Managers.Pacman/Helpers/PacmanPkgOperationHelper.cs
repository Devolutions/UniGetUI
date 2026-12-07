using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Classes.Packages.Classes;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Managers.PacmanManager;

internal sealed class PacmanPkgOperationHelper : BasePkgOperationHelper
{
    public PacmanPkgOperationHelper(Pacman manager)
        : base(manager) { }

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package,
        InstallOptions options,
        OperationType operation)
    {
        // pacman always requires root — force elevation via InstallOptions (reference type, persists)
        options.RunAsAdministrator = true;

        List<string> parameters =
        [
            operation switch
            {
                OperationType.Install   => Manager.Properties.InstallVerb,
                OperationType.Update    => Manager.Properties.UpdateVerb,
                OperationType.Uninstall => Manager.Properties.UninstallVerb,
                _ => throw new InvalidDataException("Invalid package operation"),
            },
            "--noconfirm",
            package.Id,
        ];

        if (operation is OperationType.Update)
        {
            parameters.Add("--needed");
            IReadOnlyList<string> heldBack = HeldBackPackages(Manager.Properties.Name, package.Id);
            if (heldBack.Count > 0)
                parameters.AddRange(["--ignore", string.Join(',', heldBack)]);
        }

        parameters.AddRange(
            operation switch
            {
                OperationType.Update => options.CustomParameters_Update,
                OperationType.Uninstall => options.CustomParameters_Uninstall,
                _ => options.CustomParameters_Install,
            });

        return parameters;
    }

    internal static IReadOnlyList<string> HeldBackPackages(string managerName, string updatedPackageId)
    {
        string prefix = $"{managerName.ToLowerInvariant()}\\";
        List<string> heldBack = [];
        foreach (var (ignoredId, ignoredVersion) in IgnoredUpdatesDatabase.GetDatabase())
        {
            if (!ignoredId.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            string packageId = ignoredId[prefix.Length..];
            if (packageId == updatedPackageId || !CoreTools.IsOptionSafeIdentifier(packageId) || packageId.Contains(','))
                continue;

            if (!ignoredVersion.StartsWith('<') || IgnoredUpdatesDatabase.HasUpdatesIgnored(ignoredId))
                heldBack.Add(packageId);
        }

        heldBack.Sort(StringComparer.Ordinal);
        return heldBack;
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
