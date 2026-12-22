using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Managers.BunManager;
using UniGetUI.PackageEngine.Managers.CargoManager;
using UniGetUI.PackageEngine.Managers.DotNetManager;
using UniGetUI.PackageEngine.Managers.NpmManager;
using UniGetUI.PackageEngine.Managers.PipManager;
using UniGetUI.PackageEngine.Managers.VcpkgManager;
#if WINDOWS
using UniGetUI.PackageEngine.Managers.ChocolateyManager;
using UniGetUI.PackageEngine.Managers.PowerShell7Manager;
using UniGetUI.PackageEngine.Managers.PowerShellManager;
using UniGetUI.PackageEngine.Managers.ScoopManager;
#endif
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Structs;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;

namespace UniGetUI.PackageEngine.Tests;

/// <summary>
/// What a locally built command selects, which a policy check of an operation run here is asked
/// about in place of the package as it stands.
/// </summary>
public sealed class LocalCommandShapeTests
{
    [Fact]
    public void CargoPinsTheListedVersionWhenTheOptionsChooseNone()
    {
        var manager = new Cargo();
        var package = new PackageBuilder().WithManager(manager).WithId("ripgrep")
            .WithVersion("14.0.0").WithNewVersion("14.1.0").Build();

        var shape = manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Update);

        Assert.Equal("14.1.0", shape?.Version);
    }

    [Fact]
    public void CargoDescribesEveryVerbAtUserScope()
    {
        // Default options carry no scope, but Cargo installs into the user's Cargo directory.
        var manager = new Cargo();
        var package = new PackageBuilder().WithManager(manager).WithId("ripgrep")
            .WithVersion("14.0.0").WithNewVersion("14.1.0").Build();

        foreach (OperationType operation in new[] { OperationType.Install, OperationType.Update, OperationType.Uninstall })
            Assert.Equal(PackageScope.User, manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), operation)?.Scope);
    }

    [Fact]
    public void AnUninstallNamesTheToolPathOrRootItsCommandPasses()
    {
        // The uninstall request names no location, so the command's --tool-path or --root is
        // added to what the policy is asked about.
        string root = OperatingSystem.IsWindows() ? "C:\\Tools\\Contoso" : "/opt/contoso";
        var options = new InstallOptions { CustomInstallLocation = root };
        var cargo = new Cargo();
        var crate = new PackageBuilder().WithManager(cargo).WithId("ripgrep").WithVersion("14.0.0").Build();
        var dotnet = new DotNet();
        var tool = new PackageBuilder().WithManager(dotnet).WithId("contoso.tool").WithVersion("1.0.0").Build();

        Assert.Equal(root, cargo.OperationHelper.DescribeLocalCommand(crate, options, OperationType.Uninstall)?.InstallLocation);
        Assert.Equal(root, dotnet.OperationHelper.DescribeLocalCommand(tool, options, OperationType.Uninstall)?.InstallLocation);
        Assert.Null(cargo.OperationHelper.DescribeLocalCommand(crate, new InstallOptions(), OperationType.Uninstall)?.InstallLocation);
        Assert.Null(dotnet.OperationHelper.DescribeLocalCommand(tool, new InstallOptions(), OperationType.Uninstall)?.InstallLocation);
    }

    [Fact]
    public void ACargoRootOutsideTheUsersProfileIsAskedAboutAtEveryScope()
    {
        var manager = new Cargo();
        var package = new PackageBuilder().WithManager(manager).WithId("ripgrep")
            .WithVersion("14.0.0").WithNewVersion("14.1.0").Build();
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string shared = Path.Join(Path.GetPathRoot(profile), "UniGetUI-shared-tools");

        foreach (OperationType operation in new[] { OperationType.Install, OperationType.Update, OperationType.Uninstall })
        {
            LocalCommandShape? outside = manager.OperationHelper.DescribeLocalCommand(
                package, new InstallOptions { CustomInstallLocation = shared }, operation);
            Assert.True(outside?.PassesNoScope);
            Assert.Null(outside?.Scope);
            LocalCommandShape? inside = manager.OperationHelper.DescribeLocalCommand(
                package, new InstallOptions { CustomInstallLocation = Path.Join(profile, "tools") }, operation);
            Assert.False(inside?.PassesNoScope);
            Assert.Equal(PackageScope.User, inside?.Scope);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(PackageScope.Global)]
    [InlineData(PackageScope.Local)]
    public void NpmsGlobalPrefixIsAskedAboutAtEveryScopeForEveryVerb(string scope)
    {
        // The global prefix comes from npm's configuration and may be every user's folder,
        // elevated or not; without --global (no scope saved, or a local one) npm uses the project
        // around the profile.
        var manager = new Npm();
        var package = new PackageBuilder().WithManager(manager).WithId("left-pad").WithVersion("1.0.0").Build();
        var options = new InstallOptions { InstallationScope = scope };
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        bool shared = scope == PackageScope.Global || !NpmPkgOperationHelper.LocalProjectIsTheUsers(profile, profile);

        foreach (OperationType operation in new[] { OperationType.Install, OperationType.Update, OperationType.Uninstall })
        {
            LocalCommandShape? shape = manager.OperationHelper.DescribeLocalCommand(package, options, operation);
            Assert.Equal(shared, shape?.PassesNoScope);
            Assert.Equal(shared ? null : PackageScope.User, shape?.Scope);
        }
    }

    [Fact]
    public void ALocalNpmProjectInAParentOfTheProfileIsNotTheUsers()
    {
        string root = Path.Join(Path.GetTempPath(), "UniGetUI-npm-project-" + Guid.NewGuid().ToString("N"));
        string profile = Path.Join(root, "home");
        Directory.CreateDirectory(profile);
        try
        {
            File.WriteAllText(Path.Join(root, "package.json"), "{}");
            Assert.False(NpmPkgOperationHelper.LocalProjectIsTheUsers(profile, profile));
            // The nearest project wins: one in the profile itself is the user's.
            Directory.CreateDirectory(Path.Join(profile, "node_modules"));
            Assert.True(NpmPkgOperationHelper.LocalProjectIsTheUsers(profile, profile));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ADotNetGlobalToolsFolderOutsideTheProfileIsAskedAboutAtEveryScope()
    {
        var manager = new DotNet();
        var package = new PackageBuilder().WithManager(manager).WithId("dotnet-ef").WithVersion("8.0.0").Build();
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string shared = Path.Join(Path.GetPathRoot(profile), "UniGetUI-shared-dotnet-home");
        Func<string, string?> original = DotNetPkgOperationHelper.GetEnvironmentVariable;
        try
        {
            foreach ((string? home, bool isShared) in new[] { ((string?)null, false), (shared, true), (Path.Join(profile, "dotnet-home"), false) })
            {
                DotNetPkgOperationHelper.GetEnvironmentVariable = name => name == "DOTNET_CLI_HOME" ? home : null;
                LocalCommandShape? shape = manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Install);
                Assert.Equal(isShared, shape?.PassesNoScope);
                Assert.Equal(isShared ? null : PackageScope.User, shape?.Scope);
            }
            // A local tool does not use the global tools folder, but its manifest.
            DotNetPkgOperationHelper.GetEnvironmentVariable = name => name == "DOTNET_CLI_HOME" ? shared : null;
            DotNetPkgOperationHelper.LocalManifestCheck = (_, _) => true;
            var local = new InstallOptions { InstallationScope = PackageScope.Local };
            Assert.Equal(PackageScope.User, manager.OperationHelper.DescribeLocalCommand(package, local, OperationType.Install)?.Scope);
            DotNetPkgOperationHelper.LocalManifestCheck = (_, _) => false;
            foreach (OperationType operation in new[] { OperationType.Install, OperationType.Uninstall })
            {
                LocalCommandShape? shape = manager.OperationHelper.DescribeLocalCommand(package, local, operation);
                Assert.True(shape?.PassesNoScope);
                Assert.Null(shape?.Scope);
            }
        }
        finally
        {
            DotNetPkgOperationHelper.GetEnvironmentVariable = original;
            DotNetPkgOperationHelper.LocalManifestCheck = DotNetPkgOperationHelper.LocalManifestIsTheUsers;
        }
    }

    [Fact]
    public void AFolderReachedThroughALinkAboveItIsNotKnownToBeInside()
    {
        // A profile reached through a junction above it (C:\Profiles) may lead to a shared folder.
        string root = Path.Join(Path.GetTempPath(), "UniGetUI-linked-profile-" + Guid.NewGuid().ToString("N"));
        string target = Path.Join(root, "target");
        string link = Path.Join(root, "profiles");
        Directory.CreateDirectory(Path.Join(target, "home"));
        try
        {
            string direct = Path.Join(target, "home");
            Assert.True(LocalCommandShape.IsInFolder(Path.Join(direct, "tools"), direct));
            if (!TryCreateDirectoryLink(link, target))
                return;
            string profile = Path.Join(link, "home");
            Assert.False(LocalCommandShape.IsInFolder(Path.Join(profile, "tools"), profile));
            Assert.False(LocalCommandShape.IsInFolder(profile, profile));
        }
        finally
        {
            if (Directory.Exists(link))
                Directory.Delete(link);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void APathWithAParentComponentIsNotKnownToBeInside()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.True(LocalCommandShape.IsInFolder(Path.Join(profile, "link", "tools"), profile));
        Assert.False(LocalCommandShape.IsInFolder(Path.Join(profile, "link", "..", "tools"), profile));
        // Nor is a relative path, which the package manager resolves against its own folder.
        Assert.False(LocalCommandShape.IsInFolder("tools", Environment.CurrentDirectory));
        Assert.True(LocalCommandShape.IsInFolder(Path.Join(Environment.CurrentDirectory, "tools"), Environment.CurrentDirectory));
    }

    [Fact]
    public void ADotNetToolManifestInAParentOfTheProfileIsNotTheUsers()
    {
        string root = Path.Join(Path.GetTempPath(), "UniGetUI-dotnet-manifest-" + Guid.NewGuid().ToString("N"));
        string profile = Path.Join(root, "home");
        Directory.CreateDirectory(profile);
        try
        {
            Assert.True(DotNetPkgOperationHelper.LocalManifestIsTheUsers(profile, profile));
            File.WriteAllText(Path.Join(root, "dotnet-tools.json"), "{}");
            Assert.False(DotNetPkgOperationHelper.LocalManifestIsTheUsers(profile, profile));
            // A manifest in the profile that does not list the tool leaves dotnet looking further
            // up, at the shared one: only one marked as the root stops it.
            Directory.CreateDirectory(Path.Join(profile, ".config"));
            File.WriteAllText(Path.Join(profile, ".config", "dotnet-tools.json"), "{ \"version\": 1, \"tools\": {} }");
            Assert.False(DotNetPkgOperationHelper.LocalManifestIsTheUsers(profile, profile));
            File.WriteAllText(Path.Join(profile, ".config", "dotnet-tools.json"), "{ \"version\": 1, \"isRoot\": true, \"tools\": {} }");
            Assert.True(DotNetPkgOperationHelper.LocalManifestIsTheUsers(profile, profile));
            // A root manifest elsewhere does not stop it before one outside the profile.
            File.WriteAllText(Path.Join(profile, ".config", "dotnet-tools.json"), "{ \"isRoot\": false }");
            File.WriteAllText(Path.Join(root, "dotnet-tools.json"), "{ \"isRoot\": true }");
            Assert.False(DotNetPkgOperationHelper.LocalManifestIsTheUsers(profile, profile));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ADotNetToolManifestAnInstallWouldCreateThroughALinkIsNotTheUsers()
    {
        // With no manifest yet, an install creates one in the working folder; a .config folder
        // that is a junction to a shared one would put it there.
        string root = Path.Join(Path.GetTempPath(), "UniGetUI-dotnet-new-manifest-" + Guid.NewGuid().ToString("N"));
        string profile = Path.Join(root, "home");
        string shared = Path.Join(root, "shared");
        Directory.CreateDirectory(profile);
        Directory.CreateDirectory(shared);
        string config = Path.Join(profile, ".config");
        try
        {
            Assert.True(DotNetPkgOperationHelper.LocalManifestIsTheUsers(profile, profile));
            if (!TryCreateDirectoryLink(config, shared))
                return;
            Assert.False(DotNetPkgOperationHelper.LocalManifestIsTheUsers(profile, profile));
        }
        finally
        {
            if (Directory.Exists(config))
                Directory.Delete(config);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void BunsExecutableFolderAndActiveConfigFollowItsEnvironment()
    {
        string profile = Path.Join(Path.GetTempPath(), "home");
        string xdg = Path.Join(Path.GetTempPath(), "xdg");
        Assert.Equal(Path.Combine(profile, ".bun", "bin"), Bun.GetGlobalBinDirectory(profile, _ => null));
        Assert.Equal(Path.Combine("bun-root", "bin"), Bun.GetGlobalBinDirectory(profile, name => name == "BUN_INSTALL" ? "bun-root" : null));
        Assert.Equal("bin-dir", Bun.GetGlobalBinDirectory(profile, name => name is "BUN_INSTALL_BIN" ? "bin-dir" : name == "BUN_INSTALL" ? "bun-root" : null));

        Assert.Equal(Path.Join(profile, ".bunfig.toml"), BunPkgOperationHelper.ActiveGlobalConfigFile(profile, _ => null));
        Assert.Equal(Path.Join(xdg, ".bunfig.toml"), BunPkgOperationHelper.ActiveGlobalConfigFile(profile, name => name == "XDG_CONFIG_HOME" ? xdg : null));
        // A global package or executable folder its environment moves out of the profile is not the user's.
        string realProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string shared = Path.Join(Path.GetPathRoot(realProfile), "UniGetUI-shared-bun");
        Assert.True(BunPkgOperationHelper.GlobalDirIsTheUsers(realProfile, [], _ => null));
        Assert.False(BunPkgOperationHelper.GlobalDirIsTheUsers(realProfile, [], name => name == "BUN_INSTALL_BIN" ? shared : null));
        Assert.False(BunPkgOperationHelper.GlobalDirIsTheUsers(realProfile, [], name => name == "BUN_INSTALL_GLOBAL_DIR" ? shared : null));
        // A relative XDG_CONFIG_HOME is ignored.
        Assert.Equal(Path.Join(profile, ".bunfig.toml"), BunPkgOperationHelper.ActiveGlobalConfigFile(profile, name => name == "XDG_CONFIG_HOME" ? "relative" : null));
    }

    [Fact]
    public void ABunGlobalDirSetInBunfigIsReadBeforeTakingItForTheUsers()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!LocalCommandShape.IsInUserProfile(Bun.GetGlobalPackagesDirectory(profile))
            || !LocalCommandShape.IsInUserProfile(Bun.GetGlobalBinDirectory(profile)))
            return; // This machine's environment already moves them out of the profile.

        string folder = Path.Join(Path.GetTempPath(), "UniGetUI-bunfig-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string config = Path.Join(folder, ".bunfig.toml");
        string inProfile = Path.Join(profile, "bun-global").Replace(Path.DirectorySeparatorChar, '/');
        string shared = Path.Join(Path.GetPathRoot(profile), "shared", "bun").Replace(Path.DirectorySeparatorChar, '/');
        try
        {
            bool IsTheUsers(string content)
            {
                File.WriteAllText(config, content);
                return BunPkgOperationHelper.GlobalDirIsTheUsers(profile, [Path.Join(folder, "missing.toml"), config]);
            }

            Assert.True(IsTheUsers("[install]" + Environment.NewLine + "cache = true"));
            Assert.True(IsTheUsers("[install]" + Environment.NewLine + $"globalDir = \"{inProfile}\""));
            Assert.True(IsTheUsers("install.globalDir = '~/bun-global'"));
            Assert.False(IsTheUsers("[install]" + Environment.NewLine + $"globalDir = \"{shared}\""));
            Assert.False(IsTheUsers($"install = {{ globalDir = '{shared}' }}"));
            // A value that is not a full path, or not a string, is not known to be the user's.
            Assert.False(IsTheUsers("[install]" + Environment.NewLine + "globalDir = \"bun-global\""));
            Assert.False(IsTheUsers("[install]" + Environment.NewLine + "globalDir = 3"));
            // A quoted key, and the executable folder, count too.
            Assert.False(IsTheUsers("[install]" + Environment.NewLine + $"\"globalDir\" = '{shared}'"));
            Assert.True(IsTheUsers("[install]" + Environment.NewLine + $"'globalDir' = '{inProfile}'"));
            Assert.False(IsTheUsers("[install]" + Environment.NewLine + $"globalBinDir = '{shared}'"));
            // A mention this does not read leaves the folder unknown.
            Assert.False(IsTheUsers("[install]" + Environment.NewLine + $"\"global\\u0044ir\" = '{shared}' # globalDir"));
            Assert.False(IsTheUsers("[install.\"globalDir\"]" + Environment.NewLine + "path = 1"));
            Assert.False(IsTheUsers("[\"globalDir\"]" + Environment.NewLine + "path = 1"));
            // A mention in a comment or a value sets nothing, but a setting after one still counts.
            Assert.True(IsTheUsers("# globalDir controls the install location" + Environment.NewLine + "cache = true"));
            Assert.True(IsTheUsers("[install]" + Environment.NewLine + $"note = \"globalDir = '{shared}'\""));
            Assert.True(IsTheUsers("[install]" + Environment.NewLine + "paths = ['globalDir', \"globalBinDir\"]"));
            Assert.False(IsTheUsers("# globalDir" + Environment.NewLine + "[install]" + Environment.NewLine + $"globalDir = '{shared}' # globalDir"));
            // A key spelled with a Unicode escape, mentioned nowhere else.
            Assert.False(IsTheUsers("[install]" + Environment.NewLine + $"\"global\\u0044ir\" = '{shared}'"));
            // A parent folder spelled with Unicode escapes in a value.
            Assert.False(IsTheUsers("[install]" + Environment.NewLine + $"globalDir = \"{inProfile}/\\u002e\\u002e/\\u002e\\u002e/shared\""));
            // Other escapes are decoded: an escaped backslash is a separator on Windows, an unknown
            // escape unreadable. Elsewhere a backslash is no separator, and DecodeBasicString covers it.
            if (OperatingSystem.IsWindows())
                Assert.True(IsTheUsers("[install]" + Environment.NewLine + $"globalDir = \"{inProfile.Replace("/", "\\\\")}\""));
            Assert.False(IsTheUsers("[install]" + Environment.NewLine + $"globalDir = \"{inProfile}\\q\""));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void UnicodeEscapesAreFoundInBasicStringsOnly()
    {
        Assert.True(BunPkgOperationHelper.HasUnicodeEscape("key = \"\\u0041\""));
        Assert.True(BunPkgOperationHelper.HasUnicodeEscape("\"\\U00000041\" = 1"));
        Assert.True(BunPkgOperationHelper.HasUnicodeEscape("key = \"\"\"\nline \\u0041\n\"\"\""));
        // A multi-line string may end in one or two quotes of its own: they open nothing.
        Assert.True(BunPkgOperationHelper.HasUnicodeEscape("note = '''foo''''\n\"global\\u0044ir\" = 1 # it's read"));
        Assert.True(BunPkgOperationHelper.HasUnicodeEscape("note = '''foo'''''\n\"global\\u0044ir\" = 1 # it's read"));
        Assert.False(BunPkgOperationHelper.HasUnicodeEscape("note = \"\"\"foo\"\"\"\"\n# \\u0041"));
        // A string left open cannot be read past.
        Assert.True(BunPkgOperationHelper.HasUnicodeEscape("key = \"open"));
        // Literal strings and comments hold no escapes, and an escaped backslash is not one.
        Assert.False(BunPkgOperationHelper.HasUnicodeEscape("key = 'C:\\Users\\me'"));
        // Nor does a quote in a comment.
        Assert.False(BunPkgOperationHelper.HasUnicodeEscape("# don't" + "\n" + "key = 1"));
        // A double quote in a literal string opens nothing.
        Assert.False(BunPkgOperationHelper.HasUnicodeEscape("key = '\"\\u0041\"'"));
        Assert.True(BunPkgOperationHelper.HasUnicodeEscape("key = 'open"));
        Assert.False(BunPkgOperationHelper.HasUnicodeEscape("key = '''C:\\Users'''"));
        Assert.False(BunPkgOperationHelper.HasUnicodeEscape("# \\u0041" + "\n" + "key = 1"));
        Assert.False(BunPkgOperationHelper.HasUnicodeEscape("key = \"C:\\\\Users\""));
        Assert.False(BunPkgOperationHelper.HasUnicodeEscape("key = \"a\\\"b\" # \\u0041"));

        Assert.Equal("C:\\Users\tme\"", BunPkgOperationHelper.DecodeBasicString("C:\\\\Users\\tme\\\""));
        Assert.Null(BunPkgOperationHelper.DecodeBasicString("trailing\\"));
    }

    [Fact]
    public void ALocalBunPackageIsTheUsers()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!BunPkgOperationHelper.LocalProjectIsTheUsers(profile, profile))
            return; // This machine's profile is in, or holds, a project that is not the user's.
        var manager = new Bun();
        var package = new PackageBuilder().WithManager(manager).WithId("left-pad").WithVersion("1.0.0").Build();
        var options = new InstallOptions { InstallationScope = PackageScope.Local };

        foreach (OperationType operation in new[] { OperationType.Install, OperationType.Update, OperationType.Uninstall })
        {
            LocalCommandShape? shape = manager.OperationHelper.DescribeLocalCommand(package, options, operation);
            Assert.Equal(PackageScope.User, shape?.Scope);
            Assert.False(shape?.PassesNoScope);
        }
    }

    [Fact]
    public void ANodeProjectWhoseNodeModulesLinksOutOfTheProfileIsNotTheUsers()
    {
        string root = Path.Join(Path.GetTempPath(), "UniGetUI-node-modules-" + Guid.NewGuid().ToString("N"));
        string profile = Path.Join(root, "home");
        string shared = Path.Join(root, "shared");
        Directory.CreateDirectory(profile);
        Directory.CreateDirectory(shared);
        try
        {
            File.WriteAllText(Path.Join(profile, "package.json"), "{}");
            Assert.True(NpmPkgOperationHelper.LocalProjectIsTheUsers(profile, profile));
            Assert.True(BunPkgOperationHelper.LocalProjectIsTheUsers(profile, profile));
            // Bun's global package folder holds packages in its node_modules too.
            Func<string, string?> globalDirInProfile = name => name == "BUN_INSTALL_GLOBAL_DIR" ? profile : null;
            Assert.True(BunPkgOperationHelper.GlobalDirIsTheUsers(profile, [], globalDirInProfile));
            string config = Path.Join(root, ".bunfig.toml");
            File.WriteAllText(config, $"[install]\nglobalDir = '{profile.Replace('\\', '/')}'");
            Assert.True(BunPkgOperationHelper.GlobalDirIsTheUsers(profile, [config], _ => null));

            if (!TryCreateDirectoryLink(Path.Join(profile, "node_modules"), shared))
                return;
            Assert.False(NpmPkgOperationHelper.LocalProjectIsTheUsers(profile, profile));
            Assert.False(BunPkgOperationHelper.LocalProjectIsTheUsers(profile, profile));
            Assert.False(BunPkgOperationHelper.GlobalDirIsTheUsers(profile, [], globalDirInProfile));
            Assert.False(BunPkgOperationHelper.GlobalDirIsTheUsers(profile, [config], _ => null));
        }
        finally
        {
            string link = Path.Join(profile, "node_modules");
            if (Directory.Exists(link))
                Directory.Delete(link);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ANodeProjectInsideAWorkspaceOutsideTheProfileIsNotTheUsers()
    {
        // npm and Bun write the workspace root's lockfile and package store, not the member's.
        string root = Path.Join(Path.GetTempPath(), "UniGetUI-node-workspace-" + Guid.NewGuid().ToString("N"));
        string profile = Path.Join(root, "home");
        Directory.CreateDirectory(profile);
        try
        {
            File.WriteAllText(Path.Join(profile, "package.json"), "{}");
            File.WriteAllText(Path.Join(root, "package.json"), "{ \"name\": \"shared\" }");
            Assert.True(NpmPkgOperationHelper.LocalProjectIsTheUsers(profile, profile));
            Assert.True(BunPkgOperationHelper.LocalProjectIsTheUsers(profile, profile));

            File.WriteAllText(Path.Join(root, "package.json"), "{ \"workspaces\": [\"home\"] }");
            Assert.False(NpmPkgOperationHelper.LocalProjectIsTheUsers(profile, profile));
            Assert.False(BunPkgOperationHelper.LocalProjectIsTheUsers(profile, profile));
            // The property name may be escaped, and a manifest that cannot be read may declare one.
            File.WriteAllText(Path.Join(root, "package.json"), "{ \"work\\u0073paces\": [\"home\"] }");
            Assert.False(NpmPkgOperationHelper.LocalProjectIsTheUsers(profile, profile));
            File.WriteAllText(Path.Join(root, "package.json"), "{ \"name\": ");
            Assert.False(NpmPkgOperationHelper.LocalProjectIsTheUsers(profile, profile));
            Assert.False(BunPkgOperationHelper.LocalProjectIsTheUsers(profile, profile));

            // A workspace root inside the profile is the user's.
            string member = Path.Join(profile, "app");
            Directory.CreateDirectory(member);
            File.WriteAllText(Path.Join(member, "package.json"), "{}");
            File.WriteAllText(Path.Join(root, "package.json"), "{}");
            File.WriteAllText(Path.Join(profile, "package.json"), "{ \"workspaces\": [\"app\"] }");
            Assert.True(NpmPkgOperationHelper.LocalProjectIsTheUsers(member, profile));
            Assert.True(BunPkgOperationHelper.LocalProjectIsTheUsers(member, profile));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void BunTakesTheNearestPackageJsonAsItsProject()
    {
        // A node_modules folder alone does not make a Bun project, as it does an npm one.
        string root = Path.Join(Path.GetTempPath(), "UniGetUI-bun-project-" + Guid.NewGuid().ToString("N"));
        string profile = Path.Join(root, "home");
        Directory.CreateDirectory(Path.Join(profile, "node_modules"));
        try
        {
            File.WriteAllText(Path.Join(root, "package.json"), "{}");
            Assert.False(BunPkgOperationHelper.LocalProjectIsTheUsers(profile, profile));
            Assert.True(NpmPkgOperationHelper.LocalProjectIsTheUsers(profile, profile));

            // Such a project is asked about at every scope.
            var manager = new Bun();
            var package = new PackageBuilder().WithManager(manager).WithId("left-pad").WithVersion("1.0.0").Build();
            LocalCommandShape shape = ((BunPkgOperationHelper)manager.OperationHelper).DescribeLocalCommand(
                package, new InstallOptions { InstallationScope = PackageScope.Local }, OperationType.Install, profile);
            Assert.True(shape.PassesNoScope);
            Assert.Null(shape.Scope);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ACargoRootWithAParentComponentIsNotTheUsers()
    {
        // Normalized, profile/x/../tools looks like the user's; Cargo is given the path as it is
        // configured, and follows x if it is a link.
        var manager = new Cargo();
        var package = new PackageBuilder().WithManager(manager).WithId("ripgrep").WithVersion("14.0.0").Build();
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        LocalCommandShape? throughParent = manager.OperationHelper.DescribeLocalCommand(
            package, new InstallOptions { CustomInstallLocation = Path.Join(profile, "x", "..", "cargo-tools") }, OperationType.Install);
        Assert.True(throughParent?.PassesNoScope);
        Assert.Null(throughParent?.Scope);

        LocalCommandShape? direct = manager.OperationHelper.DescribeLocalCommand(
            package, new InstallOptions { CustomInstallLocation = Path.Join(profile, "cargo-tools") }, OperationType.Install);
        Assert.Equal(PackageScope.User, direct?.Scope);

        var (resolved, configured) = CargoConfiguration.ResolveRoot(Path.Join("x", "..", "tools"));
        Assert.Equal(Path.Join(profile, "tools"), resolved);
        Assert.Equal(Path.Join(profile, "x", "..", "tools"), configured);
    }

    [Fact]
    public void ACargoRootWhoseBinFolderLinksOutIsNotTheUsers()
    {
        // Cargo puts the executables in the root's bin folder, which may link to a shared one.
        string root = Path.Join(Path.GetTempPath(), "UniGetUI-cargo-bin-" + Guid.NewGuid().ToString("N"));
        string profile = Path.Join(root, "home");
        string cargoRoot = Path.Join(profile, "cargo-tools");
        string shared = Path.Join(root, "shared");
        Directory.CreateDirectory(cargoRoot);
        Directory.CreateDirectory(shared);
        string bin = Path.Join(cargoRoot, "bin");
        try
        {
            var options = new InstallOptions { CustomInstallLocation = cargoRoot };
            Assert.True(CargoPkgOperationHelper.RootIsTheUsers(options, profile));
            if (!TryCreateDirectoryLink(bin, shared))
                return;
            Assert.False(CargoPkgOperationHelper.RootIsTheUsers(options, profile));
        }
        finally
        {
            if (Directory.Exists(bin))
                Directory.Delete(bin);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AVcpkgRootIsTheUsersOnlyInsideTheProfileAndWithoutALinkedInstalledFolder()
    {
        string root = Path.Join(Path.GetTempPath(), "UniGetUI-vcpkg-root-" + Guid.NewGuid().ToString("N"));
        string profile = Path.Join(root, "home");
        string vcpkgRoot = Path.Join(profile, "vcpkg");
        string shared = Path.Join(root, "shared");
        Directory.CreateDirectory(vcpkgRoot);
        Directory.CreateDirectory(shared);
        string installed = Path.Join(vcpkgRoot, "installed");
        try
        {
            Assert.True(VcpkgPkgOperationHelper.RootIsTheUsers(vcpkgRoot, profile));
            // C:\vcpkg, say: every user's.
            Assert.False(VcpkgPkgOperationHelper.RootIsTheUsers(shared, profile));
            Assert.False(VcpkgPkgOperationHelper.RootIsTheUsers("", profile));
            if (!TryCreateDirectoryLink(installed, shared))
                return;
            Assert.False(VcpkgPkgOperationHelper.RootIsTheUsers(vcpkgRoot, profile));
        }
        finally
        {
            if (Directory.Exists(installed))
                Directory.Delete(installed);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void VcpkgDescribesItsRootsScope()
    {
        var original = VcpkgPkgOperationHelper.FindRoot;
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var manager = new Vcpkg();
        var package = new PackageBuilder().WithManager(manager).WithId("zlib:x64-windows").Build();
        try
        {
            VcpkgPkgOperationHelper.FindRoot = () => Tuple.Create(true, Path.Join(Path.GetPathRoot(profile), "UniGetUI-shared-vcpkg"));
            LocalCommandShape? shared = manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Install);
            Assert.True(shared?.PassesNoScope);
            Assert.Null(shared?.Scope);

            VcpkgPkgOperationHelper.FindRoot = () => Tuple.Create(true, Path.Join(profile, "UniGetUI-test-vcpkg"));
            LocalCommandShape? users = manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Update);
            Assert.False(users?.PassesNoScope);
            Assert.Equal(PackageScope.User, users?.Scope);

            // A root that is not found is not known to be the user's.
            VcpkgPkgOperationHelper.FindRoot = () => Tuple.Create(false, "");
            Assert.True(manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Uninstall)?.PassesNoScope);
        }
        finally
        {
            VcpkgPkgOperationHelper.FindRoot = original;
        }
    }

#if WINDOWS
    [Fact]
    public void PowerShell7DropsTheScopeArgumentsAHistoryRevertOverrides()
    {
        var helper = new PowerShell7().OperationHelper;
        Assert.Equal(["-Force", "-Verbose"],
            helper.WithoutScopeArguments(["-Force", "-Scope", "AllUsers", "-Verbose"]));
        Assert.Equal(["-Force"], helper.WithoutScopeArguments(["-Sc:CurrentUser", "-Force"]));
        // Other managers read no scope from their custom arguments.
        Assert.Equal(["--scope", "machine"], new PowerShell().OperationHelper.WithoutScopeArguments(["--scope", "machine"]));
    }
#endif

    [Fact]
    public void AFolderReachedThroughALinkIsNotKnownToBeInside()
    {
        string root = Path.Join(Path.GetTempPath(), "UniGetUI-link-test-" + Guid.NewGuid().ToString("N"));
        string inside = Path.Join(root, "profile");
        string shared = Path.Join(root, "shared");
        string link = Path.Join(inside, "linked");
        Directory.CreateDirectory(inside);
        Directory.CreateDirectory(shared);
        try
        {
            if (!TryCreateDirectoryLink(link, shared))
                return;

            Assert.True(LocalCommandShape.IsInFolder(Path.Join(inside, "tools", "bin"), inside));
            Assert.False(LocalCommandShape.IsInFolder(link, inside));
            Assert.False(LocalCommandShape.IsInFolder(Path.Join(link, "bin"), inside));
            // The folder itself may be the link.
            Assert.False(LocalCommandShape.IsInFolder(Path.Join(link, "bin"), link));
        }
        finally
        {
            if (Directory.Exists(link) || File.Exists(link))
                Directory.Delete(link);
            Directory.Delete(root, recursive: true);
        }
    }

    // A symbolic link needs a privilege on Windows that a junction does not.
    private static bool TryCreateDirectoryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!OperatingSystem.IsWindows())
                return false;
        }

        var startInfo = new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        foreach (string argument in new[] { "/c", "mklink", "/J", link, target })
            startInfo.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(startInfo)!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0;
    }

#if WINDOWS
    [Theory]
    [InlineData(OperationType.Install)]
    [InlineData(OperationType.Update)]
    [InlineData(OperationType.Uninstall)]
    public void ChocolateyIsAskedAboutAtMachineScopeForEveryVerb(OperationType operation)
    {
        // Saved options carry no scope, and choco installs for every user.
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).WithId("git").WithVersion("2.0.0").WithNewVersion("2.1.0").Build();

        Assert.Equal(PackageScope.Machine, manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), operation)?.Scope);
    }
#endif

    [Fact]
    public void OnlyAFolderInTheUsersProfileIsTheirs()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        Assert.True(LocalCommandShape.IsInUserProfile(profile));
        Assert.True(LocalCommandShape.IsInUserProfile(Path.Join(profile, "tools", "bin")));
        Assert.False(LocalCommandShape.IsInUserProfile(profile + "-other"));
        Assert.False(LocalCommandShape.IsInUserProfile(Path.Join(Path.GetPathRoot(profile), "shared")));
        Assert.False(LocalCommandShape.IsInUserProfile(""));
    }

    [Fact]
    public void NpmAndBunPinTheListedVersions()
    {
        foreach (var manager in new UniGetUI.PackageEngine.ManagerClasses.Manager.PackageManager[] { new Npm(), new Bun() })
        {
            var package = new PackageBuilder().WithManager(manager).WithId("left-pad")
                .WithVersion("1.0.0").WithNewVersion("1.3.0").Build();

            Assert.Equal("1.3.0", manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Update)?.Version);
            Assert.Equal("1.0.0", manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Install)?.Version);
            Assert.Equal("1.2.0", manager.OperationHelper.DescribeLocalCommand(
                package, new InstallOptions { Version = "1.2.0" }, OperationType.Install)?.Version);
        }
    }

    [Fact]
    public void AnNpmAliasUninstallSelectsItsLocalName()
    {
        var manager = new Npm();
        var package = new PackageBuilder().WithManager(manager).WithId("eslint-v9:eslint@9.0.0").Build();

        Assert.Equal("eslint-v9",
            manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Uninstall)?.PackageId);
    }

    [Theory]
    [InlineData("")]
    [InlineData(PackageScope.Global)]
    [InlineData(PackageScope.Local)]
    public void BunDescribesEveryVerbAtUserScope(string scope)
    {
        // With or without --global it installs for the current user: a Deny rule on user scope
        // is asked about, whatever is saved. (npm's global prefix is asked about at every scope.)
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (scope == PackageScope.Global && !BunPkgOperationHelper.GlobalDirIsTheUsers(
                profile, [BunPkgOperationHelper.ActiveGlobalConfigFile(profile, Environment.GetEnvironmentVariable)]))
            return; // This machine's Bun configuration already moves its folders out of the profile.
        if (scope == PackageScope.Local && !BunPkgOperationHelper.LocalProjectIsTheUsers(profile, profile))
            return; // This machine's profile is in, or holds, a project that is not the user's.
        var manager = new Bun();
        var package = new PackageBuilder().WithManager(manager).WithId("left-pad").WithVersion("").Build();
        var options = new InstallOptions { InstallationScope = scope };
        foreach (OperationType operation in new[] { OperationType.Install, OperationType.Update, OperationType.Uninstall })
            Assert.Equal(PackageScope.User, manager.OperationHelper.DescribeLocalCommand(package, options, operation)?.Scope);
    }

    [Fact]
    public void DotNetToolInstallsMayUseEveryConfiguredFeed()
    {
        var manager = new DotNet();
        var package = new PackageBuilder().WithManager(manager).WithId("dotnet-ef").Build();
        LocalCommandSource[] feeds = [new("internal", "https://feeds.example.test/v3/index.json")];
        var original = DotNetPkgOperationHelper.ListSources;
        DotNetPkgOperationHelper.ListSources = (_, _) => feeds;
        try
        {
            Assert.Equal(feeds, manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Install)?.AnySourceOf?.Invoke(CancellationToken.None));
            Assert.Equal(feeds, manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Update)?.AnySourceOf?.Invoke(CancellationToken.None));
            Assert.Null(manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Uninstall)?.AnySourceOf);
        }
        finally
        {
            DotNetPkgOperationHelper.ListSources = original;
        }
    }

    [Theory]
    [InlineData("", "", true)]
    [InlineData(PackageScope.Local, "", false)]
    [InlineData("", "C:\\tools", false)]
    public void DotNetToolDescribesTheScopeItsCommandPassesForEveryVerb(string scope, string toolPath, bool global)
    {
        // A tool path outside the user's profile may be every user's: it is asked about at every
        // scope. --global installs into the user's profile, as a local tool does: every verb is
        // asked about at user scope, not left with none.
        bool shared = toolPath.Length > 0 && !LocalCommandShape.IsInUserProfile(toolPath);
        string? described = shared ? null : PackageScope.User;
        var manager = new DotNet();
        var package = new PackageBuilder().WithManager(manager).WithId("dotnet-ef").Build();
        var options = new InstallOptions { InstallationScope = scope, CustomInstallLocation = toolPath };
        var original = DotNetPkgOperationHelper.ListSources;
        DotNetPkgOperationHelper.ListSources = (_, _) => [];
        try
        {
            foreach (OperationType operation in new[] { OperationType.Install, OperationType.Update, OperationType.Uninstall })
            {
                Assert.Equal(global, manager.OperationHelper.GetParameters(package, options, operation).Contains("--global"));
                LocalCommandShape? shape = manager.OperationHelper.DescribeLocalCommand(package, options, operation);
                Assert.Equal(described, shape?.Scope);
                Assert.Equal(shared, shape?.PassesNoScope);
            }
        }
        finally
        {
            DotNetPkgOperationHelper.ListSources = original;
        }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("x64", false)]
    [InlineData("arm32", false)]
    public void DotNetToolLeavesTheArchitectureToDotnetWhenItPassesNoArch(string architecture, bool passesNone)
    {
        var manager = new DotNet();
        var package = new PackageBuilder().WithManager(manager).WithId("dotnet-ef").Build();
        var options = new InstallOptions { Architecture = architecture };

        Assert.Equal(passesNone, manager.OperationHelper.DescribeLocalCommand(package, options, OperationType.Update)!.PassesNoArchitecture);
        Assert.Equal(passesNone, !manager.OperationHelper.GetParameters(package, options, OperationType.Update).Contains("--arch"));
    }

#if WINDOWS
    [Theory]
    [InlineData("", true)]
    [InlineData("x64", true)]
    [InlineData("x86", false)]
    public void ChocolateyLeavesTheInstallerToChocoWithoutForceX86(string architecture, bool passesNone)
    {
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).WithId("git").Build();
        var options = new InstallOptions { Architecture = architecture };

        var shape = manager.OperationHelper.DescribeLocalCommand(package, options, OperationType.Install)!;

        Assert.Equal(passesNone, shape.PassesNoArchitecture);
        Assert.Equal(["x86", "x64"], shape.ArchitecturesItMayPick!);
    }
#endif

    [Fact]
    public void DotNetFeedsThatCannotBeReadAreNotReplacedByNuGetOrg()
    {
        // No dotnet executable: the configuration falls back to nuget.org alone, which the
        // policy must not be asked about as if it were every feed.
        var manager = new DotNet();

        Assert.Throws<InvalidOperationException>(() =>
            Assert.IsType<DotNetSourceHelper>(manager.SourcesHelper).ListConfiguredSources());
    }

    [Fact]
    public void DotNetFeedsAreAskedAboutUnderTheirConfiguredKeyAndTheShownName()
    {
        var manager = new DotNet();
        IManagerSource nugetOrg = manager.Properties.DefaultSource;

        var sources = DotNetSourceHelper.PolicySources(
            [new NuGetConfiguredSource("nuget", nugetOrg.Url)],
            [nugetOrg]);

        Assert.Contains(sources, source => source.Name == "nuget");
        Assert.Contains(sources, source => source.Name == nugetOrg.Name);
    }

    [Fact]
    public void PipAddsBreakSystemPackagesAfterItsRetry()
    {
        var manager = new Pip();
        var package = new PackageBuilder().WithManager(manager).WithId("black").Build();
        var user = new InstallOptions { InstallationScope = PackageScope.User };
        Assert.Null(manager.OperationHelper.DescribeLocalCommand(package, user, OperationType.Install));

        package.OverridenOptions.Pip_BreakSystemPackages = true;

        Assert.Contains("--break-system-packages",
            manager.OperationHelper.DescribeLocalCommand(package, user, OperationType.Install)!.AddedArguments);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData(PackageScope.Machine, true)]
    [InlineData(PackageScope.User, false)]
    public void PipInstallsWithoutUserLeaveTheScopeToPip(string scope, bool passesNoScope)
    {
        // Without --user, pip falls back to the user site when the system one is not writable.
        var manager = new Pip();
        var package = new PackageBuilder().WithManager(manager).WithId("black").Build();
        var options = new InstallOptions { InstallationScope = scope };

        foreach (OperationType operation in new[] { OperationType.Install, OperationType.Update })
            Assert.Equal(passesNoScope, manager.OperationHelper.DescribeLocalCommand(package, options, operation)?.PassesNoScope ?? false);
    }

    [Fact]
    public void PipUninstallPassesNoScope()
    {
        // pip uninstall takes no --user, whatever scope the package was saved with.
        var manager = new Pip();
        var package = new PackageBuilder().WithManager(manager).WithId("black")
            .WithOptions(new OverridenInstallationOptions(scope: PackageScope.User)).Build();

        var shape = manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Uninstall);
        Assert.True(shape?.PassesNoScope);
        Assert.Empty(shape!.AddedArguments);

        package.OverridenOptions.Pip_BreakSystemPackages = true;
        Assert.Contains("--break-system-packages",
            manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Uninstall)!.AddedArguments);
    }

#if WINDOWS
    [Theory]
    [InlineData("", "", true, true)]
    [InlineData(PackageScope.Machine, "", false, true)]
    [InlineData("", "x64", true, false)]
    [InlineData(PackageScope.User, "arm64", false, false)]
    public void WinGetLeavesWhatItIsNotGivenToTheInstallerItPicks(string scope, string architecture, bool noScope, bool noArchitecture)
    {
        var manager = new UniGetUI.PackageEngine.Managers.WingetManager.WinGet();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.App").Build();
        var options = new InstallOptions { InstallationScope = scope, Architecture = architecture };

        var shape = manager.OperationHelper.DescribeLocalCommand(package, options, OperationType.Install);

        Assert.Equal(noScope, shape?.PassesNoScope ?? false);
        Assert.Equal(noArchitecture, shape?.PassesNoArchitecture ?? false);
        if (noArchitecture)
            Assert.Contains("neutral", shape!.ArchitecturesItMayPick!);
        // An uninstall passes no architecture whatever is saved: none applies to it.
        Assert.False(manager.OperationHelper.DescribeLocalCommand(package, options, OperationType.Uninstall)?.PassesNoArchitecture ?? false);
    }

#if WINDOWS
    [Theory]
    [InlineData("", OperationType.Install, true)]
    [InlineData("x64", OperationType.Install, false)]
    [InlineData("", OperationType.Update, true)]
    [InlineData("x64", OperationType.Update, true)]
    [InlineData("x64", OperationType.Uninstall, false)]
    public void ScoopLeavesTheArchitectureToScoopWhenItPassesNoArch(string architecture, OperationType operation, bool passesNone)
    {
        // Without --arch Scoop installs the build it picks for the machine, which an x64 Deny
        // rule must be asked about; updates pass no architecture whatever is saved.
        var manager = new Scoop();
        var package = new PackageBuilder().WithManager(manager).WithId("7zip").Build();
        var options = new InstallOptions { Architecture = architecture };

        LocalCommandShape? shape = manager.OperationHelper.DescribeLocalCommand(package, options, operation);

        Assert.Equal(passesNone, shape!.PassesNoArchitecture);
        Assert.Equal(architecture.Length > 0 && operation is OperationType.Install,
            manager.OperationHelper.GetParameters(package, options, operation).Contains("--arch"));
    }

    [Theory]
    [InlineData("", PackageScope.User)]
    [InlineData(PackageScope.Global, PackageScope.Machine)]
    public void ScoopDescribesTheScopeItsCommandPasses(string scope, string described)
    {
        var original = ScoopPkgOperationHelper.FindUserRoot;
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        ScoopPkgOperationHelper.FindUserRoot = _ => Path.Join(profile, "UniGetUI-test-scoop");
        try
        {
            var manager = new Scoop();
            var package = new PackageBuilder().WithManager(manager).WithId("7zip").Build();
            var options = new InstallOptions { InstallationScope = scope };

            Assert.Equal(described, manager.OperationHelper.DescribeLocalCommand(package, options, OperationType.Install)?.Scope);
        }
        finally
        {
            ScoopPkgOperationHelper.FindUserRoot = original;
        }
    }

    [Fact]
    public void AScoopUserRootOutsideTheProfileIsAskedAboutAtEveryScope()
    {
        // SCOOP or root_path may name a folder every user shares; one that cannot be told is no better.
        var original = ScoopPkgOperationHelper.FindUserRoot;
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var manager = new Scoop();
        var package = new PackageBuilder().WithManager(manager).WithId("7zip").Build();
        try
        {
            foreach (string? root in new[] { Path.Join(Path.GetPathRoot(profile), "UniGetUI-shared-scoop"), null })
            {
                ScoopPkgOperationHelper.FindUserRoot = _ => root;
                LocalCommandShape? shape = manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Update);
                Assert.Null(shape?.Scope);
                Assert.True(shape?.PassesNoScope);
            }

            // --global names the machine scope whatever the user root.
            LocalCommandShape? global = manager.OperationHelper.DescribeLocalCommand(
                package, new InstallOptions { InstallationScope = PackageScope.Global }, OperationType.Install);
            Assert.Equal(PackageScope.Machine, global?.Scope);
            Assert.False(global?.PassesNoScope);
        }
        finally
        {
            ScoopPkgOperationHelper.FindUserRoot = original;
        }
    }

    [Theory]
    [InlineData("apps")]
    [InlineData("shims")]
    [InlineData("persist")]
    public void AScoopUserRootWhoseFoldersLinkOutIsNotTheUsers(string folder)
    {
        string root = Path.Join(Path.GetTempPath(), "UniGetUI-scoop-root-" + Guid.NewGuid().ToString("N"));
        string profile = Path.Join(root, "home");
        string scoopRoot = Path.Join(profile, "scoop");
        string shared = Path.Join(root, "shared");
        Directory.CreateDirectory(scoopRoot);
        Directory.CreateDirectory(shared);
        string linked = Path.Join(scoopRoot, folder);
        try
        {
            Assert.True(ScoopPkgOperationHelper.UserRootIsTheUsers(scoopRoot, profile));
            Assert.False(ScoopPkgOperationHelper.UserRootIsTheUsers(shared, profile));
            if (!TryCreateDirectoryLink(linked, shared))
                return;
            Assert.False(ScoopPkgOperationHelper.UserRootIsTheUsers(scoopRoot, profile));
        }
        finally
        {
            if (Directory.Exists(linked))
                Directory.Delete(linked);
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AScoopUninstallRemovingDataAddsPurge(bool removeData)
    {
        // --purge is added by the helper, not carried by the options the Agent request has.
        var manager = new Scoop();
        var package = new PackageBuilder().WithManager(manager).WithId("7zip").Build();
        var options = new InstallOptions { RemoveDataOnUninstall = removeData };

        LocalCommandShape? shape = manager.OperationHelper.DescribeLocalCommand(package, options, OperationType.Uninstall);

        Assert.Equal(removeData ? ["--purge"] : [], shape!.AddedArguments);
        Assert.Equal(removeData, manager.OperationHelper.GetParameters(package, options, OperationType.Uninstall).Contains("--purge"));
        Assert.Empty(manager.OperationHelper.DescribeLocalCommand(package, options, OperationType.Update)!.AddedArguments);
    }

    [Theory]
    [InlineData("-AllVersions")]
    [InlineData("-RequiredVersion:1.0.0")]
    [InlineData("-requiredversion")]
    [InlineData("-AllV")]
    [InlineData("-RequiredV:1.0.0")]
    [InlineData("-MinimumVer")]
    public void PowerShellUninstallKeepsAVersionSelectorTheUserGave(string selector)
    {
        // Uninstall-Module refuses -RequiredVersion beside -AllVersions or a second one.
        var manager = new PowerShell();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Module").WithVersion("1.2.0").Build();
        var options = new InstallOptions { CustomParameters_Uninstall = [selector] };

        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Uninstall).ToList();

        Assert.DoesNotContain("1.2.0", parameters);
        Assert.Null(manager.OperationHelper.DescribeLocalCommand(package, options, OperationType.Uninstall)?.Version);
    }
#endif

    [Theory]
    [InlineData(OperationType.Install, false, PackageScope.Machine)]
    [InlineData(OperationType.Update, true, PackageScope.Machine)]
    [InlineData(OperationType.Update, false, PackageScope.User)]
    [InlineData(OperationType.Uninstall, false, PackageScope.User)]
    public void PowerShellOperatesAtTheScopeItsCommandPasses(OperationType operation, bool throughInstall, string operated)
    {
        // Install-Module passes the scope the options name before the one the copy was found in;
        // Update-Module and Uninstall-Module pass none and act on the copy where it is.
        var manager = new PowerShell();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Module").WithVersion("1.2.0").Build();
        package.OverridenOptions.Scope = PackageScope.User;
        var options = new InstallOptions { InstallationScope = PackageScope.Global, SkipHashCheck = throughInstall };

        Assert.Equal(operated, manager.OperationHelper.OperatedScope(package, options, operation));
    }

    [Fact]
    public void PowerShellUninstallNamesTheListedVersion()
    {
        // Without it, Uninstall-Module removes the newest copy: after an update that keeps the old
        // copy side by side, the version just installed.
        var manager = new PowerShell();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Module").WithVersion("1.2.0").Build();

        var parameters = manager.OperationHelper.GetParameters(package, new InstallOptions(), OperationType.Uninstall).ToList();

        int index = parameters.IndexOf("-RequiredVersion");
        Assert.True(index >= 0);
        Assert.Equal("1.2.0", parameters[index + 1]);
        Assert.Equal("1.2.0", manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Uninstall)?.Version);
    }

    [Theory]
    [InlineData("3.0.0-beta10", true)]
    [InlineData("3.0.0-beta-1", true)]
    [InlineData("3.0.0", false)]
    public void PowerShellUninstallOfAPreReleaseAllowsIt(string version, bool allowsPrerelease)
    {
        var manager = new PowerShell();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Module").WithVersion(version).Build();

        var parameters = manager.OperationHelper.GetParameters(package, new InstallOptions(), OperationType.Uninstall).ToList();

        Assert.Equal(allowsPrerelease, parameters.Contains("-AllowPrerelease"));
        // The copy is named by its version, so that the newest one is not removed instead.
        int index = parameters.IndexOf("-RequiredVersion");
        Assert.True(index >= 0);
        Assert.Equal(version, parameters[index + 1]);
    }

    [Theory]
    [InlineData("-AllowPrerelease")]
    [InlineData("-allowp")]
    [InlineData("-Allo")]
    public void PowerShellUninstallDoesNotRepeatAPreReleaseSwitchTheUserGave(string given)
    {
        // Uninstall-Module refuses -AllowPrerelease bound twice.
        var manager = new PowerShell();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Module").WithVersion("3.0.0-beta10").Build();
        var options = new InstallOptions { CustomParameters_Uninstall = [given] };

        var parameters = manager.OperationHelper.GetParameters(package, options, OperationType.Uninstall).ToList();

        Assert.Equal(1, parameters.Count(p => p.TrimStart('-').StartsWith("allo", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains("3.0.0-beta10", parameters);
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("Latest")]
    [InlineData("1")]
    [InlineData("1.0-")]
    public void PowerShellUninstallNamesNoVersionThatIsNotAModuleVersion(string listed)
    {
        // -RequiredVersion Unknown fails parameter binding; the uninstall then removes the copy
        // Uninstall-Module picks, as it did before versions were named.
        var manager = new PowerShell();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Module").WithVersion(listed).Build();

        var parameters = manager.OperationHelper.GetParameters(package, new InstallOptions(), OperationType.Uninstall).ToList();

        Assert.DoesNotContain("-RequiredVersion", parameters);
        Assert.Null(manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Uninstall)?.Version);
    }

    [Fact]
    public void ChocolateyInstallsMayUseEveryConfiguredSource()
    {
        var manager = new Chocolatey();
        var package = new PackageBuilder().WithManager(manager).WithId("7zip").Build();
        LocalCommandSource[] sources = [new("internal repo", "https://packages.example.test/api/v2/")];
        var original = ChocolateyPkgOperationHelper.ListSources;
        ChocolateyPkgOperationHelper.ListSources = (_, _) => sources;
        try
        {
            Assert.Equal(sources, manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Update)?.AnySourceOf?.Invoke(CancellationToken.None));
            // choco uninstall takes nothing from a source.
            Assert.Null(manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Uninstall)?.AnySourceOf);
        }
        finally
        {
            ChocolateyPkgOperationHelper.ListSources = original;
        }
    }

    [Theory]
    [InlineData("internal - repo - https://packages.example.test/api/v2/ | Priority 0|Bypass Proxy - false|Self-Service - false|Admin Only - false")]
    [InlineData("internal - C:\\feeds - archive | Priority 0|Bypass Proxy - false|Self-Service - false|Admin Only - false")]
    public void ChocolateySourcesWhoseNameCannotBeToldApartAreNotGuessed(string line)
    {
        // Asked about as "internal", a source named "internal - repo" could escape a rule.
        Assert.Throws<InvalidOperationException>(() => ChocolateySourceHelper.ParseConfiguredSources([line]));
    }

    [Fact]
    public void ChocolateySourcesAreAskedAboutUnderTheirConfiguredName()
    {
        var sources = ChocolateySourceHelper.ParseConfiguredSources(
            [
                "Chocolatey v2.4.3",
                "chocolatey - https://community.chocolatey.org/api/v2/ | Priority 0|Bypass Proxy - false|Self-Service - false|Admin Only - false",
                "internal repo - https://packages.example.test/api/v2/ (Authenticated)| Priority 10|Bypass Proxy - false|Self-Service - false|Admin Only - false",
                "invalid source line",
            ]);

        Assert.Equal(
            [
                new LocalCommandSource("chocolatey", "https://community.chocolatey.org/api/v2/"),
                new LocalCommandSource("community", "https://community.chocolatey.org/api/v2/"),
                new LocalCommandSource("internal repo", "https://packages.example.test/api/v2/"),
            ],
            sources);
    }

    [Fact]
    public void PowerShellUpdateAndUninstallPassNoScope()
    {
        var manager = new PowerShell();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Module")
            .WithOptions(new OverridenInstallationOptions(scope: PackageScope.Machine)).Build();

        foreach (var operation in new[] { OperationType.Update, OperationType.Uninstall })
            Assert.True(manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), operation)?.PassesNoScope);
    }

    [Fact]
    public void PowerShellUpdateModuleMayUseEveryRegisteredRepository()
    {
        // Update-Module updates each copy from the repository it came from, which may not be the
        // one listed: every registered repository is asked about.
        var manager = new PowerShell();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Module").Build();
        LocalCommandSource[] repositories = [new("PSGallery", "https://www.powershellgallery.com/api/v2"), new("Internal", "\\\\server\\modules")];
        var original = PowerShellPkgOperationHelper.ListSources;
        PowerShellPkgOperationHelper.ListSources = (_, _) => repositories;
        try
        {
            Assert.Equal(repositories, manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Update)?.AnySourceOf?.Invoke(CancellationToken.None));
            Assert.Null(manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Uninstall)?.AnySourceOf);
            Assert.Null(manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Install)?.AnySourceOf);
        }
        finally
        {
            PowerShellPkgOperationHelper.ListSources = original;
        }
    }

    [Fact]
    public void PowerShellWithoutItsScopeParameterPassesNoScope()
    {
        var manager = new PowerShell();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Module")
            .WithOptions(new OverridenInstallationOptions(scope: PackageScope.Machine)).Build();
        package.OverridenOptions.PowerShell_DoNotSetScopeParameter = true;

        var shape = manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Install);

        Assert.True(shape!.PassesNoScope);
        Assert.Null(shape.Scope);
    }

    [Fact]
    public void PowerShell7PassesTheSavedScopeRatherThanTheDetectedOne()
    {
        var manager = new PowerShell7();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Module")
            .WithOptions(new OverridenInstallationOptions(scope: PackageScope.Machine)).Build();

        var shape = manager.OperationHelper.DescribeLocalCommand(
            package, new InstallOptions { InstallationScope = PackageScope.User }, OperationType.Update);

        Assert.Equal(PackageScope.User, shape?.Scope);
    }

    [Fact]
    public void PowerShellAddsAllowClobberAfterItsRetry()
    {
        var manager = new PowerShell();
        var package = new PackageBuilder().WithManager(manager).WithId("Contoso.Module").Build();
        package.OverridenOptions.PowerShell_AllowClobber = true;

        var shape = manager.OperationHelper.DescribeLocalCommand(package, new InstallOptions(), OperationType.Install);

        Assert.Contains("-AllowClobber", shape!.AddedArguments);
        Assert.Equal(PackageScope.User, shape.Scope);
    }
#endif
}
