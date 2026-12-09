#if WINDOWS
using Devolutions.Now.Policy.Api;
using Devolutions.Now.Policy.Client;
using UniGetUI.AgentPolicy.ElevatedHelper;
using UniGetUI.PackageEngine.AgentBroker.PolicyWriteElevation;

namespace UniGetUI.PackageEngine.Tests.PolicyWriteElevation;

public class PolicyReplacementExecutorTests
{
    [Fact]
    public void ReplacementVerifiesTheAgentExecutableBeforeOpeningThePipe()
    {
        string helper = Path.Combine(FindRepositoryRoot(), "src", "UniGetUI.AgentPolicy.ElevatedHelper");
        string executor = File.ReadAllText(Path.Combine(helper, "PolicyReplacementExecutor.cs"));
        string transport = File.ReadAllText(Path.Combine(helper, "ElevatedBrokerTransport.cs"));

        // Authenticode can go online for revocation, longer than the broker waits for a request.
        int verify = executor.IndexOf("await VerifyBrokerExecutableAsync(", StringComparison.Ordinal);
        int connect = executor.IndexOf(
            "new NamedPipeBrokerTransport(ElevatedBrokerTransport.For(",
            StringComparison.Ordinal);
        Assert.True(verify >= 0 && connect > verify);
        Assert.Contains("VerifyExecutable(imagePath)", transport);
        Assert.Contains("WindowsAuthenticodeTrustVerifier", transport);
        Assert.DoesNotContain("PolicyElevationSignerBinding.Bind", transport);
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

    [Theory]
    [InlineData(BrokerClientErrorKind.Timeout, true, PolicyElevationDisposition.Unknown)]
    [InlineData(BrokerClientErrorKind.Timeout, false, PolicyElevationDisposition.Rejected)]
    [InlineData(BrokerClientErrorKind.BrokerUnavailable, true, PolicyElevationDisposition.Unknown)]
    [InlineData(BrokerClientErrorKind.BrokerUnavailable, false, PolicyElevationDisposition.Rejected)]
    public void FailureBeforeTheServerWasAuthenticated_IsRejectedBecauseNothingWasSent(
        BrokerClientErrorKind kind,
        bool authenticated,
        PolicyElevationDisposition expected)
    {
        var exception = new BrokerClientException(kind, "failure", "/v1/policy");

        Assert.Equal(expected, PolicyReplacementExecutor.GetFailureDisposition(exception, authenticated));
    }

    [Theory]
    [InlineData(BrokerClientErrorKind.Timeout, false, "BrokerNotReached")]
    [InlineData(BrokerClientErrorKind.BrokerUnavailable, false, "BrokerNotReached")]
    [InlineData(BrokerClientErrorKind.ServerVerificationFailed, false, "ServerVerificationFailed")]
    [InlineData(BrokerClientErrorKind.Timeout, true, "Timeout")]
    public void FailureCode_TellsANotReachedBrokerFromItsOwnCodes(
        BrokerClientErrorKind kind,
        bool authenticated,
        string expected)
    {
        var exception = new BrokerClientException(kind, "failure", "/v1/policy");

        Assert.Equal(expected, PolicyReplacementExecutor.GetFailureCode(exception, authenticated));
    }

    [Fact]
    public void BrokerTimeoutRejection_KeepsTheBrokersCode()
    {
        var exception = new BrokerClientException(
            BrokerClientErrorKind.BrokerError,
            "timed out",
            "/v1/policy",
            statusCode: 504,
            brokerError: new ErrorResponse { Code = ErrorCode.Timeout, Message = "timed out" });

        Assert.Equal(nameof(ErrorCode.Timeout), PolicyReplacementExecutor.GetFailureCode(exception, true));
    }

    [Theory]
    [InlineData(BrokerClientErrorKind.ServerVerificationFailed)]
    [InlineData(BrokerClientErrorKind.ServerAuthenticationFailed)]
    public void UnverifiedBroker_IsRejectedBecauseNothingWasSent(BrokerClientErrorKind kind)
    {
        var exception = new BrokerClientException(kind, "not the Agent", "/v1/policy");

        Assert.Equal(
            PolicyElevationDisposition.Rejected,
            PolicyReplacementExecutor.GetFailureDisposition(exception));
        Assert.Equal(kind.ToString(), PolicyReplacementExecutor.GetBrokerErrorCode(exception));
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
