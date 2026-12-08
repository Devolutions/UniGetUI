using UniGetUI.PackageEngine.Operations.History;

namespace UniGetUI.PackageEngine.Operations.Reboot;

public sealed class RetryAfterRestartEntry
{
    public OperationHistoryRecord Record { get; set; } = new();
    public string? PackageScope { get; set; }
    public bool VersionIsExplicit { get; set; }
    public bool CustomInstallLocationIsExplicit { get; set; }
    public string QueuedAtUtc { get; set; } = "";
    public string BootId { get; set; } = "";
    public long UptimeTicks { get; set; }
}
