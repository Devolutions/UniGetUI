using Devolutions.Now.Policy.Api;
using Devolutions.Now.Policy.Client;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.AgentBroker;

namespace UniGetUI.PackageEngine.Tests;

public class BrokerFailureDescriberTests
{
    private static BrokerClientException BrokerError(int statusCode, ErrorCode code, string message = "", params string[] details) =>
        new(
            BrokerClientErrorKind.BrokerError,
            $"Broker returned HTTP {statusCode} ({code})",
            "/v1/package-operations/execute",
            statusCode,
            new ErrorResponse
            {
                Code = code,
                Message = message,
                Details = [.. details.Select(detail => new ErrorDetail { Message = detail })],
            });

    [Fact]
    public void DescribeUnreachable_ExplainsEachDiagnosedCause()
    {
        Assert.Equal(
            CoreTools.Translate("The Devolutions Agent package broker is not running"),
            BrokerFailureDescriber.DescribeUnreachable(BrokerUnreachableCause.NotListening)?.Title);
        Assert.Equal(
            CoreTools.Translate("Devolutions Agent refused this copy of UniGetUI"),
            BrokerFailureDescriber.DescribeUnreachable(BrokerUnreachableCause.ConnectionClosed)?.Title);
        Assert.Null(BrokerFailureDescriber.DescribeUnreachable(BrokerUnreachableCause.Unknown));
    }

    [Fact]
    public void DescribeDenial_IncludesReasonAndRule()
    {
        var description = BrokerFailureDescriber.DescribeDenial(new DecisionInfo
        {
            Decision = Decision.Deny,
            RuleId = "block-beta",
            Reason = "Pre-release versions are blocked",
        });

        Assert.Equal(CoreTools.Translate("Operation denied by policy"), description.Title);
        Assert.Contains("block-beta", description.Message);
        Assert.Contains("Pre-release versions are blocked", description.Message);
    }

    [Fact]
    public void DescribeDenial_WithoutDetailsStillExplainsThePolicy()
    {
        var description = BrokerFailureDescriber.DescribeDenial(new DecisionInfo { Decision = Decision.Deny });

        Assert.Contains(CoreTools.Translate("Your organization's package policy does not allow this operation."), description.Message);
        Assert.DoesNotContain(CoreTools.Translate("Policy rule: {0}", ""), description.Message);
    }

    [Fact]
    public void Describe_ValidationFailureShowsTheBrokerMessage()
    {
        var description = BrokerFailureDescriber.Describe(
            BrokerError(400, ErrorCode.ValidationFailed, "custom install location is not a plain local drive path", "path detail"));

        Assert.Equal(CoreTools.Translate("The package broker rejected the request"), description.Title);
        Assert.Contains("custom install location is not a plain local drive path", description.Message);
        Assert.Contains("path detail", description.Message);
    }

    [Fact]
    public void Describe_BusyBrokerAfterRetries()
    {
        var description = BrokerFailureDescriber.Describe(
            BrokerError(503, ErrorCode.BrokerPaused, "package broker is busy; retry later"));

        Assert.Equal(CoreTools.Translate("The Devolutions Agent is busy"), description.Title);
    }

    [Fact]
    public void Describe_BrokerBusyIsBusyWhateverItsMessage()
    {
        var description = BrokerFailureDescriber.Describe(
            BrokerError(503, ErrorCode.BrokerBusy, "too many connections"));

        Assert.Equal(CoreTools.Translate("The Devolutions Agent is busy"), description.Title);
    }

    [Fact]
    public void Describe_UnstructuredServiceUnavailableIsBusy()
    {
        var description = BrokerFailureDescriber.Describe(new BrokerClientException(
            BrokerClientErrorKind.BrokerError, "Broker returned HTTP 503", "/v1/capabilities", 503));

        Assert.Equal(CoreTools.Translate("The Devolutions Agent is busy"), description.Title);
    }

    [Fact]
    public void Describe_PausedBrokerWithoutPolicy()
    {
        var description = BrokerFailureDescriber.Describe(
            BrokerError(503, ErrorCode.BrokerPaused, "active policy is unavailable"));

        Assert.Equal(CoreTools.Translate("Package operations are paused"), description.Title);
    }

    [Theory]
    [InlineData(401, ErrorCode.Unauthorized, "UniGetUI is not authorized to use the Devolutions Agent")]
    [InlineData(401, ErrorCode.Unauthenticated, "UniGetUI is not authorized to use the Devolutions Agent")]
    [InlineData(403, ErrorCode.AdministratorRequired, "Administrator rights are required")]
    public void Describe_AuthorizationFailures(int statusCode, ErrorCode code, string expectedTitle)
    {
        var exception = BrokerError(statusCode, code);

        Assert.NotNull(BrokerFailureDescriber.DescribeAccessFailure(exception));
        Assert.Equal(CoreTools.Translate(expectedTitle), BrokerFailureDescriber.Describe(exception).Title);
    }

    [Fact]
    public void Describe_ForbiddenKeepsTheBrokerReason()
    {
        var exception = BrokerError(403, ErrorCode.Forbidden, "policy is not valid until 2026-11-01");

        Assert.Null(BrokerFailureDescriber.DescribeAccessFailure(exception));
        var description = BrokerFailureDescriber.Describe(exception);
        Assert.Equal(CoreTools.Translate("The Devolutions Agent refused this operation"), description.Title);
        Assert.Contains("policy is not valid until 2026-11-01", description.Message);
    }

    [Fact]
    public void DescribeAccessFailure_IgnoresOtherFailures()
    {
        Assert.Null(BrokerFailureDescriber.DescribeAccessFailure(BrokerError(400, ErrorCode.ValidationFailed)));
        Assert.Null(BrokerFailureDescriber.DescribeAccessFailure(
            new BrokerClientException(BrokerClientErrorKind.BrokerUnavailable, "pipe not found")));
    }

    [Theory]
    [InlineData(BrokerClientErrorKind.UnsupportedCapability, "Operation unsupported by broker")]
    [InlineData(BrokerClientErrorKind.Timeout, "Broker communication error")]
    [InlineData(BrokerClientErrorKind.RequestTooLarge, "The request is too large")]
    [InlineData(BrokerClientErrorKind.BrokerUnavailable, "Agent broker unavailable")]
    [InlineData(BrokerClientErrorKind.InvalidResponse, "Broker communication error")]
    [InlineData(BrokerClientErrorKind.ServerVerificationFailed, "UniGetUI could not verify the Devolutions Agent")]
    [InlineData(BrokerClientErrorKind.ServerAuthenticationFailed, "UniGetUI could not verify the Devolutions Agent")]
    public void Describe_ClientFailures(BrokerClientErrorKind kind, string expectedTitle)
    {
        var description = BrokerFailureDescriber.Describe(new BrokerClientException(kind, "client failure"));

        Assert.Equal(CoreTools.Translate(expectedTitle), description.Title);
        Assert.False(string.IsNullOrWhiteSpace(description.Message));
    }

    [Fact]
    public void DescribeUnreachable_ExplainsAnUnverifiedPipeServer()
    {
        Assert.Equal(
            BrokerFailureDescriber.DescribeServerNotVerified(),
            BrokerFailureDescriber.DescribeUnreachable(BrokerUnreachableCause.ServerNotVerified));
    }

    [Theory]
    [InlineData(BrokerClientErrorKind.ServerVerificationFailed, true, BrokerUnreachableCause.ServerNotVerified)]
    [InlineData(BrokerClientErrorKind.ServerAuthenticationFailed, true, BrokerUnreachableCause.ServerNotVerified)]
    [InlineData(BrokerClientErrorKind.ServerVerificationFailed, false, BrokerUnreachableCause.NotListening)]
    [InlineData(BrokerClientErrorKind.Timeout, true, BrokerUnreachableCause.Unknown)]
    public void Reachability_DiagnosesAnUnverifiedPipeServer(
        BrokerClientErrorKind kind,
        bool pipeExists,
        BrokerUnreachableCause expected)
    {
        Assert.Equal(
            expected,
            BrokerReachability.Diagnose(new BrokerClientException(kind, "client failure"), () => pipeExists));
    }

    [Fact]
    public void DescribeValidation_ListsEveryIssue()
    {
        var description = BrokerFailureDescriber.DescribeValidation(["first issue", "second issue"]);

        Assert.Contains("first issue", description.Message);
        Assert.Contains("second issue", description.Message);
    }
}
