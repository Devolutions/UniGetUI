using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Serialization;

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
