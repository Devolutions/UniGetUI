using Devolutions.Now.Policy.Api;
using Devolutions.Now.Policy.Client;

namespace UniGetUI.PackageEngine.AgentBroker;

internal static class BrokerPolicyFailure
{
    public static bool IsTransportUnavailable(BrokerClientException exception) =>
        exception.Kind is BrokerClientErrorKind.BrokerUnavailable or BrokerClientErrorKind.Timeout
        // Client 2026.9.3 reports named-pipe EOF (including a truncated body) as InvalidResponse
        // without a status. Errors parsing a received body always carry its HTTP status.
        || (exception.Kind is BrokerClientErrorKind.InvalidResponse or BrokerClientErrorKind.EmptyResponse
            && exception.StatusCode is null
            && exception.BrokerError is null);

    public static bool IsClientNotAuthenticated(BrokerClientException exception) =>
        exception.StatusCode is 401
        || exception.BrokerError?.Code is ErrorCode.Unauthorized or ErrorCode.Unauthenticated;

    /// <summary>
    /// True when the broker refused the request because it is over its connection limit, a
    /// rejection that started no work. Brokers before <see cref="ErrorCode.BrokerBusy"/> answer
    /// it with <see cref="ErrorCode.BrokerPaused"/>, which they also use for "no valid policy";
    /// only their busy reply says so in its message.
    /// </summary>
    public static bool IsBusy(BrokerClientException exception) =>
        exception.BrokerError is { } error
        && (error.Code is ErrorCode.BrokerBusy
            || (error.Code is ErrorCode.BrokerPaused
                && error.Message?.Contains("busy", StringComparison.OrdinalIgnoreCase) is true));

    public static bool IsAccessDenied(BrokerClientException exception) =>
        exception.BrokerError is { } error
        && (exception.StatusCode is 401 or 403
            || error.Code is ErrorCode.Unauthorized or ErrorCode.Forbidden
                or ErrorCode.Unauthenticated or ErrorCode.AdministratorRequired);
}
