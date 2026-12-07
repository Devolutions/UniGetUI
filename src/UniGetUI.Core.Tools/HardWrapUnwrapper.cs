using System.Text.RegularExpressions;

namespace UniGetUI.Core.Tools;

public static partial class HardWrapUnwrapper
{
    private const int MinWrapWidth = 40;
    private const int MaxWrapWidth = 140;

    [GeneratedRegex(@"^(?:[-*+•·]|\d{1,3}[.)])\s+")]
    private static partial Regex ListMarker();

    [GeneratedRegex(@"^\s*\|?\s*:?-+:?\s*(?:\|\s*:?-+:?\s*)+\|?\s*$")]
    private static partial Regex TableDelimiter();

    public static string? Unwrap(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('\n'))
            return text;

        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        bool[] kept = FencedLines(lines);
        MarkTables(lines, kept);
        bool[] joinWithNext = new bool[lines.Length];
        bool anyJoin = false;

        int blockStart = 0;
        for (int i = 0; i <= lines.Length; i++)
        {
            if (i < lines.Length && !kept[i] && !string.IsNullOrWhiteSpace(lines[i]))
                continue;

            anyJoin |= MarkBlock(lines, blockStart, i, joinWithNext);
            blockStart = i + 1;
        }

        if (!anyJoin)
            return text;

        List<string> result = [];
        string current = lines[0];
        for (int i = 0; i < lines.Length - 1; i++)
        {
            if (joinWithNext[i])
            {
                current = Join(current.TrimEnd(), lines[i + 1].TrimStart());
            }
            else
            {
                result.Add(current);
                current = lines[i + 1];
            }
        }
        result.Add(current);
        return string.Join('\n', result);
    }

    private static string Join(string left, string right)
    {
        if (EndsWithWordHyphen(left) && char.IsLetter(right[0]))
            return left + right;

        if (IsSpacelessScript(LastCodePoint(left)) && IsSpacelessScript(FirstCodePoint(right)))
            return left + right;

        return left + " " + right;
    }

    private static bool[] FencedLines(string[] lines)
    {
        bool[] fenced = new bool[lines.Length];
        for (int i = 0; i < lines.Length; i++)
        {
            if (!TryReadFence(lines[i], out char marker, out int length, out _))
                continue;

            for (int j = i + 1; j < lines.Length; j++)
            {
                if (TryReadFence(lines[j], out char closer, out int closerLength, out bool bare)
                    && closer == marker && closerLength >= length && bare)
                {
                    for (int k = i; k <= j; k++)
                        fenced[k] = true;
                    i = j;
                    break;
                }
            }
        }
        return fenced;
    }

    private static void MarkTables(string[] lines, bool[] kept)
    {
        for (int i = 1; i < lines.Length; i++)
        {
            if (kept[i] || kept[i - 1] || !lines[i - 1].Contains('|') || !TableDelimiter().IsMatch(lines[i]))
                continue;

            kept[i - 1] = true;
            int j = i;
            for (; j < lines.Length && !kept[j] && lines[j].Contains('|'); j++)
                kept[j] = true;
            i = j;
        }
    }

    private static bool TryReadFence(string line, out char marker, out int length, out bool bare)
    {
        string trimmed = line.TrimStart();
        marker = trimmed.Length > 0 ? trimmed[0] : '\0';
        length = 0;
        bare = false;
        if (marker is not ('`' or '~'))
            return false;

        while (length < trimmed.Length && trimmed[length] == marker)
            length++;

        if (length < 3)
            return false;

        bare = trimmed[length..].Trim().Length == 0;
        return true;
    }

    private static bool MarkBlock(string[] lines, int start, int end, bool[] joinWithNext)
    {
        if (end - start < 2)
            return false;

        int width = 0;
        for (int i = start; i < end; i++)
            width = Math.Max(width, lines[i].TrimEnd().Length);

        if (width is < MinWrapWidth or > MaxWrapWidth)
            return false;

        int[] paragraph = new int[end - start];
        bool[] eligible = new bool[end - start];
        bool[] twoLines = new bool[end - start];
        bool[] inList = new bool[end - start];
        int paragraphStart = start;
        int paragraphCount = 0;
        for (int i = start; i <= end; i++)
        {
            if (i < end && (i == paragraphStart || !IsListItem(lines[i].Trim())))
                continue;

            int longLines = 0;
            for (int j = paragraphStart; j < i; j++)
            {
                if (IsLong(lines[j], width))
                    longLines++;
            }

            bool ok = i - paragraphStart <= 2 || longLines >= 2;
            bool list = IsListItem(lines[paragraphStart].Trim());
            for (int j = paragraphStart; j < i; j++)
            {
                paragraph[j - start] = paragraphCount;
                eligible[j - start] = ok;
                twoLines[j - start] = i - paragraphStart == 2;
                inList[j - start] = list;
            }
            paragraphCount++;
            paragraphStart = i;
        }

        bool[] strictJoin = new bool[paragraphCount];
        bool any = false;
        for (int i = start; i < end - 1; i++)
        {
            if (CanJoin(i, 0))
            {
                joinWithNext[i] = true;
                strictJoin[paragraph[i - start]] = true;
                any = true;
            }
        }

        if (!any)
            return false;

        for (int i = start; i < end - 1; i++)
        {
            if (!joinWithNext[i]
                && (strictJoin[paragraph[i - start]] || ContinuesTheLine(lines[i], lines[i + 1]))
                && CanJoin(i, width / 10))
                joinWithNext[i] = true;
        }
        return true;

        bool CanJoin(int i, int slack)
        {
            if (!eligible[i - start])
                return false;

            if (twoLines[i - start] && !ContinuesTheLine(lines[i], lines[i + 1]))
                return false;

            if (!inList[i - start] && (IndentWidth(lines[i]) >= 4 || IndentWidth(lines[i + 1]) >= 4))
                return false;

            string? after = i + 2 < end ? lines[i + 2] : null;
            return LooksSoftWrapped(lines[i], lines[i + 1], after, width, slack);
        }
    }

    private static bool LooksSoftWrapped(string line, string next, string? after, int width, int slack)
    {
        if (line.EndsWith("  ") || line.EndsWith('\\'))
            return false;

        string current = line.TrimEnd();
        string trimmedCurrent = current.TrimStart();
        string trimmedNext = next.Trim();

        if (IsStructural(trimmedCurrent) || IsStructural(trimmedNext) || IsListItem(trimmedNext))
            return false;

        if (EndsSentence(trimmedCurrent))
            return false;

        if (IsListItem(trimmedCurrent)
                ? Indentation(next) <= Indentation(line)
                : Indentation(next) != Indentation(line))
            return false;

        if (!IsLong(line, width))
            return false;

        if (current.Length + 1 + FirstWordLength(trimmedNext) <= width - slack)
            return false;

        if (after is not null && !IsListItem(trimmedCurrent) && IsListItem(after.Trim())
            && (!EndsSentence(trimmedNext) || !IsLong(next, width) && !ContinuesTheLine(line, next)))
            return false;

        if (after is not null && next.TrimEnd().Length * 4 < width * 3 && !IsListItem(after.Trim()))
            return false;

        return true;
    }

    private static bool ContinuesTheLine(string line, string next)
    {
        string current = line.TrimEnd();
        string trimmedNext = next.TrimStart();
        return !char.IsUpper(trimmedNext[0]) || current.EndsWith(',') || EndsWithWordHyphen(current);
    }

    private static bool EndsWithWordHyphen(string text) =>
        text.Length >= 2 && text[^1] == '-' && char.IsLetter(text[^2]);

    private static bool IsListItem(string trimmed) => ListMarker().IsMatch(trimmed);

    private static bool IsStructural(string trimmed) =>
        trimmed.Length > 0 && trimmed[0] is '#' or '|' or '>' or '<' or '[' or '`'
        || trimmed.StartsWith("**") || trimmed.StartsWith("![")
        || trimmed.Length >= 3 && trimmed.All(c => c is '-' or '=' or '_' or '*' or ' ');

    private static bool IsLong(string line, int width) => line.TrimEnd().Length * 4 >= width * 3;

    private static bool EndsSentence(string trimmed)
    {
        string text = trimmed.TrimEnd('"', '\'', ')', ']', '”', '’', '»', '」', '』', '）');
        return text.Length > 0 && text[^1] is '.' or '!' or '?' or ':' or ';' or '。' or '！' or '？' or '：';
    }

    private static int LastCodePoint(string text) =>
        text.Length >= 2 && char.IsSurrogatePair(text[^2], text[^1])
            ? char.ConvertToUtf32(text[^2], text[^1])
            : text[^1];

    private static int FirstCodePoint(string text) =>
        text.Length >= 2 && char.IsSurrogatePair(text[0], text[1])
            ? char.ConvertToUtf32(text[0], text[1])
            : text[0];

    private static bool IsSpacelessScript(int codePoint) =>
        codePoint is >= 0x3000 and <= 0x9FFF
            or >= 0xF900 and <= 0xFAFF
            or >= 0xFF00 and <= 0xFFEF
            or >= 0x20000 and <= 0x3FFFF;

    private static int Indentation(string line) => line.Length - line.TrimStart().Length;

    private static int IndentWidth(string line)
    {
        int width = 0;
        foreach (char c in line)
        {
            if (c == ' ')
                width++;
            else if (c == '\t')
                width += 4 - width % 4;
            else
                break;
        }
        return width;
    }

    private static int FirstWordLength(string trimmed)
    {
        int space = trimmed.IndexOfAny([' ', '\t']);
        return space < 0 ? trimmed.Length : space;
    }
}
