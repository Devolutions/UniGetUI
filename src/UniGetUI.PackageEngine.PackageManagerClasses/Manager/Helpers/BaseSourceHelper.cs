using UniGetUI.Core.Classes;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.ManagerClasses.Manager;

namespace UniGetUI.PackageEngine.Classes.Manager.Providers
{
    public abstract class BaseSourceHelper : IMultiSourceHelper
    {
        private const int PackageListingTaskTimeout = 60;

        public ISourceFactory Factory { get; }
        protected IPackageManager Manager;

        public BaseSourceHelper(IPackageManager manager)
        {
            Manager = manager;
            Factory = new SourceFactory(manager);
        }

        public abstract string[] GetAddSourceParameters(IManagerSource source);
        public abstract string[] GetRemoveSourceParameters(IManagerSource source);
        protected abstract OperationVeredict _getAddSourceOperationVeredict(
            IManagerSource source,
            int ReturnCode,
            string[] Output
        );
        protected abstract OperationVeredict _getRemoveSourceOperationVeredict(
            IManagerSource source,
            int ReturnCode,
            string[] Output
        );

        public OperationVeredict GetAddOperationVeredict(
            IManagerSource source,
            int ReturnCode,
            string[] Output
        )
        {
            TaskRecycler<IReadOnlyList<IManagerSource>>.RemoveFromCache(_getSources);
            if (
                ReturnCode is 999
                && Output.Last() == "Error: The operation was canceled by the user."
            )
            {
                Logger.Warn(
                    "Elevator [or GSudo] UAC prompt was canceled, not showing error message..."
                );
                return OperationVeredict.Canceled;
            }
            return _getAddSourceOperationVeredict(source, ReturnCode, Output);
        }

        public OperationVeredict GetRemoveOperationVeredict(
            IManagerSource source,
            int ReturnCode,
            string[] Output
        )
        {
            TaskRecycler<IReadOnlyList<IManagerSource>>.RemoveFromCache(_getSources);
            if (
                ReturnCode is 999
                && Output.Last() == "Error: The operation was canceled by the user."
            )
            {
                Logger.Warn(
                    "Elevator [or GSudo] UAC prompt was canceled, not showing error message..."
                );
                return OperationVeredict.Canceled;
            }
            return _getRemoveSourceOperationVeredict(source, ReturnCode, Output);
        }

        /// <summary>
        /// Loads the sources for the manager. This method SHOULD NOT handle exceptions
        /// </summary>
        protected abstract IReadOnlyList<IManagerSource> GetSources_UnSafe();

        public virtual IReadOnlyList<IManagerSource> GetSources() =>
            TaskRecycler<IReadOnlyList<IManagerSource>>.RunOrAttach(_getSources, 15);

        public IReadOnlyList<IManagerSource> RefreshSources()
        {
            TaskRecycler<IReadOnlyList<IManagerSource>>.RemoveFromCache(_getSources);
            return GetSources();
        }

        public virtual IReadOnlyList<IManagerSource> _getSources() =>
            _getSources(secondAttempt: false);

        private IReadOnlyList<IManagerSource> _getSources(bool secondAttempt)
        {
            try
            {
                var task = Task.Run(GetSources_UnSafe);
                if (!task.Wait(TimeSpan.FromSeconds(PackageListingTaskTimeout)))
                {
                    if (!Settings.Get(Settings.K.DisableTimeoutOnPackageListingTasks))
                    {
                        CoreTools.FinalizeDangerousTask(task);
                        throw new TimeoutException(
                            $"Task _getInstalledPackages for manager {Manager.Name} did not finish after "
                                + $"{PackageListingTaskTimeout} seconds, aborting.  You may disable "
                                + $"timeouts from UniGetUI Advanced Settings"
                        );
                    }

                    task.Wait();
                }

                var sources = task.Result;
                Factory.ReplaceSources(sources);

                Logger.Debug($"Loaded {sources.Count} sources for manager {Manager.Name}");
                return sources;
            }
            catch (Exception e)
            {
                bool reloaded =
                    !secondAttempt
                    && !Manager.IsInitializing
                    && (
                        Manager is PackageManager manager
                            ? manager.TryReloadMissingExecutable(refreshSources: false)
                            : Manager.TryReloadMissingExecutable()
                    );
                if (reloaded)
                {
                    return _getSources(secondAttempt: true);
                }

                Logger.Error("Error finding sources for manager " + Manager.Name);
                Logger.Error(e);
                return [];
            }
        }
    }
}
