#if WINDOWS
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using UniGetUI.PackageEngine.Classes.Manager.Classes;
using UniGetUI.PackageEngine.Managers.PowerShellManager;

namespace UniGetUI.PackageEngine.Tests;

public sealed class PowerShellGetDependencyTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("unigetui-powershellget-");

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void ThePowerShellManagerDependsOnPowerShellGet()
    {
        var manager = new PowerShell();

        Assert.Equal(PowerShellGetDependency.Name, Assert.Single(manager.Dependencies).Name);
    }

    [Fact]
    public void InstallScriptExtractsCheckedPackagesWithoutTheirNuGetFiles()
    {
        string modules = Path.Join(_root.FullName, "Modules");
        PowerShellGetDependency.GalleryPackage[] packages =
        [
            CreatePackage("PackageManagement", "1.4.8.1"),
            CreatePackage("PowerShellGet", "2.2.5"),
        ];
        // A stale copy of a package is replaced, not merged with the new one.
        string stale = Path.Join(modules, "PowerShellGet", "2.2.5", "Stale.psm1");
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
        File.WriteAllText(stale, "");

        var (exitCode, output) = RunInstallScript(packages, modules);

        Assert.True(exitCode == 0, output);
        foreach (var package in packages)
        {
            string target = Path.Join(modules, package.Name, package.Version);
            Assert.Equal(
                $"{package.Name}.psd1",
                Path.GetFileName(Assert.Single(Directory.GetFileSystemEntries(target)))
            );
            Assert.Contains($"Installed {package.Name} {package.Version} to {target}", output);
        }
    }

    [Fact]
    public void InstallScriptInstallsNothingWhenAPackageDoesNotMatchItsHash()
    {
        string modules = Path.Join(_root.FullName, "Modules");
        PowerShellGetDependency.GalleryPackage[] packages =
        [
            CreatePackage("PackageManagement", "1.4.8.1"),
            CreatePackage("PowerShellGet", "2.2.5") with
            {
                Sha512 = Convert.ToBase64String(new byte[64]),
            },
        ];

        var (exitCode, output) = RunInstallScript(packages, modules);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("does not match the hash", output);
        Assert.False(Directory.Exists(modules), output);
    }

    [Fact]
    public void InstallScriptHasNoDoubleQuoteToBreakItsArgument()
    {
        string script = PowerShellGetDependency.BuildInstallScript(
            PowerShellGetDependency.Packages,
            PowerShellGetDependency.UserModulesExpression
        );

        Assert.DoesNotContain('"', script);
        Assert.Equal(
            $"-NoProfile -NonInteractive -Command \"{script}\"",
            PowerShellGetDependency.BuildInstallArguments(script)
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IsInstalledFollowsTheModulePathOfTheManager(bool withPowerShellGet)
    {
        string modules = Path.Join(_root.FullName, "Modules");
        Directory.CreateDirectory(modules);
        if (withPowerShellGet)
        {
            string module = Path.Join(modules, "PowerShellGet", "2.2.5");
            Directory.CreateDirectory(module);
            File.WriteAllText(
                Path.Join(module, "PowerShellGet.psd1"),
                "@{ ModuleVersion = '2.2.5'; RootModule = 'PowerShellGet.psm1';"
                + " FunctionsToExport = @('Get-InstalledModule') }"
            );
            File.WriteAllText(Path.Join(module, "PowerShellGet.psm1"), "function Get-InstalledModule {}");
        }

        bool installed = await PowerShellGetDependency.IsInstalledAsync(
            WindowsPowerShell,
            environment =>
            {
                environment["PSModulePath"] = modules;
                environment["PSExecutionPolicyPreference"] = "Bypass";
            }
        );

        Assert.Equal(withPowerShellGet, installed);
    }

    [Fact]
    public async Task IsInstalledDoesNotStartPowerShellWhenBothManifestsAreOnTheModulePath()
    {
        string modules = Path.Join(_root.FullName, "Modules");
        WriteManifest(Path.Join(modules, "PackageManagement", "1.0.0.1"), "PackageManagement");
        // A module can also sit directly in its folder, without a version folder.
        WriteManifest(Path.Join(modules, "PowerShellGet"), "PowerShellGet");
        string elsewhere = Directory.CreateDirectory(Path.Join(_root.FullName, "Elsewhere")).FullName;

        // Starting this path would throw, so a true result means no process was started.
        bool installed = await PowerShellGetDependency.IsInstalledAsync(
            Path.Join(_root.FullName, "missing-powershell.exe"),
            environment => environment["PSModulePath"] = elsewhere + Path.PathSeparator + modules
        );

        Assert.True(installed);
    }

    [Fact]
    public async Task IsInstalledAsksPowerShellWhenThePowerShellGetFolderIsEmpty()
    {
        // The affected Windows builds: an empty PowerShellGet\1.0.0.1 folder.
        string modules = Path.Join(_root.FullName, "Modules");
        WriteManifest(Path.Join(modules, "PackageManagement", "1.0.0.1"), "PackageManagement");
        Directory.CreateDirectory(Path.Join(modules, "PowerShellGet", "1.0.0.1"));

        Assert.False(PowerShellGetDependency.HasModuleManifest(modules, "PowerShellGet"));
        await Assert.ThrowsAnyAsync<System.ComponentModel.Win32Exception>(() =>
            PowerShellGetDependency.IsInstalledAsync(
                Path.Join(_root.FullName, "missing-powershell.exe"),
                environment => environment["PSModulePath"] = modules
            )
        );
    }

    [Fact]
    public void TheDialogShowsAShortHintWithTheManualDownloadPage()
    {
        ManagerDependency dependency = Assert.Single(new PowerShell().Dependencies);

        string hint = Assert.IsType<string>(dependency.ManualInstallHint);
        Assert.EndsWith(PowerShellGetDependency.ManualDownloadUrl, hint);
        Assert.True(hint.Length < 300, hint);
        Assert.True(dependency.FancyInstallCommand.Length > hint.Length);
    }

    private static void WriteManifest(string folder, string module)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Join(folder, $"{module}.psd1"), "@{ ModuleVersion = '1.0.0.1' }");
    }

    private static string WindowsPowerShell =>
        Path.Join(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    private PowerShellGetDependency.GalleryPackage CreatePackage(string name, string version)
    {
        string archive = Path.Join(_root.FullName, $"{name}.{version}.nupkg");
        using (ZipArchive zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            foreach (string entry in new[]
            {
                $"{name}.psd1",
                $"{name}.nuspec",
                "[Content_Types].xml",
                "_rels/.rels",
                "package/services/metadata/core-properties/properties.psmdcp",
            })
            {
                using var writer = new StreamWriter(zip.CreateEntry(entry).Open());
                writer.Write(entry);
            }
        }

        string hash = Convert.ToBase64String(SHA512.HashData(File.ReadAllBytes(archive)));
        return new(name, version, hash, new Uri(archive).AbsoluteUri);
    }

    // Runs the script with the arguments the missing-dependency dialog passes, in a Windows
    // PowerShell whose module path holds no module, as when it inherits PowerShell 7's path.
    private (int ExitCode, string Output) RunInstallScript(
        IReadOnlyList<PowerShellGetDependency.GalleryPackage> packages,
        string modules
    )
    {
        string emptyModulePath = Directory.CreateDirectory(Path.Join(_root.FullName, "NoModules")).FullName;
        string script = PowerShellGetDependency.BuildInstallScript(
            packages,
            "'" + modules.Replace("'", "''") + "'"
        );

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = WindowsPowerShell,
                Arguments = PowerShellGetDependency.BuildInstallArguments(script),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };
        process.StartInfo.Environment["PSModulePath"] = emptyModulePath;
        process.Start();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        string stdout = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(60000));
        return (process.ExitCode, stdout + stderr.GetAwaiter().GetResult());
    }
}
#endif
