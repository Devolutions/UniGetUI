using UniGetUI.PackageEngine.Interfaces;

namespace UniGetUI.PackageEngine.PackageLoader
{
    /// <summary>
    /// Remembers, for the current session, which available updates a notification has already
    /// announced, so that a later update check can announce only the updates it newly found.
    /// An update is identified by its package (manager, source and id) and the version it offers,
    /// so a newer release of an already announced package counts as new again.
    /// </summary>
    public sealed class UpdateNotificationTracker
    {
        public static UpdateNotificationTracker Instance { get; } = new();

        private readonly HashSet<string> _announced = [];
        private readonly object _lock = new();

        /// <summary>
        /// Records the given updates as announced and returns those that had not been announced
        /// before, in their original order.
        /// </summary>
        public IReadOnlyList<IPackage> MarkAnnounced(IEnumerable<IPackage> updates)
        {
            lock (_lock)
            {
                return updates.Where(update => _announced.Add(KeyOf(update))).ToList();
            }
        }

        private static string KeyOf(IPackage update) => $"{update.GetHash()}\\{update.NewVersionString}";
    }
}
