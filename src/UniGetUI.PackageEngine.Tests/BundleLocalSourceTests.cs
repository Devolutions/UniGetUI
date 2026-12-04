using System.Text.Json.Nodes;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Classes.Serializable;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Tests.Infrastructure.Fakes;
#if WINDOWS
using UniGetUI.PackageEngine.Managers.WingetManager;
#endif

namespace UniGetUI.PackageEngine.Tests;

public class BundleLocalSourceTests
{
    [Fact]
    public void LocalSourcePackageKeepsItsSourceManagerAndFullId()
    {
        var manager = new TestPackageManager("Winget", "WinGet");
        var local = new ManagerSource(manager, "Microsoft Store", new Uri("https://example.test/local"), isVirtualManager: true);
        var native = new Package("Some App", @"MSIX\Some.App_1.0.0.0_x64__abc", "1.0.0.0", local, manager);

        var invalid = new InvalidImportedPackage(native);

        Assert.Same(local, invalid.Source);
        Assert.Same(manager, invalid.Manager);
        Assert.Equal(@"MSIX\Some.App_1.0.0.0_x64__abc", invalid.Id);

        var serialized = invalid.AsSerializable_Incompatible();
        Assert.Equal("Microsoft Store", serialized.Source);
        Assert.Equal(manager.Id, serialized.ManagerName);
        Assert.Equal(@"MSIX\Some.App_1.0.0.0_x64__abc", serialized.Id);
    }

    [Fact]
    public void IncompatiblePackageManagerNameSurvivesJsonRoundTrip()
    {
        var original = new SerializableIncompatiblePackage
        {
            Id = "id",
            Name = "name",
            Version = "1.0",
            Source = "Steam",
            ManagerName = "Winget",
        };

        var reloaded = new SerializableIncompatiblePackage(JsonNode.Parse(original.AsJsonString())!);

        Assert.Equal("Winget", reloaded.ManagerName);
        Assert.Equal("Steam", reloaded.Source);
    }

    [Fact]
    public void BundleWithoutManagerNameStillLoadsAsUnknown()
    {
        var legacy = new SerializableIncompatiblePackage(
            JsonNode.Parse("""{"Id":"id","Name":"name","Version":"1.0","Source":"Steam"}""")!
        );

        Assert.Equal("", legacy.ManagerName);
        Assert.False(legacy.AsJsonNode().ContainsKey("ManagerName"));
        Assert.Same(NullSource.Instance, InvalidImportedPackage.ResolveSource(legacy, [new TestPackageManager("Winget")]));
    }

    [Fact]
    public void ResolveSourceFallsBackToAVirtualSourceOfTheNamedManager()
    {
        var manager = new TestPackageManager("Winget", "WinGet");
        var raw = new SerializableIncompatiblePackage { Id = "id", Name = "name", Source = "Somewhere", ManagerName = "Winget" };

        IManagerSource source = InvalidImportedPackage.ResolveSource(raw, [manager]);

        Assert.Same(manager, source.Manager);
        Assert.Equal("Somewhere", source.Name);
        Assert.IsType<UnavailableSource>(source);
        Assert.True(source.IsVirtualManager);
        Assert.Same(source, InvalidImportedPackage.ResolveSource(raw, [manager]));
        Assert.Same(NullSource.Instance, InvalidImportedPackage.ResolveSource(raw, [new TestPackageManager("Scoop")]));
    }

    [Fact]
    public void ResolveSourceMatchesManagerNamesIgnoringCase()
    {
        var manager = new TestPackageManager("Winget", "WinGet");
        var raw = new SerializableIncompatiblePackage { Id = "id", Name = "name", Source = "Somewhere", ManagerName = "WINGET" };

        Assert.Same(manager, InvalidImportedPackage.ResolveSource(raw, [manager]).Manager);
    }

#if WINDOWS
    [Fact]
    public void ResolveSourceFindsWinGetLocalSources()
    {
        var winget = new WinGet();
        foreach (var expected in new[] { winget.MicrosoftStoreSource, winget.SteamSource, winget.LocalPcSource })
        {
            var raw = new SerializableIncompatiblePackage { Id = "id", Name = "name", Source = expected.Name, ManagerName = winget.Id };
            Assert.Same(expected, InvalidImportedPackage.ResolveSource(raw, [winget]));
        }
    }

    [Fact]
    public void ResolveSourceFallsBackToTheLocalIdWhenTheNameIsInAnotherLanguage()
    {
        var winget = new WinGet();
        (string Id, IManagerSource Expected)[] cases =
        [
            (@"ARP\Machine\X64\{01234567-89AB-CDEF-0123-456789ABCDEF}", winget.LocalPcSource),
            (@"MSIX\Contoso.App_1.0.0.0_x64__8wekyb3d8bbwe", winget.MicrosoftStoreSource),
            (@"ARP\Machine\X64\Steam App 12345", winget.SteamSource),
        ];
        foreach (var (id, expected) in cases)
        {
            var raw = new SerializableIncompatiblePackage { Id = id, Name = "name", Source = "PC local", ManagerName = winget.Id };
            Assert.Same(expected, InvalidImportedPackage.ResolveSource(raw, [winget]));
        }

        var remote = new SerializableIncompatiblePackage { Id = "Contoso.App", Name = "name", Source = "contoso", ManagerName = winget.Id };
        Assert.IsType<UnavailableSource>(InvalidImportedPackage.ResolveSource(remote, [winget]));

        var malformed = new SerializableIncompatiblePackage { Id = @"ARP\Machine\X64\", Name = "name", Source = "PC local", ManagerName = winget.Id };
        Assert.IsType<UnavailableSource>(InvalidImportedPackage.ResolveSource(malformed, [winget]));
    }
#endif

    [Fact]
    public void InstallScriptRunsApplicationManagersFirstAndListsUnsupportedPackages()
    {
        var pip = new TestPackageManager("Pip");
        var winget = new TestPackageManager("Winget", "WinGet");
        var npm = new TestPackageManager("Npm");
        var local = new ManagerSource(winget, "Local PC", new Uri("https://example.test/local"), isVirtualManager: true);
        IPackage[] packages =
        [
            new Package("requests", "requests", "1.0", pip.DefaultSource, pip),
            new Package("typescript", "typescript", "1.0", npm.DefaultSource, npm),
            new Package("Python", "Python.Python.3", "1.0", winget.DefaultSource, winget),
            new InvalidImportedPackage(new Package("Old Tool", @"ARP\Machine\X64\{GUID}", "1.0", local, winget)),
        ];

        var ordered = BundleInstallScript.Order(packages).Select(p => p.Name).ToArray();
        Assert.Equal(["Old Tool", "Python", "typescript", "requests"], ordered);

        var plan = BundleInstallScript.Plan(packages.Where(p => p is InvalidImportedPackage), forceKill: false);
        Assert.Empty(plan.Commands);
        Assert.Equal([@"Old Tool (ARP\Machine\X64\{GUID}) from WinGet: Local PC"], plan.Unsupported);
    }

    [Fact]
    public void ManualInstallListEscapesSmartQuotesInPackageNames()
    {
        var winget = new TestPackageManager("Winget", "WinGet");
        var local = new ManagerSource(winget, "Local PC", new Uri("https://example.test/local"), isVirtualManager: true);
        var raw = new SerializableIncompatiblePackage
        {
            Id = "id",
            Name = "x’; Start-Process calc; #",
            Source = "Local PC",
            ManagerName = "Winget",
        };

        var plan = BundleInstallScript.Plan([new InvalidImportedPackage(raw, local)], forceKill: false);
        string block = BundleInstallScript.ManualInstallBlock(plan, afterRunning: false);

        Assert.Contains("x’’; Start-Process calc; #", block);
        Assert.DoesNotContain("x’; Start-Process", block);
    }
}
