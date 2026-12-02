namespace UniGetUI.PackageEngine.Managers.MacPortsManager;

/// <summary>
/// Orders versions the way <c>port outdated</c> does: <c>vercmp</c> (pextlib1.0/vercomp.c) on the
/// version, then the numeric revision after the last underscore (<c>1.2.3_1</c>).
/// </summary>
public static class MacPortsVersion
{
    public static int Compare(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal))
            return 0;

        var (versionA, revisionA) = Split(a);
        var (versionB, revisionB) = Split(b);
        int result = Vercmp(versionA, versionB);
        return result != 0 ? result : revisionA.CompareTo(revisionB);
    }

    private static (string Version, long Revision) Split(string compound)
    {
        int separator = compound.LastIndexOf('_');
        if (
            separator > 0
            && separator < compound.Length - 1
            && compound[(separator + 1)..].All(char.IsAsciiDigit)
            && long.TryParse(compound[(separator + 1)..], out long revision)
        )
            return (compound[..separator], revision);

        return (compound, 0);
    }

    // A line-by-line port, including its quirks: a trailing letter ranks above nothing (1.0a > 1.0).
    internal static int Vercmp(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal))
            return 0;

        char A(int i) => i < a.Length ? a[i] : '\0';
        char B(int i) => i < b.Length ? b[i] : '\0';

        int ptrA = 0, ptrB = 0;
        while (A(ptrA) != '\0' && B(ptrB) != '\0')
        {
            while (A(ptrA) != '\0' && !char.IsAsciiLetterOrDigit(A(ptrA)))
                ptrA++;
            while (B(ptrB) != '\0' && !char.IsAsciiLetterOrDigit(B(ptrB)))
                ptrB++;

            int endA = ptrA, endB = ptrB;

            if (!char.IsAsciiDigit(B(ptrB)) && char.IsAsciiDigit(A(ptrA)))
                return 1;

            if ((char.IsAsciiDigit(A(ptrA)) && char.IsAsciiLetter(B(ptrB)))
                || (char.IsAsciiLetter(A(ptrA)) && char.IsAsciiDigit(B(ptrB))))
                return -1;

            if (char.IsAsciiLetter(A(ptrA)))
            {
                while (A(endA) != '\0' && char.IsAsciiLetter(A(endA)))
                    endA++;
                while (B(endB) != '\0' && char.IsAsciiLetter(B(endB)))
                    endB++;
            }
            else
            {
                int countA = 0, countB = 0;
                while (A(endA) != '\0' && char.IsAsciiDigit(A(endA)))
                {
                    countA++;
                    endA++;
                }
                while (B(endB) != '\0' && char.IsAsciiDigit(B(endB)))
                {
                    countB++;
                    endB++;
                }

                while (ptrA != endA && A(ptrA) == '0')
                {
                    ptrA++;
                    countA--;
                }
                while (ptrB != endB && B(ptrB) == '0')
                {
                    ptrB++;
                    countB--;
                }

                if (countA != countB)
                    return countA > countB ? 1 : -1;
            }

            while (ptrA != endA && ptrB != endB && A(ptrA) == B(ptrB))
            {
                ptrA++;
                ptrB++;
            }
            if (ptrA != endA && ptrB != endB)
                return A(ptrA) < B(ptrB) ? -1 : 1;

            ptrA = endA;
            ptrB = endB;
        }

        if (A(ptrA) == '\0' && B(ptrB) == '\0')
            return 0;

        return A(ptrA) != '\0' ? 1 : -1;
    }
}
