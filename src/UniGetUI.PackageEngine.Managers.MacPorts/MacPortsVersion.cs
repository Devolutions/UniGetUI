// Vercmp below is ported from MacPorts' src/pextlib1.0/vercomp.c (macports-base v2.12.7):
//
// Copyright (c) 2002 - 2003 Apple Inc.
// Copyright (c) 2004 Landon Fuller <landonf@macports.org>
// All rights reserved.
//
// Redistribution and use in source and binary forms, with or without
// modification, are permitted provided that the following conditions
// are met:
// 1. Redistributions of source code must retain the above copyright
//    notice, this list of conditions and the following disclaimer.
// 2. Redistributions in binary form must reproduce the above copyright
//    notice, this list of conditions and the following disclaimer in the
//    documentation and/or other materials provided with the distribution.
// 3. Neither the name of Apple Inc. nor the names of its
//    contributors may be used to endorse or promote products derived from
//    this software without specific prior written permission.
//
// THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
// AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
// IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE
// ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR CONTRIBUTORS BE
// LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR
// CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF
// SUBSTITUTE GOODS OR SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS
// INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN
// CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE)
// ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE
// POSSIBILITY OF SUCH DAMAGE.

namespace UniGetUI.PackageEngine.Managers.MacPortsManager;

/// <summary>
/// Orders versions the way <c>port outdated</c> does: the epoch, then <c>vercmp</c> (pextlib1.0/vercomp.c)
/// on the version, then the numeric revision after the last underscore (<c>1.2.3_1</c>).
/// </summary>
public static class MacPortsVersion
{
    // MacPortsOutput marks a port outdated only for its platform or C++ stdlib ("2.0_0+rebuild"),
    // which ranks just above the same version without it.
    internal const string RebuildSuffix = "+rebuild";

    public static int Compare(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal))
            return 0;

        bool rebuildA = a.EndsWith(RebuildSuffix, StringComparison.Ordinal);
        bool rebuildB = b.EndsWith(RebuildSuffix, StringComparison.Ordinal);
        if (rebuildA || rebuildB)
        {
            int baseResult = Compare(rebuildA ? a[..^RebuildSuffix.Length] : a, rebuildB ? b[..^RebuildSuffix.Length] : b);
            return baseResult != 0 ? baseResult : rebuildA.CompareTo(rebuildB);
        }

        var (epochA, compoundA) = SplitEpoch(a);
        var (epochB, compoundB) = SplitEpoch(b);
        if (epochA != epochB)
            return epochA.CompareTo(epochB);

        var (versionA, revisionA) = Split(compoundA);
        var (versionB, revisionB) = Split(compoundB);
        int result = Vercmp(versionA, versionB);
        return result != 0 ? result : revisionA.CompareTo(revisionB);
    }

    // An epoch outranks the version; MacPortsOutput writes it as "1:1.5_0" when port outdated names one.
    private static (long Epoch, string Compound) SplitEpoch(string version)
    {
        int separator = version.IndexOf(':');
        if (separator > 0 && version[..separator].All(char.IsAsciiDigit) && long.TryParse(version[..separator], out long epoch))
            return (epoch, version[(separator + 1)..]);

        return (0, version);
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
