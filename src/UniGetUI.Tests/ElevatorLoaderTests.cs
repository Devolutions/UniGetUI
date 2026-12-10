using System.Diagnostics;
using UniGetUI.Avalonia.Infrastructure;

namespace UniGetUI.Tests;

public sealed class ElevatorLoaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), nameof(ElevatorLoaderTests), Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static string CreateElevator(string directory)
    {
        string path = Path.Join(directory, "Assets", "Utilities", "UniGetUI Elevator.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        return path;
    }

    [Fact]
    public void OnlyAnAskpassOtherThanUniGetUIsOwnIsKept()
    {
        Directory.CreateDirectory(_root);
        string generated = Path.Join(_root, "macos-askpass.sh");
        string user = Path.Join(_root, "user-askpass.sh");
        File.WriteAllText(generated, "");
        File.WriteAllText(user, "");

        Assert.True(ElevatorLoader.KeepsUserAskpass(user, generated));
        Assert.False(ElevatorLoader.KeepsUserAskpass(generated, generated));
        Assert.False(ElevatorLoader.KeepsUserAskpass(Path.Join(_root, "missing.sh"), generated));
        Assert.False(ElevatorLoader.KeepsUserAskpass(null, generated));
    }

    private string CreateFile(params string[] parts)
    {
        string path = Path.Join([_root, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    [UnixFact]
    public void SkipsANonExecutableAskpassHelper()
    {
        if (OperatingSystem.IsWindows()) return;
        string masked = CreateFile("first", "ksshaskpass");
        File.SetUnixFileMode(masked, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        string expected = CreateFile("second", "ksshaskpass");
        string path = string.Join(Path.PathSeparator, Path.Join(_root, "first"), Path.Join(_root, "second"));

        Assert.Equal(expected, ElevatorLoader.FindLinuxAskpassHelper(["ksshaskpass"], path));
        Assert.Null(ElevatorLoader.FindLinuxAskpassHelper([masked], null));
    }

    [UnixFact]
    public void SkipsAnAskpassHelperOnlyOthersCanExecute()
    {
        // root may execute a file whenever any execute bit is set.
        if (Environment.UserName == "root") return;
        string helper = CreateFile("libexec", "ksshaskpass");
        File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        Assert.Null(ElevatorLoader.FindLinuxAskpassHelper([helper], null));
    }

    [Fact]
    public void FindsAnAskpassHelperOnThePathInPreferenceOrder()
    {
        string first = Path.Join(_root, "first");
        string second = Path.Join(_root, "second");
        CreateFile("first", "ssh-askpass");
        string expected = CreateFile("second", "ksshaskpass");
        string path = string.Join(Path.PathSeparator, first, second);

        Assert.Equal(expected, ElevatorLoader.FindLinuxAskpassHelper(["lxqt-openssh-askpass", "ksshaskpass", "ssh-askpass"], path));
    }

    [Fact]
    public void FindsAnAskpassHelperAtAnAbsolutePath()
    {
        string expected = CreateFile("libexec", "gnome-ssh-askpass");

        Assert.Equal(expected, ElevatorLoader.FindLinuxAskpassHelper(
            ["ksshaskpass", Path.Join(_root, "missing", "gnome-ssh-askpass"), expected], Path.Join(_root, "empty")));
    }

    [Fact]
    public void FindsNoAskpassHelperWhenNoneIsInstalled()
    {
        Directory.CreateDirectory(_root);

        Assert.Null(ElevatorLoader.FindLinuxAskpassHelper(ElevatorLoader.LinuxAskpassHelpers.Where(c => !Path.IsPathRooted(c)), _root));
        Assert.Null(ElevatorLoader.FindLinuxAskpassHelper(["ksshaskpass"], null));
    }

    [Fact]
    public void PrefersTheElevatorNextToTheExecutable()
    {
        string executableDirectory = Path.Join(_root, "app");
        string expected = CreateElevator(executableDirectory);
        CreateElevator(_root);

        Assert.Equal(expected, ElevatorLoader.ResolveBundledElevatorPath(executableDirectory));
    }

    [Fact]
    public void FallsBackToTheElevatorInTheParentDirectory()
    {
        string executableDirectory = Path.Join(_root, "app");
        Directory.CreateDirectory(executableDirectory);
        string expected = CreateElevator(_root);

        Assert.Equal(expected, ElevatorLoader.ResolveBundledElevatorPath(executableDirectory));
    }

    [Fact]
    public void ReturnsNullWhenNoElevatorIsBundled()
    {
        string executableDirectory = Path.Join(_root, "app");
        Directory.CreateDirectory(executableDirectory);

        Assert.Null(ElevatorLoader.ResolveBundledElevatorPath(executableDirectory));
    }

    [Fact]
    public async Task UsesTheBundledElevatorWhenPresent()
    {
        string executableDirectory = Path.Join(_root, "app");
        string expected = CreateElevator(executableDirectory);

        Assert.Equal(expected, await ElevatorLoader.ResolveWindowsElevatorPathAsync(executableDirectory, forceUserGSudo: false, useSystemGSudo: false));
    }

    [Fact]
    public async Task OnlyUsesGSudoFromPathWhenForcedByTheUser()
    {
        if (!OperatingSystem.IsWindows()) return;
        string executableDirectory = Path.Join(_root, "app");
        Directory.CreateDirectory(executableDirectory);
        string gsudoDirectory = Path.Join(_root, "gsudo");
        Directory.CreateDirectory(gsudoDirectory);
        File.WriteAllText(Path.Join(gsudoDirectory, "gsudo.exe"), "");
        string? oldPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Process);

        try
        {
            Environment.SetEnvironmentVariable("PATH", gsudoDirectory + Path.PathSeparator + oldPath, EnvironmentVariableTarget.Process);

            Assert.Equal(string.Empty, await ElevatorLoader.ResolveWindowsElevatorPathAsync(executableDirectory, forceUserGSudo: false, useSystemGSudo: false));
            Assert.EndsWith("gsudo.exe", await ElevatorLoader.ResolveWindowsElevatorPathAsync(executableDirectory, forceUserGSudo: true, useSystemGSudo: false), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", oldPath, EnvironmentVariableTarget.Process);
        }
    }

    [Fact]
    public void MacAskpassScriptQuotesTheDialogText()
    {
        string script = ElevatorLoader.BuildMacAskpassScript("Say \"yes\" \\ now", "No", "Yes", "/Apps/U\"I.app/Contents/Resources/UniGetUI.icns");

        Assert.StartsWith("#!/bin/sh\nexec /usr/bin/osascript - <<'UNIGETUI_ASKPASS'\n", script);
        Assert.Contains("display dialog \"Say \\\"yes\\\" \\\\ now\" default answer \"\" with hidden answer", script);
        Assert.Contains("buttons {\"No\", \"Yes\"} default button 2 cancel button 1", script);
        Assert.Contains("with icon (POSIX file \"/Apps/U\\\"I.app/Contents/Resources/UniGetUI.icns\")", script);
        Assert.EndsWith("end run\nUNIGETUI_ASKPASS\n", script);
    }

    [Fact]
    public void MacAskpassScriptOmitsTheIconOutsideAnAppBundle()
    {
        Assert.DoesNotContain("with icon", ElevatorLoader.BuildMacAskpassScript("m", "c", "o", null));
    }

    [Fact]
    public void FindsTheIconOfTheAppBundle()
    {
        string contents = Path.Join(_root, "UniGetUI.app", "Contents");
        Directory.CreateDirectory(Path.Join(contents, "MacOS"));
        Directory.CreateDirectory(Path.Join(contents, "Resources"));
        string icon = Path.Join(contents, "Resources", "UniGetUI.icns");
        File.WriteAllText(icon, "");

        Assert.Equal(icon, ElevatorLoader.ResolveMacBundleIconPath(Path.Join(contents, "MacOS", "UniGetUI")));
        Assert.Null(ElevatorLoader.ResolveMacBundleIconPath(Path.Join(_root, "bin", "UniGetUI")));
        Assert.Null(ElevatorLoader.ResolveMacBundleIconPath(null));
    }

    [MacOSFact]
    public void MacAskpassScriptCompiles()
    {
        string script = ElevatorLoader.BuildMacAskpassScript("Quote \" and \\ backslash\nnew line", "Annuler", "OK", "/Applications/UniGetUI.app/Contents/Resources/UniGetUI.icns");
        string[] lines = script.Split('\n');
        int start = Array.IndexOf(lines, "on run");
        int end = Array.IndexOf(lines, "end run");
        Directory.CreateDirectory(_root);
        string source = Path.Join(_root, "askpass.applescript");
        File.WriteAllText(source, string.Join('\n', lines[start..(end + 1)]));

        using Process osacompile = Process.Start(new ProcessStartInfo("/usr/bin/osacompile", ["-o", Path.Join(_root, "askpass.scpt"), source])
        {
            RedirectStandardError = true,
        })!;
        string error = osacompile.StandardError.ReadToEnd();
        osacompile.WaitForExit();

        Assert.True(osacompile.ExitCode == 0, error);
    }
}
