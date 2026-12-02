using System.Runtime.Versioning;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;

namespace UniGetUI.PackageEngine.Managers.HomebrewManager;

/// <summary>
/// Gives Homebrew's own <c>sudo</c> calls a password prompt on macOS. Casks run <c>sudo</c> to
/// change or remove apps and files they cannot write, and UniGetUI runs brew without a terminal,
/// so without an askpass helper sudo cannot ask for the password and the operation fails. brew
/// itself refuses to run as root, so it cannot be elevated as a whole instead.
/// </summary>
internal static class HomebrewAskpass
{
    internal const string FileName = "homebrew-askpass.sh";

    // Long enough to notice the dialog behind other windows; on expiry the helper prints no
    // password, so sudo fails instead of the operation waiting indefinitely.
    internal const int PromptTimeoutSeconds = 300;

    internal static string ScriptPath => Path.Combine(CoreData.UniGetUIDataDirectory, FileName);

    /// <summary>
    /// Points <c>SUDO_ASKPASS</c> at the helper, which brew passes on to sudo as <c>-A</c>. An
    /// askpass the user already configured is kept, and none is set when elevation is prohibited.
    /// </summary>
    internal static void Apply(
        IDictionary<string, string?> environment,
        string packageName,
        bool isBackgroundOperation = false
    )
    {
        if (!OperatingSystem.IsMacOS())
            return;

        // The elevator's generic prompt is inherited from UniGetUI's own environment; brew's
        // sudo gets the package-named prompt below instead, or none in the background.
        if (CoreData.ElevatorAskpassPath.Length > 0
            && environment.TryGetValue("SUDO_ASKPASS", out string? inherited)
            && inherited == CoreData.ElevatorAskpassPath)
            environment.Remove("SUDO_ASKPASS");

        if (Settings.Get(Settings.K.ProhibitElevation))
            return;

        if (environment.TryGetValue("SUDO_ASKPASS", out string? existing) && !string.IsNullOrEmpty(existing))
            return;

        if (isBackgroundOperation)
            return;

        try
        {
            string path = ScriptPath;
            WriteScript(
                path,
                BuildScript(
                    CoreTools.Translate(
                        "Homebrew needs your administrator password to update {0}.",
                        packageName
                    ),
                    PromptTimeoutSeconds
                )
            );
            environment["SUDO_ASKPASS"] = path;
        }
        catch (Exception ex)
        {
            Logger.Warn("Could not prepare the Homebrew password prompt; operations that need sudo will fail");
            Logger.Warn(ex);
        }
    }

    /// <summary>
    /// The helper sudo runs with its prompt as the only argument; it must print the password and
    /// nothing else. Cancelling or ignoring the dialog prints nothing and exits non-zero.
    /// </summary>
    internal static string BuildScript(string message, int timeoutSeconds) =>
        string.Join(
            '\n',
            "#!/bin/sh",
            "# Written by UniGetUI to ask for the password Homebrew's sudo needs; changes are overwritten.",
            "exec /usr/bin/osascript"
                + " -e 'on run argv'"
                + " -e 'activate'"
                + " -e 'set answer to display dialog ((item 1 of argv) & return & return & (item 2 of argv))"
                + " default answer \"\" with hidden answer with title \"UniGetUI\" with icon caution"
                + $" giving up after {timeoutSeconds}'"
                + " -e 'if gave up of answer then error number -128'"
                + " -e 'text returned of answer'"
                + " -e 'end run'"
                + $" -- {CoreTools.QuoteForPosixShell(message)} \"${{1:-Password:}}\" 2>/dev/null",
            ""
        );

    // Replaced atomically, so a brew that starts while another operation rewrites the helper never
    // runs a partial file.
    [SupportedOSPlatform("macos")]
    private static void WriteScript(string path, string content)
    {
        const UnixFileMode Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        if (File.Exists(path) && File.GetUnixFileMode(path) == Mode && File.ReadAllText(path) == content)
            return;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (
                var stream = new FileStream(
                    temporary,
                    new FileStreamOptions
                    {
                        Mode = FileMode.CreateNew,
                        Access = FileAccess.Write,
                        UnixCreateMode = Mode,
                    }
                )
            )
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(content);
            }

            File.SetUnixFileMode(temporary, Mode);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }
}
