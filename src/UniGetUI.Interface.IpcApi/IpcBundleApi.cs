using System.Text.Json.Nodes;
using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.SettingsEngine.SecureSettings;
using UniGetUI.Core.Tools;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine;
using UniGetUI.PackageEngine.Classes.Manager.Classes;
using UniGetUI.PackageEngine.Classes.Serializable;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Operations;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.Interface;

public sealed class IpcBundlePackageInfo
{
    public string Name { get; set; } = "";
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    public string DisplayVersion { get; set; } = "";
    public string? SelectedVersion { get; set; }
    public string? Scope { get; set; }
    public bool PreRelease { get; set; }
    public string Source { get; set; } = "";
    public string Manager { get; set; } = "";
    public bool IsCompatible { get; set; }
    public bool IsInstalled { get; set; }
    public bool IsUpgradable { get; set; }
}

public sealed class IpcBundleInfo
{
    public int PackageCount { get; set; }
    public IReadOnlyList<IpcBundlePackageInfo> Packages { get; set; } = [];
}

public sealed class IpcBundleImportRequest
{
    public string? Content { get; set; }
    public string? Path { get; set; }
    public string? Format { get; set; }
    public bool Append { get; set; }
}

public sealed class IpcBundleExportRequest
{
    public string? Path { get; set; }
}

public sealed class IpcBundlePackageRequest
{
    public string PackageId { get; set; } = "";
    public string? ManagerName { get; set; }
    public string? PackageSource { get; set; }
    public string? Version { get; set; }
    public string? Scope { get; set; }
    public bool? PreRelease { get; set; }
    public string? Selection { get; set; }
}

public sealed class IpcBundleInstallRequest
{
    public bool? IncludeInstalled { get; set; }
    public bool? Elevated { get; set; }
    public bool? Interactive { get; set; }
    public bool? SkipHash { get; set; }
}

public sealed class IpcBundleSecurityEntry
{
    public string PackageId { get; set; } = "";
    public string ManagerName { get; set; } = "";
    public string Source { get; set; } = "";
    public string Severity { get; set; } = "";
    public string Field { get; set; } = "";
    public string Label { get; set; } = "";
    public string Value { get; set; } = "";
    public string Line { get; set; } = "";
    public bool Allowed { get; set; }
}

public class IpcBundleCommandResult
{
    public string Status { get; set; } = "success";
    public string Command { get; set; } = "";
    public string? Message { get; set; }
}

public sealed class IpcBundleImportResult : IpcBundleCommandResult
{
    public double SchemaVersion { get; set; }
    public string Format { get; set; } = "";
    public IpcBundleInfo Bundle { get; set; } = new();
    public IReadOnlyList<IpcBundleSecurityEntry> SecurityReport { get; set; } = [];
}

public sealed class IpcBundleExportResult : IpcBundleCommandResult
{
    public string Format { get; set; } = "";
    public string Content { get; set; } = "";
    public string? Path { get; set; }
    public IpcBundleInfo Bundle { get; set; } = new();
}

public sealed class IpcBundlePackageOperationResult : IpcBundleCommandResult
{
    public IpcBundlePackageInfo? Package { get; set; }
    public int RemovedCount { get; set; }
    public IpcBundleInfo Bundle { get; set; } = new();
}

public sealed class IpcBundleInstallResult : IpcBundleCommandResult
{
    public int RequestedCount { get; set; }
    public int SucceededCount { get; set; }
    public int FailedCount { get; set; }
    public int SkippedCount { get; set; }
    public IpcBundleInfo Bundle { get; set; } = new();
    public IReadOnlyList<IpcPackageOperationResult> Results { get; set; } = [];
}

public static class IpcBundleApi
{
    public static async Task<IpcBundleInfo> GetCurrentBundleAsync()
    {
        return await BuildBundleInfoAsync(GetLoader().Packages);
    }

    public static IpcCommandResult ResetBundle()
    {
        GetLoader().ClearPackages();
        return IpcCommandResult.Success("reset-bundle");
    }

    public static async Task<IpcBundleImportResult> ImportBundleAsync(
        IpcBundleImportRequest request
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        var loader = GetLoader();
        var format = ResolveImportFormat(request);
        var content = await ReadBundleContentAsync(request);

        if (!request.Append)
        {
            loader.ClearPackages();
        }

        var (schemaVersion, report) = await AddFromBundleAsync(content, format);
        return new IpcBundleImportResult
        {
            Status = "success",
            Command = "import-bundle",
            SchemaVersion = schemaVersion,
            Format = format.ToString().ToLowerInvariant(),
            Bundle = await BuildBundleInfoAsync(loader.Packages),
            SecurityReport = FlattenReport(report),
        };
    }

    public static async Task<IpcBundleExportResult> ExportBundleAsync(
        IpcBundleExportRequest? request = null
    )
    {
        request ??= new IpcBundleExportRequest();
        var packages = GetLoader().Packages;
        var content = await CreateBundleAsync(packages);
        var format = ResolveExportFormat(request.Path);

        if (!string.IsNullOrWhiteSpace(request.Path))
        {
            await File.WriteAllTextAsync(request.Path, content);
        }

        return new IpcBundleExportResult
        {
            Status = "success",
            Command = "export-bundle",
            Format = format.ToString().ToLowerInvariant(),
            Path = request.Path,
            Content = content,
            Bundle = await BuildBundleInfoAsync(packages),
        };
    }

    public static async Task<IpcBundlePackageOperationResult> AddPackageAsync(
        IpcBundlePackageRequest request
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        var loader = GetLoader();
        var package = await CreateBundlePackageAsync(request);
        await loader.AddPackagesAsync([package]);

        return new IpcBundlePackageOperationResult
        {
            Status = "success",
            Command = "add-bundle-package",
            Package = await ToBundlePackageInfoAsync(package),
            Bundle = await BuildBundleInfoAsync(loader.Packages),
        };
    }

    public static async Task<IpcBundlePackageOperationResult> RemovePackageAsync(
        IpcBundlePackageRequest request
    )
    {
        ArgumentNullException.ThrowIfNull(request);

        var loader = GetLoader();
        var packages = loader.Packages;
        var toRemove = new List<IPackage>();
        foreach (var package in packages)
        {
            if (await MatchesBundleRequestAsync(package, request))
            {
                toRemove.Add(package);
            }
        }

        loader.RemoveRange(toRemove);

        return new IpcBundlePackageOperationResult
        {
            Status = "success",
            Command = "remove-bundle-package",
            RemovedCount = toRemove.Count,
            Bundle = await BuildBundleInfoAsync(loader.Packages),
        };
    }

    public static async Task<IpcBundleInstallResult> InstallBundleAsync(
        IpcBundleInstallRequest? request = null
    )
    {
        request ??= new IpcBundleInstallRequest();

        var packages = GetLoader().Packages;
        bool includeInstalled =
            request.IncludeInstalled ?? Settings.Get(Settings.K.InstallInstalledPackagesBundlesPage);
        List<IpcPackageOperationResult> results = [];

        foreach (var package in packages)
        {
            if (package is not ImportedPackage imported)
            {
                results.Add(
                    new IpcPackageOperationResult
                    {
                        Status = "error",
                        Command = "install-bundle",
                        OperationStatus = "invalid",
                        Message = "The bundle entry is incompatible and cannot be installed.",
                        Package = IpcPackageApi.CreateIpcPackageInfo(package),
                    }
                );
                continue;
            }

            if (!includeInstalled && package.Tag == PackageTag.AlreadyInstalled)
            {
                results.Add(
                    new IpcPackageOperationResult
                    {
                        Status = "success",
                        Command = "install-bundle",
                        OperationStatus = "skipped",
                        Message = "The package is already installed and include-installed is disabled.",
                        Package = IpcPackageApi.CreateIpcPackageInfo(package),
                    }
                );
                continue;
            }

            var registeredPackage = await imported.RegisterAndGetPackageAsync();
            var options = await imported.LoadOptionsForInstallationAsync(
                registeredPackage,
                elevated: request.Elevated,
                interactive: request.Interactive,
                noIntegrity: request.SkipHash
            );

            using var operation = new InstallPackageOperation(registeredPackage, options);
            using (IpcOperationApi.BeginActivity())
                await operation.MainThread();
            if (operation.Status == OperationStatus.Succeeded)
            {
                imported.SetTag(PackageTag.AlreadyInstalled);
            }
            results.Add(
                IpcPackageApi.CreateOperationResult(
                    "install-bundle",
                    imported,
                    operation
                )
            );
        }

        return new IpcBundleInstallResult
        {
            Status = results.Any(result => result.Status == "error") ? "error" : "success",
            Command = "install-bundle",
            RequestedCount = packages.Count,
            SucceededCount = results.Count(result =>
                result.Status == "success" && result.OperationStatus != "skipped"
            ),
            FailedCount = results.Count(result => result.Status == "error"),
            SkippedCount = results.Count(result => result.OperationStatus == "skipped"),
            Bundle = await BuildBundleInfoAsync(GetLoader().Packages),
            Results = results,
        };
    }

    private static PackageBundlesLoader GetLoader()
    {
        return PackageBundlesLoader.Instance
            ?? throw new InvalidOperationException("The package bundle loader is not available.");
    }

    private static async Task<IpcBundleInfo> BuildBundleInfoAsync(
        IReadOnlyList<IPackage> packages
    )
    {
        var bundlePackages = await Task.WhenAll(packages.Select(ToBundlePackageInfoAsync));
        var sortedPackages = bundlePackages
            .OrderBy(package => package.Manager, StringComparer.OrdinalIgnoreCase)
            .ThenBy(package => package.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(package => package.Version, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new IpcBundleInfo
        {
            PackageCount = sortedPackages.Length,
            Packages = sortedPackages,
        };
    }

    private static async Task<IpcBundlePackageInfo> ToBundlePackageInfoAsync(IPackage package)
    {
        if (package is ImportedPackage imported)
        {
            var serialized = await imported.AsSerializableAsync();
            return new IpcBundlePackageInfo
            {
                Name = imported.Name,
                Id = imported.Id,
                Version = serialized.Version,
                DisplayVersion = imported.VersionString,
                SelectedVersion = string.IsNullOrWhiteSpace(serialized.InstallationOptions.Version)
                    ? null
                    : serialized.InstallationOptions.Version,
                Scope = string.IsNullOrWhiteSpace(serialized.InstallationOptions.InstallationScope)
                    ? null
                    : serialized.InstallationOptions.InstallationScope,
                PreRelease = serialized.InstallationOptions.PreRelease,
                Source = imported.Source.AsString_DisplayName,
                Manager = IpcManagerSettingsApi.GetPublicManagerId(imported.Manager),
                IsCompatible = true,
                IsInstalled = imported.Tag == PackageTag.AlreadyInstalled,
                IsUpgradable = imported.Tag == PackageTag.IsUpgradable || imported.IsUpgradable,
            };
        }

        if (package is InvalidImportedPackage invalid)
        {
            var serialized = invalid.AsSerializable_Incompatible();
            return new IpcBundlePackageInfo
            {
                Name = invalid.Name,
                Id = invalid.Id,
                Version = serialized.Version,
                DisplayVersion = invalid.VersionString,
                Source = invalid.SourceAsString,
                Manager = IpcManagerSettingsApi.GetPublicManagerId(invalid.Manager),
                IsCompatible = false,
                IsInstalled = false,
                IsUpgradable = false,
            };
        }

        return new IpcBundlePackageInfo
        {
            Name = package.Name,
            Id = package.Id,
            Version = package.VersionString,
            DisplayVersion = package.VersionString,
            Source = package.Source.AsString_DisplayName,
            Manager = IpcManagerSettingsApi.GetPublicManagerId(package.Manager),
            IsCompatible = !package.Source.IsVirtualManager,
            IsInstalled = package.Tag == PackageTag.AlreadyInstalled,
            IsUpgradable = package.Tag == PackageTag.IsUpgradable || package.IsUpgradable,
        };
    }

    private static async Task<IPackage> CreateBundlePackageAsync(
        IpcBundlePackageRequest request
    )
    {
        var packageRequest = new IpcPackageActionRequest
        {
            PackageId = request.PackageId,
            ManagerName = request.ManagerName,
            PackageSource = request.PackageSource,
            Version = request.Version,
            Scope = request.Scope,
            PreRelease = request.PreRelease,
        };
        var package = IpcPackageApi.ResolvePackage(
            packageRequest,
            ParseLookupMode(request.Selection)
        );

        if (package.Source.IsVirtualManager)
        {
            return package is Package native
                ? new InvalidImportedPackage(native)
                : new InvalidImportedPackage(package.AsSerializable_Incompatible(), package.Source);
        }

        var serialized = await package.AsSerializableAsync();
        if (!serialized.InstallationOptions.OverridesNextLevelOpts && !string.IsNullOrWhiteSpace(request.Scope))
            serialized.InstallationOptions.BundleScopeIsExplicit = true;
        IpcPackageApi.ApplyRequestedOptions(serialized.InstallationOptions, packageRequest);
        return new ImportedPackage(serialized, package.Manager, package.Source);
    }

    private static async Task<bool> MatchesBundleRequestAsync(
        IPackage package,
        IpcBundlePackageRequest request
    )
    {
        if (!package.Id.Equals(request.PackageId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!IpcManagerSettingsApi.MatchesManagerId(package.Manager, request.ManagerName))
        {
            return false;
        }

        if (
            !string.IsNullOrWhiteSpace(request.PackageSource)
            && !package.Source.Name.Equals(request.PackageSource, StringComparison.OrdinalIgnoreCase)
            && !package.Source.AsString_DisplayName.Equals(
                request.PackageSource,
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(request.Version))
        {
            return true;
        }

        return request.Version.Equals(
            await GetBundlePackageVersionAsync(package),
            StringComparison.OrdinalIgnoreCase
        );
    }

    private static async Task<string> GetBundlePackageVersionAsync(IPackage package)
    {
        if (package is ImportedPackage imported)
        {
            return (await imported.AsSerializableAsync()).Version;
        }

        if (package is InvalidImportedPackage invalid)
        {
            return invalid.AsSerializable_Incompatible().Version;
        }

        return package.VersionString;
    }

    private static async Task<string> ReadBundleContentAsync(IpcBundleImportRequest request)
    {
        bool hasContent = !string.IsNullOrWhiteSpace(request.Content);
        bool hasPath = !string.IsNullOrWhiteSpace(request.Path);

        if (hasContent == hasPath)
        {
            throw new InvalidOperationException(
                "Exactly one of content or path must be supplied when importing a bundle."
            );
        }

        if (hasContent)
        {
            return request.Content!;
        }

        return await File.ReadAllTextAsync(request.Path!);
    }

    private static BundleFormatType ResolveImportFormat(IpcBundleImportRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.Format))
        {
            return ParseFormat(request.Format);
        }

        if (string.IsNullOrWhiteSpace(request.Path))
        {
            return BundleFormatType.UBUNDLE;
        }

        return ParseFormat(Path.GetExtension(request.Path));
    }

    private static BundleFormatType ResolveExportFormat(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return BundleFormatType.UBUNDLE;
        }

        var extension = Path.GetExtension(path);
        return extension.ToLowerInvariant() switch
        {
            ".json" => BundleFormatType.JSON,
            ".ubundle" or "" => BundleFormatType.UBUNDLE,
            _ => throw new InvalidOperationException(
                "Bundle export only supports .ubundle and .json output files."
            ),
        };
    }

    private static BundleFormatType ParseFormat(string? format)
    {
        return format?.Trim().TrimStart('.').ToLowerInvariant() switch
        {
            null or "" or "ubundle" => BundleFormatType.UBUNDLE,
            "json" => BundleFormatType.JSON,
            "yaml" or "yml" => BundleFormatType.YAML,
            "xml" => BundleFormatType.XML,
            _ => throw new InvalidOperationException(
                $"The bundle format \"{format}\" is not supported."
            ),
        };
    }

    private static IpcPackageLookupMode ParseLookupMode(string? selection)
    {
        return selection?.Trim().ToLowerInvariant() switch
        {
            null or "" or "search" => IpcPackageLookupMode.Search,
            "installed" => IpcPackageLookupMode.Installed,
            "updates" or "upgradable" => IpcPackageLookupMode.Upgradable,
            "auto" => IpcPackageLookupMode.Any,
            _ => throw new InvalidOperationException(
                $"The bundle selection mode \"{selection}\" is not supported."
            ),
        };
    }

    internal static async Task<string> CreateBundleAsync(IReadOnlyList<IPackage> unsortedPackages)
    {
        var exportableData = new SerializableBundle();
        var packages = unsortedPackages.ToList();
        packages.Sort((x, y) =>
        {
            if (x.Id != y.Id)
            {
                return string.Compare(x.Id, y.Id, StringComparison.Ordinal);
            }

            if (x.Name != y.Name)
            {
                return string.Compare(x.Name, y.Name, StringComparison.Ordinal);
            }

            return x.NormalizedVersion > y.NormalizedVersion ? -1 : 1;
        });

        foreach (var package in packages)
        {
            // Backups pass installed packages, which are plain packages rather than bundle entries
            if (package is Package && !package.Source.IsVirtualManager)
            {
                exportableData.packages.Add(await package.AsSerializableAsync());
            }
            else
            {
                exportableData.incompatible_packages.Add(package.AsSerializable_Incompatible());
            }
        }

        return exportableData.AsJsonString();
    }

    internal static async Task<(double SchemaVersion, BundleReport Report)> AddFromBundleAsync(
        string content,
        BundleFormatType format
    )
    {
        if (format == BundleFormatType.YAML)
        {
            content = await SerializationHelpers.YAML_to_JSON(content);
        }
        else if (format == BundleFormatType.XML)
        {
            content = await SerializationHelpers.XML_to_JSON(content);
        }

        var deserializedData = await Task.Run(() =>
            new SerializableBundle(
                JsonNode.Parse(content)
                    ?? throw new InvalidOperationException("The bundle content could not be parsed.")
            )
        );

        var report = new BundleReport { IsEmpty = true };
        bool allowCliArguments = BundleImportFilter.CliArgumentsAllowed();
        bool allowPrePostCommands = BundleImportFilter.PrePostCommandsAllowed();

        List<IPackage> packages = [];
        foreach (var package in deserializedData.packages)
        {
            var manager = IpcManagerSettingsApi.ResolveImportedManager(package.ManagerName);
            var (sourceName, sourceStatus) = BundleImportFilter.ClassifySource(
                manager,
                package.Source
            );
            package.InstallationOptions = BundleImportFilter.Apply(
                ref report,
                new BundleReportSubject(
                    package.Id,
                    package.Name,
                    manager?.DisplayName ?? package.ManagerName,
                    sourceName
                ),
                package.InstallationOptions,
                allowCliArguments,
                allowPrePostCommands,
                manager?.CommandLineIsShellInterpreted ?? false,
                sourceName,
                sourceStatus
            );
            packages.Add(DeserializePackage(package));
        }

        foreach (var incompatiblePackage in deserializedData.incompatible_packages)
        {
            packages.Add(new InvalidImportedPackage(
                incompatiblePackage,
                InvalidImportedPackage.ResolveSource(incompatiblePackage, PEInterface.Managers)
            ));
        }

        BundleImportFilter.LogReport(report, "IPC bundle import");

        await GetLoader().AddPackagesAsync(packages);
        return (deserializedData.export_version, report);
    }

    private static IPackage DeserializePackage(SerializablePackage raw)
    {
        IPackageManager? manager = IpcManagerSettingsApi.ResolveImportedManager(raw.ManagerName);

        IManagerSource? source;
        if (manager?.Capabilities.SupportsCustomSources == true)
        {
            if (raw.Source.Contains(": "))
            {
                raw.Source = raw.Source.Split(": ")[^1];
            }

            source = manager.SourcesHelper?.Factory.GetSourceIfExists(raw.Source);
        }
        else
        {
            source = manager?.DefaultSource;
        }

        if (manager is null || source is null)
        {
            SerializableIncompatiblePackage invalid = raw.GetInvalidEquivalent();
            return new InvalidImportedPackage(
                invalid,
                InvalidImportedPackage.ResolveSource(invalid, PEInterface.Managers)
            );
        }

        return new ImportedPackage(raw, manager, source);
    }

    private static IReadOnlyList<IpcBundleSecurityEntry> FlattenReport(BundleReport report)
    {
        if (report.IsEmpty)
        {
            return [];
        }

        return report
            .Contents.SelectMany(pair =>
                pair.Value.Entries.Select(entry =>
                    (PackageId: pair.Value.Subject, Entry: entry)
                )
            )
            .OrderBy(item => item.PackageId.Id, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.PackageId.ManagerName, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(item => item.Entry.Severity)
            .ThenBy(item => item.Entry.Line, StringComparer.OrdinalIgnoreCase)
            .Select(item => new IpcBundleSecurityEntry
            {
                PackageId = item.PackageId.Id,
                ManagerName = item.PackageId.ManagerName,
                Source = item.PackageId.Source,
                Severity = item.Entry.Severity.ToString().ToLowerInvariant(),
                Field = item.Entry.Field,
                Label = item.Entry.Label,
                Value = item.Entry.Value,
                Line = item.Entry.Line,
                Allowed = item.Entry.Allowed,
            })
            .ToArray();
    }
}
