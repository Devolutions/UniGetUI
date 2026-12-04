#if WINDOWS
using Devolutions.Now.Policy.Api;
using Devolutions.Now.Policy.Client;
using UniGetUI.AgentPolicy.ElevatedHelper;
using UniGetUI.PackageEngine.AgentBroker.PolicyWriteElevation;

namespace UniGetUI.PackageEngine.Tests.PolicyWriteElevation;

public class PolicyReplacementExecutorTests
{
    [Fact]
    public void ElevatedBrokerTransportLimitsImpersonationAndAuthenticatesBeforeWriting()
    {
        string root = FindRepositoryRoot();
        string source = File.ReadAllText(Path.Combine(
            root,
            "src",
            "UniGetUI.AgentPolicy.ElevatedHelper",
            "AuthenticatedBrokerTransport.cs"));

        Assert.Contains("TokenImpersonationLevel.Identification", source);
        int authenticate = source.IndexOf(
            "AuthenticatedBrokerServer.Authenticate",
            StringComparison.Ordinal);
        int write = source.IndexOf("WriteRequestAsync", StringComparison.Ordinal);
        Assert.True(authenticate >= 0 && write > authenticate);
        Assert.Contains("GetNamedPipeServerProcessId", source);
        Assert.Contains("VerifyExecutable(imagePath)", source);
        Assert.DoesNotContain("PolicyElevationSignerBinding.Bind", source);
    }

    [Fact]
    public void ElevatedBrokerTransportBudgetsTheCompleteReplacementResponse()
    {
        Assert.True(
            AuthenticatedBrokerTransport.MaxPolicyManagementResponseBytes
            > BrokerApi.MaxPolicyManagementBodyBytes * 3);
    }

    [Fact]
    public void PrivilegedTrustChecksUseQueryOnlyTokensAndOnlineWholeChainRevocation()
    {
        string root = FindRepositoryRoot();
        string processInspector = File.ReadAllText(Path.Combine(
            root,
            "src",
            "UniGetUI.PackageEngine.AgentBroker",
            "PolicyWriteElevation",
            "Interop",
            "WindowsProcessInspector.cs"));
        string trustVerifier = File.ReadAllText(Path.Combine(
            root,
            "src",
            "UniGetUI.PackageEngine.AgentBroker",
            "PolicyWriteElevation",
            "Interop",
            "WindowsAuthenticodeTrustVerifier.cs"));

        Assert.DoesNotContain("TokenDuplicate", processInspector);
        Assert.DoesNotContain("DuplicateTokenEx", processInspector);
        Assert.Contains("WtdRevokeWholeChain", trustVerifier);
        Assert.Contains("WtdRevocationCheckChain", trustVerifier);
        Assert.DoesNotContain("WtdCacheOnlyUrlRetrieval", trustVerifier);
    }

    [Fact]
    public void TrustedHelperSelfChecksElevationAndHostDoesNotOpenCrossAccountToken()
    {
        string root = FindRepositoryRoot();
        string helper = File.ReadAllText(Path.Combine(
            root,
            "src",
            "UniGetUI.AgentPolicy.ElevatedHelper",
            "Program.cs"));
        string host = File.ReadAllText(Path.Combine(
            root,
            "src",
            "UniGetUI.PackageEngine.AgentBroker",
            "PolicyWriteElevation",
            "WindowsPolicyWriteElevator.cs"));

        Assert.Contains("PolicyElevationNative.GetCurrentProcess()", helper);
        Assert.Contains("|| !isElevated", helper);
        Assert.Contains("|| !isAdministrator", helper);
        Assert.Contains("RequireElevatedAdministrator = false", host);
        Assert.Contains("RequireSignerBinding = false", host);
    }

    [Fact]
    public void UnreadableBrokerError_IsUnknownBecausePersistenceCannotBeRuledOut()
    {
        var exception = new BrokerClientException(
            BrokerClientErrorKind.BrokerError,
            "HTTP 500 body could not be parsed",
            statusCode: 500);

        PolicyElevationDisposition disposition =
            PolicyReplacementExecutor.GetFailureDisposition(exception);

        Assert.Equal(PolicyElevationDisposition.Unknown, disposition);
    }

    [Fact]
    public void StructuredBrokerError_IsDefinitiveRejection()
    {
        var exception = new BrokerClientException(
            BrokerClientErrorKind.BrokerError,
            "structured rejection",
            statusCode: 403,
            brokerError: new ErrorResponse
            {
                Code = ErrorCode.Forbidden,
                Message = "forbidden",
            });

        PolicyElevationDisposition disposition =
            PolicyReplacementExecutor.GetFailureDisposition(exception);

        Assert.Equal(PolicyElevationDisposition.Rejected, disposition);
    }

    [Theory]
    [InlineData("BrokerBusy", "too many connections", "BrokerBusy")]
    [InlineData("BrokerPaused", "package broker is busy; retry later", "BrokerBusy")]
    [InlineData("BrokerPaused", "active policy is unavailable", "BrokerPaused")]
    public async Task BusyOrPausedBrokerReply_IsRejectedAndForwardsTheBusyCode(
        string code,
        string message,
        string expectedCode)
    {
        var transport = new ServiceUnavailableTransport(
            $$"""{"ResponseKind":"ErrorResponse","ResponseVersion":"1.0","Server":{"ServerVersion":"1","Transport":"HttpNamedPipe"},"Code":"{{code}}","Message":"{{message}}"}""");
        using var client = new BrokerClient(
            PolicyReplacementExecutor.CreateClientOptions(@"CONTOSO\tester", transport));

        BrokerClientException exception = await Assert.ThrowsAsync<BrokerClientException>(
            () => client.GetPolicy(CancellationToken.None));

        Assert.Equal(PolicyElevationDisposition.Rejected, PolicyReplacementExecutor.GetFailureDisposition(exception));
        Assert.Equal(expectedCode, PolicyReplacementExecutor.GetBrokerErrorCode(exception));
    }

    private sealed class ServiceUnavailableTransport(string body) : IBrokerTransport
    {
        public Transport Kind => Transport.HttpNamedPipe;

        public Task<BrokerTransportResponse> Send(
            BrokerTransportRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new BrokerTransportResponse { StatusCode = 503, Body = body });

        public void Dispose()
        {
        }
    }

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "src", "UniGetUI.Windows.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Repository root was not found.");
    }
}
#endif
