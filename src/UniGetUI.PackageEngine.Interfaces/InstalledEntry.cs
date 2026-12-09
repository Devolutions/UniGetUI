namespace UniGetUI.PackageEngine.Interfaces;

/// <summary>The registry hive holding an Apps and Features (ARP) entry.</summary>
public enum ArpHive
{
    /// <summary>HKEY_LOCAL_MACHINE.</summary>
    Machine,

    /// <summary>HKEY_CURRENT_USER of the user who ran the scan.</summary>
    User,
}

/// <summary>The registry view an Apps and Features entry was read from.</summary>
public enum ArpView
{
    Registry64,

    /// <summary>The WOW64 view (WOW6432Node).</summary>
    Registry32,
}

/// <summary>
/// The system entry a package manager matched an installation to during its installed scan.
/// It points at evidence and proves nothing by itself: a consumer re-reads the entry it names.
/// </summary>
public abstract record InstalledEntry
{
    private protected InstalledEntry() { }
}

/// <summary>An entry under <c>SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall</c>.</summary>
/// <param name="Key">The subkey name, verbatim.</param>
public sealed record ArpInstalledEntry(ArpHive Hive, ArpView View, string Key) : InstalledEntry;

/// <summary>An MSIX package registered for the user who ran the scan.</summary>
public sealed record MsixInstalledEntry(string PackageFamilyName, string PackageFullName) : InstalledEntry;
