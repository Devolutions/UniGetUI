using System.Xml;
using UniGetUI.Core.Logging;

namespace UniGetUI.PackageEngine.Managers.MicrosoftStoreManager.Internal;

/// <summary>Which manifest attribute a logo reference came from.</summary>
internal enum AppxLogoKind
{
    /// <c>Properties/Logo</c>: the 50x50 Store logo.
    StoreLogo = 0,

    /// <c>VisualElements/@Square150x150Logo</c>: the medium Start tile.
    Square150x150 = 1,

    /// <c>VisualElements/@Square44x44Logo</c>: the app-list / taskbar icon, which ships
    /// transparent full-colour <c>targetsize-*_altform-unplated</c> variants.
    Square44x44 = 2,
}

internal readonly record struct AppxLogoReference(string RelativePath, AppxLogoKind Kind);

/// <summary>
/// Picks the best on-disk image for an installed MSIX/AppX package from its
/// <c>AppxManifest.xml</c>. A manifest names a logo without its MRT qualifiers
/// (<c>Assets\AppList.png</c>) while the files on disk carry them
/// (<c>Assets\AppList.targetsize-256_altform-unplated.png</c>, <c>.scale-200</c>, ...), so the
/// qualified siblings are enumerated and scored: large, unplated (transparent, full-colour)
/// variants win, and high-contrast variants are never used.
/// </summary>
internal static class AppxLogoPicker
{
    private const long MaxManifestBytes = 4L * 1024 * 1024;
    private const int PreferredSize = 256;
    private const int MaxQualifierFolderDepth = 3;

    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg"];

    private static readonly HashSet<string> QualifierNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "scale",
        "targetsize",
        "altform",
        "contrast",
        "theme",
        "lang",
        "language",
        "dxfeaturelevel",
        "homeregion",
        "configuration",
        "devicefamily",
    };

    /// <summary>Reads the manifest in <paramref name="installLocation"/> and returns the best logo file, or null.</summary>
    internal static string? FindBestLogo(string installLocation)
    {
        if (string.IsNullOrWhiteSpace(installLocation))
            return null;

        string manifestPath = Path.Join(installLocation, "AppxManifest.xml");
        try
        {
            var info = new FileInfo(manifestPath);
            if (!info.Exists || info.Length > MaxManifestBytes)
                return null;

            using FileStream stream = info.OpenRead();
            return PickBestLogo(installLocation, ReadLogoReferences(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            Logger.Debug($"Could not read AppX manifest {manifestPath}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Extracts the logo references declared by an <c>AppxManifest.xml</c>.</summary>
    internal static IReadOnlyList<AppxLogoReference> ReadLogoReferences(Stream manifest)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreWhitespace = true,
            IgnoreProcessingInstructions = true,
        };

        List<AppxLogoReference> references = [];
        bool sawVisualElements = false;
        int propertiesDepth = -1;

        using XmlReader reader = XmlReader.Create(manifest, settings);
        bool hasNode = reader.Read();
        while (hasNode)
        {
            if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "Properties")
            {
                propertiesDepth = -1;
                hasNode = reader.Read();
                continue;
            }

            if (reader.NodeType != XmlNodeType.Element)
            {
                hasNode = reader.Read();
                continue;
            }

            switch (reader.LocalName)
            {
                case "Properties" when reader.Depth == 1 && !reader.IsEmptyElement:
                    propertiesDepth = reader.Depth;
                    break;

                case "Logo" when propertiesDepth >= 0 && reader.Depth == propertiesDepth + 1:
                    // ReadElementContentAsString leaves the reader on the node after </Logo>
                    // (often </Properties>), so that node must be examined, not skipped.
                    AddReference(references, reader.ReadElementContentAsString(), AppxLogoKind.StoreLogo);
                    hasNode = !reader.EOF;
                    continue;

                // Packages with several applications repeat these; the first one is the package's main app.
                case "VisualElements" when !sawVisualElements:
                    sawVisualElements = true;
                    AddReference(references, reader.GetAttribute("Square44x44Logo"), AppxLogoKind.Square44x44);
                    AddReference(references, reader.GetAttribute("Square150x150Logo"), AppxLogoKind.Square150x150);
                    break;
            }

            hasNode = reader.Read();
        }

        return references;
    }

    private static void AddReference(List<AppxLogoReference> references, string? path, AppxLogoKind kind)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        string trimmed = path.Trim();
        // Logos given as resource references would need MRT resolution; skip them.
        if (trimmed.StartsWith("ms-", StringComparison.OrdinalIgnoreCase))
            return;

        references.Add(new AppxLogoReference(trimmed, kind));
    }

    /// <summary>Chooses the best existing image among the qualified variants of each reference.</summary>
    internal static string? PickBestLogo(string installLocation, IEnumerable<AppxLogoReference> references)
    {
        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installLocation));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        string? bestPath = null;
        (int Score, AppxLogoKind Kind) best = (int.MinValue, AppxLogoKind.StoreLogo);

        foreach (AppxLogoReference reference in references)
        {
            foreach ((string path, int score) in EnumerateCandidates(root, reference))
            {
                if (
                    bestPath is null
                    || score > best.Score
                    || (score == best.Score && reference.Kind > best.Kind)
                    || (
                        score == best.Score
                        && reference.Kind == best.Kind
                        && string.CompareOrdinal(path, bestPath) < 0
                    )
                )
                {
                    bestPath = path;
                    best = (score, reference.Kind);
                }
            }
        }

        return bestPath;
    }

    private static IEnumerable<(string Path, int Score)> EnumerateCandidates(string root, AppxLogoReference reference)
    {
        string relative = reference.RelativePath.Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar)
            .TrimStart(Path.DirectorySeparatorChar);

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(Path.Join(root, relative));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            yield break;
        }

        // A manifest must not point outside its own package.
        if (!fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            yield break;

        string? directory = Path.GetDirectoryName(fullPath);
        string extension = Path.GetExtension(fullPath);
        if (directory is null || !ImageExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            yield break;

        string baseName = StripQualifiers(Path.GetFileNameWithoutExtension(fullPath));
        if (baseName.Length == 0)
            yield break;

        List<(string File, string FolderQualifiers)> files = [];
        try
        {
            if (!Directory.Exists(directory))
                yield break;
            CollectQualifiedFiles(directory, baseName, "", 0, files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            yield break;
        }

        foreach ((string file, string folderQualifiers) in files)
        {
            string name = Path.GetFileName(file);
            if (
                name.Length < baseName.Length + extension.Length
                || !name.StartsWith(baseName, StringComparison.OrdinalIgnoreCase)
                || !name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            )
            {
                continue;
            }

            string middle = name[baseName.Length..^extension.Length];
            string qualifiers;
            if (middle.Length == 0)
                qualifiers = "";
            else if (middle[0] == '.' && middle.Length > 1)
                qualifiers = middle[1..];
            else
                continue;

            if (folderQualifiers.Length > 0)
                qualifiers = qualifiers.Length > 0 ? $"{folderQualifiers}_{qualifiers}" : folderQualifiers;

            int? score = ScoreQualifiers(qualifiers, reference.Kind);
            if (score is null)
                continue;

            if (!IsNonEmptyFile(file))
                continue;

            yield return (file, score.Value);
        }
    }

    /// <summary>
    /// Collects the variants of <paramref name="baseName"/> in <paramref name="directory"/> and in
    /// its MRT qualifier folders. MRT lets qualifiers be folder names instead of file-name parts
    /// (<c>Assets\scale-200\Logo.png</c>, <c>Assets\contrast-standard\scale-200\Logo.png</c>,
    /// <c>Assets\contrast-high_scale-200\Logo.png</c>); a folder's qualifiers are prepended to
    /// its files' own. Only folders whose whole name is qualifiers are followed.
    /// </summary>
    private static void CollectQualifiedFiles(
        string directory,
        string baseName,
        string folderQualifiers,
        int depth,
        List<(string File, string FolderQualifiers)> files
    )
    {
        foreach (string file in Directory.EnumerateFiles(directory, baseName + ".*"))
            files.Add((file, folderQualifiers));

        if (depth >= MaxQualifierFolderDepth)
            return;

        foreach (string subdirectory in Directory.EnumerateDirectories(directory))
        {
            string name = Path.GetFileName(subdirectory);
            if (name.Length == 0 || !name.Split('_').All(IsQualifierToken))
                continue;

            // Skip variants that can never be used rather than walking into them.
            if (ScoreQualifiers(name, AppxLogoKind.StoreLogo) is null)
                continue;

            CollectQualifiedFiles(
                subdirectory,
                baseName,
                folderQualifiers.Length > 0 ? $"{folderQualifiers}_{name}" : name,
                depth + 1,
                files
            );
        }
    }

    private static bool IsNonEmptyFile(string path)
    {
        try
        {
            return new FileInfo(path).Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Removes MRT qualifiers a manifest may already carry (<c>Square44x44Logo.scale-200</c>).</summary>
    internal static string StripQualifiers(string fileNameWithoutExtension)
    {
        int dot = fileNameWithoutExtension.LastIndexOf('.');
        if (dot <= 0)
            return fileNameWithoutExtension;

        string tail = fileNameWithoutExtension[(dot + 1)..];
        return tail.Split('_').All(IsQualifierToken)
            ? fileNameWithoutExtension[..dot]
            : fileNameWithoutExtension;
    }

    private static bool IsQualifierToken(string token)
    {
        int dash = token.IndexOf('-');
        return dash > 0 && dash < token.Length - 1 && QualifierNames.Contains(token[..dash]);
    }

    /// <summary>
    /// Scores one variant from its qualifier list (<c>targetsize-256_altform-unplated</c>), or
    /// returns null when it must not be used (high-contrast assets, unknown qualifiers).
    /// </summary>
    internal static int? ScoreQualifiers(string qualifiers, AppxLogoKind kind)
    {
        int baseSize = kind switch
        {
            AppxLogoKind.Square44x44 => 44,
            AppxLogoKind.Square150x150 => 150,
            _ => 50,
        };

        int size = baseSize;
        int bonus = 0;

        if (qualifiers.Length > 0)
        {
            foreach (string token in qualifiers.Split('_'))
            {
                int dash = token.IndexOf('-');
                if (dash <= 0 || dash == token.Length - 1)
                    return null;

                string name = token[..dash].ToLowerInvariant();
                string value = token[(dash + 1)..].ToLowerInvariant();
                switch (name)
                {
                    case "contrast" when value == "standard":
                        break;
                    case "contrast":
                        return null;
                    case "targetsize" when int.TryParse(value, out int target) && target > 0:
                        size = target;
                        break;
                    case "scale" when int.TryParse(value, out int scale) && scale > 0:
                        size = baseSize * scale / 100;
                        break;
                    case "altform" when value == "unplated":
                        bonus += 100;
                        break;
                    case "altform" when value == "lightunplated":
                        bonus += 50;
                        break;
                    case "altform":
                        bonus -= 20;
                        break;
                    case "theme" when value == "light":
                        bonus -= 20;
                        break;
                    case "theme":
                        bonus -= 5;
                        break;
                    default:
                        if (!QualifierNames.Contains(name))
                            return null;
                        break;
                }
            }
        }

        return Math.Min(size, PreferredSize) + bonus;
    }
}
