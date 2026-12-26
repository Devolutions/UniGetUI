using UniGetUI.Core.Logging;

namespace UniGetUI.PackageOperations;

/// <summary>
/// Measures a WinGet download from the installer file WinGet is writing.
/// Redirected WinGet output has no byte counters, so the file size is the progress source.
/// </summary>
public static class WinGetDownloadMeter
{
    private static readonly HashSet<string> IgnoredExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".log",
        ".yaml",
        ".yml",
        ".txt",
        ".json",
        ".xml",
    };

    public static IReadOnlyList<string> DefaultRoots()
    {
        var roots = new List<string>();
        AddRoot(roots, Path.Combine(Path.GetTempPath(), "WinGet"));
        try
        {
            AddRoot(roots, Path.Combine(AppPaths.ElevatedTempDirectory, "WinGet"));
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not resolve the elevated WinGet download folder: {ex.Message}");
        }

        return roots;
    }

    public static long MeasureDownloadedBytes(string packageId, string? version, IEnumerable<string> roots)
    {
        if (string.IsNullOrWhiteSpace(packageId))
            return 0;

        string? chosen = null;
        DateTime chosenWrite = DateTime.MinValue;
        foreach (string root in roots)
        {
            if (!Directory.Exists(root))
                continue;

            string? directory = CandidateDirectory(root, packageId, version);
            if (directory is null)
                continue;

            DateTime written;
            try
            {
                written = Directory.GetLastWriteTimeUtc(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (chosen is null || written > chosenWrite)
            {
                chosen = directory;
                chosenWrite = written;
            }
        }

        return chosen is null ? 0 : LargestDownload(chosen);
    }

    private static string? CandidateDirectory(string root, string packageId, string? version)
    {
        // An older cached installer for the same package must not count as this download.
        if (!string.IsNullOrWhiteSpace(version))
        {
            string exact = Path.Combine(root, packageId + "." + version);
            if (Directory.Exists(exact))
                return exact;
        }

        string prefix = packageId + ".";
        IEnumerable<string> directories;
        try
        {
            directories = Directory.EnumerateDirectories(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        string? newest = null;
        DateTime newestWrite = DateTime.MinValue;
        foreach (string directory in directories)
        {
            string name = Path.GetFileName(directory);
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && !name.Equals(packageId, StringComparison.OrdinalIgnoreCase))
                continue;

            DateTime written;
            try
            {
                written = Directory.GetLastWriteTimeUtc(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (newest is null || written > newestWrite)
            {
                newest = directory;
                newestWrite = written;
            }
        }

        return newest;
    }

    private static long LargestDownload(string directory)
    {
        long best = 0;
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }

        foreach (string file in files)
        {
            // While the download runs, WinGet writes a hash-named file with no extension,
            // and Delivery Optimization may write a .tmp beside it. Logs and manifests stay out.
            if (IgnoredExtensions.Contains(Path.GetExtension(file)))
                continue;

            try
            {
                long length = new FileInfo(file).Length;
                if (length > best)
                    best = length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return best;
    }

    private static void AddRoot(List<string> roots, string path)
    {
        if (!roots.Contains(path, StringComparer.OrdinalIgnoreCase))
            roots.Add(path);
    }
}
