using System.Diagnostics.CodeAnalysis;
using UniGetUI.Core.Logging;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.BunManager;
using UniGetUI.PackageEngine.Managers.CargoManager;
using UniGetUI.PackageEngine.Managers.DotNetManager;
using UniGetUI.PackageEngine.Managers.NpmManager;
using UniGetUI.PackageEngine.Managers.PipManager;
using UniGetUI.PackageEngine.Managers.PowerShell7Manager;
using UniGetUI.PackageEngine.Managers.UvManager;
using UniGetUI.PackageEngine.Managers.VcpkgManager;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;
#if WINDOWS
using UniGetUI.PackageEngine.Managers.ChocolateyManager;
using UniGetUI.PackageEngine.Managers.MicrosoftStoreManager;
using UniGetUI.PackageEngine.Managers.PowerShellManager;
using UniGetUI.PackageEngine.Managers.ScoopManager;
using UniGetUI.PackageEngine.Managers.WingetManager;
using UniGetUI.PackageEngine.Managers.WinInstallerManager;
#else
using UniGetUI.PackageEngine.Managers.AptManager;
using UniGetUI.PackageEngine.Managers.AurManager;
using UniGetUI.PackageEngine.Managers.DnfManager;
using UniGetUI.PackageEngine.Managers.HomebrewManager;
using UniGetUI.PackageEngine.Managers.MacPkgManager;
using UniGetUI.PackageEngine.Managers.MacPortsManager;
using UniGetUI.PackageEngine.Managers.PacmanManager;
using UniGetUI.PackageEngine.Managers.SnapManager;
using UniGetUI.PackageEngine.Managers.FlatpakManager;
#endif

namespace UniGetUI.PackageEngine
{
    /// <summary>
    /// The interface/entry point for the UniGetUI Package Engine
    /// </summary>
    public static class PEInterface
    {
        private const int ManagerLoadTimeout = 60; // 60 seconds timeout for Package Manager initialization (in seconds)
#if WINDOWS
        public static readonly WinGet? WinGet = Create(() => new WinGet());
        public static readonly MicrosoftStore? MicrosoftStore = Create(() => new MicrosoftStore());
        public static readonly Scoop? Scoop = Create(() => new Scoop());
        public static readonly Chocolatey? Chocolatey = Create(() => new Chocolatey());
        public static readonly WinInstaller? WinInstaller = Create(() => new WinInstaller());
#endif
        public static readonly Npm? Npm = Create(() => new Npm());
        public static readonly Bun? Bun = Create(() => new Bun());
        public static readonly Pip? Pip = Create(() => new Pip());
        public static readonly Uv? Uv = Create(() => new Uv());
        public static readonly DotNet? DotNet = Create(() => new DotNet());
        public static readonly PowerShell7? PowerShell7 = Create(() => new PowerShell7());
#if WINDOWS
        public static readonly PowerShell? PowerShell = Create(() => new PowerShell());
#endif
        public static readonly Cargo? Cargo = Create(() => new Cargo());
        public static readonly Vcpkg? Vcpkg = Create(() => new Vcpkg());
#if !WINDOWS
        public static readonly Apt? Apt = Create(() => new Apt());
        public static readonly Dnf? Dnf = Create(() => new Dnf());
        public static readonly Pacman? Pacman = Create(() => new Pacman());
        public static readonly Aur? Aur = Create(() => new Aur());
        public static readonly Homebrew? Homebrew = Create(() => new Homebrew());
        public static readonly MacPkg? MacPkg = Create(() => new MacPkg());
        public static readonly MacPorts? MacPorts = Create(() => new MacPorts());
        public static readonly Snap? Snap = Create(() => new Snap());
        public static readonly Flatpak? Flatpak = Create(() => new Flatpak());
#endif

        public static readonly IPackageManager[] Managers = CreateManagers();

        // A single manager that fails to construct must not take down the whole engine (and with it
        // the app, via TypeInitializationException). Log it and leave the field null; CreateManagers
        // drops nulls so the rest of the managers stay usable.
        private static T? Create<T>(Func<T> factory) where T : class, IPackageManager
        {
            try
            {
                return factory();
            }
            catch (Exception ex)
            {
                // Logging runs inside its own guard: this method must never throw, or it would
                // re-trigger the TypeInitializationException it exists to prevent (it runs from
                // a static field initializer).
                try
                {
                    Logger.Error($"Failed to construct package manager {typeof(T).Name}; it will be unavailable this session.");
                    Logger.Error(ex);
                }
                catch { /* swallow: never let static initialization fail */ }
                return null;
            }
        }

#if !WINDOWS
        private static void ReloadInstalledPackagesWhenAurFinishesLate(Dictionary<IPackageManager, Task> initializeTasks)
        {
            if (Aur is null || !initializeTasks.TryGetValue(Aur, out Task? aurInitialization) || aurInitialization.IsCompleted)
                return;

            _ = aurInitialization.ContinueWith(
                _ =>
                {
                    if (Aur.IsReady())
                        _ = InstalledPackagesLoader.Instance.ReloadPackages();
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default
            );
        }
#endif

        private static IPackageManager[] CreateManagers()
        {
            List<IPackageManager?> candidates = [Npm, Bun, Pip, Uv, Cargo, Vcpkg, DotNet, PowerShell7];
#if WINDOWS
            candidates.InsertRange(0, [WinGet, MicrosoftStore, WinInstaller, Scoop, Chocolatey]);
            candidates.Add(PowerShell);
            if (WinGet is not null && MicrosoftStore is not null)
            {
                // WinGet comes first: the Microsoft Store manager leaves out the apps and updates
                // WinGet already lists.
                MicrosoftStore.WinGetInstalledRows = wait => WinGet.IsReady() ? WinGet.PeekInstalledRows(wait) : null;
                MicrosoftStore.WinGetUpdateRows = wait => WinGet.IsReady() ? WinGet.PeekUpdateRows(wait) : null;
                // Store apps no catalog claimed are listed by WinGet under their MSIX local
                // identifier; show them under their Store Product ID instead.
                WinGet.StoreProductIdForMsixId = MicrosoftStore.ResolveWinGetMsixProductId;
            }
#else
            candidates.Insert(0, Homebrew);
            if (OperatingSystem.IsMacOS())
            {
                candidates.Insert(1, MacPkg);
                candidates.Insert(2, MacPorts);
            }
            if (OperatingSystem.IsLinux())
            {
                var families = ReadLinuxDistroFamilies();
                // If /etc/os-release is unreadable, include both as a safe fallback.
                bool unknown = families.Count == 0;
                if (unknown || families.Contains("debian") || families.Contains("ubuntu"))
                    candidates.Add(Apt);
                if (unknown || families.Contains("fedora") || families.Contains("rhel") || families.Contains("centos"))
                    candidates.Add(Dnf);
                if (unknown || families.Contains("arch"))
                {
                    candidates.Add(Pacman);
                    candidates.Add(Aur);
                    if (Pacman is not null && Aur is not null)
                        Pacman.ForeignPackagesListedElsewhere = Aur.IsReady;
                }
                if (unknown || families.Contains("ubuntu") || families.Contains("debian") || families.Contains("fedora") || families.Contains("arch"))
                {
                    candidates.Add(Snap);
                    candidates.Add(Flatpak);
                }
            }
#endif
            List<IPackageManager> managers = [];
            foreach (IPackageManager? manager in candidates)
                if (manager is not null)
                    managers.Add(manager);
            return [.. managers];
        }

        public static void LoadLoaders()
        {
            DiscoverablePackagesLoader.Instance = new DiscoverablePackagesLoader(Managers);
            InstalledPackagesLoader.Instance = new InstalledPackagesLoader(Managers);
            UpgradablePackagesLoader.Instance = new UpgradablePackagesLoader(Managers);
            PackageBundlesLoader.Instance = new PackageBundlesLoader_I(Managers);
        }

        private static volatile bool _managersLoaded;

        /// <summary>True once <see cref="LoadManagers"/> has finished, including after a timeout.</summary>
        public static bool AreManagersLoaded => _managersLoaded;

        /// <summary>Raised once, from a background thread, when <see cref="AreManagersLoaded"/> becomes true.</summary>
        public static event EventHandler? ManagersLoaded;

        private static readonly TaskCompletionSource _managersLoadedCompletion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static Task WhenManagersLoaded => _managersLoadedCompletion.Task;

        public static void LoadManagers()
        {
            try
            {
                Dictionary<IPackageManager, Task> initializeTasks = [];

                foreach (IPackageManager manager in Managers)
                {
                    initializeTasks[manager] = Task.Run(manager.Initialize);
                }

                Task ManagersMegaTask = Task.WhenAll(initializeTasks.Values);

                if (!ManagersMegaTask.Wait(TimeSpan.FromSeconds(ManagerLoadTimeout)))
                {
                    Logger.Warn("Timeout: Not all package managers have finished initializing.");
#if !WINDOWS
                    ReloadInstalledPackagesWhenAurFinishesLate(initializeTasks);
#endif
                }

                _ = InstalledPackagesLoader.Instance.ReloadPackages();
                _ = UpgradablePackagesLoader.Instance.ReloadPackages();
#if !WINDOWS
                // Re-run any search that was triggered before all managers were ready,
                // so results from managers that finished initializing late are included.
                _ = DiscoverablePackagesLoader.Instance.ReloadPackages();
#endif
            }
            catch (Exception ex)
            {
                Logger.Error(ex);
            }
            finally
            {
                _managersLoaded = true;
                _managersLoadedCompletion.TrySetResult();
                ManagersLoaded?.Invoke(null, EventArgs.Empty);
            }
        }

#if !WINDOWS
        [System.Runtime.Versioning.SupportedOSPlatform("linux")]
        private static HashSet<string> ReadLinuxDistroFamilies()
        {
            var families = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var line in File.ReadLines("/etc/os-release"))
                {
                    if (!line.StartsWith("ID=", StringComparison.Ordinal) &&
                        !line.StartsWith("ID_LIKE=", StringComparison.Ordinal))
                        continue;
                    var value = line[(line.IndexOf('=') + 1)..].Trim('"');
                    foreach (var token in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        families.Add(token);
                }
            }
            catch { /* /etc/os-release not readable — caller will use fallback */ }
            return families;
        }
#endif
    }

    public class PackageBundlesLoader_I : PackageBundlesLoader
    {
        public PackageBundlesLoader_I(IReadOnlyList<IPackageManager> managers)
            : base(managers) { }

        public override async Task AddPackagesAsync(IReadOnlyList<IPackage> foreign_packages)
        {
            List<IPackage> added = new();
            foreach (IPackage foreign in foreign_packages)
            {
                IPackage? package = null;

                if (foreign is not ImportedPackage && foreign is Package native)
                {
                    if (native.Source.IsVirtualManager)
                    {
                        Logger.Debug(
                            $"Adding native package with id={native.Id} to bundle as an INVALID package..."
                        );
                        package = new InvalidImportedPackage(native);
                    }
                    else
                    {
                        Logger.Debug(
                            $"Adding native package with id={native.Id} to bundle as a VALID package..."
                        );
                        package = new ImportedPackage(
                            await native.AsSerializableAsync(),
                            native.Manager,
                            native.Source
                        );
                    }
                }
                else if (foreign is ImportedPackage imported)
                {
                    Logger.Debug(
                        $"Adding loaded imported package with id={imported.Id} to bundle..."
                    );
                    package = imported;
                }
                else if (foreign is InvalidImportedPackage invalid)
                {
                    Logger.Debug(
                        $"Adding loaded incompatible package with id={invalid.Id} to bundle..."
                    );
                    package = invalid;
                }
                else
                {
                    Logger.Error(
                        $"An IPackage instance id={foreign.Id} did not match the types Package, ImportedPackage or InvalidImportedPackage. This should never be the case"
                    );
                }

                if (package is not null)
                { // Here, AddForeign is not used so a single PackagesChangedEvent can be invoked.
                    await AddPackage(package);
                    added.Add(package);
                }
            }
            InvokePackagesChangedEvent(true, added, []);
        }
    }
}
