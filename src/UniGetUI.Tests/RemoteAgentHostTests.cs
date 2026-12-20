using UniGetUI.Avalonia.Infrastructure;
using UniGetUI.PackageEngine.RemoteHosts;

namespace UniGetUI.Tests;

public sealed class RemoteAgentHostTests
{
    [Theory]
    [InlineData("hello")]
    [InlineData("inventory")]
    [InlineData("search")]
    [InlineData("update")]
    [InlineData("uninstall")]
    [InlineData("update-all")]
    public void GetVerbSkipsOptionValuesLikeProtocolVersion(string verb)
    {
        IReadOnlyList<string> args = RemoteSshClient.AgentArguments(verb, "apt", "curl");
        Assert.True(RemoteAgentHost.IsRemoteCommand(args));
        Assert.Equal(verb, RemoteAgentHost.GetVerb(args));

        Dictionary<string, string> options = RemoteAgentHost.ParseOptions(args);
        Assert.Equal(RemoteControlProtocol.Version.ToString(), options["protocol"]);
        Assert.Equal("apt", options["manager"]);
        Assert.Equal("curl", options["id"]);
    }

    [Fact]
    public void ParseOptionsDecodesBase64UrlValuesFromWindowsAgentCommand()
    {
        const string trickyQuery = "x\" & whoami & $(id); %OS%";
        string cmd = RemoteSshClient.BuildWindowsAgentCommand(
            ["remote", "--protocol", "1", "search", "--query", trickyQuery]
        );
        string[] argv = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1..];
        Assert.Equal("search", RemoteAgentHost.GetVerb(argv));

        Dictionary<string, string> options = RemoteAgentHost.ParseOptions(argv);
        Assert.Equal(trickyQuery, options["query"]);
    }
}
