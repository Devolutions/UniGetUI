namespace UniGetUI.PackageEngine.Structs;

/// <summary>
/// Whether the manager's own installer code (a managed operation helper) ran anything elevated
/// during the package operation run that the calling code belongs to. Held per asynchronous flow,
/// like <see cref="OperationRoute"/>, so two operations never see each other's evidence; code
/// running outside a run reports to nothing.
/// </summary>
public static class ManagedRunElevation
{
    private static readonly AsyncLocal<ManagedRunEvidence?> _current = new();

    /// <summary>
    /// Starts collecting evidence for the managed run continuing in the calling flow, and
    /// returns what <see cref="ReportStarted"/> and <see cref="ReportElevated"/> set.
    /// </summary>
    public static ManagedRunEvidence Begin()
    {
        var evidence = new ManagedRunEvidence();
        _current.Value = evidence;
        return evidence;
    }

    /// <summary>Records that the current run started its installer or uninstaller, whatever it then returned.</summary>
    public static void ReportStarted() => _current.Value?.Started = true;

    /// <summary>Records that the current run started something elevated, which it therefore started.</summary>
    public static void ReportElevated()
    {
        if (_current.Value is { } evidence)
        {
            evidence.Started = true;
            evidence.Elevated = true;
        }
    }
}

/// <summary>What a managed run reported: whether it started anything, and whether elevated.</summary>
public sealed class ManagedRunEvidence
{
    public bool Started { get; set; }

    public bool Elevated { get; set; }
}
