using Devolutions.Now.Policy.Api;
using Devolutions.Now.Policy.Client;
using UniGetUI.Core.Tools;

namespace UniGetUI.PackageEngine.AgentBroker;

/// <summary>A localized title and explanation for a package operation the broker did not run.</summary>
public sealed record BrokerFailureDescription(string Title, string Message);

/// <summary>
/// Turns package broker outcomes (policy denials, structured errors and client failures)
/// into specific, localized explanations for the operation failure dialog.
/// </summary>
public static class BrokerFailureDescriber
{
    /// <summary>Explains a request that the organization's policy denied.</summary>
    public static BrokerFailureDescription DescribeDenial(DecisionInfo decision)
    {
        List<string> lines =
        [
            CoreTools.Translate("Your organization's package policy does not allow this operation."),
        ];

        if (!string.IsNullOrWhiteSpace(decision.Reason))
            lines.Add(CoreTools.Translate("Reason: {0}", decision.Reason.Trim()));

        if (!string.IsNullOrWhiteSpace(decision.RuleId))
            lines.Add(CoreTools.Translate("Policy rule: {0}", decision.RuleId.Trim()));

        lines.Add(CoreTools.Translate("Contact your administrator if you need this operation to be allowed."));

        return new(CoreTools.Translate("Operation denied by policy"), string.Join(Environment.NewLine, lines));
    }

    /// <summary>Explains a request that UniGetUI did not send because the broker would reject it.</summary>
    public static BrokerFailureDescription DescribeValidation(IReadOnlyList<string> issues) =>
        new(
            CoreTools.Translate("The package broker cannot accept this request"),
            string.Join(
                Environment.NewLine,
                [
                    CoreTools.Translate("The Devolutions Agent would reject the following options of this operation:"),
                    .. issues.Select(issue => "• " + issue),
                    CoreTools.Translate("Adjust the installation options of this package, or choose another package or source, then try again."),
                ]));

    /// <summary>
    /// Explains why the broker did not accept the client's identity. Returns null when the
    /// failure is not an authentication or authorization failure.
    /// </summary>
    public static BrokerFailureDescription? DescribeAccessFailure(BrokerClientException exception)
    {
        if (BrokerPolicyFailure.IsClientNotAuthenticated(exception))
        {
            return DescribeClientNotAuthorized();
        }

        if (exception.BrokerError?.Code is ErrorCode.AdministratorRequired)
        {
            return new(
                CoreTools.Translate("Administrator rights are required"),
                CoreTools.Translate(
                    "The Devolutions Agent only accepts this request from an administrator running with elevated rights."));
        }

        return null;
    }

    /// <summary>
    /// Explains a refused capabilities request. The broker only requires an authenticated client
    /// there, so any 401 or 403 means it does not accept this copy of UniGetUI. Returns null
    /// for other failures.
    /// </summary>
    public static BrokerFailureDescription? DescribeCapabilitiesAccessFailure(BrokerClientException exception) =>
        DescribeAccessFailure(exception)
        ?? (exception.StatusCode is 403 ? DescribeClientNotAuthorized() : null);

    public static BrokerFailureDescription DescribeClientNotAuthorized() =>
        new(
            CoreTools.Translate("UniGetUI is not authorized to use the Devolutions Agent"),
            CoreTools.Translate(
                "The Devolutions Agent only accepts requests from signed, unmodified copies of UniGetUI. If you are running a development or self-built version, install an official release of UniGetUI and try again."));

    public static BrokerFailureDescription DescribeBrokerNotRunning() =>
        new(
            CoreTools.Translate("The Devolutions Agent package broker is not running"),
            CoreTools.Translate(
                "UniGetUI could not find the package broker of Devolutions Agent on this computer. Make sure that Devolutions Agent is installed and running, and that its package broker is enabled in the Agent configuration. Versions of Devolutions Agent without a package broker cannot run package operations."));

    public static BrokerFailureDescription DescribeClientRejected() =>
        new(
            CoreTools.Translate("Devolutions Agent refused this copy of UniGetUI"),
            CoreTools.Translate(
                "The package broker is running, but it closed the connection without answering. This usually means that it does not trust this copy of UniGetUI: the Devolutions Agent only accepts UniGetUI installed for all users in a folder that only administrators can modify, such as Program Files. If you are running a development or self-built version, install an official release of UniGetUI and try again."));

    public static BrokerFailureDescription DescribeBusy() =>
        new(
            CoreTools.Translate("The Devolutions Agent is busy"),
            CoreTools.Translate(
                "The Devolutions Agent is handling too many requests right now. Wait a moment, then try again."));

    /// <summary>True when the broker refused the request as busy, a rejection that started no work.</summary>
    public static bool IsBusy(BrokerClientException exception) => BrokerPolicyFailure.IsBusy(exception);

    /// <summary>
    /// True when UniGetUI refused the pipe server before sending anything, because it could not
    /// confirm that the server is the Devolutions Agent service.
    /// </summary>
    public static bool IsServerNotVerified(BrokerClientException exception) =>
        exception.Kind is BrokerClientErrorKind.ServerVerificationFailed
            or BrokerClientErrorKind.ServerAuthenticationFailed;

    public static BrokerFailureDescription DescribeServerNotVerified() =>
        new(
            CoreTools.Translate("UniGetUI could not verify the Devolutions Agent"),
            CoreTools.Translate(
                "The package broker is not served by the Devolutions Agent service, or UniGetUI could not confirm that it is, so nothing was sent to it. Make sure that Devolutions Agent is installed and running as a service, then try again. If the problem persists, contact your administrator."));

    /// <summary>Explains a broker failure after the Agent accepted the operation, which may still run.</summary>
    public static BrokerFailureDescription DescribeTrackingLost() =>
        new(
            CoreTools.Translate("Lost track of the operation"),
            CoreTools.Translate(
                "The Devolutions Agent accepted the operation, but UniGetUI could not follow it to the end. It may still be running on the agent. Reload the installed packages before trying again."));

    /// <summary>
    /// True when submitting an operation failed in a way that does not prove it was not started:
    /// the request may have reached the broker before the connection or its answer was lost.
    /// </summary>
    public static bool IsSubmissionOutcomeUnknown(BrokerClientException exception) =>
        exception.Kind is BrokerClientErrorKind.BrokerUnavailable
            or BrokerClientErrorKind.Timeout
            or BrokerClientErrorKind.EmptyResponse
            or BrokerClientErrorKind.InvalidResponse
        || (exception.Kind is BrokerClientErrorKind.BrokerError && exception.BrokerError is null);

    public static BrokerFailureDescription DescribeSubmissionOutcomeUnknown() =>
        new(
            CoreTools.Translate("The outcome of the operation is unknown"),
            CoreTools.Translate(
                "UniGetUI lost contact with the Devolutions Agent while sending the operation, so it may have started. Reload the installed packages before trying again."));

    public static BrokerFailureDescription? DescribeUnreachable(BrokerUnreachableCause cause) =>
        cause switch
        {
            BrokerUnreachableCause.NotListening => DescribeBrokerNotRunning(),
            BrokerUnreachableCause.ConnectionClosed => DescribeClientRejected(),
            BrokerUnreachableCause.ServerNotVerified => DescribeServerNotVerified(),
            _ => null,
        };

    /// <summary>Explains a failed broker request.</summary>
    public static BrokerFailureDescription Describe(BrokerClientException exception)
    {
        if (DescribeAccessFailure(exception) is { } accessFailure)
            return accessFailure;

        if (IsServerNotVerified(exception))
            return DescribeServerNotVerified();

        ErrorResponse? error = exception.BrokerError;
        string? brokerMessage = string.IsNullOrWhiteSpace(error?.Message) ? null : error.Message.Trim();

        // An unstructured 503 is treated as busy too: a broker newer than this client may answer
        // busy with a code the client cannot parse.
        bool busy = error is null
            ? exception.StatusCode is 503
            : BrokerPolicyFailure.IsBusy(exception);
        if (busy)
        {
            return DescribeBusy();
        }

        switch (error?.Code)
        {
            case ErrorCode.BrokerPaused:
                return new(
                    CoreTools.Translate("Package operations are paused"),
                    WithDetails(
                        CoreTools.Translate(
                            "The Devolutions Agent is not accepting package operations, usually because no valid package policy is installed. Contact your administrator."),
                        brokerMessage));

            case ErrorCode.ValidationFailed or ErrorCode.BadRequest:
                return new(
                    CoreTools.Translate("The package broker rejected the request"),
                    WithDetails(
                        CoreTools.Translate("The Devolutions Agent did not accept one of the options of this operation."),
                        DescribeErrorDetails(error, brokerMessage)));

            case ErrorCode.Forbidden:
                // Also used when the active policy is outside its validity period.
                return new(
                    CoreTools.Translate("The Devolutions Agent refused this operation"),
                    WithDetails(
                        CoreTools.Translate("The Devolutions Agent does not allow this operation at the moment. Contact your administrator if the problem persists."),
                        DescribeErrorDetails(error, brokerMessage)));

            case ErrorCode.PayloadTooLarge:
                return new(
                    CoreTools.Translate("The request is too large"),
                    CoreTools.Translate(
                        "The options of this operation exceed the size the Devolutions Agent accepts. Shorten the custom arguments or commands, then try again."));
        }

        return exception.Kind switch
        {
            BrokerClientErrorKind.PolicyDenied => new(
                CoreTools.Translate("Operation denied by policy"),
                CoreTools.Translate("Your organization's package policy does not allow this operation.")),
            BrokerClientErrorKind.UnsupportedCapability => new(
                CoreTools.Translate("Operation unsupported by broker"),
                WithDetails(
                    CoreTools.Translate("The Devolutions Agent on this computer does not support this operation or one of its options."),
                    exception.Message)),
            BrokerClientErrorKind.RequestTooLarge => new(
                CoreTools.Translate("The request is too large"),
                CoreTools.Translate(
                    "The options of this operation exceed the size the Devolutions Agent accepts. Shorten the custom arguments or commands, then try again.")),
            BrokerClientErrorKind.Timeout => new(
                CoreTools.Translate("Broker communication error"),
                CoreTools.Translate("The Devolutions Agent did not respond in time. Try again in a moment.")),
            BrokerClientErrorKind.BrokerUnavailable => new(
                CoreTools.Translate("Agent broker unavailable"),
                CoreTools.Translate(
                    "The Devolutions Agent broker is not available. The operation cannot be performed. Please ensure the Devolutions Agent is installed and running.")),
            BrokerClientErrorKind.EmptyResponse or BrokerClientErrorKind.InvalidResponse => new(
                CoreTools.Translate("Broker communication error"),
                CoreTools.Translate("The Devolutions Agent returned an unexpected response.")),
            _ => new(
                CoreTools.Translate("Operation failed via broker"),
                brokerMessage ?? exception.Message),
        };
    }

    private static string? DescribeErrorDetails(ErrorResponse error, string? brokerMessage)
    {
        List<string> lines = [];
        if (brokerMessage is not null)
            lines.Add(brokerMessage);

        foreach (ErrorDetail detail in error.Details ?? [])
        {
            if (!string.IsNullOrWhiteSpace(detail.Message) && detail.Message.Trim() != brokerMessage)
                lines.Add("• " + detail.Message.Trim());
        }

        return lines.Count == 0 ? null : string.Join(Environment.NewLine, lines);
    }

    private static string WithDetails(string summary, string? details) =>
        string.IsNullOrWhiteSpace(details)
            ? summary
            : summary + Environment.NewLine + CoreTools.Translate("Details: {0}", details);
}
