using Devolutions.Now.Policy.Client;
using UniGetUI.PackageEngine.AgentBroker.PolicyWriteElevation;
using UniGetUI.PackageEngine.AgentBroker.PolicyWriteElevation.Interop;

namespace UniGetUI.AgentPolicy.ElevatedHelper;

/// <summary>
/// Options of the SDK pipe transport used for the elevated policy replacement.
/// </summary>
internal static class ElevatedBrokerTransport
{
    /// <remarks>
    /// The SDK opens the pipe with read and write-data access only, with identification-level
    /// impersonation, and verifies that the server is the Agent service running as LocalSystem.
    /// <see cref="AuthenticateServer"/> also requires its executable to be elevated, in a protected
    /// location and Authenticode-trusted. A replacement is not idempotent, so it is never resent, and a
    /// connection closed mid-response leaves its outcome unknown.
    /// </remarks>
    public static NamedPipeBrokerTransportOptions Options { get; } = new()
    {
        VerifyServer = true,
        ServerAuthenticator = AuthenticateServer,
        ImpersonationLevel = System.Security.Principal.TokenImpersonationLevel.Identification,
        MaxResponseBodyBytes = NamedPipeBrokerTransportOptions.DefaultMaxResponseBodyBytes,
        MaxBusyRetries = 0,
        IncompleteResponseErrorKind = BrokerClientErrorKind.BrokerUnavailable,
    };

    /// <summary>
    /// Requires the pipe server process, held open by the transport, to run elevated as an
    /// administrator from a protected, Authenticode-trusted executable. The returned location
    /// verification is kept until the exchange completes.
    /// </summary>
    internal static ValueTask<IDisposable?> AuthenticateServer(
        BrokerPipeServerContext context,
        CancellationToken cancellationToken)
    {
        string path = context.Endpoint;
        if (context.ServerProcess is not { IsInvalid: false } process
            || context.ServerProcessId is not { } serverProcessId
            || !WindowsProcessInspector.TryGetProcessId(
                process.DangerousGetHandle(),
                out uint heldProcessId)
            || heldProcessId != (uint)serverProcessId
            || !WindowsProcessInspector.TryGetImagePath(
                process.DangerousGetHandle(),
                out string? imagePath)
            || (imagePath = WindowsProcessInspector.TryGetCanonicalPath(imagePath)) is null
            || !WindowsProcessInspector.TryGetTokenElevation(
                process.DangerousGetHandle(),
                out bool elevated,
                out bool administrator)
            || !elevated
            || !administrator)
        {
            throw Failure($"The package broker identity could not be verified for {path}.", path);
        }

        cancellationToken.ThrowIfCancellationRequested();
        PolicyElevationLocationVerification location =
            new WindowsProtectedLocationVerifier().VerifyExecutable(imagePath);
        try
        {
            if (!location.IsProtected
                || !WindowsProcessInspector.PathsAreEqual(location.CanonicalHelperPath, imagePath))
            {
                throw Failure(
                    $"The package broker executable is not in a protected location for {path}.",
                    path);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!new WindowsAuthenticodeTrustVerifier().VerifyExecutable(imagePath).IsTrusted)
            {
                throw Failure($"The package broker publisher could not be verified for {path}.", path);
            }

            return ValueTask.FromResult<IDisposable?>(location);
        }
        catch
        {
            location.Dispose();
            throw;
        }
    }

    private static BrokerClientException Failure(string message, string path) =>
        new(BrokerClientErrorKind.ServerVerificationFailed, message, path);
}
