using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Managers.MicrosoftStoreManager;

internal sealed class MicrosoftStorePkgOperationHelper : BasePkgOperationHelper, IManagedPackageOperationHelper
{
    private readonly MicrosoftStore _store;

    public MicrosoftStorePkgOperationHelper(MicrosoftStore manager)
        : base(manager)
    {
        _store = manager;
    }

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package,
        InstallOptions options,
        OperationType operation
    )
    {
        List<string> parameters;

        switch (operation)
        {
            case OperationType.Install:
                parameters = [Manager.Properties.InstallVerb, FormatTarget(package.Id)];
                parameters.AddRange(options.CustomParameters_Install);
                break;

            case OperationType.Update:
                string target = _store.GetUpdateTarget(package);
                if (!CoreTools.IsOptionSafeIdentifier(target, quotedByTheSink: true))
                {
                    throw new InvalidOperationException(
                        $"Refusing to build a {Manager.Name} command line for the update target \"{target}\": it would be read as a command-line option."
                    );
                }

                parameters = [Manager.Properties.UpdateVerb, FormatTarget(target), "--apply"];
                parameters.AddRange(options.CustomParameters_Update);
                break;

            case OperationType.Uninstall:
                // Never run: TryPerformAsync performs uninstalls in-process. These parameters only
                // describe the operation while it waits in the queue.
                parameters = [Manager.Properties.UninstallVerb, FormatTarget(package.Id)];
                break;

            default:
                throw new InvalidDataException("Invalid package operation");
        }

        return parameters;
    }

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package,
        InstallOptions options,
        OperationType operation,
        bool standalone
    ) =>
        standalone && operation is OperationType.Uninstall
            ? throw new InvalidOperationException(
                "Microsoft Store CLI (store.exe) has no uninstall command: UniGetUI removes the app's MSIX package itself."
            )
            : _getOperationParameters(package, options, operation);

    protected override OperationVeredict _getOperationResult(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode
    )
    {
        return new StoreCommandResult(processOutput, "", returnCode, TimedOut: false).Succeeded
            ? MicrosoftStoreOutput.EvaluateOperationOutput(operation, processOutput, returnCode)
            : OperationVeredict.Failure;
    }

    public async Task<OperationVeredict?> TryPerformAsync(
        IPackage package,
        InstallOptions options,
        OperationType operation,
        Action<string> log,
        Action<OperationProgress> progress,
        CancellationToken cancellationToken
    )
    {
        // Installs and updates run store.exe as an ordinary operation process.
        if (operation is not OperationType.Uninstall)
            return null;

        return await Task.Run(() => _store.UninstallPackage(package, log), CancellationToken.None);
    }

    internal static string FormatTarget(string value) =>
        value.IndexOfAny([' ', '\t', '"']) >= 0
            ? CoreTools.EscapeCommandLineArgument(value)
            : value;
}
