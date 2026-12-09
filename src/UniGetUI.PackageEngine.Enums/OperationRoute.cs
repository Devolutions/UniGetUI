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

    private static readonly AsyncLocal<StrongBox<bool>?> _heldToAgentPolicy = new();

    /// <summary>
    /// Whether the run runs here while delegation to the Agent is on, so that what its command
    /// selects must be what the Agent's policy was asked about. Managers then bind what they
    /// would otherwise leave to the package manager, such as the repository.
    /// </summary>
    public static bool HeldToAgentPolicy => _heldToAgentPolicy.Value?.Value ?? false;

    /// <summary>Starts, not held, the policy hold of the run continuing in the calling flow; call it from a synchronous method.</summary>
    public static StrongBox<bool> BeginPolicyHold()
    {
        var held = new StrongBox<bool>();
        _heldToAgentPolicy.Value = held;
        return held;
    }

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
