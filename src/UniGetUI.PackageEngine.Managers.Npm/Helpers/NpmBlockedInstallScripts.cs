using System.Text.Json;
using System.Text.RegularExpressions;

namespace UniGetUI.PackageEngine.Managers.NpmManager;

internal readonly record struct BlockedInstallScript(string Name, string Version);

internal sealed record BlockedInstallScriptsReport(IReadOnlyList<BlockedInstallScript> Packages);

internal static partial class NpmBlockedInstallScripts
{
    private const string LogTitle = "npm warn install-scripts";
    private const string Header = "install scripts blocked because they are not covered by allowScripts";
    private const string JsonKey = "\"unreviewedScripts\"";
    private const long MaxLockfileBytes = 64L * 1024 * 1024;

    private static readonly string[] DependencyGroups =
    [
        "dependencies",
        "optionalDependencies",
        "peerDependencies",
    ];

    [GeneratedRegex(@"^(?<name>(?:@[^\s/@]+/)?[^\s/@]+)@(?<version>[^\s()]+) \(")]
    private static partial Regex EntryPattern();

    public static BlockedInstallScriptsReport? Read(IReadOnlyList<string> output)
    {
        List<BlockedInstallScript> packages = [];
        bool headerSeen = false;

        foreach (string line in output)
        {
            if (line.Contains(Header, StringComparison.OrdinalIgnoreCase))
                headerSeen = true;

            if (!line.StartsWith(LogTitle, StringComparison.OrdinalIgnoreCase))
                continue;

            Match entry = EntryPattern().Match(line[LogTitle.Length..].Trim());
            if (entry.Success)
                packages.Add(new(entry.Groups["name"].Value, entry.Groups["version"].Value));
        }

        bool jsonSeen = ReadJsonSummary(output, packages);

        return headerSeen || jsonSeen || packages.Count > 0 ? new(packages) : null;
    }

    private static bool ReadJsonSummary(IReadOnlyList<string> output, List<BlockedInstallScript> packages)
    {
        if (!output.Any(line => line.Contains(JsonKey, StringComparison.Ordinal)))
            return false;

        int start = -1;
        for (int i = 0; i < output.Count; i++)
        {
            if (output[i] == "{")
            {
                start = i;
                break;
            }
        }

        if (start < 0)
            return true;

        try
        {
            using JsonDocument summary = JsonDocument.Parse(
                string.Join('\n', output.Skip(start)),
                new JsonDocumentOptions { AllowTrailingCommas = true }
            );
            if (
                summary.RootElement.ValueKind is not JsonValueKind.Object
                || !summary.RootElement.TryGetProperty("unreviewedScripts", out JsonElement scripts)
                || scripts.ValueKind is not JsonValueKind.Array
            )
                return true;

            foreach (JsonElement script in scripts.EnumerateArray())
            {
                if (script.ValueKind is not JsonValueKind.Object)
                    continue;
                string name = StringProperty(script, "name");
                if (name.Length > 0)
                    packages.Add(new(name, StringProperty(script, "version")));
            }
        }
        catch (JsonException) { }

        return true;
    }

    public static string FindLocalProjectRoot(string start)
    {
        for (DirectoryInfo? directory = new(start); directory is not null; directory = directory.Parent)
        {
            if (
                File.Exists(Path.Combine(directory.FullName, "package.json"))
                || Directory.Exists(Path.Combine(directory.FullName, "node_modules"))
            )
                return directory.FullName;
        }

        return start;
    }

    public static IReadOnlySet<BlockedInstallScript>? DependencyClosure(string projectRoot, string packageFolder)
    {
        string? lockfile = new[]
        {
            Path.Combine(projectRoot, "node_modules", ".package-lock.json"),
            Path.Combine(projectRoot, "package-lock.json"),
        }.FirstOrDefault(File.Exists);
        if (lockfile is null)
            return null;

        try
        {
            if (new FileInfo(lockfile).Length > MaxLockfileBytes)
                return null;

            using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(lockfile));
            if (
                document.RootElement.ValueKind is not JsonValueKind.Object
                || !document.RootElement.TryGetProperty("packages", out JsonElement entries)
                || entries.ValueKind is not JsonValueKind.Object
            )
                return null;

            string root = "node_modules/" + packageFolder;
            if (!entries.TryGetProperty(root, out _))
                return null;

            HashSet<BlockedInstallScript> closure = [];
            HashSet<string> visited = new(StringComparer.Ordinal);
            Queue<string> pending = new([root]);
            while (pending.TryDequeue(out string? path))
            {
                if (!visited.Add(path) || !entries.TryGetProperty(path, out JsonElement entry))
                    continue;
                if (entry.ValueKind is not JsonValueKind.Object)
                    continue;

                string folder = path[(path.LastIndexOf("node_modules/", StringComparison.Ordinal) + 13)..];
                string name = StringProperty(entry, "name") is { Length: > 0 } declared ? declared : folder;
                closure.Add(new(name, StringProperty(entry, "version")));

                foreach (string group in DependencyGroups)
                {
                    if (!entry.TryGetProperty(group, out JsonElement dependencies))
                        continue;
                    if (dependencies.ValueKind is not JsonValueKind.Object)
                        continue;
                    foreach (JsonProperty dependency in dependencies.EnumerateObject())
                    {
                        if (ResolveDependency(entries, path, dependency.Name) is { } dependencyPath)
                            pending.Enqueue(dependencyPath);
                    }
                }
            }

            return closure;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string? ResolveDependency(JsonElement entries, string fromPath, string dependency)
    {
        string? basePath = fromPath;
        while (true)
        {
            string candidate = (basePath is null ? "" : basePath + "/") + "node_modules/" + dependency;
            if (entries.TryGetProperty(candidate, out _))
                return candidate;
            if (basePath is null)
                return null;

            int parent = basePath.LastIndexOf("/node_modules/", StringComparison.Ordinal);
            basePath = parent < 0 ? null : basePath[..parent];
        }
    }

    private static string StringProperty(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind is JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
}
