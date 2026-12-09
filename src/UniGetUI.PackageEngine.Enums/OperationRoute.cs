using System.Runtime.CompilerServices;

namespace UniGetUI.PackageEngine.Structs;

/// <summary>
/// The route of the package operation run that the calling code belongs to: true through the
/// Devolutions Agent, false in this process, null outside a run or while it is not decided
/// (callers then follow the setting). It is held per asynchronous flow, not per package, so
/// two operations on the same package never see each other's route, and code running outside
/// a run (such as the install options dialog) never sees a finished run's route.
/// </summary>
public static class OperationRoute
{
    private static readonly AsyncLocal<StrongBox<bool?>?> _current = new();

    public static bool? ThroughAgent => _current.Value?.Value;

    /// <summary>Whether <paramref name="route"/> is the route of the calling flow.</summary>
    public static bool IsCurrent(StrongBox<bool?> route) => ReferenceEquals(_current.Value, route);

    /// <summary>
    /// Starts an undecided route for the run continuing in the calling flow. Call it from a
    /// synchronous method: a value set inside an async method does not reach its caller.
    /// </summary>
    public static StrongBox<bool?> Begin()
    {
        var route = new StrongBox<bool?>();
        _current.Value = route;
        return route;
    }
}
