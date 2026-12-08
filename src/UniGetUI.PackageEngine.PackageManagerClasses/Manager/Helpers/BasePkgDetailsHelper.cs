using UniGetUI.Core.IconEngine;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;

namespace UniGetUI.PackageEngine.Classes.Manager.BaseProviders
{
    public abstract class BasePkgDetailsHelper : IPackageDetailsHelper
    {
        protected IPackageManager Manager;

        public BasePkgDetailsHelper(IPackageManager manager)
        {
            Manager = manager;
        }

        protected void RequireShellSafeId(IPackage package)
        {
            if (!CoreTools.IsOptionSafeIdentifier(package.Id, Manager.IdentifiersAreQuotedOnCommandLine))
                throw new InvalidOperationException(
                    $"Refusing to look up package \"{package.Id}\" on manager {Manager.Name}: the identifier would be read as a command-line option or split into further arguments."
                );

            if (
                Manager.CommandLineIsShellInterpreted
                && !CoreTools.IsValidPackageIdentifier(package.Id)
            )
                throw new InvalidOperationException(
                    $"Refusing to look up package \"{package.Id}\" on manager {Manager.Name}: the identifier is not a valid package identifier and this manager's command line is interpreted by a shell."
                );
        }

        public void GetDetails(IPackageDetails details) => GetDetails(details, secondAttempt: false);

        private void GetDetails(IPackageDetails details, bool secondAttempt)
        {
            if (!Manager.IsReady())
            {
                Logger.Warn(
                    $"Manager {Manager.Name} is disabled but yet GetPackageDetails was called"
                );
                return;
            }
            try
            {
                RequireShellSafeId(details.Package);
                GetDetails_UnSafe(details);
                Logger.Info(
                    $"Loaded details for package {details.Package.Id} on manager {Manager.Name}"
                );
            }
            catch (Exception e)
            {
                if (!secondAttempt && Manager.TryReloadMissingExecutable())
                {
                    GetDetails(details, secondAttempt: true);
                    return;
                }

                Logger.Error("Error finding installed packages on manager " + Manager.Name);
                Logger.Error(e);
            }
        }

        public IReadOnlyList<string> GetVersions(IPackage package) =>
            GetVersions(package, secondAttempt: false);

        private IReadOnlyList<string> GetVersions(IPackage package, bool secondAttempt)
        {
            if (!Manager.IsReady())
            {
                Logger.Warn(
                    $"Manager {Manager.Name} is disabled but yet GetPackageVersions was called"
                );
                return [];
            }
            try
            {
                RequireShellSafeId(package);
                if (Manager.Capabilities.SupportsCustomVersions && !Manager.Capabilities.CanListVersions)
                    return [];

                if (Manager.Capabilities.SupportsCustomVersions)
                {
                    var result = GetInstallableVersions_UnSafe(package);
                    Logger.Debug(
                        $"Found {result.Count} versions for package Id={package.Id} on manager {Manager.Name}"
                    );
                    return result;
                }

                Logger.Warn(
                    $"Manager {Manager.Name} does not support version retrieving, this method should have not been called"
                );
                return [];
            }
            catch (Exception e)
            {
                if (!secondAttempt && Manager.TryReloadMissingExecutable())
                {
                    return GetVersions(package, secondAttempt: true);
                }

                Logger.Error(
                    $"Error finding available package versions for package {package.Id} on manager "
                        + Manager.Name
                );
                Logger.Error(e);
                return [];
            }
        }

        public CacheableIcon? GetIcon(IPackage package)
        {
            try
            {
                RequireShellSafeId(package);

                // Load native icon
                if (Manager.Capabilities.SupportsCustomPackageIcons)
                {
                    var nativeIcon = GetIcon_UnSafe(package);
                    if (nativeIcon is not null)
                    {
                        return nativeIcon;
                    }
                }

                foreach (string lookupId in GetIconDatabaseLookupIds(package))
                {
                    string? iconUrl = IconDatabase.Instance.GetIconUrlForId(lookupId);
                    if (iconUrl is not null)
                        return new CacheableIcon(new Uri(iconUrl));
                }

                return null;
            }
            catch (Exception e)
            {
                Logger.Error(
                    $"Error when loading the package icon for the package {package.Id} on manager "
                        + Manager.Name
                );
                Logger.Error(e);
                return null;
            }
        }

        public IReadOnlyList<Uri> GetScreenshots(IPackage package)
        {
            try
            {
                RequireShellSafeId(package);

                IReadOnlyList<Uri> URIs = [];

                // Load native screenshots
                if (Manager.Capabilities.SupportsCustomPackageScreenshots)
                {
                    URIs = GetScreenshots_UnSafe(package);
                }
                else
                {
                    Logger.Debug($"Manager {Manager.Name} does not support native screenshots");
                }

                // Try to get exact screenshots for this package
                if (!URIs.Any())
                {
                    foreach (string lookupId in GetIconDatabaseLookupIds(package))
                    {
                        string[] UrlArray = IconDatabase.Instance.GetScreenshotsUrlForId(
                            lookupId
                        );
                        List<Uri> UriList = [];
                        foreach (string url in UrlArray)
                        {
                            if (url != "")
                                UriList.Add(new Uri(url));
                        }

                        if (UriList.Count > 0)
                        {
                            URIs = UriList;
                            break;
                        }
                    }
                }

                Logger.Info($"Found {URIs.Count} screenshots for package Id={package.Id}");
                return URIs;
            }
            catch (Exception e)
            {
                Logger.Error(
                    $"Error when loading the package icon for the package {package.Id} on manager "
                        + Manager.Name
                );
                Logger.Error(e);
                return [];
            }
        }

        private IEnumerable<string> GetIconDatabaseLookupIds(IPackage package)
        {
            yield return Manager.Name + "." + package.Id;

            if (Manager.Name == "Winget")
            {
                yield return package.Id;
            }

            yield return package.GetIconId();
        }

        protected abstract void GetDetails_UnSafe(IPackageDetails details);
        protected abstract IReadOnlyList<string> GetInstallableVersions_UnSafe(IPackage package);
        protected abstract CacheableIcon? GetIcon_UnSafe(IPackage package);
        protected abstract IReadOnlyList<Uri> GetScreenshots_UnSafe(IPackage package);
        protected abstract string? GetInstallLocation_UnSafe(IPackage package);

        protected virtual string? GetOwnedInstallLocation_UnSafe(IPackage package) => null;

        public string? GetOwnedInstallLocation(IPackage package)
        {
            try
            {
                RequireShellSafeId(package);
                string? path = GetOwnedInstallLocation_UnSafe(package);
                return path is not null && Directory.Exists(path) ? path : null;
            }
            catch (Exception ex)
            {
                Logger.Warn(
                    $"Could not find the folder owned by package Id={package.Id} with Manager={package.Manager.Name}"
                );
                Logger.Warn(ex);
                return null;
            }
        }

        public string? GetInstallLocation(IPackage package)
        {
            try
            {
                RequireShellSafeId(package);
                string? path = GetInstallLocation_UnSafe(package);
                if (path is not null && !Directory.Exists(path))
                {
                    Logger.Warn(
                        $"Path returned by the package manager \"{path}\" did not exist while loading package install location for package Id={package.Id} with Manager={package.Manager.Name}"
                    );
                    path = null;
                }

                // Manager-agnostic fallback: most Windows installers register an "Add/Remove
                // programs" entry regardless of which manager ran them, so try to locate the
                // package there when the manager's own logic came up empty. No-op on non-Windows.
                path ??= ArpRegistryHelper.ResolveByName(package.Name, package.Id);

                return path;
            }
            catch (Exception ex)
            {
                Logger.Error(
                    $"An error occurred while loading package install location for package Id={package.Id} with Manager={package.Manager.Name}"
                );
                Logger.Error(ex);
                return null;
            }
        }
    }
}
