using UniGetUI.PackageEngine.Interfaces;

namespace UniGetUI.PackageEngine.PackageLoader
{
    /// <summary>Why a manager's listing did not complete in a load.</summary>
    public enum ManagerScanFailure
    {
        Failed,
        TimedOut,
    }

    /// <summary>
    /// The packages a full load held when it finished, the UTC time it finished, and the managers
    /// whose listing completed without a reported failure in that load. <paramref name="StartGeneration"/>
    /// is the loader's <c>LoadGeneration</c> the load started with, so a caller that read a smaller
    /// generation knows this load started after it.
    /// </summary>
    /// <param name="FailedManagers">
    /// The managers whose listing ran and failed in that load, and how. A manager in neither this
    /// map nor <paramref name="SucceededManagers"/> was not listed, for example because it was not ready.
    /// </param>
    /// <param name="DistinguishesReportedScopes">
    /// Whether the load kept installations that differ only by reported scope as separate packages.
    /// </param>
    public sealed record CompletedPackageScan(
        IReadOnlyList<IPackage> Packages,
        DateTime CompletedUtc,
        IReadOnlySet<IPackageManager> SucceededManagers,
        long StartGeneration = 0,
        IReadOnlyDictionary<IPackageManager, ManagerScanFailure>? FailedManagers = null,
        bool DistinguishesReportedScopes = true
    );
}
