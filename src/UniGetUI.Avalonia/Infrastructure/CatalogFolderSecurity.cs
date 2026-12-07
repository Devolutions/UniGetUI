using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace UniGetUI.Avalonia.Infrastructure;

/// <summary>
/// The access the machine-wide UniGetUI folder needs before the Devolutions Agent writes the
/// software catalog into it: SYSTEM and Administrators change it, every user reads it, and
/// nothing is inherited from ProgramData, which lets any user add entries. Users may traverse
/// subfolders but never execute the files in it. The Agent sets aside a folder that does not
/// match exactly, including one another account owns.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class CatalogFolderSecurity
{
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    /// <summary>FILE_GENERIC_READ | FILE_TRAVERSE (0x1200A9): reading and traversing a folder.</summary>
    internal const FileSystemRights FolderRead = FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize;

    /// <summary>FILE_GENERIC_READ (0x120089): reading a file without executing it.</summary>
    internal const FileSystemRights FileRead = FileSystemRights.Read | FileSystemRights.Synchronize;

    internal static DirectorySecurity Protected()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var (account, rights, inheritance, propagation) in new[]
        {
            (System, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None),
            (Administrators, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None),
            (Users, FolderRead, InheritanceFlags.ContainerInherit, PropagationFlags.None),
            (Users, FileRead, InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly),
        })
        {
            security.AddAccessRule(new FileSystemAccessRule(account, rights, inheritance, propagation,
                AccessControlType.Allow));
        }
        return security;
    }

    /// <summary>
    /// Creates <paramref name="folder"/> with <see cref="Protected"/> access; its parent is created
    /// normally. <paramref name="administratorsOwn"/> needs an elevated process.
    /// </summary>
    internal static void Create(string folder, bool administratorsOwn)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var security = Protected();
        if (administratorsOwn)
            security.SetOwner(Administrators);
        new DirectoryInfo(full).Create(security);
    }
}
