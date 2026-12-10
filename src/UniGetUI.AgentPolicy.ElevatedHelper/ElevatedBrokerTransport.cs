using System.Security.Principal;
using Devolutions.Now.Policy.Client;
using UniGetUI.PackageEngine.AgentBroker.PolicyWriteElevation.Interop;

namespace UniGetUI.AgentPolicy.ElevatedHelper;

/// <summary>
/// Options of the SDK pipe transport used for the elevated policy replacement.
/// </summary>
/// <remarks>
/// The SDK opens the pipe with read and write-data access only, with identification-level
/// impersonation, and verifies that the server is the Agent service running as LocalSystem. On
/// top of that, the server's executable must run elevated as an administrator from a protected,
/// Authenticode-trusted location. Authenticode may go online for revocation, which can take longer
/// than the broker waits for a request on a connected pipe. So the helper first connects without
/// sending anything to learn which executable serves the pipe, verifies that executable with no
/// such limit (<see cref="VerifiedBrokerExecutable"/>), then connects again, and the connected
/// server only has to match it. A replacement is not idempotent, so it is never resent, and a
/// connection closed mid-response leaves its outcome unknown.
/// </remarks>
internal static class ElevatedBrokerTransport
{
    /// <summary>Options without a pre-verified executable: the server is verified in band.</summary>
    public static NamedPipeBrokerTransportOptions Options { get; } = new()
    {
        VerifyServer = true,
        ServerAuthenticator = AuthenticateServer,
        ImpersonationLevel = TokenImpersonationLevel.Identification,
        MaxResponseBodyBytes = NamedPipeBrokerTransportOptions.DefaultMaxResponseBodyBytes,
        MaxBusyRetries = 0,
        IncompleteResponseErrorKind = BrokerClientErrorKind.BrokerUnavailable,
    };

    /// <summary>
    /// Options whose server authentication accepts a pre-verified executable without verifying
    /// it again. The caller keeps <paramref name="verified"/> alive for the whole exchange.
    /// <paramref name="onAuthenticated"/> runs once the server is authenticated: the request is
    /// written only after that, so a failure before it means nothing was sent.
    /// </summary>
    public static NamedPipeBrokerTransportOptions For(
        VerifiedBrokerExecutable? verified,
        Action? onAuthenticated = null)
    {
        BrokerPipeServerAuthenticator authenticator = verified is null
            ? AuthenticateServer
            : (context, cancellationToken) => Authenticate(context, verified, cancellationToken);
        return verified is null && onAuthenticated is null
            ? Options
            : Options with
            {
                ServerAuthenticator = onAuthenticated is null
                    ? authenticator
                    : NotifyOnSuccess(authenticator, onAuthenticated),
            };
    }

    /// <summary>
    /// Runs <paramref name="onAuthenticated"/> when <paramref name="authenticator"/> accepts the
    /// server in time. An authentication the transport stopped waiting for does not count.
    /// </summary>
    /// <remarks>
    /// The transport's deadline can still expire between this report and the transport seeing the
    /// result, in which case nothing is written although success was reported. The write is then
    /// reported as unknown, never as not sent: the error is only ever on the safe side.
    /// </remarks>
    internal static BrokerPipeServerAuthenticator NotifyOnSuccess(
        BrokerPipeServerAuthenticator authenticator,
        Action onAuthenticated) =>
        async (context, cancellationToken) =>
        {
            IDisposable? result = await authenticator(context, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                result?.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
            }

            onAuthenticated();
            return result;
        };

    /// <summary>Authenticates the pipe server with a full in-band verification of its executable.</summary>
    internal static ValueTask<IDisposable?> AuthenticateServer(
        BrokerPipeServerContext context,
        CancellationToken cancellationToken) =>
        Authenticate(context, verified: null, cancellationToken);

    private static ValueTask<IDisposable?> Authenticate(
        BrokerPipeServerContext context,
        VerifiedBrokerExecutable? verified,
        CancellationToken cancellationToken)
    {
        string path = context.Endpoint;
        if (context.ServerProcess is not { IsInvalid: false } process
            || context.ServerProcessId is not { } serverProcessId
            || !WindowsProcessInspector.TryGetProcessId(process.DangerousGetHandle(), out uint heldProcessId)
            || heldProcessId != (uint)serverProcessId
            || TryReadElevatedImagePath(process.DangerousGetHandle()) is not { } imagePath)
        {
            throw Failure($"The package broker identity could not be verified for {path}.", path);
        }

        return ValueTask.FromResult(AuthenticateImage(
            imagePath,
            verified,
            image => VerifyExecutable(image, path, cancellationToken)));
    }

    /// <summary>
    /// Accepts a server whose executable was verified before connecting. Any other executable,
    /// for example after the Agent service restarted from another path, is verified in band.
    /// </summary>
    internal static IDisposable? AuthenticateImage(
        string imagePath,
        VerifiedBrokerExecutable? verified,
        Func<string, IDisposable> verifyInBand) =>
        verified?.IsVerified(imagePath) is true ? null : verifyInBand(imagePath);

    /// <summary>
    /// Connects to the broker pipe and reads the executable of the process serving it, then drops
    /// the connection before sending anything. The SDK checks that the server is the Agent service
    /// (<see cref="NamedPipeBrokerTransportOptions.VerifyServer"/>) before the executable is read.
    /// Returns null when the pipe cannot be reached or its server cannot be identified, which
    /// leaves verification to the real connection.
    /// </summary>
    internal static async Task<string?> FindPipeServerImageAsync(
        NamedPipeBrokerTransportOptions options,
        CancellationToken cancellationToken)
    {
        string? image = null;
        using var transport = new NamedPipeBrokerTransport(options with
        {
            MaxBusyRetries = 0,
            ServerAuthenticator = (context, _) =>
            {
                if (context.ServerProcess is { IsInvalid: false } process
                    && context.ServerProcessId is { } serverProcessId
                    && WindowsProcessInspector.TryGetProcessId(process.DangerousGetHandle(), out uint heldProcessId)
                    && heldProcessId == (uint)serverProcessId)
                {
                    image = TryReadElevatedImagePath(process.DangerousGetHandle());
                }

                // Refusing the server here is what keeps the request from being written.
                throw new PipeServerIdentified();
            },
        });

        try
        {
            await transport.Send(
                new BrokerTransportRequest
                {
                    Method = "GET",
                    Path = "/v1/health",
                    Headers = new Dictionary<string, string>(),
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (BrokerClientException)
        {
        }

        return image;
    }

    private sealed class PipeServerIdentified : Exception;
    /// <summary>The canonical image path of a process running elevated as an administrator, or null.</summary>
    internal static string? TryReadElevatedImagePath(nint process) =>
        WindowsProcessInspector.TryGetImagePath(process, out string? imagePath)
        && WindowsProcessInspector.TryGetCanonicalPath(imagePath) is { } canonical
        && WindowsProcessInspector.TryGetTokenElevation(process, out bool elevated, out bool administrator)
        && elevated
        && administrator
            ? canonical
            : null;

    /// <summary>
    /// Requires the executable to be in a protected location and Authenticode-trusted. The
    /// returned verification pins the executable and its directories until it is disposed.
    /// </summary>
    internal static PolicyElevationLocationVerification VerifyExecutable(
        string imagePath,
        string path,
        CancellationToken cancellationToken)
    {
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

            return location;
        }
        catch
        {
            location.Dispose();
            throw;
        }
    }

    internal static BrokerClientException Failure(string message, string path) =>
        new(BrokerClientErrorKind.ServerVerificationFailed, message, path);
}

/// <summary>
/// The executable of the process serving the broker pipe, verified before the real connection
/// is opened, and pinned (with its directories) until this is disposed.
/// </summary>
internal sealed class VerifiedBrokerExecutable : IDisposable
{
    private readonly IDisposable _pin;

    private VerifiedBrokerExecutable(string canonicalPath, IDisposable pin)
    {
        CanonicalPath = canonicalPath;
        _pin = pin;
    }

    public string CanonicalPath { get; }

    public bool IsVerified(string imagePath) =>
        WindowsProcessInspector.PathsAreEqual(CanonicalPath, imagePath);

    /// <summary>
    /// Finds the executable serving the broker pipe and verifies it, without the few seconds'
    /// limit of a connected pipe. Returns null when the server could not be identified, which
    /// leaves verification to the connection, and throws a
    /// <see cref="BrokerClientErrorKind.ServerVerificationFailed"/> failure when it is untrusted.
    /// </summary>
    public static Task<VerifiedBrokerExecutable?> CreateAsync(
        string path,
        CancellationToken cancellationToken) =>
        CreateAsync(
            token => ElevatedBrokerTransport.FindPipeServerImageAsync(ElevatedBrokerTransport.Options, token),
            executable => ElevatedBrokerTransport.VerifyExecutable(executable, path, cancellationToken),
            IdentificationAttempts,
            IdentificationRetryDelay,
            cancellationToken);

    internal const int IdentificationAttempts = 3;
    internal static readonly TimeSpan IdentificationRetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Retries identifying the pipe server, which fails while the pipe is briefly unavailable,
    /// so that verification stays out of the connected pipe's few-second deadline whenever it can.
    /// </summary>
    internal static async Task<VerifiedBrokerExecutable?> CreateAsync(
        Func<CancellationToken, Task<string?>> findImage,
        Func<string, IDisposable> verifyExecutable,
        int attempts,
        TimeSpan retryDelay,
        CancellationToken cancellationToken)
    {
        string? image = null;
        for (int attempt = 1; image is null && attempt <= attempts; attempt++)
        {
            if (attempt > 1)
                await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);

            image = await findImage(cancellationToken).ConfigureAwait(false);
        }

        return Create(image, verifyExecutable);
    }

    /// <param name="verifyExecutable">
    /// Returns a pin for a trusted executable, and throws for an untrusted one.
    /// </param>
    internal static VerifiedBrokerExecutable? Create(
        string? imagePath,
        Func<string, IDisposable> verifyExecutable) =>
        imagePath is null ? null : new(imagePath, verifyExecutable(imagePath));

    public void Dispose() => _pin.Dispose();
}
