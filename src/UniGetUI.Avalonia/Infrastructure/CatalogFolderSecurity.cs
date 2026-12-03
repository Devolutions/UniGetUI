using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace UniGetUI.Avalonia.Infrastructure;

/// <summary>
/// The access the machine-wide UniGetUI folder needs before the Devolutions Agent writes the
/// software catalog into it: SYSTEM and Administrators change it, every user reads it, and
/// nothing is inherited from ProgramData, which lets any user add entries. The Agent sets aside
/// a folder that does not match, including one another account owns.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class CatalogFolderSecurity
{
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    internal static DirectorySecurity Protected()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var (account, rights) in new[]
        {
            (System, FileSystemRights.FullControl),
            (Administrators, FileSystemRights.FullControl),
            (Users, FileSystemRights.ReadAndExecute),
        })
        {
            security.AddAccessRule(new FileSystemAccessRule(account, rights,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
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

    /// <summary>Gives the current user back full control of a folder it owns, so it can be deleted.</summary>
    internal static void Release(string folder)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
            AccessControlType.Allow));
        new DirectoryInfo(folder).SetAccessControl(security);
    }
}
