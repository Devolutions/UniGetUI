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
    public void CopyingSecurityIsAskedOnlyWhenTheFolderIsToBeProtected()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.DoesNotContain("/SEC", WindowsAdminFileInstaller.CreateStartInfo(@"C:\s", @"C:\d\f.json").ArgumentList);
        Assert.Contains("/SEC", WindowsAdminFileInstaller.CreateStartInfo(@"C:\s", @"C:\d\f.json", copySecurity: true).ArgumentList);
    }

    [Fact]
    public async Task TheCopyCommandGivesANewFolderTheProtectedCatalogAccess()
    {
        if (!OperatingSystem.IsWindows()) return;
        string staging = Path.Combine(_root, "staging");
        string destination = Path.Combine(_root, "Devolutions", "UniGetUI", "SoftwareCatalog.json");
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(Path.Combine(_root, "Devolutions"));
        await File.WriteAllTextAsync(Path.Combine(staging, "SoftwareCatalog.json"), "new");
        // The elevated copy can write into the protected folder it creates; this unelevated one
        // needs its own entry, which the copied access then carries too.
        var stagingSecurity = CatalogFolderSecurity.Protected();
        stagingSecurity.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(staging).SetAccessControl(stagingSecurity);
        try
        {
            var startInfo = WindowsAdminFileInstaller.CreateStartInfo(staging, destination, copySecurity: true);
            startInfo.Verb = "";
            startInfo.UseShellExecute = false;
            startInfo.CreateNoWindow = true;
            using var process = Process.Start(startInfo)!;
            await process.WaitForExitAsync();

            Assert.InRange(process.ExitCode, 0, 7);
            Assert.Equal("new", await File.ReadAllTextAsync(destination));
            AssertProtectedCatalogAccess(Path.GetDirectoryName(destination)!, WindowsIdentity.GetCurrent().User!.Value);
        }
        finally
        {
            CatalogFolderSecurity.Release(staging);
            if (Directory.Exists(Path.GetDirectoryName(destination)))
                CatalogFolderSecurity.Release(Path.GetDirectoryName(destination)!);
        }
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
            CatalogFolderSecurity.Release(folder);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void AssertProtectedCatalogAccess(string folder, string? extraFullControl = null)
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
        if (extraFullControl is not null)
            expected.Add((extraFullControl, FileSystemRights.FullControl, AccessControlType.Allow, false));
        Assert.Equal(expected, rules);
    }
}
