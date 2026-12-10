using System.Runtime.InteropServices;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.SettingsEngine.SecureSettings;
using UniGetUI.Core.Tools;

namespace UniGetUI.Avalonia.Infrastructure;

internal static partial class ElevatorLoader
{
    public static async Task LoadAsync()
    {
        try
        {
            if (Settings.Get(Settings.K.ProhibitElevation))
            {
                Logger.Warn("UniGetUI Elevator has been disabled since elevation is prohibited!");
                return;
            }

            if (OperatingSystem.IsLinux())
            {
                await LoadLinuxElevatorAsync();
                return;
            }

            if (OperatingSystem.IsMacOS())
            {
                await LoadMacElevatorAsync();
                return;
            }

            CoreData.ElevatorPath = await ResolveWindowsElevatorPathAsync(
                CoreData.UniGetUIExecutableDirectory,
                SecureSettings.Get(SecureSettings.K.ForceUserGSudo),
                UseSystemGSudo
            );
        }
        catch (Exception ex)
        {
            Logger.Error("Elevator/GSudo failed to be loaded!");
            Logger.Error(ex);
        }
    }

#if DEBUG
    private const bool UseSystemGSudo = true;
#else
    private const bool UseSystemGSudo = false;
#endif

    internal static async Task<string> ResolveWindowsElevatorPathAsync(
        string executableDirectory,
        bool forceUserGSudo,
        bool useSystemGSudo
    )
    {
        if (forceUserGSudo)
        {
            var (found, path) = await CoreTools.WhichAsync("gsudo.exe");
            if (found)
            {
                Logger.Warn($"Using user GSudo (forced by user) at {path}");
                return path;
            }
        }

        if (useSystemGSudo)
        {
            var (found, path) = await CoreTools.WhichAsync("gsudo.exe");
            if (found)
            {
                Logger.Warn($"Using system GSudo at {path} since UniGetUI Elevator is not available in DEBUG builds");
                return path;
            }

            Logger.Error("GSudo was not found and UniGetUI Elevator is not available in DEBUG builds; operations that require administrator rights will fail.");
            return string.Empty;
        }

        string? bundledPath = ResolveBundledElevatorPath(executableDirectory);
        if (bundledPath is not null)
        {
            Logger.Debug($"Using built-in UniGetUI Elevator at {bundledPath}");
            return bundledPath;
        }

        Logger.Error("UniGetUI Elevator was not found; operations that require administrator rights will fail.");
        return string.Empty;
    }

    internal static string? ResolveBundledElevatorPath(string executableDirectory)
    {
        string localPath = Path.Join(
            executableDirectory,
            "Assets",
            "Utilities",
            "UniGetUI Elevator.exe"
        );

        if (File.Exists(localPath))
        {
            return localPath;
        }

        string? parentDirectory = Path.GetDirectoryName(executableDirectory);
        if (!string.IsNullOrEmpty(parentDirectory))
        {
            string parentPath = Path.Join(
                parentDirectory,
                "Assets",
                "Utilities",
                "UniGetUI Elevator.exe"
            );

            if (File.Exists(parentPath))
            {
                return parentPath;
            }
        }

        return null;
    }

    internal const string MacSudoPath = "/usr/bin/sudo";
    internal const string MacOsaScriptPath = "/usr/bin/osascript";

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    private static async Task LoadMacElevatorAsync()
    {
        if (!File.Exists(MacSudoPath) || !File.Exists(MacOsaScriptPath))
        {
            Logger.Warn("sudo or osascript is missing; operations that require administrator rights will fail.");
            return;
        }

        // sudo -A asks this helper for the password, which shows it in a native dialog,
        // so elevated commands keep streaming their output into the operation log.
        string? askpass = Environment.GetEnvironmentVariable("SUDO_ASKPASS");
        string generated = Path.Join(CoreData.UniGetUIDataDirectory, "macos-askpass.sh");
        if (!KeepsUserAskpass(askpass, generated))
        {
            askpass = generated;
            await File.WriteAllTextAsync(askpass, BuildMacAskpassScript(
                CoreTools.Translate("UniGetUI is trying to make changes that require administrator rights. Enter your password to allow this."),
                CoreTools.Translate("Cancel"),
                CoreTools.Translate("OK"),
                ResolveMacBundleIconPath(Environment.ProcessPath)));
            File.SetUnixFileMode(askpass, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Environment.SetEnvironmentVariable("SUDO_ASKPASS", askpass);
            CoreData.ElevatorAskpassPath = askpass;
        }

        CoreData.ElevatorPath = MacSudoPath;
        CoreData.ElevatorArgs = "-A";
        Logger.Debug($"Using sudo -A with askpass '{askpass}'");
    }

    // A relaunched UniGetUI inherits SUDO_ASKPASS pointing to its own helper, which must still be
    // rewritten (its text may be in another language) and registered as UniGetUI's.
    internal static bool KeepsUserAskpass(string? inherited, string generatedPath) =>
        !string.IsNullOrEmpty(inherited)
        && File.Exists(inherited)
        && !string.Equals(Path.GetFullPath(inherited), Path.GetFullPath(generatedPath), StringComparison.Ordinal);

    internal static string BuildMacAskpassScript(string message, string cancelLabel, string okLabel, string? iconPath)
    {
        string icon = iconPath is null ? "" : $" with icon (POSIX file {AppleScriptString(iconPath)})";
        return "#!/bin/sh\n"
            + $"exec {MacOsaScriptPath} - <<'UNIGETUI_ASKPASS'\n"
            + "on run\n"
            + $"\tset dialogResult to display dialog {AppleScriptString(message)} default answer \"\" with hidden answer"
            + $" with title \"UniGetUI\" buttons {{{AppleScriptString(cancelLabel)}, {AppleScriptString(okLabel)}}}"
            + $" default button 2 cancel button 1{icon}\n"
            + "\treturn text returned of dialogResult\n"
            + "end run\n"
            + "UNIGETUI_ASKPASS\n";
    }

    internal static string? ResolveMacBundleIconPath(string? processPath)
    {
        // Inside UniGetUI.app the executable is Contents/MacOS/UniGetUI; dev builds have no bundle.
        string? macOsDirectory = Path.GetDirectoryName(processPath);
        string? contentsDirectory = Path.GetDirectoryName(macOsDirectory);
        if (contentsDirectory is null)
            return null;

        string icon = Path.Join(contentsDirectory, "Resources", "UniGetUI.icns");
        return File.Exists(icon) ? icon : null;
    }

    private static string AppleScriptString(string value) =>
        "\"" + value.ReplaceLineEndings(" ").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static async Task LoadLinuxElevatorAsync()
    {
        // Prefer sudo over pkexec: sudo caches credentials on disk (per user, not per
        // process), so the user is only prompted once per ~15-minute window regardless
        // of how many packages are installed. pkexec prompts on every single invocation
        // because polkit ties its authorization cache to the calling process PID.
        var results = await Task.WhenAll(
            CoreTools.WhichAsync("sudo"),
            CoreTools.WhichAsync("pkexec"),
            CoreTools.WhichAsync("zenity"));
        var (sudoFound, sudoPath) = results[0];
        var (pkexecFound, pkexecPath) = results[1];
        var (zenityFound, zenityPath) = results[2];

        if (sudoFound)
        {
            // Find a graphical askpass helper so sudo can prompt without a terminal.
            // Most DEs (KDE, XFCE, ...) pre-set SSH_ASKPASS to their native tool;
            // GNOME doesn't, so we fall back to zenity with a small wrapper script
            // (zenity --password ignores positional args, so it needs the wrapper
            // to forward the prompt text via --text="$1").
            string? askpass = null;
            var envAskpass = Environment.GetEnvironmentVariable("SSH_ASKPASS");
            if (!string.IsNullOrEmpty(envAskpass) && File.Exists(envAskpass))
                askpass = envAskpass;
            else if (zenityFound)
            {
                askpass = Path.Join(CoreData.UniGetUIDataDirectory, "linux-askpass.sh");
                await File.WriteAllTextAsync(askpass,
                    $"#!/bin/sh\n\"{zenityPath}\" --password --title=\"UniGetUI\" --text=\"$1\"\n");
                File.SetUnixFileMode(askpass,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            else
            {
                askpass = FindLinuxAskpassHelper(LinuxAskpassHelpers, Environment.GetEnvironmentVariable("PATH"));
            }

            if (askpass != null)
            {
                Environment.SetEnvironmentVariable("SUDO_ASKPASS", askpass);
                CoreData.ElevatorPath = sudoPath;
                CoreData.ElevatorArgs = "-A";
                Logger.Debug($"Using sudo -A with askpass '{askpass}'");
                return;
            }
        }

        // Fall back to pkexec when no usable sudo+askpass combination is found.
        // pkexec handles its own graphical prompt via polkit but prompts every invocation.
        if (pkexecFound)
        {
            CoreData.ElevatorPath = pkexecPath;
            Logger.Warn($"Using pkexec at {pkexecPath} (prompts on every operation)");
            return;
        }

        if (sudoFound)
        {
            CoreData.ElevatorPath = sudoPath;
            Logger.Warn($"Falling back to sudo without graphical askpass at {sudoPath}");
            return;
        }

        Logger.Warn("No elevation tool found (pkexec/sudo). Admin operations will fail.");
    }

    internal static readonly string[] LinuxAskpassHelpers =
    [
        "lxqt-openssh-askpass",
        "ksshaskpass",
        "/usr/lib/openssh/gnome-ssh-askpass",
        "/usr/libexec/openssh/gnome-ssh-askpass",
        "ssh-askpass",
        "/usr/libexec/openssh/ssh-askpass",
        "/usr/lib/ssh/ssh-askpass",
    ];

    internal static string? FindLinuxAskpassHelper(IEnumerable<string> candidates, string? pathVariable)
    {
        string[] directories = (pathVariable ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (string candidate in candidates)
        {
            if (Path.IsPathRooted(candidate))
            {
                if (IsExecutableFile(candidate))
                    return candidate;
                continue;
            }

            foreach (string directory in directories)
            {
                string path = Path.Join(directory, candidate);
                if (IsExecutableFile(path))
                    return path;
            }
        }

        return null;
    }

    private static bool IsExecutableFile(string path)
    {
        if (!File.Exists(path))
            return false;
        if (OperatingSystem.IsWindows())
            return true;

        // An execute bit for another user or group does not let sudo run it for us.
        return access(path, X_OK) == 0;
    }

    private const int X_OK = 1;

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int access(string path, int mode);
}
