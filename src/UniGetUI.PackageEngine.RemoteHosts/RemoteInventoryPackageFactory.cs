using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Structs;

namespace UniGetUI.PackageEngine.RemoteHosts;

public static class RemoteInventoryPackageFactory
{
    public static IPackage Create(RemoteInventoryPackageDto dto, Guid hostId)
    {
        RemotePackageManager manager = RemotePackageManager.For(dto.ManagerId);
        IManagerSource source = string.IsNullOrWhiteSpace(dto.Source)
            || dto.Source.Equals(manager.DefaultSource.Name, StringComparison.OrdinalIgnoreCase)
            ? manager.DefaultSource
            : new ManagerSource(manager, dto.Source, new Uri("about:blank"), isVirtualManager: true);
        string name = string.IsNullOrWhiteSpace(dto.Name) ? dto.Id : dto.Name;
        string version = dto.Version;
        string newVersion = string.IsNullOrWhiteSpace(dto.NewVersion) ? version : dto.NewVersion;
        OverridenInstallationOptions? options = string.IsNullOrWhiteSpace(dto.Scope)
            ? null
            : new OverridenInstallationOptions(dto.Scope);

        if (dto.IsUpgradable && newVersion != version)
        {
            return new Package(name, dto.Id, version, newVersion, source, manager, options, remoteHostId: hostId);
        }

        return new Package(name, dto.Id, version, source, manager, options, remoteHostId: hostId);
    }

    public static RemoteInventoryPackageDto ToDto(IPackage package)
    {
        return new RemoteInventoryPackageDto
        {
            ManagerId = package.Manager.Id,
            Id = package.Id,
            Name = package.Name,
            Version = package.VersionString,
            NewVersion = package.IsUpgradable ? package.NewVersionString : null,
            Source = package.Source.Name,
            Scope = package.NormalizedReportedScope,
            IsUpgradable = package.IsUpgradable,
            CanRunAsAdmin = package.Manager.Capabilities.CanRunAsAdmin,
        };
    }
}
