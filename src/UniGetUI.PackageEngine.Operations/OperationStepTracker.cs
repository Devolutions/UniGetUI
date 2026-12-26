using System.Globalization;
using System.Text.RegularExpressions;
using UniGetUI.PackageEngine.Enums;

namespace UniGetUI.PackageOperations;

/// <summary>
/// The column a running operation occupies on the operations board.
/// </summary>
public enum OperationBoardColumn
{
    Waiting,
    Downloading,
    Verifying,
    Installing,
    Finished,
}

/// <summary>
/// One board snapshot: which step the operation is in, and how far that step has gone.
/// <see cref="StepPercent"/> is always 0..100 for the current step. It resets when the
/// column changes. Unknown inner progress stays at the last measured value, never a loop.
/// </summary>
public sealed record OperationStepSnapshot(
    OperationBoardColumn Column,
    double StepPercent,
    string StepKey,
    string? PackageId,
    string? PackageVersion,
    string? DownloadUrl
);

/// <summary>
/// Turns operation status, log lines, structured progress, and measured download bytes
/// into a board column and a 0..100 arc for the current step.
///
/// WinGet prints no percentage when its output is redirected, which is how UniGetUI runs
/// it. The reliable download measure is therefore the growing installer file, compared
/// with the Content-Length of the URL WinGet printed. Other steps advance on the lines
/// WinGet does print, and reach 100 when that step's closing line arrives.
/// </summary>
public sealed partial class OperationStepTracker
{
    private OperationBoardColumn _column = OperationBoardColumn.Waiting;
    private double _stepPercent;
    private string _stepKey = "Waiting";
    private string? _packageId;
    private string? _packageVersion;
    private string? _downloadUrl;
    private int _installMarks;
    private const int InstallMarkCount = 4;
    private bool _inPreOperation;
    private readonly object _gate = new();

    public OperationStepSnapshot Snapshot
    {
        get
        {
            lock (_gate)
                return SnapshotUnlocked();
        }
    }

    public OperationStepSnapshot ObserveStatus(OperationStatus status)
    {
        lock (_gate)
            return ObserveStatusUnlocked(status);
    }

    private OperationStepSnapshot ObserveStatusUnlocked(OperationStatus status)
    {
        switch (status)
        {
            case OperationStatus.InQueue:
                MoveTo(OperationBoardColumn.Waiting, "Waiting", 0);
                break;
            case OperationStatus.Running:
                // Stay in Waiting until a log line or a byte sample names the step.
                // Jumping straight to Installing would hide the download that follows.
                if (_column is OperationBoardColumn.Finished)
                    MoveTo(OperationBoardColumn.Waiting, "Waiting", 0);
                break;
            case OperationStatus.Succeeded:
            case OperationStatus.Failed:
            case OperationStatus.Canceled:
                MoveTo(OperationBoardColumn.Finished, StatusKey(status), 100);
                break;
        }

        return SnapshotUnlocked();
    }

    public void Identify(string packageId, string? version)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(_packageId) && !string.IsNullOrWhiteSpace(packageId))
                _packageId = packageId;
            if (string.IsNullOrWhiteSpace(_packageVersion) && !string.IsNullOrWhiteSpace(version))
                _packageVersion = version;
        }
    }

    public OperationStepSnapshot ObserveStructured(OperationProgress progress)
    {
        lock (_gate)
            return ObserveStructuredUnlocked(progress);
    }

    private OperationStepSnapshot ObserveStructuredUnlocked(OperationProgress progress)
    {
        if (progress.Stage is OperationProgressStage.Downloading)
        {
            if (_column is not OperationBoardColumn.Finished)
                MoveTo(OperationBoardColumn.Downloading, "Downloading", progress.IsDeterminate ? progress.Percentage!.Value : _stepPercent);
            else
                return SnapshotUnlocked();

            if (progress.IsDeterminate)
                _stepPercent = Clamp(progress.Percentage!.Value);
            return SnapshotUnlocked();
        }

        // Package operations report an indeterminate Updating/Installing stage as soon as
        // they start, before WinGet has printed the download. That marker must not move
        // the card out of Waiting or Downloading. A real percentage still fills the install arc.
        if (
            progress.IsDeterminate
            && _column is OperationBoardColumn.Installing
            && progress.Stage
                is OperationProgressStage.Installing
                    or OperationProgressStage.Updating
                    or OperationProgressStage.Uninstalling
        )
        {
            _stepPercent = Math.Max(_stepPercent, Clamp(progress.Percentage!.Value));
        }

        return SnapshotUnlocked();
    }

    public OperationStepSnapshot ObserveLine(string line)
    {
        lock (_gate)
            return ObserveLineUnlocked(line);
    }

    private OperationStepSnapshot ObserveLineUnlocked(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || _column is OperationBoardColumn.Finished)
            return SnapshotUnlocked();

        string text = line.Trim();

        Match found = FoundPackage().Match(text);
        if (found.Success)
        {
            _packageId = found.Groups["id"].Value;
            _packageVersion = found.Groups["version"].Value.Trim();
            return SnapshotUnlocked();
        }

        if (text.StartsWith("Operation on queue", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Waiting for another", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Waiting for it to finish", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Another installation is already in progress", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Expect a prompt", StringComparison.OrdinalIgnoreCase))
        {
            MoveTo(OperationBoardColumn.Waiting, "Waiting", 0);
            return SnapshotUnlocked();
        }

        Match download = DownloadUrl().Match(text);
        if (download.Success)
        {
            _downloadUrl = download.Groups["url"].Value;
            MoveTo(OperationBoardColumn.Downloading, "Downloading", 0);
            return SnapshotUnlocked();
        }

        if (TryReadPercent(text, out double parsed))
        {
            if (_column is OperationBoardColumn.Waiting or OperationBoardColumn.Installing)
            {
                if (LooksLikeDownload(text))
                    MoveTo(OperationBoardColumn.Downloading, "Downloading", parsed);
                else if (_column is OperationBoardColumn.Installing)
                    _stepPercent = Math.Max(_stepPercent, parsed);
            }
            else if (_column is OperationBoardColumn.Downloading)
            {
                _stepPercent = Math.Max(_stepPercent, parsed);
            }

            return SnapshotUnlocked();
        }

        if (text.Contains("verified installer hash", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Installer hash verified", StringComparison.OrdinalIgnoreCase))
        {
            MoveTo(OperationBoardColumn.Verifying, "Verifying", 100);
            return SnapshotUnlocked();
        }

        if (text.Contains("hash does not match", StringComparison.OrdinalIgnoreCase))
        {
            MoveTo(OperationBoardColumn.Verifying, "Verifying", 100);
            return SnapshotUnlocked();
        }

        if (text.StartsWith("Starting package install", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Starting package uninstall", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Extracting archive", StringComparison.OrdinalIgnoreCase))
        {
            BeginInstall(text.StartsWith("Starting package uninstall", StringComparison.OrdinalIgnoreCase)
                ? "Uninstalling"
                : "Installing");
            return SnapshotUnlocked();
        }

        // Some updates uninstall the old package first. That work is not the install
        // step, and the card has to return to Waiting so the download that follows shows.
        if (text.StartsWith("Running PreOperation", StringComparison.OrdinalIgnoreCase))
        {
            _inPreOperation = true;
            BeginInstall("Uninstalling");
            return SnapshotUnlocked();
        }

        if (_inPreOperation
            && text.Contains("PreOperation", StringComparison.OrdinalIgnoreCase)
            && text.Contains("finished", StringComparison.OrdinalIgnoreCase))
        {
            _inPreOperation = false;
            MoveTo(OperationBoardColumn.Waiting, "Waiting", 0);
            return SnapshotUnlocked();
        }

        if (text.Contains("Successfully extracted", StringComparison.OrdinalIgnoreCase))
        {
            if (_column is not OperationBoardColumn.Installing)
                BeginInstall("Installing");
            NoteInstallMark();
            return SnapshotUnlocked();
        }

        if (text.StartsWith("Installer downloaded", StringComparison.OrdinalIgnoreCase))
        {
            if (_column is OperationBoardColumn.Downloading or OperationBoardColumn.Verifying)
                _stepPercent = 100;
            return SnapshotUnlocked();
        }

        if (text.StartsWith("Successfully installed", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Successfully uninstalled", StringComparison.OrdinalIgnoreCase))
        {
            // The prompt or the installer lock can park the card in Waiting. The success
            // line still closes the install step. A pre-operation uninstall stays on
            // that uninstall until the pre-operation reports that it finished.
            MoveTo(
                OperationBoardColumn.Installing,
                text.StartsWith("Successfully uninstalled", StringComparison.OrdinalIgnoreCase)
                    ? "Uninstalling"
                    : "Installing",
                100
            );
            return SnapshotUnlocked();
        }

        return SnapshotUnlocked();
    }

    /// <summary>
    /// Applies a measured download size. A missing total leaves the arc where it is
    /// rather than inventing a percentage.
    /// </summary>
    public OperationStepSnapshot ObserveDownloadBytes(long downloaded, long? total)
    {
        lock (_gate)
            return ObserveDownloadBytesUnlocked(downloaded, total);
    }

    private OperationStepSnapshot ObserveDownloadBytesUnlocked(long downloaded, long? total)
    {
        if (_column is not OperationBoardColumn.Downloading || downloaded < 0)
            return SnapshotUnlocked();

        if (total is > 0)
        {
            double percent = Clamp(downloaded * 100.0 / total.Value);
            _stepPercent = Math.Max(_stepPercent, percent);
            if (downloaded >= total.Value)
            {
                _stepPercent = 100;
                MoveTo(OperationBoardColumn.Verifying, "Verifying", 0);
            }
        }

        return SnapshotUnlocked();
    }

    private OperationStepSnapshot SnapshotUnlocked() =>
        new(_column, _stepPercent, _stepKey, _packageId, _packageVersion, _downloadUrl);

    private void BeginInstall(string key)
    {
        if (_column is OperationBoardColumn.Installing)
        {
            _stepKey = key;
            return;
        }

        _installMarks = 0;
        MoveTo(OperationBoardColumn.Installing, key, 0);
    }

    private void NoteInstallMark()
    {
        _installMarks = Math.Min(_installMarks + 1, InstallMarkCount);
        // Leave the last mark for the success line, so the arc reaches 100 only when the step ends.
        double percent = _installMarks * (100.0 / (InstallMarkCount + 1));
        _stepPercent = Math.Max(_stepPercent, percent);
    }

    private void MoveTo(OperationBoardColumn column, string key, double percent)
    {
        if (_column != column)
        {
            _column = column;
            _stepPercent = Clamp(percent);
        }
        else
        {
            _stepPercent = Math.Max(_stepPercent, Clamp(percent));
        }

        _stepKey = key;
    }

    private static string StatusKey(OperationStatus status) =>
        status switch
        {
            OperationStatus.Succeeded => "Done",
            OperationStatus.Failed => "Failed",
            OperationStatus.Canceled => "Canceled",
            _ => "Done",
        };

    private static bool LooksLikeDownload(string text) =>
        text.Contains("download", StringComparison.OrdinalIgnoreCase)
        || text.Contains("MB", StringComparison.OrdinalIgnoreCase)
        || text.Contains("KB", StringComparison.OrdinalIgnoreCase);

    internal static bool TryReadPercent(string text, out double percent)
    {
        percent = 0;
        Match match = PercentValue().Match(text);
        if (!match.Success)
            return false;

        if (!double.TryParse(match.Groups["percent"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out percent))
            return false;

        percent = Clamp(percent);
        return true;
    }

    private static double Clamp(double value) => Math.Clamp(value, 0, 100);

    [GeneratedRegex(@"^Found .+ \[(?<id>[^\]]+)\] Version (?<version>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex FoundPackage();

    [GeneratedRegex(@"^Downloading (?<url>https?://\S+)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex DownloadUrl();

    [GeneratedRegex(@"(?<![\d.])(?<percent>\d{1,3}(?:\.\d+)?)\s*%", RegexOptions.CultureInvariant)]
    private static partial Regex PercentValue();
}
