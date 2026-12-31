using System.Globalization;

namespace UniGetUI.PackageEngine.Managers.WingetManager;

/// <summary>
/// A port of WinGet's own <c>Version</c> (AppInstallerSharedLib/Versions.cpp in winget-cli), which decides
/// what <c>winget upgrade</c> offers.
/// </summary>
internal static class WinGetVersion
{
    private const string LessThanPrefix = "< ";
    private const string GreaterThanPrefix = "> ";

    private readonly record struct Part(ulong Number, string Suffix)
    {
        public bool IsEmpty => Number is 0 && Suffix.Length is 0;

        public int CompareTo(Part other)
        {
            if (Number != other.Number)
                return Number.CompareTo(other.Number);

            // A part with a suffix is older than the bare number: 1.2.3-beta < 1.2.3.
            if (Suffix.Length is 0 || other.Suffix.Length is 0)
                return (Suffix.Length is 0).CompareTo(other.Suffix.Length is 0);

            return string.CompareOrdinal(Suffix, other.Suffix);
        }
    }

    public static int Compare(string versionA, string versionB)
    {
        var (partsA, boundA) = Parse(versionA);
        var (partsB, boundB) = Parse(versionB);

        int comparison = Rank(partsA).CompareTo(Rank(partsB));
        for (int i = 0; comparison is 0 && i < Math.Max(partsA.Count, partsB.Count); i++)
            comparison = PartAt(partsA, i).CompareTo(PartAt(partsB, i));

        return Math.Sign(comparison is 0 ? boundA.CompareTo(boundB) : comparison);
    }

    // "Latest" is above and "Unknown" below every other version.
    private static int Rank(List<Part> parts) =>
        parts is [{ Number: 0, Suffix: var suffix }]
            ? suffix switch
            {
                "latest" => 1,
                "unknown" => -1,
                _ => 0,
            }
            : 0;

    private static Part PartAt(List<Part> parts, int index) =>
        index < parts.Count ? parts[index] : new Part(0, "");

    private static (List<Part> Parts, int Bound) Parse(string version)
    {
        // An installed version outside every range its manifests map is reported as "< X" or "> X".
        int bound = 0;
        version = version.Trim();
        if (version.StartsWith(LessThanPrefix, StringComparison.Ordinal))
            bound = -1;
        else if (version.StartsWith(GreaterThanPrefix, StringComparison.Ordinal))
            bound = 1;
        if (bound is not 0)
            version = version[LessThanPrefix.Length..];

        // Text in front of the first number is dropped: "v1.2" is 1.2.
        int firstDigit = version.AsSpan().IndexOfAnyInRange('0', '9');
        int firstDot = version.IndexOf('.');
        if (firstDigit >= 0 && (firstDot < 0 || firstDigit < firstDot))
            version = version[firstDigit..];

        List<Part> parts = [.. version.Split('.').Select(ParsePart)];
        while (parts.Count > 0 && parts[^1].IsEmpty)
            parts.RemoveAt(parts.Count - 1);

        return (parts, bound);
    }

    private static Part ParsePart(string text)
    {
        text = text.Trim();
        int length = text.AsSpan().IndexOfAnyExceptInRange('0', '9');
        ReadOnlySpan<char> digits = length < 0 ? text : text.AsSpan(0, length);

        ulong number = 0;
        if (!digits.IsEmpty && !ulong.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out number))
            return new Part(0, text.ToLowerInvariant());

        return new Part(number, text[digits.Length..].ToLowerInvariant());
    }
}
