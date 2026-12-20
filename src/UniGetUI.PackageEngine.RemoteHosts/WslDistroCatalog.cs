using System.Security.Cryptography;
using System.Text;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;

namespace UniGetUI.PackageEngine.RemoteHosts;

public static class WslDistroCatalog
{
    internal static Func<IReadOnlyList<WslDistroInfo>>? ListOverride { get; set; }

    public static Guid CreateHostId(string distroName)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes("wsl:" + distroName));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x80);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16));
    }

    public static IReadOnlyList<WslDistroInfo> ListInstalled()
        => TryListInstalled(out IReadOnlyList<WslDistroInfo> distros) ? distros : [];

    public static bool TryListInstalled(out IReadOnlyList<WslDistroInfo> distros)
    {
        IReadOnlyList<WslDistroInfo> raw;
        if (ListOverride is not null)
        {
            raw = ListOverride();
        }
        else if (!OperatingSystem.IsWindows())
        {
            distros = [];
            return true;
        }
        else
        {
            try
            {
                if (!TryRunWslListVerbose(out byte[] output))
                {
                    distros = [];
                    return false;
                }

                raw = WslListParser.ParseVerboseList(WslListParser.DecodeListOutput(output));
            }
            catch (Exception ex)
            {
                Logger.Debug("WSL distro listing failed");
                Logger.Debug(ex);
                distros = [];
                return false;
            }
        }

        distros = raw
            .Where(distro =>
                !WslListParser.IsHelperDistro(distro.Name)
                && RemoteHost.IsValidDestination(distro.Name))
            .ToList();
        return true;
    }

    public static IReadOnlyList<RemoteHost> GetEnabledHosts()
        => TryGetEnabledHosts(out IReadOnlyList<RemoteHost> hosts) ? hosts : [];

    public static bool TryGetEnabledHosts(out IReadOnlyList<RemoteHost> hosts)
    {
        if (!TryListInstalled(out IReadOnlyList<WslDistroInfo> installed))
        {
            hosts = [];
            return false;
        }

        HashSet<string> disabled = GetDisabledNames();
        hosts = installed
            .Where(distro => !disabled.Contains(distro.Name))
            .Select(RemoteHost.ForWsl)
            .ToList();
        return true;
    }

    public static bool IsEnabled(string distroName)
        => !GetDisabledNames().Contains(distroName);

    public static void SetEnabled(string distroName, bool enabled)
    {
        HashSet<string> disabled = GetDisabledNames();
        if (enabled)
            disabled.Remove(distroName);
        else
            disabled.Add(distroName);

        if (disabled.Count == 0)
            Settings.SetValue(Settings.K.DisabledWslDistros, "");
        else
            Settings.SetValue(Settings.K.DisabledWslDistros, RemoteHostsJson.SerializeStringList([.. disabled]));
    }

    public static HashSet<string> GetDisabledNames()
    {
        string json = Settings.GetValue(Settings.K.DisabledWslDistros);
        if (string.IsNullOrWhiteSpace(json))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            return new HashSet<string>(RemoteHostsJson.DeserializeStringList(json), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Logger.Error("Could not load disabled WSL distros");
            Logger.Error(ex);
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static bool TryRunWslListVerbose(out byte[] output)
    {
        output = [];
        string systemWsl = Path.Combine(Environment.SystemDirectory, "wsl.exe");
        using var process = new System.Diagnostics.Process();
        process.StartInfo.FileName = File.Exists(systemWsl) ? systemWsl : "wsl.exe";
        process.StartInfo.ArgumentList.Add("--list");
        process.StartInfo.ArgumentList.Add("--verbose");
        process.StartInfo.UseShellExecute = false;
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.RedirectStandardError = true;
        process.StartInfo.CreateNoWindow = true;
        if (!process.Start())
            return false;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var registration = cts.Token.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Already exited.
            }
        });

        using var buffer = new MemoryStream();
        Task stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(buffer, cts.Token);
        Task stderrTask = process.StandardError.BaseStream.CopyToAsync(Stream.Null, cts.Token);
        try
        {
            Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync(cts.Token)).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            Logger.Warn("wsl.exe --list --verbose timed out");
            return false;
        }

        if (process.ExitCode != 0)
            return false;

        output = buffer.ToArray();
        return true;
    }
}
