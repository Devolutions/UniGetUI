using System.Runtime.InteropServices;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.RemoteHosts;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.Avalonia.Infrastructure;

internal static class RemoteAgentHost
{
    public static bool IsRemoteCommand(IReadOnlyList<string> args)
    {
        int index = FirstNonOptionIndex(args);
        return index >= 0 && string.Equals(args[index], "remote", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            Dictionary<string, string> options = ParseOptions(args);
            int version = 0;
            if (!options.TryGetValue("protocol", out string? protocol)
                || !int.TryParse(protocol, out version)
                || version != RemoteControlProtocol.Version)
            {
                WriteResponse(new RemoteControlResponse
                {
                    Protocol = version,
                    Ok = false,
                    Message = "incompatible-protocol",
                });
                return 2;
            }

            string verb = GetVerb(args);
            // A connection test needs no package manager, so it answers before loading them.
            if (verb == "hello")
            {
                WriteResponse(BuildHello());
                return 0;
            }

            ProcessEnvironmentConfigurator.PrepareForCurrentPlatform();
            PEInterface.LoadLoaders();
            await Task.Run(PEInterface.LoadManagers).ConfigureAwait(false);

            RemoteControlResponse response = verb switch
            {
                "hello" => BuildHello(),
                "inventory" => await InventoryAsync().ConfigureAwait(false),
                "search" => await SearchAsync(options.GetValueOrDefault("query") ?? "").ConfigureAwait(false),
                "update" => await MutateAsync(OperationType.Update, options).ConfigureAwait(false),
                "uninstall" => await MutateAsync(OperationType.Uninstall, options).ConfigureAwait(false),
                "update-all" => await UpdateAllAsync().ConfigureAwait(false),
                _ => new RemoteControlResponse { Ok = false, Message = $"Unknown remote verb '{verb}'." },
            };

            WriteResponse(response);
            return response.Ok ? 0 : 1;
        }
        catch (Exception ex)
        {
            WriteResponse(new RemoteControlResponse { Ok = false, Message = ex.Message });
            return 1;
        }
    }

    private static bool? _canElevate;

    /// <summary>
    /// Whether system packages can be changed. On Linux, system package manager actions run the
    /// agentless script, which elevates with sudo -n, so passwordless sudo counts as well.
    /// </summary>
    private static bool CanElevate()
    {
        if (_canElevate is bool known)
            return known;

        bool result = CoreTools.IsAdministrator();
        if (!result && OperatingSystem.IsLinux())
        {
            try
            {
                using var sudo = new System.Diagnostics.Process();
                sudo.StartInfo.FileName = File.Exists("/usr/bin/sudo") ? "/usr/bin/sudo" : "/bin/sudo";
                sudo.StartInfo.ArgumentList.Add("-n");
                sudo.StartInfo.ArgumentList.Add("true");
                sudo.StartInfo.UseShellExecute = false;
                sudo.StartInfo.RedirectStandardInput = true;
                sudo.StartInfo.RedirectStandardOutput = true;
                sudo.StartInfo.RedirectStandardError = true;
                sudo.Start();
                sudo.StandardInput.Close();
                result = sudo.WaitForExit(5000) && sudo.ExitCode == 0;
                if (!sudo.HasExited)
                    sudo.Kill();
            }
            catch (Exception)
            {
                result = false;
            }
        }

        _canElevate = result;
        return result;
    }

    private static RemoteControlResponse BuildHello()
    {
        return new RemoteControlResponse
        {
            Ok = true,
            Backend = "agent",
            Os = CurrentOs(),
            HostDescription = $"{Environment.MachineName} ({RuntimeInformation.OSDescription})",
            CanElevate = CanElevate(),
        };
    }

    private static async Task<RemoteControlResponse> InventoryAsync()
    {
        List<IPackage> installed = [];
        List<IPackage> updates = [];
        List<string> errors = [];
        foreach (IPackageManager manager in PEInterface.Managers)
        {
            if (!manager.IsReady())
                continue;
            installed.AddRange(await Task.Run(manager.GetInstalledPackages).ConfigureAwait(false));
            if (manager.LastInstalledListingFailed)
                errors.Add($"{manager.DisplayName} could not list installed packages.");
            updates.AddRange(await Task.Run(manager.GetAvailableUpdates).ConfigureAwait(false));
            if (manager.LastUpdatesListingFailed)
                errors.Add($"{manager.DisplayName} could not check for updates.");
        }

        Dictionary<string, IPackage> updateMap = updates
            .GroupBy(PackageIdentityKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        List<RemoteInventoryPackageDto> packages = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (IPackage pkg in installed)
        {
            string key = PackageIdentityKey(pkg);
            seen.Add(key);
            if (updateMap.TryGetValue(key, out IPackage? update))
                packages.Add(RemoteInventoryPackageFactory.ToDto(update));
            else
                packages.Add(RemoteInventoryPackageFactory.ToDto(pkg));
        }

        foreach (IPackage pkg in updates)
        {
            string key = PackageIdentityKey(pkg);
            if (seen.Add(key))
                packages.Add(RemoteInventoryPackageFactory.ToDto(pkg));
        }

        return new RemoteControlResponse
        {
            Ok = true,
            Backend = "agent",
            Os = CurrentOs(),
            HostDescription = Environment.MachineName,
            CanElevate = CanElevate(),
            Packages = packages,
            Errors = errors,
        };
    }

    private static async Task<RemoteControlResponse> SearchAsync(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new RemoteControlResponse { Ok = true, Backend = "agent", Os = CurrentOs(), Packages = [] };

        List<RemoteInventoryPackageDto> packages = [];
        foreach (IPackageManager manager in PEInterface.Managers)
        {
            if (!manager.IsReady())
                continue;
            IReadOnlyList<IPackage> found = await Task.Run(() => manager.FindPackages(query)).ConfigureAwait(false);
            packages.AddRange(found.Take(50).Select(RemoteInventoryPackageFactory.ToDto));
        }

        return new RemoteControlResponse
        {
            Ok = true,
            Backend = "agent",
            Os = CurrentOs(),
            CanElevate = CanElevate(),
            Packages = packages,
        };
    }

    private static async Task<RemoteControlResponse> MutateAsync(
        OperationType role,
        Dictionary<string, string> options
    )
    {
        if (!options.TryGetValue("manager", out string? managerId)
            || !options.TryGetValue("id", out string? packageId))
        {
            return new RemoteControlResponse { Ok = false, Message = "Missing --manager or --id." };
        }

        options.TryGetValue("source", out string? source);
        options.TryGetValue("scope", out string? scope);
        options.TryGetValue("version", out string? version);
        IPackage? package = FindPackage(role, managerId, packageId, source, scope, version, out string? findError);
        if (package is null)
            return new RemoteControlResponse { Ok = false, Message = findError ?? $"Package {packageId} was not found." };

        InstallOptions opts = await InstallOptionsFactory.LoadApplicableAsync(package).ConfigureAwait(false);
        PackageOperation operation = role is OperationType.Update
            ? new UpdatePackageOperation(package, opts, IgnoreParallelInstalls: true)
            : new UninstallPackageOperation(package, opts, IgnoreParallelInstalls: true);

        await operation.MainThread().ConfigureAwait(false);
        bool ok = operation.Status == OperationStatus.Succeeded;
        RemoteControlResponse inventory = await InventoryAsync().ConfigureAwait(false);
        inventory.Ok = ok;
        if (!ok)
            inventory.Message = $"Remote {role} of {packageId} failed.";
        return inventory;
    }

    private static async Task<RemoteControlResponse> UpdateAllAsync()
    {
        RemoteControlResponse before = await InventoryAsync().ConfigureAwait(false);
        List<string> failures = [.. before.Errors];
        foreach (RemoteInventoryPackageDto dto in before.Packages.Where(pkg => pkg.IsUpgradable))
        {
            IPackage? package = FindPackage(OperationType.Update, dto.ManagerId, dto.Id, dto.Source, dto.Scope, dto.Version, out string? findError);
            if (package is null)
            {
                failures.Add(findError ?? dto.Id);
                continue;
            }
            InstallOptions opts = await InstallOptionsFactory.LoadApplicableAsync(package).ConfigureAwait(false);
            var operation = new UpdatePackageOperation(package, opts, IgnoreParallelInstalls: true);
            await operation.MainThread().ConfigureAwait(false);
            if (operation.Status != OperationStatus.Succeeded)
                failures.Add(dto.Id);
        }

        RemoteControlResponse after = await InventoryAsync().ConfigureAwait(false);
        if (failures.Count > 0 || after.Errors.Count > 0)
        {
            after.Ok = false;
            after.Message = failures.Count > 0
                ? $"Failed to update: {string.Join(", ", failures)}."
                : string.Join('\n', after.Errors);
        }
        return after;
    }

    private static string PackageIdentityKey(IPackage pkg)
    {
        string source = pkg.Manager.Capabilities.InstalledPackagesKeepTheirSource ? pkg.Source.Name : "";
        return $"{pkg.Manager.Id}\0{source}\0{pkg.Id}\0{pkg.NormalizedReportedScope ?? ""}\0{pkg.VersionString}";
    }

    private static IPackage? FindPackage(
        OperationType role,
        string managerId,
        string packageId,
        string? source,
        string? scope,
        string? version,
        out string? error
    )
    {
        error = null;
        IPackageManager? manager = PEInterface.Managers.FirstOrDefault(
            item => item.Id.Equals(managerId, StringComparison.OrdinalIgnoreCase)
        );
        if (manager is null)
            return null;

        if (role is OperationType.Uninstall)
        {
            return MatchSinglePackage(
                manager.GetInstalledPackages(),
                packageId,
                manager.Capabilities.InstalledPackagesKeepTheirSource ? source : null,
                scope,
                version,
                out error
            );
        }

        IPackage? matchedUpdate = MatchSinglePackage(manager.GetAvailableUpdates(), packageId, source, scope, version, out error);
        if (matchedUpdate is not null || error is not null)
            return matchedUpdate;

        return MatchSinglePackage(
            manager.GetInstalledPackages(),
            packageId,
            manager.Capabilities.InstalledPackagesKeepTheirSource ? source : null,
            scope,
            version,
            out error
        );
    }

    private static IPackage? MatchSinglePackage(
        IReadOnlyList<IPackage> candidates,
        string packageId,
        string? source,
        string? scope,
        string? version,
        out string? error
    )
    {
        error = null;
        string? normalizedScope = string.IsNullOrWhiteSpace(scope) ? null : IPackage.NormalizeReportedScope(scope);
        List<IPackage> matches = candidates
            .Where(pkg =>
                pkg.Id.Equals(packageId, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(source) || pkg.Source.Name.Equals(source, StringComparison.OrdinalIgnoreCase))
                && (normalizedScope is null || string.Equals(pkg.NormalizedReportedScope, normalizedScope, StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrWhiteSpace(version) || pkg.VersionString.Equals(version, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (matches.Count == 1)
            return matches[0];
        if (matches.Count > 1)
            error = $"Multiple installed copies matched {packageId}.";
        return null;
    }

    private static void WriteResponse(RemoteControlResponse response)
        => Console.Out.WriteLine(RemoteHostsJson.SerializeResponse(response));

    private static string CurrentOs()
    {
        if (OperatingSystem.IsWindows()) return "windows";
        if (OperatingSystem.IsMacOS()) return "macos";
        if (OperatingSystem.IsLinux()) return "linux";
        return "unknown";
    }

    private static int FirstNonOptionIndex(IReadOnlyList<string> args)
    {
        for (int i = 0; i < args.Count; i++)
        {
            if (!args[i].StartsWith('-'))
                return i;
        }
        return -1;
    }

    internal static string GetVerb(IReadOnlyList<string> args)
    {
        bool seenRemote = false;
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                // Skip option values (e.g. "--protocol 1") so the option value is never mistaken for the verb.
                if (i + 1 < args.Count && !args[i + 1].StartsWith('-'))
                    i++;
                continue;
            }
            if (arg.StartsWith('-'))
                continue;
            if (!seenRemote && arg.Equals("remote", StringComparison.OrdinalIgnoreCase))
            {
                seenRemote = true;
                continue;
            }
            if (seenRemote)
                return arg.ToLowerInvariant();
        }
        return "hello";
    }

    internal static Dictionary<string, string> ParseOptions(IReadOnlyList<string> args)
    {
        Dictionary<string, string> options = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Count; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Count)
                continue;
            string name = args[i][2..];
            string value = args[i + 1];
            i++;

            if (name.EndsWith("-b64", StringComparison.OrdinalIgnoreCase))
            {
                if (RemoteControlProtocol.TryDecodeBase64Url(value, out string decoded))
                    options[name[..^4]] = decoded;
            }
            else
            {
                options[name] = value;
            }
        }
        return options;
    }
}
