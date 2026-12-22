using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.CargoManager;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;

namespace UniGetUI.PackageEngine.Tests;

[Collection(nameof(OperationOrchestrationTestCollection))]
public sealed class CargoConfigurationTests
{
    [Fact]
    public void GetRootHonorsExplicitEnvironmentConfigurationAndHomePrecedence()
    {
        using var sandbox = new CargoTestSandbox();
        using var environment = sandbox.IsolateEnvironment();
        Assert.Equal(sandbox.PathFor("home"), CargoConfiguration.GetRoot());
        sandbox.WriteText("home/config.toml", "[install]\nroot = 'relative-install'");
        Assert.Equal(sandbox.PathFor("relative-install"), CargoConfiguration.GetRoot());
        using var installRoot = new CargoTestEnvironment(("CARGO_INSTALL_ROOT", sandbox.PathFor("env-root")));
        Assert.Equal(sandbox.PathFor("env-root"), CargoConfiguration.GetRoot());
        Assert.Equal(sandbox.PathFor("explicit-root"), CargoConfiguration.GetRoot(sandbox.PathFor("explicit-root")));
        Assert.Equal(Path.GetFullPath("relative-root", CargoConfiguration.WorkingDirectory),
            CargoConfiguration.GetRoot("relative-root"));
    }

    [Fact]
    public void LegacyConfigWinsAndTomlParserPreservesQuotedAndMultilineValues()
    {
        using var sandbox = new CargoTestSandbox();
        using var environment = sandbox.IsolateEnvironment();
        sandbox.WriteText("home/config.toml", "[install]\nroot = 'ignored'");
        sandbox.WriteText("home/config", """
            [install]
            root = 'legacy path'
            [metadata]
            "key.with.dots" = '''first
            second'''
            """);
        Assert.Equal(sandbox.PathFor("legacy path"), CargoConfiguration.GetRoot());
        var metadata = CargoConfiguration.Table(CargoConfiguration.ReadConfiguration(), "metadata")!;
        Assert.Equal("first\nsecond", CargoConfiguration.String(metadata, "key.with.dots")?.Replace("\r\n", "\n"));
        Assert.Null(CargoConfiguration.Table(metadata, "absent"));
        Assert.Null(CargoConfiguration.String(metadata, "absent"));
    }

    [Fact]
    public void HasBuildOverridesDetectsConfigAndEnvironmentWithoutInventingDefaults()
    {
        using var sandbox = new CargoTestSandbox();
        using var environment = sandbox.IsolateEnvironment();
        Assert.False(CargoConfiguration.HasBuildOverrides());
        sandbox.WriteText("home/config.toml", "[build]\ntarget = 'aarch64-unknown-linux-musl'");
        Assert.True(CargoConfiguration.HasBuildOverrides());
        sandbox.WriteText("home/config.toml", "[build]");
        Assert.False(CargoConfiguration.HasBuildOverrides());
        using var target = new CargoTestEnvironment(("CARGO_BUILD_TARGET", "x86_64-unknown-linux-gnu"));
        Assert.True(CargoConfiguration.HasBuildOverrides());
    }

    [Fact]
    public void ACargoRegistryThatStandsInForCratesIoIsAskedAbout()
    {
        using var sandbox = new CargoTestSandbox();
        using var environment = sandbox.IsolateEnvironment();
        using var configuration = sandbox.IsolateConfigurationSearch();
        var manager = new Cargo();
        var crate = new PackageBuilder().WithManager(manager).WithId("ripgrep").WithVersion("14.0.0").Build();
        var fromGit = new PackageBuilder().WithManager(manager).WithId("ripgrep").WithVersion("14.0.0")
            .WithSource(new ManagerSource(manager, "git+https://git.example.test/rg", new Uri("https://git.example.test/rg"))).Build();
        IEnumerable<string> Sources(IPackage package) => manager.OperationHelper
            .DescribeLocalCommand(package, new InstallOptions(), OperationType.Install)!.AnySourceOf!
            .Invoke(CancellationToken.None).Select(source => source.Name).Order();

        Assert.Empty(Sources(crate));
        Assert.NotNull(manager.OperationHelper.DescribeLocalCommand(crate, new InstallOptions(), OperationType.Update)?.AnySourceOf);
        Assert.Null(manager.OperationHelper.DescribeLocalCommand(crate, new InstallOptions(), OperationType.Uninstall)?.AnySourceOf);

        // A login or a registry that stands in for nothing changes no source.
        sandbox.WriteText("home/config.toml", "[registry]\ntoken = 'x'\n[registries.unused]\nindex = 'https://unused.example.test'");
        Assert.Empty(Sources(crate));

        // Replacements chain; the default registry applies only when the command names no source.
        sandbox.WriteText("home/config.toml", """
            [registry]
            default = "internal"
            [source.crates-io]
            replace-with = "mirror"
            [source.mirror]
            registry = "https://mirror.example.test"
            replace-with = "vendored"
            """);
        Assert.Equal(["internal", "mirror", "vendored"], Sources(crate));
        Assert.Equal(["mirror", "vendored"], Sources(fromGit));

        // cargo install also reads the configuration above Cargo's home folder.
        sandbox.WriteText(".cargo/config.toml", "[registry]\ndefault = 'above'");
        Assert.Contains("above", Sources(crate));

        using (new CargoTestEnvironment(("CARGO_REGISTRY_DEFAULT", "from-environment")))
        {
            Assert.Contains("from-environment", Sources(crate));
            Assert.DoesNotContain("from-environment", Sources(fromGit));
        }
        using (new CargoTestEnvironment(("CARGO_REGISTRY_DEFAULT", "crates-io")))
            Assert.DoesNotContain("crates-io", Sources(crate));
        using (new CargoTestEnvironment(("CARGO_SOURCE_CRATES_IO_REPLACE_WITH", "other")))
            Assert.Throws<InvalidDataException>(() => Sources(crate));
    }

    [Theory]
    [InlineData("include = ['other.toml']")]
    [InlineData("[source.crates-io]\nregistry = 'https://mirror.example.test'")]
    [InlineData("[source.crates-io]\nreplace-with = 1")]
    [InlineData("source = 'mirror'")]
    [InlineData("[registry")]
    public void ACargoConfigurationWhoseSourcesCannotBeNamedCannotBeAskedAbout(string text)
    {
        using var sandbox = new CargoTestSandbox();
        using var environment = sandbox.IsolateEnvironment();
        using var configuration = sandbox.IsolateConfigurationSearch();
        sandbox.WriteText("home/config.toml", text);
        var manager = new Cargo();
        var crate = new PackageBuilder().WithManager(manager).WithId("ripgrep").WithVersion("14.0.0").Build();
        var shape = manager.OperationHelper.DescribeLocalCommand(crate, new InstallOptions(), OperationType.Install);

        Assert.ThrowsAny<Exception>(() => shape!.AnySourceOf!.Invoke(CancellationToken.None));
    }

    [Fact]
    public void InvalidTomlCannotSilentlyBecomeAnEmptyConfiguration()
    {
        Assert.ThrowsAny<Exception>(() => CargoConfiguration.Parse("[install\nroot = 'broken'"));
    }

    [Theory]
    [InlineData("registry")]
    [InlineData("target")]
    [InlineData("include")]
    public void CargoSourceRegistryAndTargetConfigurationConservativelyDisablesManagedCompilationBypass(string section)
    {
        using var sandbox = new CargoTestSandbox();
        using var environment = sandbox.IsolateEnvironment();
        sandbox.WriteText("home/config.toml", section == "include"
            ? "include = ['other.toml']" : $"[{section}]\nsetting = 'custom'");
        Assert.True(CargoConfiguration.HasBuildOverrides());
    }

    [Fact]
    public void BinaryNeutralBuildKeysKeepTheManagedBinaryInstall()
    {
        using var sandbox = new CargoTestSandbox();
        using var environment = sandbox.IsolateEnvironment();

        // The exact developer config from the issue: a build directory, a cache
        // wrapper, a publish-age policy, and a linker override change neither the
        // produced binary nor where the crate comes from.
        sandbox.WriteText("home/config.toml", """
            [registry]
            global-min-publish-age = "3 days"

            [build]
            target-dir = "C:/tmp/cargo-build-dir"
            rustc-wrapper = "sccache"
            jobs = 4
            incremental = true

            [target.x86_64-pc-windows-msvc]
            linker = "rust-lld.exe"
            runner = "run.cmd"
            """);
        Assert.False(CargoConfiguration.HasBuildOverrides());
    }

    [Theory]
    [InlineData("[build]\ntarget-dir = 'C:/tmp'")]
    [InlineData("[build]\nrustc-wrapper = 'sccache'")]
    [InlineData("[build]\njobs = 4")]
    [InlineData("[build]\nincremental = true")]
    [InlineData("[target.x86_64-pc-windows-msvc]\nlinker = 'rust-lld.exe'")]
    [InlineData("[target.x86_64-pc-windows-msvc]\nrunner = 'run.cmd'")]
    [InlineData("[target.'cfg(target_os = \"linux\")']\nlinker = 'clang'")]
    [InlineData("[registry]\nglobal-min-publish-age = '3 days'")]
    [InlineData("[registry]\nmin-publish-age = '1 day'")]
    [InlineData("[registry]\ntoken = 'tok'")]
    [InlineData("[registries.private]\nindex = 'https://example.com'")]
    [InlineData("[source.private-source]\nregistry = 'https://example.com'")]
    public void EachBinaryNeutralKeyAloneKeepsTheManagedBinaryInstall(string config)
    {
        using var sandbox = new CargoTestSandbox();
        using var environment = sandbox.IsolateEnvironment();
        sandbox.WriteText("home/config.toml", config);
        Assert.False(CargoConfiguration.HasBuildOverrides());
    }

    [Theory]
    [InlineData("[build]\nrustflags = ['-C', 'target-cpu=native']")]
    [InlineData("[build]\ntarget = 'aarch64-unknown-linux-musl'")]
    [InlineData("[build]\nsome-unknown-setting = true")]
    [InlineData("[target.x86_64-pc-windows-msvc]\nrustflags = '-Ctarget-cpu=native'")]
    [InlineData("[target.'cfg(all())']\nrustflags = '-Ctarget-cpu=native'")]
    [InlineData("[source.crates-io]\nreplace-with = 'mirrors'")]
    [InlineData("[registry]\ndefault = 'private'")]
    [InlineData("[registry]\nsome-unknown-setting = true")]
    [InlineData("include = ['other.toml']")]
    public void EachBinaryChangingKeyAloneForcesSourceCompilation(string config)
    {
        using var sandbox = new CargoTestSandbox();
        using var environment = sandbox.IsolateEnvironment();
        sandbox.WriteText("home/config.toml", config);
        Assert.True(CargoConfiguration.HasBuildOverrides());
    }

    [Fact]
    public void RustflagEnvironmentMirrorsForceSourceCompilation()
    {
        using var sandbox = new CargoTestSandbox();
        using var environment = sandbox.IsolateEnvironment();
        Assert.False(CargoConfiguration.HasBuildOverrides());
        using var rustflags = new CargoTestEnvironment(("CARGO_BUILD_RUSTFLAGS", "-Ctarget-cpu=native"));
        Assert.True(CargoConfiguration.HasBuildOverrides());
        using var encoded = new CargoTestEnvironment(("CARGO_ENCODED_RUSTFLAGS", "\x1f-Ctarget-cpu=native"));
        Assert.True(CargoConfiguration.HasBuildOverrides());
    }

    [Theory]
    [InlineData("wrong-table")]
    [InlineData("wrong-path-type")]
    [InlineData("empty-path")]
    public void InvalidInstallRootConfigurationDoesNotSilentlyUseTheDefault(string scenario)
    {
        using var sandbox = new CargoTestSandbox();
        using var environment = sandbox.IsolateEnvironment();
        sandbox.WriteText("home/config.toml", scenario switch
        {
            "wrong-table" => "install = 42",
            "wrong-path-type" => "[install]\nroot = 42",
            _ => "[install]\nroot = ''",
        });
        Assert.Throws<InvalidDataException>(() => CargoConfiguration.GetRoot());
    }
}
