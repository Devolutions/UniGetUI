using System.Diagnostics;
using UniGetUI.Core.Data;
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

        public static ManagerDependency Create(PowerShell manager)
        {
            string script = BuildInstallScript(Packages, UserModulesExpression);
            return new ManagerDependency(
                Name,
                CoreData.PowerShell5,
                BuildInstallArguments(script),
                script,
                () => IsInstalledAsync(manager.Status.ExecutablePath, manager.PrepareProcessEnvironment),
                () => (manager.Status.ExecutablePath, BuildInstallArguments(script))
            );
        }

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

        private static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
    }
}
