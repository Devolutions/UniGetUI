using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine;
using UniGetUI.PackageEngine.Classes.Serializable;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;

namespace UniGetUI.Tests;

public sealed class BundleIncompatibleSourceTests
{
    [Theory]
    [InlineData("Local PC", IconType.LocalPc)]
    [InlineData("Microsoft Store", IconType.MsStore)]
    [InlineData("Steam", IconType.Steam)]
    public async Task AddingPackageFromVirtualSourceKeepsSourceNameAndIcon(string name, IconType icon)
    {
        var previousLoader = PackageBundlesLoader.Instance;
        try
        {
            var source = new NullSource(name, icon);
            var loader = new PackageBundlesLoader_I([source.Manager]);

            await loader.AddPackagesAsync([new Package("Tool", "Contoso.Tool", "1.0", source, source.Manager)]);

            var added = Assert.IsType<InvalidImportedPackage>(Assert.Single(loader.Packages));
            Assert.Equal(name, added.Source.AsString_DisplayName);
            Assert.Equal(icon, added.Source.IconId);
            Assert.Equal(name, added.AsSerializable_Incompatible().Source);
            // Creating a NullSource before NullSource.Instance must not leave the placeholder without a manager
            Assert.Same(source.Manager, NullSource.Instance.Manager);
        }
        finally
        {
            PackageBundlesLoader.Instance = previousLoader;
        }
    }

    [Theory]
    [InlineData("Local PC", "Local PC")]
    [InlineData("", null)]
    [InlineData("  ", null)]
    public void ImportedIncompatiblePackageShowsItsRecordedSource(string recorded, string? shown)
    {
        var raw = new SerializableIncompatiblePackage
        {
            Id = "Contoso.Tool",
            Name = "Tool",
            Version = "1.0",
            Source = recorded,
        };

        var package = new InvalidImportedPackage(raw, NullSource.Instance);

        Assert.Equal(shown ?? NullSource.Instance.Name, package.Source.AsString_DisplayName);
        Assert.Equal(recorded, package.AsSerializable_Incompatible().Source);
    }
}
