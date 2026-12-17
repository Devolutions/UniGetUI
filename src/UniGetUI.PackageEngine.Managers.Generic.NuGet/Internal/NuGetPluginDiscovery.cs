using System.Security;
using UniGetUI.Core.Logging;

namespace UniGetUI.PackageEngine.Managers.Generic.NuGet.Internal
{
    internal sealed record NuGetPluginDescriptor(string FilePath, bool RequiresDotnetHost);

    internal sealed class NuGetPluginDiscoveryEnvironment
    {
        public static NuGetPluginDiscoveryEnvironment Default { get; } = new();

        public Func<string, string?> GetEnvironmentVariable { get; init; } =
            Environment.GetEnvironmentVariable;

        public Func<string?> GetUserProfile { get; init; } =
            () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        public Func<string?> GetProgramFiles { get; init; } =
            () => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        public Func<string?> GetProgramFilesX86 { get; init; } =
            () => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        public bool IsWindows { get; init; } = OperatingSystem.IsWindows();

        public char PathSeparator { get; init; } = Path.PathSeparator;

        public Func<string, bool> FileExists { get; init; } = File.Exists;

        public Func<string, bool> DirectoryExists { get; init; } = Directory.Exists;

        public Func<string, IEnumerable<string>> EnumerateDirectories { get; init; } =
            Directory.EnumerateDirectories;

        public Func<string, IEnumerable<string>> EnumerateFiles { get; init; } =
            Directory.EnumerateFiles;

        public Func<string, bool> IsUnixExecutable { get; init; } = DefaultIsUnixExecutable;

        public Func<NuGetPluginDiscoveryEnvironment, string?> ResolveDotnetHost { get; init; } =
            NuGetPluginDiscovery.DefaultResolveDotnetHost;

        private static bool DefaultIsUnixExecutable(string path)
        {
            if (OperatingSystem.IsWindows())
                return false;

            try
            {
                UnixFileMode mode = File.GetUnixFileMode(path);
                return (
                        mode
                        & (
                            UnixFileMode.UserExecute
                            | UnixFileMode.GroupExecute
                            | UnixFileMode.OtherExecute
                        )
                    ) != 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                return false;
            }
        }
    }

    internal static class NuGetPluginDiscovery
    {
        internal const string NetCorePluginPathsEnvVar = "NUGET_NETCORE_PLUGIN_PATHS";
        internal const string PluginPathsEnvVar = "NUGET_PLUGIN_PATHS";
        internal const string NetFxPluginPathsEnvVar = "NUGET_NETFX_PLUGIN_PATHS";
        private const string PathPluginPrefix = "nuget-plugin-";

        public static IReadOnlyList<NuGetPluginDescriptor> Discover(
            NuGetPluginDiscoveryEnvironment? env = null
        )
        {
            env ??= NuGetPluginDiscoveryEnvironment.Default;
            bool hasDotnetHost = !string.IsNullOrWhiteSpace(env.ResolveDotnetHost(env));

            string? netCoreEnv = env.GetEnvironmentVariable(NetCorePluginPathsEnvVar);
            string? pluginPathsEnv = env.GetEnvironmentVariable(PluginPathsEnvVar);
            string? netFxEnv = env.IsWindows
                ? env.GetEnvironmentVariable(NetFxPluginPathsEnvVar)
                : null;

            bool hasExplicitOverride =
                !string.IsNullOrWhiteSpace(netCoreEnv)
                || !string.IsNullOrWhiteSpace(pluginPathsEnv)
                || !string.IsNullOrWhiteSpace(netFxEnv);

            if (hasExplicitOverride)
            {
                if (!string.IsNullOrWhiteSpace(netCoreEnv))
                {
                    var resolved = ResolveDirectPaths(netCoreEnv, env, hasDotnetHost);
                    if (resolved.Count > 0)
                        return resolved;
                }

                if (!string.IsNullOrWhiteSpace(pluginPathsEnv))
                {
                    var resolved = ResolvePluginPaths(pluginPathsEnv, env, hasDotnetHost);
                    if (resolved.Count > 0)
                        return resolved;
                }

                if (!string.IsNullOrWhiteSpace(netFxEnv))
                {
                    var resolved = ResolveDirectPaths(netFxEnv, env, hasDotnetHost);
                    if (resolved.Count > 0)
                        return resolved;
                }

                return [];
            }

            return DiscoverFromStandardLocations(env, hasDotnetHost);
        }

        public static string? ResolveDotnetHost(NuGetPluginDiscoveryEnvironment? env = null)
        {
            env ??= NuGetPluginDiscoveryEnvironment.Default;
            return env.ResolveDotnetHost(env);
        }

        internal static string? DefaultResolveDotnetHost(NuGetPluginDiscoveryEnvironment env)
        {
            string? hostPath = env.GetEnvironmentVariable("DOTNET_HOST_PATH")?.Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(hostPath) && env.FileExists(hostPath))
                return hostPath;

            string executableName = env.IsWindows ? "dotnet.exe" : "dotnet";
            string? pathEnv = env.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(pathEnv))
            {
                foreach (string segment in SplitEnvPaths(pathEnv, env.PathSeparator))
                {
                    string candidate = Path.Combine(segment, executableName);
                    if (env.FileExists(candidate))
                        return candidate;
                }
            }

            if (env.IsWindows)
            {
                string? programFiles = env.GetProgramFiles();
                if (!string.IsNullOrWhiteSpace(programFiles))
                {
                    string candidate = Path.Combine(programFiles, "dotnet", executableName);
                    if (env.FileExists(candidate))
                        return candidate;
                }
            }
            else
            {
                string? userProfile = env.GetUserProfile();
                string[] unixCandidates =
                [
                    "/usr/local/share/dotnet/dotnet",
                    "/usr/share/dotnet/dotnet",
                    .. (
                        string.IsNullOrWhiteSpace(userProfile)
                            ? Array.Empty<string>()
                            : [Path.Combine(userProfile, ".dotnet", "dotnet")]
                    ),
                ];

                foreach (string candidate in unixCandidates)
                {
                    if (env.FileExists(candidate))
                        return candidate;
                }
            }

            return null;
        }

        private static IReadOnlyList<NuGetPluginDescriptor> ResolveDirectPaths(
            string rawPaths,
            NuGetPluginDiscoveryEnvironment env,
            bool hasDotnetHost
        )
        {
            List<NuGetPluginDescriptor> results = [];
            HashSet<string> seenPaths = CreatePathSet(env);

            foreach (string entry in SplitEnvPaths(rawPaths, env.PathSeparator))
            {
                if (!env.FileExists(entry))
                    continue;

                TryAddDescriptor(entry, hasDotnetHost, seenPaths, results);
            }

            return results;
        }

        private static IReadOnlyList<NuGetPluginDescriptor> ResolvePluginPaths(
            string rawPaths,
            NuGetPluginDiscoveryEnvironment env,
            bool hasDotnetHost
        )
        {
            List<NuGetPluginDescriptor> results = [];
            HashSet<string> seenPaths = CreatePathSet(env);

            foreach (string entry in SplitEnvPaths(rawPaths, env.PathSeparator))
            {
                if (env.FileExists(entry))
                {
                    TryAddDescriptor(entry, hasDotnetHost, seenPaths, results);
                    continue;
                }

                if (!env.DirectoryExists(entry))
                    continue;

                foreach (string file in SafeEnumerateFiles(entry, env))
                {
                    if (IsPathPluginFile(file, env))
                        TryAddDescriptor(file, hasDotnetHost, seenPaths, results);
                }
            }

            return results;
        }

        private static IReadOnlyList<NuGetPluginDescriptor> DiscoverFromStandardLocations(
            NuGetPluginDiscoveryEnvironment env,
            bool hasDotnetHost
        )
        {
            List<NuGetPluginDescriptor> results = [];
            HashSet<string> seenPaths = CreatePathSet(env);
            HashSet<string> seenPluginNames = new(StringComparer.OrdinalIgnoreCase);

            string? userProfile = env.GetUserProfile();
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                string nugetPluginsRoot = Path.Combine(userProfile, ".nuget", "plugins");
                DiscoverPluginSubdirectories(
                    Path.Combine(nugetPluginsRoot, "netcore"),
                    preferredExtension: ".dll",
                    fallbackExtension: env.IsWindows ? ".exe" : null,
                    env,
                    hasDotnetHost,
                    seenPluginNames,
                    seenPaths,
                    results
                );

                if (env.IsWindows)
                {
                    DiscoverPluginSubdirectories(
                        Path.Combine(nugetPluginsRoot, "netfx"),
                        preferredExtension: ".exe",
                        fallbackExtension: null,
                        env,
                        hasDotnetHost,
                        seenPluginNames,
                        seenPaths,
                        results
                    );
                }
            }

            if (env.IsWindows)
            {
                DiscoverVisualStudioPlugins(env, hasDotnetHost, seenPluginNames, seenPaths, results);
            }

            string? pathEnv = env.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(pathEnv))
            {
                foreach (string directory in SplitEnvPaths(pathEnv, env.PathSeparator))
                {
                    if (!env.DirectoryExists(directory))
                        continue;

                    foreach (string file in SafeEnumerateFiles(directory, env))
                    {
                        if (IsPathPluginFile(file, env))
                            TryAddDescriptor(file, hasDotnetHost, seenPaths, results);
                    }
                }
            }

            return results;
        }

        private static void DiscoverPluginSubdirectories(
            string rootDirectory,
            string preferredExtension,
            string? fallbackExtension,
            NuGetPluginDiscoveryEnvironment env,
            bool hasDotnetHost,
            HashSet<string> seenPluginNames,
            HashSet<string> seenPaths,
            List<NuGetPluginDescriptor> results
        )
        {
            if (!env.DirectoryExists(rootDirectory))
                return;

            foreach (string pluginDirectory in SafeEnumerateDirectories(rootDirectory, env))
            {
                string pluginName = Path.GetFileName(pluginDirectory);
                if (string.IsNullOrWhiteSpace(pluginName) || seenPluginNames.Contains(pluginName))
                    continue;

                string preferredFile = Path.Combine(pluginDirectory, pluginName + preferredExtension);
                if (
                    env.FileExists(preferredFile)
                    && TryAddDescriptor(preferredFile, hasDotnetHost, seenPaths, results)
                )
                {
                    seenPluginNames.Add(pluginName);
                    continue;
                }

                if (fallbackExtension is not null)
                {
                    string fallbackFile = Path.Combine(pluginDirectory, pluginName + fallbackExtension);
                    if (
                        env.FileExists(fallbackFile)
                        && TryAddDescriptor(fallbackFile, hasDotnetHost, seenPaths, results)
                    )
                    {
                        seenPluginNames.Add(pluginName);
                    }
                }
            }
        }

        private static void DiscoverVisualStudioPlugins(
            NuGetPluginDiscoveryEnvironment env,
            bool hasDotnetHost,
            HashSet<string> seenPluginNames,
            HashSet<string> seenPaths,
            List<NuGetPluginDescriptor> results
        )
        {
            string?[] programFilesRoots = [env.GetProgramFiles(), env.GetProgramFilesX86()];
            foreach (string? root in programFilesRoots)
            {
                if (string.IsNullOrWhiteSpace(root))
                    continue;

                string vsRoot = Path.Combine(root, "Microsoft Visual Studio");
                if (!env.DirectoryExists(vsRoot))
                    continue;

                List<string> versionDirs =
                [
                    .. SafeEnumerateDirectories(vsRoot, env)
                        .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase),
                ];

                foreach (string versionDir in versionDirs)
                {
                    foreach (string editionDir in SafeEnumerateDirectories(versionDir, env))
                    {
                        string pluginsDir = Path.Combine(
                            editionDir,
                            "Common7",
                            "IDE",
                            "CommonExtensions",
                            "Microsoft",
                            "NuGet",
                            "Plugins"
                        );
                        DiscoverPluginSubdirectories(
                            pluginsDir,
                            preferredExtension: ".exe",
                            fallbackExtension: null,
                            env,
                            hasDotnetHost,
                            seenPluginNames,
                            seenPaths,
                            results
                        );
                    }
                }
            }
        }

        private static bool TryAddDescriptor(
            string filePath,
            bool hasDotnetHost,
            HashSet<string> seenPaths,
            List<NuGetPluginDescriptor> results
        )
        {
            bool requiresDotnet = filePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
            if (requiresDotnet && !hasDotnetHost)
            {
                Logger.Debug(
                    $"Skipping NuGet .NET plugin '{filePath}' because no dotnet host was found."
                );
                return false;
            }

            string normalized = NormalizePath(filePath);
            if (!seenPaths.Add(normalized))
                return false;

            results.Add(new NuGetPluginDescriptor(normalized, requiresDotnet));
            return true;
        }

        private static bool IsPathPluginFile(string filePath, NuGetPluginDiscoveryEnvironment env)
        {
            string fileName = Path.GetFileName(filePath);
            if (!fileName.StartsWith(PathPluginPrefix, StringComparison.OrdinalIgnoreCase))
                return false;

            if (env.IsWindows)
            {
                return fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    || fileName.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
            }

            return env.IsUnixExecutable(filePath);
        }

        private static IEnumerable<string> SplitEnvPaths(string value, char separator)
        {
            foreach (string raw in value.Split(separator, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = raw.Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(trimmed))
                    yield return trimmed;
            }
        }

        private static IEnumerable<string> SafeEnumerateDirectories(
            string directory,
            NuGetPluginDiscoveryEnvironment env
        )
        {
            try
            {
                return env.EnumerateDirectories(directory).ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                return [];
            }
        }

        private static IEnumerable<string> SafeEnumerateFiles(
            string directory,
            NuGetPluginDiscoveryEnvironment env
        )
        {
            try
            {
                return env.EnumerateFiles(directory).ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                return [];
            }
        }

        private static HashSet<string> CreatePathSet(NuGetPluginDiscoveryEnvironment env) =>
            new(env.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        private static string NormalizePath(string path)
        {
            try
            {
                return Path.GetFullPath(path);
            }
            catch (Exception)
            {
                return path;
            }
        }
    }
}
