using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using UniGetUI.Core.Tools;

namespace UniGetUI.Avalonia.Infrastructure;

[SupportedOSPlatform("windows")]
internal static class WindowsAdminFileInstaller
{
    private const int ErrorCancelled = 1223;
    private const int RobocopyFirstFailureCode = 8;

    /// <param name="protectNewFolder">
    /// When the destination folder does not exist yet, create it with
    /// <see cref="CatalogFolderSecurity.Protected"/> access: robocopy's /SEC gives a folder it creates
    /// the staging folder's access, and the elevated copy makes Administrators its owner.
    /// </param>
    public static async Task<bool> WriteAsync(string destination, string contents, bool protectNewFolder = false)
    {
        string stagingDirectory = Directory.CreateTempSubdirectory("unigetui-admin-write-").FullName;
        bool protectedStaging = false;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(stagingDirectory, Path.GetFileName(destination)), contents);
            bool secure = protectNewFolder && !Directory.Exists(Path.GetDirectoryName(destination));
            if (secure)
            {
                new DirectoryInfo(stagingDirectory).SetAccessControl(CatalogFolderSecurity.Protected());
                protectedStaging = true;
            }

            using var process = new Process { StartInfo = CreateStartInfo(stagingDirectory, destination, secure) };
            CoreTools.PrepareForegroundForElevation();
            try
            {
                process.Start();
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                return false;
            }
            await process.WaitForExitAsync();
            if (process.ExitCode >= RobocopyFirstFailureCode)
                throw new IOException(CoreTools.Translate("Could not copy the file to {0} as an administrator (robocopy exit code {1}).",
                    destination, process.ExitCode));
            return true;
        }
        finally
        {
            try
            {
                if (protectedStaging)
                    CatalogFolderSecurity.Release(stagingDirectory);
                Directory.Delete(stagingDirectory, recursive: true);
            }
            catch { }
        }
    }

    internal static ProcessStartInfo CreateStartInfo(string stagingDirectory, string destination, bool copySecurity = false)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "robocopy.exe"))
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        foreach (string argument in new[]
        {
            stagingDirectory, Path.GetDirectoryName(destination)!, Path.GetFileName(destination),
            "/IS", "/IT", "/R:0", "/W:0", "/NP", "/NJH", "/NJS",
        })
            startInfo.ArgumentList.Add(argument);
        if (copySecurity)
            startInfo.ArgumentList.Add("/SEC");
        return startInfo;
    }
}
