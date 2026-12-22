using System.Collections;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Serialization;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;

namespace UniGetUI.PackageEngine.Managers.CargoManager;

internal static class CargoConfiguration
{
    internal static string WorkingDirectory =>
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    internal static string Home => Path.GetFullPath(HomeSetting, WorkingDirectory);

    private static string HomeSetting =>
        Environment.GetEnvironmentVariable("CARGO_HOME") is { Length: > 0 } home ? home : Path.Join(WorkingDirectory, ".cargo");

    // As configured, not normalized: a '..' after a link stays visible to the checks. A path
    // rooted but not fully qualified is kept as is, and is not known to be the user's.
    private static string Against(string path, string baseDirectory) =>
        Path.IsPathRooted(path) ? path : Path.Join(baseDirectory, path);

    internal static TomlTable ReadConfiguration()
    {
        string legacy = Path.Join(Home, "config");
        string path = File.Exists(legacy) ? legacy : Path.Join(Home, "config.toml");
        return File.Exists(path) ? Parse(File.ReadAllText(path)) : new TomlTable();
    }

    internal static TomlTable Parse(string text) =>
        TomlSerializer.Deserialize(text, CargoTomlContext.Default.TomlTable)
        ?? throw new InvalidDataException("Cargo TOML document was empty.");

    internal static string GetRoot(string? explicitRoot = null) => ResolveRoot(explicitRoot).Root;

    /// <summary>
    /// The install root, and the path it was configured as, joined to the folder a relative one
    /// is read against but not normalized: Cargo is given that path, and follows a link that a
    /// '..' after it would hide once normalized.
    /// </summary>
    internal static (string Root, string Configured) ResolveRoot(string? explicitRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
            return (Path.GetFullPath(explicitRoot, WorkingDirectory), Against(explicitRoot, WorkingDirectory));
        if (Environment.GetEnvironmentVariable("CARGO_INSTALL_ROOT") is { Length: > 0 } root)
            return (Path.GetFullPath(root, WorkingDirectory), Against(root, WorkingDirectory));
        string configuredHome = Against(HomeSetting, WorkingDirectory);
        string home = Home;
        var configuration = ReadConfiguration();
        if (configuration.TryGetValue("install", out object? installValue))
        {
            if (installValue is not TomlTable install)
                throw new InvalidDataException("Cargo install configuration must be a table.");
            if (install.TryGetValue("root", out object? configured))
            {
                if (configured is not string { Length: > 0 } configuredRoot)
                    throw new InvalidDataException("Cargo install.root configuration must be a nonempty path.");
                return (Path.GetFullPath(configuredRoot, Path.GetDirectoryName(home) ?? home),
                    Against(configuredRoot, Path.GetDirectoryName(configuredHome) ?? configuredHome));
            }
        }
        return (home, configuredHome);
    }

    internal static TomlTable? Table(TomlTable table, string key) =>
        table.TryGetValue(key, out object? value) ? value as TomlTable : null;

    internal static string? String(TomlTable table, string key) =>
        table.TryGetValue(key, out object? value) ? value as string : null;

    // Keys that do not change the produced binary or where a crate comes from:
    // where artifacts are written, how the build is cached or parallelized, and
    // how the built crate is launched. Any other key in the same table is treated
    // as a build override, so an unknown setting keeps the source-build fallback.
    private static readonly HashSet<string> IgnoredBuildKeys = new(StringComparer.OrdinalIgnoreCase)
        { "target-dir", "rustc-wrapper", "jobs", "incremental" };

    private static readonly HashSet<string> IgnoredTargetKeys = new(StringComparer.OrdinalIgnoreCase)
        { "linker", "runner" };

    private static readonly HashSet<string> IgnoredRegistryKeys = new(StringComparer.OrdinalIgnoreCase)
        { "global-min-publish-age", "min-publish-age", "token" };

    internal static bool HasBuildOverrides()
    {
        TomlTable configuration = ReadConfiguration();

        // Environment mirrors of the config keys that change the produced binary.
        if (Environment.GetEnvironmentVariable("CARGO_BUILD_TARGET") is { Length: > 0 }
            || Environment.GetEnvironmentVariable("CARGO_BUILD_RUSTFLAGS") is { Length: > 0 }
            || Environment.GetEnvironmentVariable("RUSTFLAGS") is { Length: > 0 }
            || Environment.GetEnvironmentVariable("CARGO_ENCODED_RUSTFLAGS") is { Length: > 0 })
            return true;

        // A table forces source compilation when it sets a key that is not known
        // to be binary-neutral: build.target/rustflags, target.<triple>.rustflags,
        // an unknown build or target setting, and registry.default.
        return TableSetsMeaningfulKeys(Table(configuration, "build"), IgnoredBuildKeys)
            || TargetSetsMeaningfulKeys(Table(configuration, "target"))
            // Only a replacement of crates-io changes where the crate comes from;
            // other [source.*] and [registries.*] entries are authentication or
            // bookkeeping, so they keep the publisher's verified binary.
            || (Table(configuration, "source") is { } sources
                && Table(sources, "crates-io") is { } cratesIo
                && cratesIo.ContainsKey("replace-with"))
            || TableSetsMeaningfulKeys(Table(configuration, "registry"), IgnoredRegistryKeys)
            || configuration.ContainsKey("include");
    }

    private static bool TableSetsMeaningfulKeys(TomlTable? table, HashSet<string> ignoredKeys)
    {
        if (table is null) return false;
        return table.Keys.Any(key => !ignoredKeys.Contains(key));
    }

    private static bool TargetSetsMeaningfulKeys(TomlTable? target)
    {
        if (target is null) return false;
        foreach ((_, object? value) in target)
        {
            // [target.<triple>] and [target.'cfg(...)'] hold per-target settings:
            // only the ones outside the ignored set change the binary.
            if (value is TomlTable perTarget
                && TableSetsMeaningfulKeys(perTarget, IgnoredTargetKeys)) return true;
            // A malformed non-table entry is treated conservatively.
            if (value is not TomlTable) return true;
        }
        return false;
    }

    private static readonly string[] SourceLocationKeys = ["registry", "local-registry", "directory", "git"];

    // Cargo's own name for crates.io, which the request already names.
    private const string CratesIo = "crates-io";

    /// <summary>
    /// The registries and sources that 'cargo install' may take a crates.io package from instead:
    /// the default registry (<paramref name="usesDefaultRegistry"/>, for a command that names no
    /// source) and every source replacement, by the names the configuration gives them. A
    /// replacement is listed whatever source it replaces, since replacements chain. Throws when the
    /// configuration cannot be read, or moves crates.io somewhere no name tells.
    /// </summary>
    internal static IReadOnlyList<LocalCommandSource> ConfiguredReplacements(bool usesDefaultRegistry)
    {
        List<string> names = [];
        if (usesDefaultRegistry && Environment.GetEnvironmentVariable("CARGO_REGISTRY_DEFAULT") is { Length: > 0 } fromEnvironment)
            names.Add(fromEnvironment);
        // Cargo applies these to the sources its files define.
        if (Environment.GetEnvironmentVariables().Keys.Cast<string>()
                .FirstOrDefault(name => name.StartsWith("CARGO_SOURCE_", StringComparison.OrdinalIgnoreCase)) is { } variable)
            throw new InvalidDataException($"The environment variable {variable} changes Cargo's sources.");

        foreach (string path in InstallConfigurationFiles())
        {
            TomlTable configuration = Parse(File.ReadAllText(path));
            if (configuration.ContainsKey("include"))
                throw new InvalidDataException($"The Cargo configuration {path} includes other files.");

            if (usesDefaultRegistry && RequiredTable(configuration, "registry", path) is { } registry
                && registry.TryGetValue("default", out object? defaultRegistry))
                names.Add(RequiredName(defaultRegistry, "registry.default", path));

            if (RequiredTable(configuration, "source", path) is not { } sources)
                continue;
            foreach (string name in sources.Keys)
            {
                TomlTable source = RequiredTable(sources, name, path)!;
                if (source.TryGetValue("replace-with", out object? replacement))
                    names.Add(RequiredName(replacement, $"source.{name}.replace-with", path));
                if (name == CratesIo && SourceLocationKeys.Any(source.ContainsKey))
                    throw new InvalidDataException($"The Cargo configuration {path} gives crates.io another location.");
            }
        }
        return [.. names.Where(name => name != CratesIo).Distinct(StringComparer.Ordinal)
            .Select(name => new LocalCommandSource(name, null))];
    }

    internal static string? TopFolderForTests { get; set; }

    // 'cargo install' reads its configuration from its home folder: the .cargo folder of that
    // folder and of every folder above it, then the home folder itself.
    private static IEnumerable<string> InstallConfigurationFiles()
    {
        string home = Home;
        List<string> folders = [];
        for (string? current = home; current is not null; current = Path.GetDirectoryName(current))
        {
            folders.Add(Path.Join(current, ".cargo"));
            if (current == TopFolderForTests)
                break;
        }
        folders.Add(home);
        foreach (string folder in folders.Distinct(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
        {
            string legacy = Path.Join(folder, "config");
            string path = File.Exists(legacy) ? legacy : Path.Join(folder, "config.toml");
            if (File.Exists(path))
                yield return path;
        }
    }

    private static TomlTable? RequiredTable(TomlTable table, string key, string path) =>
        !table.TryGetValue(key, out object? value) ? null
        : value as TomlTable
            ?? throw new InvalidDataException($"'{key}' in the Cargo configuration {path} must be a table.");

    private static string RequiredName(object? value, string key, string path) =>
        value is string { Length: > 0 } name ? name
        : throw new InvalidDataException($"'{key}' in the Cargo configuration {path} must be a name.");

    internal static void RequireRegularPath(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null;
            current = Path.GetDirectoryName(current))
        {
            if (Path.Exists(current)
                && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Cargo installation path contains a link: {current}");
        }
    }
}

[TomlSerializable(typeof(TomlTable))]
internal partial class CargoTomlContext : TomlSerializerContext;
