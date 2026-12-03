using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using UniGetUI.Avalonia.Infrastructure;

namespace UniGetUI.Tests;

public sealed class WindowsAdminFileInstallerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), nameof(WindowsAdminFileInstallerTests), Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void ElevatesTheSystemRobocopyWithoutAShell()
    {
        if (!OperatingSystem.IsWindows()) return;
        var startInfo = WindowsAdminFileInstaller.CreateStartInfo(@"C:\Staging Dir", @"C:\Program Data\Org & Co\SoftwareCatalog.json");
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "robocopy.exe"), startInfo.FileName);
        Assert.Equal("runas", startInfo.Verb);
        Assert.True(startInfo.UseShellExecute);
        Assert.Equal(ProcessWindowStyle.Hidden, startInfo.WindowStyle);
        Assert.Equal([@"C:\Staging Dir", @"C:\Program Data\Org & Co", "SoftwareCatalog.json"], startInfo.ArgumentList.Take(3));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheCopyCommandCreatesTheFolderAndReplacesTheFile(bool destinationExists)
    {
        if (!OperatingSystem.IsWindows()) return;
        string staging = Path.Combine(_root, "staging dir");
        string destination = Path.Combine(_root, "dest & folder", "nested", "SoftwareCatalog.json");
        Directory.CreateDirectory(staging);
        await File.WriteAllTextAsync(Path.Combine(staging, "SoftwareCatalog.json"), "new");
        if (destinationExists)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await File.WriteAllTextAsync(destination, "old contents");
            File.SetLastWriteTimeUtc(destination, DateTime.UtcNow.AddDays(1));
        }

        var startInfo = WindowsAdminFileInstaller.CreateStartInfo(staging, destination);
        startInfo.Verb = "";
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        using var process = Process.Start(startInfo)!;
        await process.WaitForExitAsync();

        Assert.InRange(process.ExitCode, 0, 7);
        Assert.Equal("new", await File.ReadAllTextAsync(destination));
    }

    [Fact]
    public void TheEditorCreatesTheFolderWithTheProtectedCatalogAccess()
    {
        if (!OperatingSystem.IsWindows()) return;
        string folder = Path.Combine(_root, "Devolutions", "UniGetUI");
        CatalogFolderSecurity.Create(folder, administratorsOwn: false);
        try
        {
            AssertProtectedCatalogAccess(folder);
            Assert.False(new DirectoryInfo(Path.GetDirectoryName(folder)!).GetAccessControl().AreAccessRulesProtected);
        }
        finally
        {
            // The test owns the folder, so it can take back full control to delete it.
            var release = new DirectorySecurity();
            release.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            release.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(folder).SetAccessControl(release);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void AssertProtectedCatalogAccess(string folder)
    {
        var security = new DirectoryInfo(folder).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        // Windows reports Synchronize on some entries and not others; it is not part of the policy.
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Select(rule => (
                ((SecurityIdentifier)rule.IdentityReference).Value,
                rule.FileSystemRights | FileSystemRights.Synchronize,
                rule.AccessControlType,
                rule.IsInherited))
            .ToHashSet();
        var expected = new HashSet<(string, FileSystemRights, AccessControlType, bool)>
        {
            ("S-1-5-18", FileSystemRights.FullControl, AccessControlType.Allow, false),
            ("S-1-5-32-544", FileSystemRights.FullControl, AccessControlType.Allow, false),
            ("S-1-5-32-545", FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, AccessControlType.Allow, false),
        };
        Assert.Equal(expected, rules);
    }
}
