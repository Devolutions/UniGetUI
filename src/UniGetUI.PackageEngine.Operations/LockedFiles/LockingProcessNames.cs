using UniGetUI.Core.Tools;

namespace UniGetUI.PackageEngine.Operations.LockedFiles;

public static class LockingProcessNames
{
    internal const int MaxNamesListed = 4;
    private const string Bullet = "• ";

    public static IReadOnlyList<string> Distinct(IEnumerable<LockingProcess> processes)
        => processes
            .Select(process => process.DisplayName)
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public static string Join(IEnumerable<LockingProcess> processes)
        => string.Join(", ", Distinct(processes));

    public static string BulletList(IEnumerable<LockingProcess> processes)
    {
        var names = Distinct(processes);
        var lines = names.Count <= MaxNamesListed
            ? names.Select(name => Bullet + name).ToList()
            : names.Take(MaxNamesListed - 1).Select(name => Bullet + name).ToList();

        if (names.Count > MaxNamesListed)
            lines.Add(Bullet + CoreTools.Translate("{0} more", names.Count - (MaxNamesListed - 1)));

        return string.Join("\n", lines);
    }
}
