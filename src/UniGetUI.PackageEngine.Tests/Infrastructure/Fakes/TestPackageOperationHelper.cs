using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Tests.Infrastructure.Fakes;

public sealed class TestPackageOperationHelper(TestPackageManager manager)
    : BasePkgOperationHelper(manager)
{
    public Func<IPackage, InstallOptions, OperationType, IReadOnlyList<string>> ParametersFactory { get; set; } =
        static (_, _, _) => [];

    public Func<IPackage, OperationType, IReadOnlyList<string>, int, OperationVeredict> ResultFactory { get; set; } =
        static (_, _, _, returnCode) => returnCode == 0 ? OperationVeredict.Success : OperationVeredict.Failure;

    public Action<IPackage, InstallOptions, OperationType>? ElevationRequirementsAction { get; set; }

    public bool AppliesWhenQueued { get; set; }

    public override bool AppliesElevationRequirementsWhenQueued => AppliesWhenQueued;

    public override void ApplyElevationRequirements(
        IPackage package,
        InstallOptions options,
        OperationType operation
    )
    {
        ElevationRequirementsAction?.Invoke(package, options, operation);
    }

    public Action<IPackage, InstallOptions, OperationType>? OperationOverridesAction { get; set; }

    public Action<IPackage, InstallOptions, OperationType>? AgentAttemptAction { get; set; }

    public override void PrepareAgentAttempt(IPackage package, InstallOptions options, OperationType operation) =>
        AgentAttemptAction?.Invoke(package, options, operation);

    public override void ApplyOperationOverrides(
        IPackage package,
        InstallOptions options,
        OperationType operation
    )
    {
        OperationOverridesAction?.Invoke(package, options, operation);
    }

    public Func<IPackage, OperationType, IReadOnlyList<string>, int, string?> FailureExplanationFactory { get; set; } =
        static (_, _, _, _) => null;

    public override string? GetFailureExplanation(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode,
        InstallOptions? options = null
    ) => FailureExplanationFactory(package, operation, processOutput, returnCode);

    public Func<IPackage, OperationType, IReadOnlyList<string>, int, bool> FailureChangedPackageFactory { get; set; } =
        static (_, _, _, _) => false;

    public override bool FailedOperationChangedPackage(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode,
        InstallOptions? options = null
    ) => FailureChangedPackageFactory(package, operation, processOutput, returnCode);

    public Func<IPackage, OperationType, OperationStallPolicy?> StallPolicyFactory { get; set; } = (_, _) => null;

    public override OperationStallPolicy? GetStallPolicy(IPackage package, OperationType operation) =>
        StallPolicyFactory(package, operation);

    public Func<IPackage, InstallOptions, string?> ReinstallRefusalFactory { get; set; } =
        static (_, _) => null;

    public override string? GetReinstallRefusal(IPackage package, InstallOptions options) =>
        ReinstallRefusalFactory(package, options);

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package,
        InstallOptions options,
        OperationType operation
    )
    {
        return ParametersFactory(package, options, operation);
    }

    protected override OperationVeredict _getOperationResult(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode
    )
    {
        return ResultFactory(package, operation, processOutput, returnCode);
    }
}
