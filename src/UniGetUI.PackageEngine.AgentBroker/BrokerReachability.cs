using System.ComponentModel;
using Devolutions.Now.Policy.Api;
using Devolutions.Now.Policy.Client;

namespace UniGetUI.PackageEngine.AgentBroker;

public enum BrokerUnreachableCause
{
    Unknown,
    NotListening,
    ConnectionClosed,
    /// <summary>The pipe server could not be confirmed to be the Devolutions Agent service; nothing was sent.</summary>
    ServerNotVerified,
}

public static class BrokerReachability
{
    private const int DiagnosticResponseBodyBytes = 65536;
    private const int ErrorBrokenPipe = 109;
    private const int ErrorNoData = 232;
    private const int ErrorPipeNotConnected = 233;

    public static bool BrokerPipeExists()
    {
        if (!OperatingSystem.IsWindows())
            return true;

        try
        {
            return Directory.EnumerateFiles(@"\\.\pipe\", BrokerApi.DefaultPipeName).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    public static BrokerUnreachableCause Diagnose(BrokerClientException exception, Func<bool> brokerPipeExists)
    {
        if (!brokerPipeExists())
            return BrokerUnreachableCause.NotListening;

        if (BrokerFailureDescriber.IsServerNotVerified(exception))
            return BrokerUnreachableCause.ServerNotVerified;

        return IsConnectionClosed(exception)
            ? BrokerUnreachableCause.ConnectionClosed
            : BrokerUnreachableCause.Unknown;
    }

    // The SDK transport reports a connection the broker closed before answering as BrokerUnavailable,
    // without a status, caused by end of stream (no inner exception) or a pipe the server closed. An
    // inaccessible pipe, a failed server verification or a timeout is reported otherwise.
    private static bool IsConnectionClosed(BrokerClientException exception) =>
        exception.Kind == BrokerClientErrorKind.BrokerUnavailable
        && exception.StatusCode is null
        && exception.InnerException switch
        {
            null => true,
            Win32Exception win32 => IsPipeClosedError(win32.NativeErrorCode),
            IOException io => IsPipeClosedError(io.HResult & 0xFFFF),
            _ => false,
        };

    private static bool IsPipeClosedError(int error) =>
        error is ErrorBrokenPipe or ErrorNoData or ErrorPipeNotConnected;

    public static Task<BrokerUnreachableCause> DiagnoseAsync(CancellationToken cancellationToken) =>
        OperatingSystem.IsWindows()
            ? DiagnoseAsync(BrokerPipeExists, CreateDiagnosticClient, cancellationToken)
            : Task.FromResult(BrokerUnreachableCause.Unknown);

    internal static async Task<BrokerUnreachableCause> DiagnoseAsync(
        Func<bool> brokerPipeExists,
        Func<BrokerClient> clientFactory,
        CancellationToken cancellationToken)
    {
        if (!brokerPipeExists())
            return BrokerUnreachableCause.NotListening;

        try
        {
            using BrokerClient client = clientFactory();
            await client.GetHealth(cancellationToken).ConfigureAwait(false);
            return BrokerUnreachableCause.Unknown;
        }
        catch (BrokerClientException ex)
        {
            return Diagnose(ex, brokerPipeExists);
        }
    }

    internal static NamedPipeBrokerTransportOptions DiagnosticTransportOptions { get; } = new()
    {
        MaxResponseBodyBytes = DiagnosticResponseBodyBytes,
    };

    private static BrokerClient CreateDiagnosticClient() =>
        BrokerClientFactory.Create(Elevation.Standard, namedPipeTransport: DiagnosticTransportOptions);
}
