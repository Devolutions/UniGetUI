namespace UniGetUI.PackageEngine.Structs;

/// <summary>
/// Gives the calling asynchronous flow its own copy of one package's overrides: while it is in
/// place, that package's <c>OverridenOptions</c> reads and writes the copy, in this flow and the
/// flows it starts, and every other flow keeps seeing the package's own. A probe that only looks
/// at what building a command would change (the badge's) runs under it, so it needs no lock that
/// others wait for, and leaves nothing behind however long it takes.
/// </summary>
public static class IsolatedOverrides
{
    private sealed class Scope(object package, OverridenInstallationOptions value)
    {
        public readonly object Package = package;
        public OverridenInstallationOptions Value = value;
    }

    private sealed class Restore(Scope? previous) : IDisposable
    {
        public void Dispose() => _current.Value = previous;
    }

    private static readonly AsyncLocal<Scope?> _current = new();

    /// <summary>Starts using <paramref name="copy"/> as <paramref name="package"/>'s overrides in the calling flow.</summary>
    public static IDisposable Begin(object package, OverridenInstallationOptions copy)
    {
        Scope? previous = _current.Value;
        _current.Value = new Scope(package, copy);
        return new Restore(previous);
    }

    /// <summary>The overrides <paramref name="package"/> uses in the calling flow: its isolated copy, if any, else <paramref name="shared"/>.</summary>
    public static ref OverridenInstallationOptions Resolve(object package, ref OverridenInstallationOptions shared)
    {
        Scope? scope = _current.Value;
        if (scope is not null && ReferenceEquals(scope.Package, package))
            return ref scope.Value;
        return ref shared;
    }
}
