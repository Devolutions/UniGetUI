using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Interfaces.ManagerProviders;

/// <summary>An optional local execution path; null selects the ordinary manager process.</summary>
public interface IManagedPackageOperationHelper
{
    Task<OperationVeredict?> TryPerformAsync(
        IPackage package,
        InstallOptions options,
        OperationType operation,
        Action<string> log,
        Action<OperationProgress> progress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Whether the managed path starts anything elevated for this operation (an installer it
    /// launches through runas), from what it already knows; null when it cannot tell. Only the
    /// operation's badge reads it, before the run.
    /// </summary>
    bool? StartsElevated(IPackage package, InstallOptions options, OperationType operation) => null;
}
