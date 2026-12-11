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
                // package.Id was already refused by BasePkgOperationHelper if it reads as an
                // option; only the update target, which is not the id, needs its own check.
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
        if (new StoreCommandResult(processOutput, "", returnCode, TimedOut: false).Succeeded)
            return MicrosoftStoreOutput.EvaluateOperationOutput(operation, processOutput, returnCode);

        if (
            operation is OperationType.Update
            && _store.ConfirmSelfUpdateAfterTermination(package, processOutput, returnCode)
        )
        {
            return OperationVeredict.Success;
        }

        return OperationVeredict.Failure;
    }

    public override string? GetFailureExplanation(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode,
        InstallOptions? options = null
    )
    {
        if (operation is not OperationType.Install)
            return null;

        // The Store's own wording, kept translatable: store.exe prints it in English only.
        if (MicrosoftStoreOutput.MentionsPurchaseRequired(processOutput))
        {
            return CoreTools.Translate(
                "You don't own this product. You can purchase it from the Microsoft Store app."
            );
        }

        // store.exe does not always say why a paid app failed to install, and it has no way to
        // ask whether the user owns it, so a failed paid install names the likely cause.
        if (_store.TryGetSearchMetadata(package, out StoreSearchItem? item) && item?.PaidLabel is not null)
        {
            return CoreTools.Translate(
                "{0} is a paid app. If you have not bought it, buy it in the Microsoft Store app, then install it again",
                package.Name
            );
        }

        return null;
    }

    internal static TimeSpan StallTimeout = TimeSpan.FromMinutes(5);

    public override OperationStallPolicy? GetStallPolicy(IPackage package, OperationType operation) =>
        operation is OperationType.Uninstall
            ? null
            : new OperationStallPolicy(
                StallTimeout,
                MicrosoftStoreOutput.IsWaitingStageLine,
                CoreTools.Translate(
                    "Microsoft Store made no progress with {package} for {minutes} minutes and may be waiting for you. Open the Microsoft Store app and finish it from its Library page",
                    new Dictionary<string, object?>
                    {
                        { "package", package.Name },
                        { "minutes", (int)Math.Ceiling(StallTimeout.TotalMinutes) },
                    }
                )
            );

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

        return await Task.Run(() => _store.UninstallPackage(package, log, cancellationToken), cancellationToken);
    }

    internal static string FormatTarget(string value) =>
        value.IndexOfAny([' ', '\t', '"']) >= 0
            ? CoreTools.EscapeCommandLineArgument(value)
            : value;
}
