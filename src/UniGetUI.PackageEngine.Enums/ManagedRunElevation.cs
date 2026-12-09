using System.Runtime.CompilerServices;

namespace UniGetUI.PackageEngine.Structs;

/// <summary>
/// Whether the manager's own installer code (a managed operation helper) ran anything elevated
/// during the package operation run that the calling code belongs to. Held per asynchronous flow,
/// like <see cref="OperationRoute"/>, so two operations never see each other's evidence; code
/// running outside a run reports to nothing.
/// </summary>
public static class ManagedRunElevation
{
    private static readonly AsyncLocal<StrongBox<bool>?> _current = new();

    /// <summary>
    /// Starts collecting evidence for the managed run continuing in the calling flow, and
    /// returns the box that <see cref="ReportElevated"/> sets.
    /// </summary>
    public static StrongBox<bool> Begin()
    {
        var evidence = new StrongBox<bool>();
        _current.Value = evidence;
        return evidence;
    }

    /// <summary>Records that the current run started something elevated.</summary>
    public static void ReportElevated() => _current.Value?.Value = true;
}
