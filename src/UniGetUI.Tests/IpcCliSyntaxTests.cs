using UniGetUI.Interface;

namespace UniGetUI.Tests;

public sealed class IpcCliSyntaxTests
{
    private static string GetCommand(IpcCliParseResult result)
    {
        return Assert.IsType<string>(result.Command);
    }

    private static string[] GetEffectiveArgs(IpcCliParseResult result)
    {
        return Assert.IsType<string[]>(result.EffectiveArgs);
    }

    [Fact]
    public void ParseMapsTopLevelStatusCommand()
    {
        IpcCliParseResult result = IpcCliSyntax.Parse(["status"]);

        Assert.Equal(IpcCliParseStatus.Success, result.Status);
        Assert.Equal("status", GetCommand(result));
        Assert.Equal([], GetEffectiveArgs(result));
    }

    [Fact]
    public void ParsePreservesLeadingTransportOverrides()
    {
        IpcCliParseResult result = IpcCliSyntax.Parse(
            ["--transport", "named-pipe", "--pipe-name", "probe-1", "status"]
        );

        Assert.Equal(IpcCliParseStatus.Success, result.Status);
        Assert.Equal("status", GetCommand(result));
        Assert.Equal(["--transport", "named-pipe", "--pipe-name", "probe-1"], GetEffectiveArgs(result));
    }

    [Fact]
    public void ParseMapsOperationIdAlias()
    {
        IpcCliParseResult result = IpcCliSyntax.Parse(
            ["operation", "wait", "--id", "op-123", "--timeout", "30"]
        );

        Assert.Equal(IpcCliParseStatus.Success, result.Status);
        Assert.Equal("wait-operation", GetCommand(result));
        Assert.Equal(["--operation-id", "op-123", "--timeout", "30"], GetEffectiveArgs(result));
    }

    [Fact]
    public void ParseMapsPackageAliases()
    {
        IpcCliParseResult result = IpcCliSyntax.Parse(
            ["package", "details", "--manager", "dotnet-tool", "--id", "dotnetsay", "--source", "nuget.org"]
        );

        Assert.Equal(IpcCliParseStatus.Success, result.Status);
        Assert.Equal("package-details", GetCommand(result));
        Assert.Equal(
            ["--manager", "dotnet-tool", "--package-id", "dotnetsay", "--package-source", "nuget.org"],
            GetEffectiveArgs(result)
        );
    }

    [Fact]
    public void ParseKeepsRefreshFlagOnPackageUpdates()
    {
        IpcCliParseResult result = IpcCliSyntax.Parse(
            ["package", "updates", "--manager", "winget", "--refresh"]
        );

        Assert.Equal(IpcCliParseStatus.Success, result.Status);
        Assert.Equal("get-updates", GetCommand(result));
        Assert.Equal(["--manager", "winget", "--refresh"], GetEffectiveArgs(result));
    }

    [Fact]
    public void ParseMapsNestedBackupCommands()
    {
        IpcCliParseResult result = IpcCliSyntax.Parse(
            ["backup", "github", "login", "start", "--launch-browser"]
        );

        Assert.Equal(IpcCliParseStatus.Success, result.Status);
        Assert.Equal("start-github-sign-in", GetCommand(result));
        Assert.Equal(["--launch-browser"], GetEffectiveArgs(result));
    }

    [Fact]
    public void ParseMapsManagerNotificationSubcommands()
    {
        IpcCliParseResult result = IpcCliSyntax.Parse(
            ["manager", "notifications", "disable", "--manager", "dotnet-tool"]
        );

        Assert.Equal(IpcCliParseStatus.Success, result.Status);
        Assert.Equal("set-manager-update-notifications", GetCommand(result));
        Assert.Equal(["--enabled", "false", "--manager", "dotnet-tool"], GetEffectiveArgs(result));
    }

    [Fact]
    public void ParseMapsSecureSettingsDomain()
    {
        IpcCliParseResult result = IpcCliSyntax.Parse(
            ["settings", "secure", "list", "--user", "alice"]
        );

        Assert.Equal(IpcCliParseStatus.Success, result.Status);
        Assert.Equal("list-secure-settings", GetCommand(result));
        Assert.Equal(["--user", "alice"], GetEffectiveArgs(result));
    }

    [Fact]
    public void ParseMapsSourceDocumentationAliases()
    {
        IpcCliParseResult result = IpcCliSyntax.Parse(
            ["source", "add", "--manager", "dotnet-tool", "--source-name", "nuget.org", "--source-url", "https://api.nuget.org/v3/index.json"]
        );

        Assert.Equal(IpcCliParseStatus.Success, result.Status);
        Assert.Equal("add-source", GetCommand(result));
        Assert.Equal(
            ["--manager", "dotnet-tool", "--name", "nuget.org", "--url", "https://api.nuget.org/v3/index.json"],
            GetEffectiveArgs(result)
        );
    }

    [Fact]
    public void ParseTreatsHelpAsCliHelp()
    {
        IpcCliParseResult result = IpcCliSyntax.Parse(["help"]);

        Assert.Equal(IpcCliParseStatus.Help, result.Status);
    }

    [Fact]
    public void HasVerbCommandReturnsTrueForVerbInvocation()
    {
        Assert.True(IpcCliSyntax.HasVerbCommand(["package", "search", "--manager", "npm"]));
    }

    [Fact]
    public void HasVerbCommandReturnsTrueForHelpVerb()
    {
        Assert.True(IpcCliSyntax.HasVerbCommand(["help"]));
    }

    [Fact]
    public void HasVerbCommandReturnsTrueAfterLeadingTransportOverride()
    {
        Assert.True(IpcCliSyntax.HasVerbCommand(["--transport", "named-pipe", "status"]));
    }

    [Fact]
    public void HasVerbCommandReturnsFalseForStartupParameter()
    {
        Assert.False(IpcCliSyntax.HasVerbCommand(["--daemon"]));
    }

    [Fact]
    public void HasVerbCommandReturnsFalseForGlobalHelpFlag()
    {
        Assert.False(IpcCliSyntax.HasVerbCommand(["--help"]));
    }

    [Fact]
    public void HasVerbCommandReturnsFalseForShortHelpFlag()
    {
        Assert.False(IpcCliSyntax.HasVerbCommand(["-h"]));
    }

    [Fact]
    public void HasVerbCommandReturnsFalseForHeadlessStartup()
    {
        Assert.False(IpcCliSyntax.HasVerbCommand(["--headless"]));
    }

    [Fact]
    public void HasVerbCommandReturnsFalseForUnknownBareToken()
    {
        Assert.False(IpcCliSyntax.HasVerbCommand(["foo"]));
    }

    [Theory]
    [InlineData("list", "list-start-menu-shortcuts")]
    [InlineData("set", "set-start-menu-shortcut")]
    [InlineData("reset", "reset-start-menu-shortcut")]
    [InlineData("reset-all", "reset-start-menu-shortcuts")]
    public void ParseMapsStartMenuShortcutCommands(string verb, string expected)
    {
        IpcCliParseResult result = IpcCliSyntax.Parse(["start-menu", "shortcut", verb]);

        Assert.Equal(IpcCliParseStatus.Success, result.Status);
        Assert.Equal(expected, GetCommand(result));
    }

    [Theory]
    [InlineData("list", "list-start-menu-folders")]
    [InlineData("set", "set-start-menu-folder")]
    [InlineData("remove", "remove-start-menu-folder")]
    public void ParseMapsStartMenuFolderCommands(string verb, string expected)
    {
        IpcCliParseResult result = IpcCliSyntax.Parse(["start-menu", "folder", verb]);

        Assert.Equal(IpcCliParseStatus.Success, result.Status);
        Assert.Equal(expected, GetCommand(result));
    }

    [Fact]
    public void ParseNormalizesStartMenuAliases()
    {
        IpcCliParseResult result = IpcCliSyntax.Parse(
            ["startmenu", "folders", "set", "--package", "winget\\Contoso.Tool", "--folder", "Dev Tools"]
        );

        Assert.Equal(IpcCliParseStatus.Success, result.Status);
        Assert.Equal("set-start-menu-folder", GetCommand(result));
        Assert.Equal(
            ["--package", "winget\\Contoso.Tool", "--folder", "Dev Tools"],
            GetEffectiveArgs(result)
        );
    }

    [Fact]
    public void ParseKeepsStartMenuShortcutArguments()
    {
        IpcCliParseResult result = IpcCliSyntax.Parse(
            ["start-menu", "shortcut", "set", "--path", "C:\\Programs\\App.lnk", "--status", "delete"]
        );

        Assert.Equal(IpcCliParseStatus.Success, result.Status);
        Assert.Equal("set-start-menu-shortcut", GetCommand(result));
        Assert.Equal(
            ["--path", "C:\\Programs\\App.lnk", "--status", "delete"],
            GetEffectiveArgs(result)
        );
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("--HELP")]
    public void IsHelpRequestRecognizesTheGlobalHelpFlags(string flag)
    {
        Assert.True(IpcCliSyntax.IsHelpRequest([flag]));
    }

    [Fact]
    public void IsHelpRequestRecognizesHelpAfterACommandPath()
    {
        Assert.True(IpcCliSyntax.IsHelpRequest(["package", "install", "--help"]));
    }

    [Fact]
    public void IsHelpRequestReturnsFalseForStartupParameters()
    {
        Assert.False(IpcCliSyntax.IsHelpRequest(["--daemon", "--headless"]));
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public void ParseTreatsTheGlobalHelpFlagsAsCliHelp(string flag)
    {
        Assert.Equal(IpcCliParseStatus.Help, IpcCliSyntax.Parse([flag]).Status);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public void IsIpcCommandClaimsTheGlobalHelpFlags(string flag)
    {
        Assert.True(IpcCliSyntax.IsIpcCommand([flag]));
    }
}
