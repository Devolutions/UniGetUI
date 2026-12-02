using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Managers.MacPortsManager;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;

namespace UniGetUI.PackageEngine.Tests;

public sealed class MacPortsManagerTests
{
    // Expected results follow MacPorts' vercmp (pextlib1.0/vercomp.c) and port outdated, not rpm.
    [Theory]
    [InlineData("1.0", "1.0", 0)]
    [InlineData("1.10", "1.9", 1)]
    [InlineData("1.0.1", "1.0", 1)]
    [InlineData("1.0", "1.0.1", -1)]
    [InlineData("1.01", "1.1", 0)]
    [InlineData("1.0a", "1.0", 1)]
    [InlineData("2.0rc1", "2.0", 1)]
    [InlineData("1.0b", "1.0a", 1)]
    [InlineData("1.0", "1a", 1)]
    [InlineData("1a", "1.0", -1)]
    [InlineData("20240101", "20231231", 1)]
    [InlineData("1.2.3_1", "1.2.3_0", 1)]
    [InlineData("1.2.3_10", "1.2.3_9", 1)]
    [InlineData("1:1.5_0", "2.0_0", 1)]
    [InlineData("2:1.0_0", "1:9.0_0", 1)]
    [InlineData("1:1.5_0", "1:1.5_1", -1)]
    [InlineData("3.1_0+rebuild", "3.1_0", 1)]
    [InlineData("3.1_0+rebuild", "3.1_1", -1)]
    [InlineData("3.2_0", "3.1_0+rebuild", 1)]
    [InlineData("1.2.4_0", "1.2.3_9", 1)]
    [InlineData("1.2.3", "1.2.3_0", 0)]
    public void VersionsCompareLikePortOutdated(string a, string b, int expected)
    {
        Assert.Equal(expected, Math.Sign(MacPortsVersion.Compare(a, b)));
        Assert.Equal(-expected, Math.Sign(MacPortsVersion.Compare(b, a)));
    }

    [Fact]
    public void SearchReadsTheLineFormat()
    {
        var ports = MacPortsOutput.ParseSearch(
            [
                "wget\t1.25.0\tnet www\tinternet file retriever",
                "wget2\t2.2.0\t\tsuccessor of wget",
                "No match for nothing found",
                "",
            ]).ToList();

        Assert.Equal([new("wget", "1.25.0"), new("wget2", "2.2.0")], ports);
    }

    [Fact]
    public void SearchPutsTheExactNameAndPrefixMatchesFirst()
    {
        var ports = MacPortsOutput.RankSearchResults(
            "tree",
            [new("as-tree", "0.12.0"), new("treesheets", "1.0"), new("tree", "2.2.1"), new("tree-sitter", "0.25.0")]);

        Assert.Equal(["tree", "treesheets", "tree-sitter", "as-tree"], ports.Select(port => port.Name));
    }

    [Fact]
    public void InstalledListsActivePortsWithoutVariants()
    {
        var ports = MacPortsOutput.ParseInstalled(
            [
                "The following ports are currently installed:",
                "  curl @8.11.1_0+ssl (active)",
                "  curl @8.10.0_0+ssl",
                "  python312 @3.12.8_0+lto+optimizations (active)",
                "  zlib @1.3.1_0 (active)",
            ]).ToList();

        Assert.Equal([new("curl", "8.11.1_0"), new("python312", "3.12.8_0"), new("zlib", "1.3.1_0")], ports);
    }

    [Fact]
    public void OutdatedReadsInstalledAndLatestVersions()
    {
        var ports = MacPortsOutput.ParseOutdated(
            [
                "The following installed ports are outdated:",
                "curl                           8.10.0_0 < 8.11.1_0",
                "gettext                        0.22.5_0 < 0.22.5_1",
                "libfoo                         2.0_0 < 1.5_0 (epoch 0 < 1)",
                "libqux                         2.0_0 < 1.5_0 (epoch 1 < 2)",
                "libbar                         3.1_0 < 3.1_0 (platform darwin 24 != darwin 25)",
                "libbaz                         1.0_2 < 1.0_2 (C++ stdlib libstdc++ != libc++)",
                "No installed ports are outdated.",
            ]).ToList();

        Assert.Equal(
            [
                new("curl", "8.10.0_0", "8.11.1_0"),
                new("gettext", "0.22.5_0", "0.22.5_1"),
                new("libfoo", "2.0_0", "1:1.5_0"),
                new("libqux", "2.0_0", "2:1.5_0"),
                new("libbar", "3.1_0", "3.1_0+rebuild"),
                new("libbaz", "1.0_2", "1.0_2+rebuild"),
            ],
            ports);
    }

    [Fact]
    public void DetailsComeFromTheLabelledInfoFields()
    {
        var details = new PackageDetails(new PackageBuilder().WithManager(new MacPorts()).WithId("wget").Build());
        var fields = MacPortsOutput.ParseInfo(
            [
                "description: internet file retriever",
                "long_description: GNU Wget is a free software package.\\nIt supports HTTP and FTP.",
                "homepage: https://www.gnu.org/software/wget/",
                "license: GPL-3+",
                "categories: net, www",
                "depends_lib: port:gettext-runtime, path:lib/libssl.dylib:openssl, port:zlib",
                "depends_run: ",
                "Warning: port definitions are more than two weeks old",
            ]);

        MacPortsPkgDetailsHelper.Apply(details, fields);

        Assert.Equal("GNU Wget is a free software package.\nIt supports HTTP and FTP.", details.Description);
        Assert.Equal(new Uri("https://www.gnu.org/software/wget/"), details.HomepageUrl);
        Assert.Equal("GPL-3+", details.License);
        Assert.Equal(["net", "www"], details.Tags);
        Assert.Equal(["gettext-runtime", "openssl", "zlib"], details.Dependencies.Select(d => d.Name));
        Assert.DoesNotContain("Warning", fields.Keys);
    }

    // Updates drop the version they replace, and uninstalls remove every installed version:
    // a bare "port uninstall wget" fails once an update has left an inactive copy behind.
    [Theory]
    [InlineData(OperationType.Install, new[] { "-N", "install", "wget" })]
    [InlineData(OperationType.Update, new[] { "-N", "-u", "upgrade", "wget" })]
    [InlineData(OperationType.Uninstall, new[] { "-N", "uninstall", "wget", "and", "installed" })]
    public void OperationsRunNonInteractivelyAsAdministrator(OperationType operation, string[] expected)
    {
        var manager = new MacPorts();
        var package = new PackageBuilder().WithManager(manager).WithId("wget").Build();
        var options = new InstallOptions();

        var parameters = manager.OperationHelper.GetParameters(package, options, operation);

        Assert.Equal(expected, parameters.Take(expected.Length));
        Assert.True(package.OverridenOptions.RunAsAdministrator);
    }

    [Fact]
    public void TheInstallPrefixIsFoundThroughASymlinkedExecutable()
    {
        if (OperatingSystem.IsWindows())
            return;

        string root = Path.Combine(Path.GetTempPath(), "MacPortsPrefix", Guid.NewGuid().ToString("N"));
        try
        {
            string prefix = Path.Combine(root, "opt", "local");
            Directory.CreateDirectory(Path.Combine(prefix, "bin"));
            string port = Path.Combine(prefix, "bin", "port");
            File.WriteAllText(port, "");
            Directory.CreateDirectory(Path.Combine(root, "usr", "bin"));
            string link = Path.Combine(root, "usr", "bin", "port");
            File.CreateSymbolicLink(link, port);

            Assert.Equal(prefix, MacPortsPkgDetailsHelper.InstallPrefix(port));
            Assert.Equal(prefix, MacPortsPkgDetailsHelper.InstallPrefix(link));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // A manual action's command runs in the user's terminal, so it needs sudo just like the operation.
    [Theory]
    [InlineData(OperationType.Install, "port -N install wget")]
    [InlineData(OperationType.Uninstall, "port -N uninstall wget and installed")]
    public void ManualCommandsRunThroughSudo(OperationType operation, string command)
    {
        var manager = new MacPorts();
        var package = new PackageBuilder().WithManager(manager).WithId("wget").Build();

        string expected = OperatingSystem.IsWindows() ? command : "sudo " + command;
        Assert.Equal(expected, StandaloneCommand.Build(package, new InstallOptions(), operation, "/usr/bin/sudo"));
    }

    [Fact]
    public void ManualCommandsUseTheElevatorUniGetUIFound()
    {
        var package = new PackageBuilder().WithManager(new MacPorts()).WithId("wget").Build();

        string command = StandaloneCommand.Build(package, new InstallOptions(), OperationType.Install, "/usr/bin/pkexec");
        Assert.Equal(OperatingSystem.IsWindows() ? "port -N install wget" : "pkexec port -N install wget", command);
    }

    [Fact]
    public void VersionCommandOutputIsReadWithOrWithoutItsLabel()
    {
        Assert.Equal("2.10.5", MacPortsOutput.ParseVersion("Version: 2.10.5\n"));
        Assert.Equal("2.10.5", MacPortsOutput.ParseVersion("2.10.5\n"));
    }

    [Fact]
    public void OnlyMacOSLooksForThePortExecutable()
    {
        if (!OperatingSystem.IsMacOS())
            Assert.Empty(new MacPorts().FindCandidateExecutableFiles());
    }
}
