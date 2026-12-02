using UniGetUI.Core.IconEngine;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;

namespace UniGetUI.PackageEngine.Managers.MacPortsManager;

internal sealed class MacPortsPkgDetailsHelper : BasePkgDetailsHelper
{
    private readonly MacPorts _macPorts;

    public MacPortsPkgDetailsHelper(MacPorts manager)
        : base(manager)
    {
        _macPorts = manager;
    }

    // --index reads the local PortIndex, so details need neither root nor a fetched Portfile.
    // No -q: in quiet mode port info drops the "field: " labels.
    protected override void GetDetails_UnSafe(IPackageDetails details)
    {
        var (output, _, _) = _macPorts.RunPort(
            LoggableTaskType.LoadPackageDetails,
            "info", "--index",
            "--description", "--long_description", "--homepage", "--license",
            "--categories", "--depends_lib", "--depends_run",
            details.Package.Id);

        Apply(details, MacPortsOutput.ParseInfo(output));
        details.ManifestUrl = new Uri($"https://ports.macports.org/port/{Uri.EscapeDataString(details.Package.Id)}/");
    }

    internal static void Apply(IPackageDetails details, IReadOnlyDictionary<string, string> fields)
    {
        string? Field(string name) => fields.TryGetValue(name, out string? value) && value.Length > 0 ? value : null;

        // long_description keeps its line breaks as a literal "\n" outside --pretty.
        details.Description = Field("long_description")?.Replace("\\n", "\n") ?? Field("description");
        details.License = Field("license");
        if (Field("homepage") is { } homepage && Uri.TryCreate(homepage, UriKind.Absolute, out Uri? url))
            details.HomepageUrl = url;
        if (Field("categories") is { } categories)
            details.Tags = categories.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        details.Dependencies.Clear();
        foreach (var (field, mandatory) in new[] { ("depends_lib", true), ("depends_run", true) })
        {
            if (Field(field) is not { } value)
                continue;
            foreach (string name in MacPortsOutput.ParseDependencies(value))
            {
                if (!details.Dependencies.Any(dependency => dependency.Name == name))
                    details.Dependencies.Add(new() { Name = name, Version = "", Mandatory = mandatory });
            }
        }
    }

    protected override CacheableIcon? GetIcon_UnSafe(IPackage package)
        => throw new NotImplementedException();

    protected override IReadOnlyList<Uri> GetScreenshots_UnSafe(IPackage package)
        => throw new NotImplementedException();

    // Every port installs into the MacPorts prefix: /opt/local for /opt/local/bin/port.
    protected override string? GetInstallLocation_UnSafe(IPackage package)
        => InstallPrefix(Manager.Status.ExecutablePath);

    // The prefix is two levels above the real port binary, which may be reached through a symlink.
    internal static string? InstallPrefix(string executablePath)
    {
        string binary = executablePath;
        try
        {
            binary = new FileInfo(executablePath).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? executablePath;
        }
        catch (IOException) { }

        string? prefix = Path.GetDirectoryName(Path.GetDirectoryName(binary));
        return prefix is not null && Directory.Exists(prefix) ? prefix : null;
    }

    protected override IReadOnlyList<string> GetInstallableVersions_UnSafe(IPackage package)
        => throw new InvalidOperationException("MacPorts does not support installing arbitrary versions");
}
