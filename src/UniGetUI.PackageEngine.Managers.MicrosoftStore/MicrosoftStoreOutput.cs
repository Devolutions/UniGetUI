using System.Text;
using System.Text.RegularExpressions;
using UniGetUI.PackageEngine.Enums;

namespace UniGetUI.PackageEngine.Managers.MicrosoftStoreManager;

internal sealed record StoreSearchItem(
    string Name,
    string ProductId,
    string Publisher,
    string Categories,
    string Price,
    bool GamePass = false
)
{
    /// <summary>
    /// What a search row shows in its version column: the price of a paid app, with
    /// " · Game Pass" added when the app is included in it, or null for a free app.
    /// </summary>
    public string? PaidLabel =>
        MicrosoftStoreOutput.IsPaidPrice(Price) ? (GamePass ? $"{Price.Trim()} · Game Pass" : Price.Trim()) : null;
}

internal sealed record StoreInstalledItem(
    string Name,
    string Id,
    string Publisher,
    string Version,
    string Date
);

internal sealed record StoreUpdateItem(
    string Name,
    string? UpdateId,
    string Publisher,
    string? CurrentVersion,
    string? NewVersion,
    string Date
);

internal sealed record StoreProductDetails(
    string? Name,
    string? Publisher,
    string? Developer,
    string? Price,
    string? AgeRating,
    string? Description,
    string? AdditionalNotes,
    IReadOnlyList<string> Categories,
    string? ProductId,
    string? PublisherId,
    string? Pfn
);

internal static partial class MicrosoftStoreOutput
{
    private sealed record BoxTable(IReadOnlyList<string> Headers, IReadOnlyList<string[]> Rows);

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]")]
    private static partial Regex AnsiEscapeRegex();

    [GeneratedRegex(@"^\s*v?(\d+(?:\.\d+){1,3}(?:\s*-\s*[^\r\n]+)?)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex VersionLineRegex();

    [GeneratedRegex(
        @"^(Pending|Starting|Acquiring License|Ready to Download|Paused):\s*\d+(\.\d+)?\s*%$",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex WaitingStageRegex();

    internal static string StripAnsi(string line) =>
        line.Contains('\x1B') ? AnsiEscapeRegex().Replace(line, "") : line;

    internal static bool IsWaitingStageLine(string line) => WaitingStageRegex().IsMatch(StripAnsi(line).Trim());

    internal static bool LooksLikeStoreProductId(string? value) => StoreProductIds.IsProductId(value);

    internal static string ParseVersion(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return "Unknown";

        foreach (string rawLine in output.Split('\n'))
        {
            string line = StripAnsi(rawLine).Trim();
            if (line.Length == 0)
                continue;

            Match match = VersionLineRegex().Match(line);
            if (match.Success)
                return match.Groups[1].Value.Trim();
        }

        return "Unknown";
    }

    internal static IReadOnlyList<StoreSearchItem> ParseSearch(IEnumerable<string> lines)
    {
        BoxTable? table = ParseBoxTable(
            lines,
            static headers =>
            {
                int[] anchors = FindAnchorColumns(headers, "price", "gamepass", "game pass");
                return anchors.Length > 0
                    ? anchors
                    : FindAnchorColumns(headers, "product id", "productid", "id");
            },
            static headers => FindAnchorColumns(headers, "product id", "productid", "id")
        );
        if (table is null)
            return [];

        int nameIdx = FindColumn(table.Headers, "name", "app", "title");
        int idIdx = FindColumn(table.Headers, "product id", "productid", "id");
        int publisherIdx = FindColumn(table.Headers, "publisher", "developer");
        int categoriesIdx = FindColumn(table.Headers, "categories", "category");
        int priceIdx = FindColumn(table.Headers, "price");
        int gamePassIdx = FindColumn(table.Headers, "gamepass", "game pass");

        if (nameIdx < 0 || idIdx < 0)
            return [];

        List<StoreSearchItem> results = [];
        HashSet<string> seenIds = new(StringComparer.OrdinalIgnoreCase);

        foreach (string[] row in table.Rows)
        {
            string name = Cell(row, nameIdx);
            string productId = Cell(row, idIdx);
            if (name.Length == 0 || productId.Length == 0)
                continue;

            if (!seenIds.Add(productId))
                continue;

            results.Add(
                new StoreSearchItem(
                    Name: name,
                    ProductId: productId,
                    Publisher: Cell(row, publisherIdx),
                    Categories: Cell(row, categoriesIdx),
                    Price: Cell(row, priceIdx),
                    GamePass: Cell(row, gamePassIdx).Equals("Yes", StringComparison.OrdinalIgnoreCase)
                )
            );
        }

        return results;
    }

    /// <summary>
    /// True for a price the Store asks money for. An empty price is unknown, and the Store shows a
    /// free app as "Free" or "Free (with free trial)".
    /// </summary>
    /// <summary>
    /// Reads the amount of a price in any market's format ("29,99 €", "$1,299.00", "1.299 kr"),
    /// for sorting only: a separator followed by one or two digits is the decimal one.
    /// </summary>
    internal static decimal? ParsePriceAmount(string? price)
    {
        if (string.IsNullOrWhiteSpace(price))
            return null;

        StringBuilder number = new();
        foreach (char c in price)
        {
            if (char.IsAsciiDigit(c) || c is ',' or '.')
                number.Append(c);
        }

        string digits = number.ToString().Trim(',', '.');
        if (digits.Length == 0)
            return null;

        string integral = digits;
        string fraction = "";
        int lastSeparator = digits.LastIndexOfAny([',', '.']);
        if (lastSeparator >= 0 && digits.Length - lastSeparator - 1 is 1 or 2)
        {
            integral = digits[..lastSeparator];
            fraction = digits[(lastSeparator + 1)..];
        }

        integral = integral.Replace(",", "").Replace(".", "");
        return decimal.TryParse(
            fraction.Length > 0 ? $"{integral}.{fraction}" : integral,
            System.Globalization.NumberStyles.AllowDecimalPoint,
            System.Globalization.CultureInfo.InvariantCulture,
            out decimal amount
        )
            ? amount
            : null;
    }

    internal static bool IsFreePrice(string? price) =>
        price?.Trim().StartsWith("Free", StringComparison.OrdinalIgnoreCase) == true;

    internal static bool IsPaidPrice(string? price) =>
        price is { Length: > 0 }
        && price.Trim() is { Length: > 0 } trimmed
        && !trimmed.StartsWith("Free", StringComparison.OrdinalIgnoreCase);

    internal static IReadOnlyList<StoreInstalledItem> ParseInstalled(IEnumerable<string> lines)
    {
        BoxTable? table = ParseBoxTable(
            lines,
            static headers =>
                FindAnchorColumns(
                    headers,
                    "product id",
                    "update id",
                    "pfn",
                    "id",
                    "version",
                    "date"
                )
        );
        if (table is null)
            return [];

        int nameIdx = FindColumn(table.Headers, "name", "app", "title");
        int idIdx = FindColumn(table.Headers, "product id", "update id", "package id", "pfn", "id");
        int publisherIdx = FindColumn(table.Headers, "publisher", "developer");
        int versionIdx = FindColumn(table.Headers, "version", "installed version", "current version");
        int dateIdx = FindColumn(table.Headers, "date", "install date", "updated");

        if (nameIdx < 0)
            return [];

        List<StoreInstalledItem> results = [];
        foreach (string[] row in table.Rows)
        {
            string name = Cell(row, nameIdx);
            if (name.Length == 0)
                continue;

            string explicitId = Cell(row, idIdx);
            string id = explicitId.Length > 0 ? explicitId : name;
            string version = Cell(row, versionIdx);
            if (version.Length == 0)
                version = "Unknown";

            results.Add(
                new StoreInstalledItem(
                    Name: name,
                    Id: id,
                    Publisher: Cell(row, publisherIdx),
                    Version: version,
                    Date: Cell(row, dateIdx)
                )
            );
        }

        return results;
    }

    internal static IReadOnlyList<StoreUpdateItem> ParseUpdates(IEnumerable<string> lines)
    {
        BoxTable? table = ParseBoxTable(
            lines,
            static headers =>
                FindAnchorColumns(
                    headers,
                    "update id",
                    "product id",
                    "package id",
                    "pfn",
                    "id",
                    "current version",
                    "installed version",
                    "new version",
                    "available version",
                    "available",
                    "version",
                    "date"
                )
        );
        if (table is null)
            return [];

        int nameIdx = FindColumn(table.Headers, "name", "app", "title");
        int idIdx = FindColumn(table.Headers, "update id", "product id", "package id", "pfn", "id");
        int publisherIdx = FindColumn(table.Headers, "publisher", "developer");
        int currentVersionIdx = FindColumn(
            table.Headers,
            "current version",
            "installed version",
            "installed",
            "version"
        );
        int newVersionIdx = FindColumn(
            table.Headers,
            "new version",
            "available version",
            "available",
            "latest version",
            "update version"
        );
        int dateIdx = FindColumn(table.Headers, "date", "updated");

        if (nameIdx < 0 && idIdx < 0)
            return [];

        List<StoreUpdateItem> results = [];
        foreach (string[] row in table.Rows)
        {
            string name = Cell(row, nameIdx);
            string explicitId = Cell(row, idIdx);
            if (name.Length == 0 && explicitId.Length == 0)
                continue;

            if (name.Length == 0)
                name = explicitId;

            string currentVersion = Cell(row, currentVersionIdx);
            string newVersion = Cell(row, newVersionIdx);

            results.Add(
                new StoreUpdateItem(
                    Name: name,
                    UpdateId: explicitId.Length > 0 ? explicitId : null,
                    Publisher: Cell(row, publisherIdx),
                    CurrentVersion: currentVersion.Length > 0 ? currentVersion : null,
                    NewVersion: newVersion.Length > 0 ? newVersion : null,
                    Date: Cell(row, dateIdx)
                )
            );
        }

        return results;
    }

    internal static StoreProductDetails? ParseShow(IEnumerable<string> lines)
    {
        List<string> normalized = [];
        foreach (string rawLine in lines)
        {
            string line = StripAnsi(rawLine).TrimEnd('\r');
            normalized.Add(line);
        }

        foreach (string line in normalized)
        {
            string trimmed = line.Trim();
            if (
                trimmed.Contains("No product found", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("Cannot show selection prompt", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("Error:", StringComparison.OrdinalIgnoreCase)
            )
            {
                return null;
            }
        }

        Dictionary<string, List<string>> sections = new(StringComparer.OrdinalIgnoreCase);
        string? currentSection = null;

        for (int i = 0; i < normalized.Count; i++)
        {
            string line = normalized[i];
            string trimmed = line.Trim();

            if (
                i + 1 < normalized.Count
                && trimmed.Length > 0
                && !line.StartsWith(' ')
                && IsSectionUnderline(normalized[i + 1])
            )
            {
                currentSection = trimmed;
                if (!sections.ContainsKey(currentSection))
                    sections[currentSection] = [];
                i++; // skip underline
                continue;
            }

            if (currentSection is not null)
                sections[currentSection].Add(line);
        }

        if (sections.Count == 0)
            return null;

        Dictionary<string, string> basic = ParseKeyValues(sections.GetValueOrDefault("Basic Information"));
        Dictionary<string, string> technical = ParseKeyValues(sections.GetValueOrDefault("Technical Information"));

        string? name = GetField(basic, "Name");
        string? publisher = GetField(basic, "Publisher");
        string? developer = GetField(basic, "Developer");
        string? price = GetField(basic, "Price");
        string? ageRating = GetField(basic, "Age Rating");
        string? productId = GetField(technical, "Product ID");
        string? publisherId = GetField(technical, "Publisher ID");
        string? pfn = GetField(technical, "PFN");

        string? description = ParseProseSection(sections.GetValueOrDefault("Description"));
        string? additionalNotes = ParseProseSection(sections.GetValueOrDefault("Additional Notes"));

        List<string> categories = ParseBullets(sections.GetValueOrDefault("Categories"));
        if (categories.Count == 0 && GetField(basic, "Categories") is { } basicCategories)
        {
            foreach (string part in basicCategories.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (part.Length > 0)
                    categories.Add(part);
        }

        if (name is null && publisher is null && description is null && productId is null && pfn is null)
            return null;

        return new StoreProductDetails(
            Name: name,
            Publisher: publisher,
            Developer: developer,
            Price: price,
            AgeRating: ageRating,
            Description: description,
            AdditionalNotes: additionalNotes,
            Categories: categories,
            ProductId: productId,
            PublisherId: publisherId,
            Pfn: pfn
        );
    }

    internal static OperationVeredict EvaluateOperationOutput(
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode
    )
    {
        if (returnCode != 0)
            return OperationVeredict.Failure;

        if (operation is OperationType.Uninstall)
            return OperationVeredict.Failure;

        foreach (string rawLine in processOutput)
        {
            string line = StripAnsi(rawLine).Trim();
            if (line.Length == 0)
                continue;

            if (
                IsErrorLine(line)
                || line.StartsWith("Product not found", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("Unknown parameter", StringComparison.OrdinalIgnoreCase)
                || line.Contains("No product found", StringComparison.OrdinalIgnoreCase)
                || line.Contains("No matches found", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Cannot show selection prompt", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Installation failed", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Update failed", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("Failed to ", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Access denied", StringComparison.OrdinalIgnoreCase)
                || IsPurchaseRequiredLine(line)
            )
            {
                return OperationVeredict.Failure;
            }
        }

        return OperationVeredict.Success;
    }

    internal static bool IsErrorLine(string line) =>
        line.StartsWith("Error:", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("Error executing command", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("Installation error:", StringComparison.OrdinalIgnoreCase)
        || line.Contains('❌');

    internal static string? FindErrorMessage(IEnumerable<string> lines)
    {
        string? message = null;
        foreach (string rawLine in lines)
        {
            string line = StripAnsi(rawLine).Trim();
            if (message is null)
            {
                if (IsErrorLine(line))
                    message = line;
                continue;
            }

            if (line.Length == 0 || IsErrorLine(line))
                break;

            message += " " + line;
        }

        return message;
    }

    internal static bool MentionsPurchaseRequired(IReadOnlyList<string> processOutput) =>
        processOutput.Any(line => IsPurchaseRequiredLine(StripAnsi(line)));

    /// <summary>
    /// True when <c>store.exe</c> reported download or installation progress before exiting.
    /// </summary>
    internal static bool MentionsUpdateProgress(IReadOnlyList<string> processOutput) =>
        processOutput.Any(rawLine =>
        {
            string line = StripAnsi(rawLine).Trim();
            return line.StartsWith("Downloading:", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("Installing:", StringComparison.OrdinalIgnoreCase);
        });

    // store.exe prints "Error: You don't own this product. You can purchase it from the Microsoft
    // Store app." and exits with 0; the apostrophe may be typographic.
    private static bool IsPurchaseRequiredLine(string line) =>
        line.Contains("t own this product", StringComparison.OrdinalIgnoreCase)
        || line.Contains("do not own this product", StringComparison.OrdinalIgnoreCase)
        || line.Contains("requires purchase", StringComparison.OrdinalIgnoreCase)
        || line.Contains("purchase required", StringComparison.OrdinalIgnoreCase);

    private static BoxTable? ParseBoxTable(
        IEnumerable<string> lines,
        Func<IReadOnlyList<string>, int[]> anchorSelector,
        Func<IReadOnlyList<string>, int[]>? concatColumnsSelector = null
    )
    {
        bool inTable = false;
        bool inBody = false;
        string[]? headerCells = null;
        int[] anchorColumns = [];
        int[] concatColumns = [];
        int[] columnWidths = [];
        List<string[]> rows = [];
        string[]? currentRow = null;
        string[]? headerLastSegments = null;
        string[]? rowLastSegments = null;

        foreach (string rawLine in lines)
        {
            string line = StripAnsi(rawLine).Trim();
            if (line.Length == 0)
                continue;

            if (!inTable)
            {
                if (IsTopBorder(line))
                {
                    inTable = true;
                    columnWidths = ReadColumnWidths(line);
                }
                continue;
            }

            if (IsBottomBorder(line))
            {
                if (currentRow is not null)
                    rows.Add(currentRow);
                break;
            }

            if (IsRowSeparator(line))
            {
                if (!inBody)
                {
                    if (headerCells is null)
                        return null;

                    inBody = true;
                    anchorColumns = anchorSelector(headerCells);
                    concatColumns = concatColumnsSelector is not null
                        ? concatColumnsSelector(headerCells)
                        : [];
                }
                else if (currentRow is not null)
                {
                    rows.Add(currentRow);
                    currentRow = null;
                }
                continue;
            }

            if (!line.StartsWith('\u2502') || !line.EndsWith('\u2502'))
                continue;

            string[] cells = SplitTableRow(line);
            if (cells.Length == 0)
                continue;

            if (!inBody)
            {
                if (headerCells is null)
                {
                    headerCells = cells;
                    headerLastSegments = (string[])cells.Clone();
                }
                else
                {
                    AppendRowCells(headerCells, headerLastSegments!, cells, columnWidths);
                }
                continue;
            }

            if (headerCells is null || cells.Length != headerCells.Length)
                continue;

            bool startsNewRow = currentRow is null || HasAnchorContent(cells, anchorColumns);
            if (startsNewRow)
            {
                if (currentRow is not null)
                    rows.Add(currentRow);
                currentRow = cells;
                rowLastSegments = (string[])cells.Clone();
            }
            else
            {
                AppendRowCells(currentRow!, rowLastSegments!, cells, columnWidths, concatColumns);
            }
        }

        if (headerCells is null || !inBody)
            return null;

        return new BoxTable(headerCells, rows);
    }

    private static bool IsTopBorder(string line) =>
        line.Length >= 3 && line[0] == '\u250C' && line[^1] == '\u2510';

    private static bool IsRowSeparator(string line) =>
        line.Length >= 3 && line[0] == '\u251C' && line[^1] == '\u2524';

    private static bool IsBottomBorder(string line) =>
        line.Length >= 3 && line[0] == '\u2514' && line[^1] == '\u2518';

    private static bool IsSectionUnderline(string line)
    {
        string trimmed = line.Trim();
        if (trimmed.Length < 3)
            return false;

        foreach (char c in trimmed)
            if (c != '\u2500')
                return false;

        return true;
    }

    private static string[] SplitTableRow(string line)
    {
        // Strip outer leading/trailing box vertical bars (│ ... │).
        string inner = line[1..^1];
        string[] parts = inner.Split('\u2502');
        for (int i = 0; i < parts.Length; i++)
            parts[i] = parts[i].Trim();
        return parts;
    }

    private static void AppendRowCells(
        string[] target,
        string[] lastSegments,
        string[] continuation,
        int[] columnWidths,
        int[]? concatColumns = null
    )
    {
        int count = Math.Min(target.Length, continuation.Length);
        for (int i = 0; i < count; i++)
        {
            if (continuation[i].Length == 0)
                continue;

            if (target[i].Length == 0)
            {
                target[i] = continuation[i];
            }
            else if (
                (concatColumns is not null && Array.IndexOf(concatColumns, i) >= 0)
                || IsMidWordBreak(
                    i < lastSegments.Length ? lastSegments[i] : "",
                    continuation[i],
                    i < columnWidths.Length ? columnWidths[i] : -1
                )
            )
            {
                target[i] += continuation[i];
            }
            else
            {
                target[i] = $"{target[i]} {continuation[i]}";
            }

            if (i < lastSegments.Length)
                lastSegments[i] = continuation[i];
        }
    }

    /// <summary>
    /// Reads the text width of every column from a top border such as <c>┌────┬──┐</c>.
    /// store.exe pads each cell with one space on both sides, so a column's text width is
    /// its run of <c>─</c> minus two.
    /// </summary>
    private static int[] ReadColumnWidths(string topBorder)
    {
        string inner = topBorder[1..^1];
        string[] runs = inner.Split('\u252C');
        int[] widths = new int[runs.Length];
        for (int i = 0; i < runs.Length; i++)
            widths[i] = Math.Max(0, runs[i].Length - 2);
        return widths;
    }

    /// <summary>
    /// store.exe wraps a cell at word boundaries, but breaks a word that is wider than its
    /// column mid-word (<c>Personaliza</c> / <c>tion</c>), and breaks text without spaces,
    /// such as Chinese or Japanese, wherever the column ends. Such a break is recognized by
    /// the previous line being a single token that fills the column. A token that fills the
    /// column exactly and is followed by a new word is indistinguishable from a broken word,
    /// so for alphabetic text the break is only assumed when the continuation does not start
    /// with an upper-case letter, which is what a new word in a name or publisher usually does.
    /// </summary>
    private static bool IsMidWordBreak(string previous, string continuation, int columnWidth)
    {
        if (columnWidth <= 0 || previous.Length == 0 || continuation.Length == 0)
            return false;

        foreach (char c in previous)
            if (char.IsWhiteSpace(c))
                return false;

        int width = DisplayWidth(previous);
        bool endsWide = IsWide(previous[^1]);
        // A wide character cannot occupy the last cell of an odd-width remainder, so a column
        // filled with wide characters can end one cell short.
        if (width < columnWidth - (endsWide ? 1 : 0))
            return false;

        if (endsWide || IsWide(continuation[0]))
            return true;

        return !char.IsUpper(continuation[0]);
    }

    private static int DisplayWidth(string text)
    {
        int width = 0;
        foreach (char c in text)
        {
            if (char.IsLowSurrogate(c))
                continue;
            width += IsWide(c) || char.IsHighSurrogate(c) ? 2 : 1;
        }
        return width;
    }

    // East Asian Wide and Fullwidth ranges of the Basic Multilingual Plane (UAX #11).
    private static bool IsWide(char c) =>
        c is >= '\u1100' and <= '\u115F'
            or >= '\u2E80' and <= '\u303E'
            or >= '\u3041' and <= '\u33FF'
            or >= '\u3400' and <= '\u4DBF'
            or >= '\u4E00' and <= '\u9FFF'
            or >= '\uA000' and <= '\uA4CF'
            or >= '\uAC00' and <= '\uD7A3'
            or >= '\uF900' and <= '\uFAFF'
            or >= '\uFE30' and <= '\uFE4F'
            or >= '\uFF00' and <= '\uFF60'
            or >= '\uFFE0' and <= '\uFFE6';

    private static bool HasAnchorContent(string[] cells, int[] anchorColumns)
    {
        if (anchorColumns.Length == 0)
            return cells.Length > 0 && cells[0].Length > 0;

        foreach (int index in anchorColumns)
        {
            if (index >= 0 && index < cells.Length && cells[index].Length > 0)
                return true;
        }

        return false;
    }

    private static int[] FindAnchorColumns(IReadOnlyList<string> headers, params string[] names)
    {
        List<int> indices = [];
        for (int i = 0; i < headers.Count; i++)
        {
            string normalized = NormalizeHeader(headers[i]);
            foreach (string candidate in names)
            {
                if (normalized.Equals(candidate, StringComparison.OrdinalIgnoreCase))
                {
                    indices.Add(i);
                    break;
                }
            }
        }
        return [.. indices];
    }

    private static int FindColumn(IReadOnlyList<string> headers, params string[] names)
    {
        foreach (string candidate in names)
        {
            for (int i = 0; i < headers.Count; i++)
            {
                if (NormalizeHeader(headers[i]).Equals(candidate, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }
        return -1;
    }

    private static string NormalizeHeader(string header) =>
        string.Join(' ', header.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Cell(string[] row, int index) =>
        index >= 0 && index < row.Length ? row[index].Trim() : "";

    private static Dictionary<string, string> ParseKeyValues(List<string>? lines)
    {
        Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
        if (lines is null)
            return result;

        string? lastKey = null;
        foreach (string rawLine in lines)
        {
            string trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
            {
                lastKey = null;
                continue;
            }

            int colon = trimmed.IndexOf(':');
            if (colon > 0)
            {
                string key = trimmed[..colon].Trim();
                string value = trimmed[(colon + 1)..].Trim();
                if (key.Length > 0)
                {
                    result[key] = value;
                    lastKey = key;
                    continue;
                }
            }

            if (lastKey is not null)
                result[lastKey] = result[lastKey].Length == 0 ? trimmed : $"{result[lastKey]} {trimmed}";
        }

        return result;
    }

    private static string? ParseProseSection(List<string>? lines)
    {
        if (lines is null || lines.Count == 0)
            return null;

        List<string> paragraphs = [];
        StringBuilder current = new();

        void Flush()
        {
            if (current.Length > 0)
            {
                paragraphs.Add(current.ToString());
                current.Clear();
            }
        }

        foreach (string rawLine in lines)
        {
            string trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
            {
                Flush();
                continue;
            }

            bool isBullet =
                trimmed.StartsWith('\u2022') // •
                || trimmed.StartsWith('\u2219') // ∙
                || trimmed.StartsWith("- ", StringComparison.Ordinal);

            if (isBullet)
                Flush();

            if (current.Length > 0)
                current.Append(' ');
            current.Append(trimmed);
        }

        Flush();
        return paragraphs.Count > 0 ? string.Join("\n\n", paragraphs) : null;
    }

    private static List<string> ParseBullets(List<string>? lines)
    {
        List<string> items = [];
        if (lines is null)
            return items;

        foreach (string rawLine in lines)
        {
            string trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
                continue;

            if (trimmed[0] is '\u2022' or '\u2219' or '-' or '*')
                trimmed = trimmed[1..].Trim();

            if (trimmed.Length > 0)
                items.Add(trimmed);
        }

        return items;
    }

    private static string? GetField(Dictionary<string, string> fields, string key) =>
        fields.TryGetValue(key, out string? value) && value.Length > 0 ? value : null;
}
