using UniGetUI.PackageEngine.Classes.Serializable;
using UniGetUI.PackageEngine.PackageClasses;

namespace UniGetUI.Tests;

public sealed class BundleIncompatibleSourceTests
{
    [Fact]
    public void CreatingASourceDoesNotLeaveThePlaceholderWithoutAManager()
    {
        // Must hold even when this is the first NullSource of the process
        var source = new NullSource("Local PC");

        Assert.Same(source.Manager, NullSource.Instance.Manager);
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
