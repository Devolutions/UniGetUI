using System.ComponentModel;
using UniGetUI.Core.Tools;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine.Classes.Serializable;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Structs;

namespace UniGetUI.PackageEngine.Interfaces
{
    public interface IPackage : INotifyPropertyChanged, IEquatable<IPackage>
    {
        public IPackageDetails Details { get; }
        public PackageTag Tag { get; set; }
        public bool IsChecked { get; set; }
        public string Name { get; }
        public string Id { get; }
        public string VersionString { get; }

        /// <summary>
        /// Whether <see cref="VersionString"/> names an actual version rather than text shown in
        /// the UI in place of one. An imported package with no pinned version reports the
        /// translated "Latest" there, which is not a version and is more than one word in several
        /// languages, so it must never be substituted into a command line.
        /// </summary>
        public bool HasConcreteVersion { get; }
        public bool InstalledVersionIsUnverified { get; }
        public bool RequiresReinstallToUpdate { get; }

        /// <summary>
        /// Why updating this package replaces the installation instead of upgrading it in place,
        /// when the manager can say more than the generic reinstall notice. Null leaves the
        /// generic text in place.
        /// </summary>
        public string? ReinstallNotice => null;
        public CoreTools.Version NormalizedVersion { get; }
        public CoreTools.Version NormalizedNewVersion { get; }
        public IManagerSource Source { get; }
        public IPackageManager Manager { get; }
        public Guid? RemoteHostId { get; }
        public string NewVersionString { get; }
        public bool IsUpgradable { get; }
        public ref OverridenInstallationOptions OverridenOptions { get; }

        /// <summary>
        /// The scope the manager reported for this installation, or null when it did not report one.
        /// Unlike <see cref="OverridenOptions"/>, it never changes after construction. A manager-relative
        /// label such as <c>Global</c> is kept as reported and does not prove machine-wide ownership.
        /// </summary>
        public string? ReportedScope => null;

        /// <summary>
        /// The system entry the manager's installed scan matched this installation to, or null when
        /// it named none. Like <see cref="InstallLocation"/>, it is evidence to re-check, not a verdict.
        /// </summary>
        public InstalledEntry? InstalledEntry => null;

        /// <summary>
        /// The folder the manager's installed scan placed this installation in, as an absolute path,
        /// or null when the scan did not say. It may be a root shared with other packages of the
        /// same manager and scope.
        /// </summary>
        public string? InstallLocation => null;

        /// <summary>
        /// Like <see cref="GetVersionedHash"/>, but keyed on the canonical source name (the display name omits
        /// it for managers without custom sources) and also distinguishing installations that differ by <see cref="ReportedScope"/>. Unknown scope has its own identity.
        /// </summary>
        public long GetInstalledIdentityHash();

        /// <summary>
        /// <see cref="ReportedScope"/> compared case-insensitively; null when it is null or blank (unknown).
        /// </summary>
        public string? NormalizedReportedScope => NormalizeReportedScope(ReportedScope);

        public static string? NormalizeReportedScope(string? scope) =>
            string.IsNullOrWhiteSpace(scope) ? null : scope.ToLowerInvariant();

        /// <summary>
        /// A location reported by a manager, trimmed and unquoted, or null unless it is a plain local
        /// drive path (<c>C:\...</c>): never a UNC, device or relative path, and with no other colon.
        /// </summary>
        public static string? NormalizeInstallLocation(string? location)
        {
            string? trimmed = location?.Trim();
            if (trimmed is { Length: >= 2 } && trimmed[0] == '"' && trimmed[^1] == '"')
                trimmed = trimmed[1..^1].Trim();
            return trimmed is { Length: >= 3 }
                && char.IsAsciiLetter(trimmed[0])
                && trimmed[1] == ':'
                && trimmed[2] == '\\'
                && trimmed.IndexOf(':', 2) < 0
                && trimmed.IndexOfAny(Path.GetInvalidPathChars()) < 0
                && !trimmed.Contains('\0')
                && !trimmed.Contains('/')
                ? trimmed
                : null;
        }

        /// <summary>
        /// Whether a registry subkey name can be sent as an Apps and Features key: 1 to 255
        /// characters with no backslash and no NUL.
        /// </summary>
        public static bool IsValidArpKey(string? key) =>
            key is { Length: >= 1 and <= 255 } && key.IndexOfAny(['\\', '\0']) < 0;

        /// <summary>
        /// Whether an MSIX package family or full name can be sent: nonempty, with no backslash and no NUL.
        /// </summary>
        public static bool IsValidMsixName(string? name) =>
            !string.IsNullOrEmpty(name) && name.IndexOfAny(['\\', '\0']) < 0;

        public string AutomationName { get; }

        /// <summary>
        /// Returns an identifier that can be used to compare different package instances that refer to the same package.
        /// What is taken into account:
        ///    - Remote host (if any)
        ///    - Manager and Source
        ///    - Package Identifier
        /// For more specific comparison use GetVersionedHash()
        /// </summary>
        public long GetHash();

        /// <summary>
        /// Returns an identifier that can be used to compare different package instances that refer to the same package.
        /// What is taken into account:
        ///    - Manager and Source
        ///    - Package Identifier
        ///    - Package version
        ///    - Package new version (if any)
        /// </summary>
        public long GetVersionedHash();

        /// <summary>
        /// Check whether two packages are **REALLY** the same package.
        /// What is taken into account:
        ///    - Manager and Source
        ///    - Package Identifier
        ///    - Package version
        ///    - Package new version (if any)
        /// </summary>
        public bool Equals(object? other);

        /// <summary>
        /// Check whether two package instances represent the same package.
        /// What is taken into account:
        ///    - Manager and Source
        ///    - Package Identifier
        /// For more specific comparison use package.Equals(object? other)
        /// </summary>
        /// <param name="other">A package</param>
        /// <returns>Whether the two instances refer to the same instance</returns>
        public bool IsEquivalentTo(IPackage? other);

        /// <summary>
        /// Load the package's normalized icon id,
        /// </summary>
        /// <returns>a string with the package's normalized icon id</returns>
        public string GetIconId();

        /// <summary>
        /// Get the package's icon url. If the package has no icon, a fallback image is returned.
        /// After calling this method, the returned URL points to a location on the local machine
        /// </summary>
        /// <returns>An always-valid URI object, pointing to a file:// or to a ms-appx:// URL</returns>
        public Uri GetIconUrl();

        /// <summary>
        /// Get the package's icon url. If the package has no icon, null is returned.
        /// After calling this method, the returned URL (if any) points to a location on the local machine
        /// </summary>
        /// <returns>An always-valid URI object, pointing to a file:// or to a ms-appx:// URL</returns>
        public Uri? GetIconUrlIfAny();

        /// <summary>
        /// Retrieves a list og URIs representing the available screenshots for this package.
        /// </summary>
        public IReadOnlyList<Uri> GetScreenshots();

        /// <summary>
        /// Adds the package to the ignored updates list. If no version is provided, all updates are ignored.
        /// Calling this method will override older ignored updates.
        /// </summary>
        public Task AddToIgnoredUpdatesAsync(string version = "*");

        /// <summary>
        /// Removes the package from the ignored updates list, either if it is ignored for all updates or for a specific version only.
        /// </summary>
        public Task RemoveFromIgnoredUpdatesAsync();

        /// <summary>
        /// Returns true if the package's updates are ignored. If the version parameter
        /// is passed it will be checked if that version is ignored. Please note that if
        /// all updates are ignored, calling this method with a specific version will
        /// still return true, although the passed version is not explicitly ignored.
        /// </summary>
        public Task<bool> HasUpdatesIgnoredAsync(string version = "*");

        /// <summary>
        /// Returns (as a string) the version for which a package has been ignored. When no versions
        /// are ignored, an empty string will be returned; and when all versions are ignored an asterisk
        /// will be returned.
        /// </summary>
        public Task<string> GetIgnoredUpdatesVersionAsync();

        /// <summary>
        /// Returns the corresponding installed Package object. Will return null if not applicable
        /// </summary>
        /// <returns>a Package object if found, null if not</returns>
        public IReadOnlyList<IPackage> GetInstalledPackages();

        /// <summary>
        /// Returns the corresponding available Package object. Will return null if not applicable
        /// </summary>
        /// <returns>a Package object if found, null if not</returns>
        public IPackage? GetAvailablePackage();

        /// <summary>
        /// Returns the corresponding upgradable Package object. Will return null if not applicable
        /// </summary>
        /// <returns>a Package object if found, null if not</returns>
        public IPackage? GetUpgradablePackage();

        /// <summary>
        /// Sets the package tag. You may as well use the Tag property.
        /// This function is used for compatibility with the ? operator
        /// </summary>
        public void SetTag(PackageTag tag);

        /// <summary>
        /// Checks whether a new version of this package is installed
        /// </summary>
        public bool NewerVersionIsInstalled();

        /// <summary>
        /// Gets the installer file name for this package
        /// </summary>
        /// <returns></returns>
        public Task<string?> GetInstallerFileName();

        /// <summary>
        /// Checks whether a new update of this package is a minor update or not, according to
        /// <paramref name="level"/> — the 1-based version-number position (2=Minor, 3=Patch, 4=Remainder)
        /// from which a change is still considered minor.
        /// </summary>
        /// <returns>False if the most significant changed component is more significant than <paramref name="level"/> or the update doesn't exist, true otherwise</returns>
        public bool IsUpdateMinor(int level = InstallOptions.DefaultSkipMinorLevel);

        public bool IsUpdateMajor();

        /// <summary>
        /// Gets the applicable install options for this package
        /// </summary>
        /// <returns>The package install options, or, if not overriden, the manager install options</returns>
        public Task<InstallOptions> GetInstallOptions();

        public Task<SerializablePackage> AsSerializableAsync();

        public SerializableIncompatiblePackage AsSerializable_Incompatible();
    }
}
