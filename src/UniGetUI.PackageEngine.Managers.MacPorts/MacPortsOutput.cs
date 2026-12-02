namespace UniGetUI.PackageEngine.Managers.MacPortsManager;

/// <summary>Parsers for the formats port.tcl prints; notices and warnings are skipped.</summary>
internal static class MacPortsOutput
{
    internal readonly record struct Listed(string Name, string Version);

    internal readonly record struct Outdated(string Name, string InstalledVersion, string NewVersion);

    // port search --name --line: "name<TAB>version<TAB>categories<TAB>description"
    internal static IEnumerable<Listed> ParseSearch(IEnumerable<string> lines)
    {
        foreach (string line in lines)
        {
            string[] fields = line.Split('\t');
            if (fields.Length >= 2 && fields[0].Length > 0 && fields[1].Length > 0)
                yield return new(fields[0], fields[1]);
        }
    }

    // port search lists matches alphabetically and Discover keeps only the first 100, so the
    // exact name goes first, then names starting with the query, shortest first.
    internal static IEnumerable<Listed> RankSearchResults(string query, IEnumerable<Listed> ports) =>
        ports
            .OrderBy(port => port.Name.Equals(query, StringComparison.OrdinalIgnoreCase) ? 0
                : port.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .ThenBy(port => port.Name.Length)
            .ThenBy(port => port.Name, StringComparer.Ordinal);

    // port installed: "  name @1.2.3_0+variant1+variant2 (active)"; inactive images are skipped.
    internal static IEnumerable<Listed> ParseInstalled(IEnumerable<string> lines)
    {
        foreach (string line in lines)
        {
            string[] tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 3 || tokens[1].Length < 2 || tokens[1][0] != '@' || !tokens.Contains("(active)"))
                continue;

            string version = tokens[1][1..];
            int variants = version.IndexOf('+');
            yield return new(tokens[0], variants >= 0 ? version[..variants] : version);
        }
    }

    // port outdated: "name   1.2.3_0 < 1.2.4_0 [reason]"
    internal static IEnumerable<Outdated> ParseOutdated(IEnumerable<string> lines)
    {
        foreach (string line in lines)
        {
            string[] tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 4 || tokens[2] != "<")
                continue;

            // "(epoch 0 < 1)": the new version reads as older, so it carries its epoch ("1:1.5_0").
            // The installed one stays as port installed prints it, which names the row to replace.
            if (tokens.Length >= 8 && tokens[4] == "(epoch"
                && long.TryParse(tokens[7].TrimEnd(')'), out long latestEpoch))
                yield return new(tokens[0], tokens[1], WithEpoch(latestEpoch, tokens[3]));
            // The same version, built for another macOS release or C++ stdlib: port upgrade rebuilds it.
            else if (tokens[1] == tokens[3])
                yield return new(tokens[0], tokens[1], tokens[3] + MacPortsVersion.RebuildSuffix);
            else
                yield return new(tokens[0], tokens[1], tokens[3]);
        }
    }

    private static string WithEpoch(long epoch, string version) => epoch == 0 ? version : $"{epoch}:{version}";

    // port info (without --line or --pretty): one "field: value" line per requested field.
    internal static Dictionary<string, string> ParseInfo(IEnumerable<string> lines)
    {
        Dictionary<string, string> fields = new(StringComparer.Ordinal);
        foreach (string line in lines)
        {
            int separator = line.IndexOf(": ", StringComparison.Ordinal);
            // Field names are lowercase identifiers, which keeps "Warning: ..." lines out.
            if (separator <= 0 || line[..separator].Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '_'))
                continue;

            fields.TryAdd(line[..separator], line[(separator + 2)..].Trim());
        }
        return fields;
    }

    // "port:openssl3, path:lib/libz.dylib:zlib, bin:git:git" -> openssl3, zlib, git
    internal static IEnumerable<string> ParseDependencies(string value)
    {
        foreach (string dependency in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string name = dependency[(dependency.LastIndexOf(':') + 1)..];
            if (name.Length > 0)
                yield return name;
        }
    }

    // port version: "Version: 2.10.5"
    internal static string ParseVersion(string output)
    {
        const string Prefix = "Version:";
        foreach (string line in output.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith(Prefix, StringComparison.Ordinal))
                return trimmed[Prefix.Length..].Trim();
        }
        return output.Trim();
    }
}
