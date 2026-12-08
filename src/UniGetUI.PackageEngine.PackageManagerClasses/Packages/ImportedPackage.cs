using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Serializable;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.PackageClasses
{
    public partial class ImportedPackage : Package
    {
        /// <summary>
        /// Construct an invalid package with a given name, id, version, source and manager, and an optional scope.
        /// </summary>
        public SerializableUpdatesOptions updates_options;
        public InstallOptions installation_options;

        private readonly string _version;
        private static readonly string _latestString = CoreTools.Translate("Latest");

        public override bool HasConcreteVersion => installation_options.Version != "";

        public override string VersionString
        {
            get
            {
                if (installation_options.Version != "")
                    return installation_options.Version;
                return _latestString;
            }
        }

        public ImportedPackage(
            SerializablePackage raw_data,
            IPackageManager manager,
            IManagerSource source
        )
            : base(raw_data.Name, raw_data.Id, raw_data.Version, source, manager)
        {
            _version = raw_data.Version;
            installation_options = raw_data.InstallationOptions;
            updates_options = raw_data.Updates;
        }

        public async Task<Package> RegisterAndGetPackageAsync()
        {
            var package = new Package(Name, Id, _version, Source, Manager);
            var savedOptions = installation_options.Copy();
            // The bundle's scope selection applies to this install, not later package operations.
            savedOptions.BundleScopeIsExplicit = false;
            await InstallOptionsFactory.SaveForPackageAsync(savedOptions, package);

            // UpdatesIgnored is only set when every version is ignored or updates are paused, so
            // a skipped version is recorded by its IgnoredVersion alone. An expired pause, whose
            // IgnoredVersion starts with '<', must not come back.
            string ignoredVersion = updates_options.IgnoredVersion;
            if (
                updates_options.UpdatesIgnored
                || (ignoredVersion.Length > 0 && !ignoredVersion.StartsWith('<'))
            )
                await AddToIgnoredUpdatesAsync(ignoredVersion);

            return package;
        }

        public async Task<InstallOptions> LoadOptionsForInstallationAsync(
            IPackage package,
            bool? elevated = null,
            bool? interactive = null,
            bool? noIntegrity = null
        )
        {
            var bundleOptions = installation_options.Copy();
            var options = await InstallOptionsFactory.LoadApplicableAsync(
                package,
                elevated: elevated,
                interactive: interactive,
                no_integrity: noIntegrity,
                overridePackageOptions: bundleOptions
            );
            if (!bundleOptions.OverridesNextLevelOpts && bundleOptions.BundleScopeIsExplicit)
                options.InstallationScope = bundleOptions.InstallationScope;
            return options;
        }

        public override Task<InstallOptions> GetInstallOptions() =>
            Task.FromResult(installation_options.Copy());

        public override Task<SerializablePackage> AsSerializableAsync()
        {
            return Task.FromResult(
                new SerializablePackage
                {
                    Id = Id,
                    Name = Name,
                    Version = _version,
                    Source = Source.Name,
                    ManagerName = Manager.Id,
                    InstallationOptions = installation_options.Copy(),
                    Updates = updates_options.Copy(),
                }
            );
        }

        public void FirePackageVersionChangedEvent()
        {
            OnPropertyChanged(nameof(VersionString));
        }
    }
}
