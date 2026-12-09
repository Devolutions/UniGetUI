using Devolutions.Now.Policy.Api;
using Devolutions.Now.Policy.Client;

namespace UniGetUI.PackageEngine.AgentBroker.PolicyWriteElevation;

/// <summary>Recognizes the broker's busy reply. Linked into the elevated helper.</summary>
internal static class BrokerBusyReply
{
    /// <summary>
    /// True when the broker refused the request because it is over its connection limit, a
    /// rejection that started no work. Brokers before <see cref="ErrorCode.BrokerBusy"/> answer
    /// it with <see cref="ErrorCode.BrokerPaused"/>, which they also use for "no valid policy";
    /// only their busy reply says so in its message.
    /// </summary>
    public static bool Is(BrokerClientException exception) =>
        exception.BrokerError is { } error
        && (error.Code is ErrorCode.BrokerBusy
            || (error.Code is ErrorCode.BrokerPaused
                && error.Message?.Contains("busy", StringComparison.OrdinalIgnoreCase) is true));
}
