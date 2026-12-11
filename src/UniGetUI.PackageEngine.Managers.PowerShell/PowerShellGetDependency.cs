using System.Collections;
using System.Diagnostics;
using UniGetUI.Core.Data;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.Classes;

namespace UniGetUI.PackageEngine.Managers.PowerShellManager
{
    /// <summary>
    /// PowerShellGet provides Get-InstalledModule, Install-Module and the other commands the
    /// PowerShell 5.x manager runs. Some Windows builds ship Windows PowerShell 5.1 without it (an
    /// empty PowerShellGet\1.0.0.1 folder and no PackageManagement), and Windows PowerShell cannot
    /// install it with its own commands then. The install command downloads PackageManagement and
    /// PowerShellGet from the PowerShell Gallery into the user's Windows PowerShell module folder,
    /// the documented manual installation, after checking each package against the hash the gallery
    /// publishes for it.
    /// </summary>
    internal static class PowerShellGetDependency
    {
        internal const string Name = "PowerShellGet";

        internal readonly record struct GalleryPackage(
            string Name,
            string Version,
            string Sha512,
            string Url
        );

        // The last PowerShellGet 2 release and the PackageManagement version it requires. The
        // hashes are the PackageHash values the gallery publishes for these exact packages.
        internal static readonly GalleryPackage[] Packages =
        [
            new(
                "PackageManagement",
                "1.4.8.1",
                "WJa/auhJbq/YGt0y3CEhbe0PrQtIOVmPbJsEquqKH5A+bMUZ1+pDKRe0ZBSC11a9ULyUc9NiTpWWTjnz/Gm6OQ==",
                "https://www.powershellgallery.com/api/v2/package/PackageManagement/1.4.8.1"
            ),
            new(
                "PowerShellGet",
                "2.2.5",
                "Wkr3qmG2/w9Envo4To1EzXiZ1YZRWvnPe6JmwmpiWr8zwMDb4NR2zReYCvOaXHZNTKci51K+wD7UeKc6ODl8PA==",
                "https://www.powershellgallery.com/api/v2/package/PowerShellGet/2.2.5"
            ),
        ];

        internal const string UserModulesExpression =
            "[IO.Path]::Combine([Environment]::GetFolderPath('MyDocuments'), 'WindowsPowerShell', 'Modules')";

        internal const string IsInstalledCommand =
            "if (Get-Command Get-InstalledModule -ErrorAction SilentlyContinue) { exit 0 }; exit 1";

        internal const string ManualDownloadUrl =
            "https://learn.microsoft.com/powershell/gallery/how-to/working-with-packages/manual-download";

        public static ManagerDependency Create(PowerShell manager)
        {
            string script = BuildInstallScript(Packages, UserModulesExpression);
            return new ManagerDependency(
                Name,
                CoreData.PowerShell5,
                BuildInstallArguments(script),
                script,
                () => IsInstalledAsync(manager.Status.ExecutablePath, manager.PrepareProcessEnvironment),
                () => (manager.Status.ExecutablePath, BuildInstallArguments(script)),
                BuildManualInstallHint()
            );
        }

        internal static string BuildManualInstallHint() =>
            CoreTools.Translate(
                "Download PackageManagement {0} and PowerShellGet {1} from the PowerShell Gallery and extract them into {2}, as described here:",
                Packages[0].Version,
                Packages[1].Version,
                @"Documents\WindowsPowerShell\Modules"
            )
            + Environment.NewLine
            + ManualDownloadUrl;

        internal static string BuildInstallArguments(string script) =>
            $"-NoProfile -NonInteractive -Command \"{script}\"";

        /// <summary>
        /// Builds a one-line Windows PowerShell script that installs <paramref name="packages"/> into
        /// the folder <paramref name="modulesExpression"/> evaluates to. It calls .NET only, no
        /// cmdlet, because a Windows PowerShell started with PowerShell 7's module path cannot load
        /// the modules that hold cmdlets such as Invoke-WebRequest. Every package is downloaded and
        /// checked before any is extracted, so a failed download or hash check installs nothing.
        /// The script holds no double quote, so it can be passed in one quoted -Command argument.
        /// </summary>
        internal static string BuildInstallScript(
            IReadOnlyList<GalleryPackage> packages,
            string modulesExpression
        )
        {
            string list = string.Join(
                ", ",
                packages.Select(package =>
                    $"@({Quote(package.Name)}, {Quote(package.Version)}, {Quote(package.Sha512)}, {Quote(package.Url)})"
                )
            );

            return string.Join(
                " ",
                "$ErrorActionPreference = 'Stop';",
                "[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12;",
                "$null = [Reflection.Assembly]::Load('System.IO.Compression.FileSystem, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089');",
                $"$modules = {modulesExpression};",
                $"$packages = @({list});",
                "$archives = @{};",
                "try {",
                "foreach ($package in $packages) {",
                "$archive = [IO.Path]::GetTempFileName(); $archives[$package[0]] = $archive;",
                "[Net.WebClient]::new().DownloadFile($package[3], $archive);",
                "$hash = [Convert]::ToBase64String([Security.Cryptography.SHA512]::Create().ComputeHash([IO.File]::ReadAllBytes($archive)));",
                "if ($hash -ne $package[2]) { throw ('The download of ' + $package[0] + ' ' + $package[1] + ' does not match the hash the PowerShell Gallery publishes for it.') }",
                "};",
                "foreach ($package in $packages) {",
                "$target = [IO.Path]::Combine($modules, $package[0], $package[1]);",
                "if ([IO.Directory]::Exists($target)) { [IO.Directory]::Delete($target, $true) };",
                "[IO.Compression.ZipFile]::ExtractToDirectory($archives[$package[0]], $target);",
                "foreach ($entry in @('_rels', 'package')) { $path = [IO.Path]::Combine($target, $entry); if ([IO.Directory]::Exists($path)) { [IO.Directory]::Delete($path, $true) } };",
                "foreach ($entry in @('[Content_Types].xml', ($package[0] + '.nuspec'))) { [IO.File]::Delete([IO.Path]::Combine($target, $entry)) };",
                "'Installed ' + $package[0] + ' ' + $package[1] + ' to ' + $target",
                "}",
                "} finally { foreach ($archive in $archives.Values) { [IO.File]::Delete($archive) } }"
            );
        }

        internal static async Task<bool> IsInstalledAsync(
            string executablePath,
            Action<IDictionary<string, string?>> prepareEnvironment
        )
        {
            // Nearly every machine has both modules on disk, so look for their manifests in the
            // module path the manager prepares, and start Windows PowerShell only when one is
            // missing. On an affected build the PowerShellGet\1.0.0.1 folder is empty, so this
            // misses and the check below gives the real answer.
            Dictionary<string, string?> environment = new(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
                environment[(string)variable.Key] = (string?)variable.Value;
            prepareEnvironment(environment);
            if (
                environment.TryGetValue(WindowsPowerShellModulePath.VariableName, out string? modulePath)
                && modulePath is not null
                && RequiredModules.All(module => HasModuleManifest(modulePath, module))
            )
            {
                return true;
            }

            using Process process = new()
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = executablePath,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                },
            };
            process.StartInfo.ArgumentList.Add("-NoProfile");
            process.StartInfo.ArgumentList.Add("-NonInteractive");
            process.StartInfo.ArgumentList.Add("-ExecutionPolicy");
            process.StartInfo.ArgumentList.Add("Bypass");
            process.StartInfo.ArgumentList.Add("-Command");
            process.StartInfo.ArgumentList.Add(IsInstalledCommand);
            prepareEnvironment(process.StartInfo.Environment);

            process.Start();
            await Task.WhenAll(
                process.StandardOutput.ReadToEndAsync(),
                process.StandardError.ReadToEndAsync()
            );
            await process.WaitForExitAsync();
            return process.ExitCode == 0;
        }

        // PowerShellGet loads PackageManagement, so a usable PowerShellGet needs both.
        private static readonly string[] RequiredModules = ["PackageManagement", "PowerShellGet"];

        /// <summary>
        /// Whether a folder of <paramref name="modulePath"/> holds <paramref name="module"/>'s
        /// manifest, directly or in a version folder, where Windows PowerShell looks for it.
        /// </summary>
        internal static bool HasModuleManifest(string modulePath, string module)
        {
            string manifest = module + ".psd1";
            foreach (
                string entry in modulePath.Split(
                    Path.PathSeparator,
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
                )
            )
            {
                string folder = Path.Join(Environment.ExpandEnvironmentVariables(entry), module);
                try
                {
                    if (
                        File.Exists(Path.Join(folder, manifest))
                        || (
                            Directory.Exists(folder)
                            && Directory
                                .EnumerateDirectories(folder)
                                .Any(version => File.Exists(Path.Join(version, manifest)))
                        )
                    )
                    {
                        return true;
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // An unreadable folder only means the PowerShell check runs instead.
                }
            }

            return false;
        }

        private static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
    }
}
