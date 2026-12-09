namespace UniGetUI.PackageEngine.Operations.LockedFiles;

public enum LockingProcessKind
{
    Unknown,
    Window,
    Console,
    Service,
    Explorer,
    Critical,
}

public sealed record LockingProcess(
    int ProcessId,
    long StartTime,
    string AppName,
    string ExecutableName,
    LockingProcessKind Kind
)
{
    public bool CanBeClosed =>
        Kind is LockingProcessKind.Window or LockingProcessKind.Console
        || (Kind is LockingProcessKind.Unknown && ExecutableName.Length > 0);

    public string DisplayName
    {
        get
        {
            if (ExecutableName.Length == 0)
                return AppName.Length > 0 ? AppName : $"PID {ProcessId}";

            bool appNameAddsNothing =
                AppName.Length == 0
                || AppName.Equals(ExecutableName, StringComparison.OrdinalIgnoreCase)
                || AppName.Equals(Path.GetFileNameWithoutExtension(ExecutableName), StringComparison.OrdinalIgnoreCase);

            return appNameAddsNothing ? ExecutableName : $"{AppName} ({ExecutableName})";
        }
    }
}
