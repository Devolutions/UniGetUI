using Devolutions.Now.Policy.Api;
using Devolutions.Now.Policy.Client;
using UniGetUI.PackageEngine.AgentBroker.PolicyWriteElevation;

namespace UniGetUI.PackageEngine.AgentBroker;

internal static class BrokerPolicyFailure
{
    public static bool IsTransportUnavailable(BrokerClientException exception) =>
        exception.Kind is BrokerClientErrorKind.BrokerUnavailable or BrokerClientErrorKind.Timeout
            // The pipe server is not the Agent service, or that could not be established. Callers
            // that can show why check BrokerFailureDescriber.IsServerNotVerified first.
            or BrokerClientErrorKind.ServerVerificationFailed
            or BrokerClientErrorKind.ServerAuthenticationFailed
        // Client 2026.9.3 reports named-pipe EOF (including a truncated body) as InvalidResponse
        // without a status. Errors parsing a received body always carry its HTTP status.
        || (exception.Kind is BrokerClientErrorKind.InvalidResponse or BrokerClientErrorKind.EmptyResponse
            && exception.StatusCode is null
            && exception.BrokerError is null);

    public static bool IsClientNotAuthenticated(BrokerClientException exception) =>
        exception.StatusCode is 401
        || exception.BrokerError?.Code is ErrorCode.Unauthorized or ErrorCode.Unauthenticated;

    /// <summary>True when the broker refused the request as busy; see <see cref="BrokerBusyReply"/>.</summary>
    public static bool IsBusy(BrokerClientException exception) => BrokerBusyReply.Is(exception);

    public static bool IsAccessDenied(BrokerClientException exception) =>
        exception.BrokerError is { } error
        && (exception.StatusCode is 401 or 403
            || error.Code is ErrorCode.Unauthorized or ErrorCode.Forbidden
                or ErrorCode.Unauthenticated or ErrorCode.AdministratorRequired);
}
