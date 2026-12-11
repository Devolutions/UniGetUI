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

    private static readonly AsyncLocal<bool> _probing = new();

    /// <summary>
    /// Whether the calling code builds a command only to see what it would need or select, not to
    /// run it: helpers then leave the state they keep for the attempt that runs alone, since an
    /// attempt of another operation on the package may be waiting for it.
    /// </summary>
    public static bool Probing => _probing.Value;

    /// <summary>Marks the calling flow as probing until the result is disposed; call it from a synchronous method.</summary>
    public static ProbeScope BeginProbe()
    {
        bool before = _probing.Value;
        _probing.Value = true;
        return new ProbeScope(before);
    }

    /// <summary>Ends a probe started by <see cref="BeginProbe"/>.</summary>
    public readonly struct ProbeScope(bool before) : IDisposable
    {
        public void Dispose() => _probing.Value = before;
    }

    /// <summary>
    /// Makes the calling flow see <paramref name="throughAgent"/> as its route until the result is
    /// disposed, then the route it had: for code that builds another operation's command, or this
    /// one's as another route would, in the flow of the run it belongs to. Call it from a
    /// synchronous method.
    /// </summary>
    public static RouteScope Use(bool? throughAgent)
    {
        StrongBox<bool?>? before = _current.Value;
        _current.Value = new StrongBox<bool?>(throughAgent);
        return new RouteScope(before);
    }

    /// <summary>Gives the calling flow back the route it had before <see cref="Use"/>.</summary>
    public readonly struct RouteScope(StrongBox<bool?>? before) : IDisposable
    {
        public void Dispose() => _current.Value = before;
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
