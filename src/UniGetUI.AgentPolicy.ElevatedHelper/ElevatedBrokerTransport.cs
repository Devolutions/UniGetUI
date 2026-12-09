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
/// than the broker waits for a request on a connected pipe, so the running Agent service's
/// executable is verified before connecting (<see cref="VerifiedBrokerExecutable"/>), and the
/// connected server only has to match it. A replacement is not idempotent, so it is never resent,
/// and a connection closed mid-response leaves its outcome unknown.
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
    /// Options whose server authentication accepts the pre-verified executable without verifying
    /// it again. The caller keeps <paramref name="verified"/> alive for the whole exchange.
    /// </summary>
    public static NamedPipeBrokerTransportOptions For(VerifiedBrokerExecutable? verified) =>
        verified is null
            ? Options
            : Options with
            {
                ServerAuthenticator = (context, cancellationToken) =>
                    Authenticate(context, verified.CanonicalPath, cancellationToken),
            };

    /// <summary>Authenticates the pipe server with a full in-band verification of its executable.</summary>
    internal static ValueTask<IDisposable?> AuthenticateServer(
        BrokerPipeServerContext context,
        CancellationToken cancellationToken) =>
        Authenticate(context, preverifiedPath: null, cancellationToken);

    private static ValueTask<IDisposable?> Authenticate(
        BrokerPipeServerContext context,
        string? preverifiedPath,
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
            preverifiedPath,
            image => VerifyExecutable(image, path, cancellationToken)));
    }

    /// <summary>
    /// Accepts a server whose executable is the pre-verified one. Otherwise, for example when the
    /// Agent service restarted from another path, verifies the server's executable in band.
    /// </summary>
    internal static IDisposable? AuthenticateImage(
        string imagePath,
        string? preverifiedPath,
        Func<string, IDisposable> verifyInBand) =>
        preverifiedPath is not null && WindowsProcessInspector.PathsAreEqual(preverifiedPath, imagePath)
            ? null
            : verifyInBand(imagePath);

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
/// The executable of the running Agent service, verified before the broker pipe is opened, and
/// pinned (with its directories) until this is disposed.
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

    /// <summary>
    /// Verifies the executable of the first running Agent service. Returns null when no such
    /// service runs, which leaves verification to the connection, and throws a
    /// <see cref="BrokerClientErrorKind.ServerVerificationFailed"/> failure when the executable
    /// is not trusted.
    /// </summary>
    public static VerifiedBrokerExecutable? Create(string path, CancellationToken cancellationToken) =>
        Create(
            () => FindRunningServiceImage(ElevatedBrokerTransport.Options.ServerServiceNames),
            image => ElevatedBrokerTransport.VerifyExecutable(image, path, cancellationToken));

    internal static VerifiedBrokerExecutable? Create(
        Func<string?> findServiceImage,
        Func<string, IDisposable> verifyExecutable)
    {
        string? imagePath = findServiceImage();
        return imagePath is null ? null : new(imagePath, verifyExecutable(imagePath));
    }

    private static string? FindRunningServiceImage(IReadOnlyList<string> serviceNames)
    {
        foreach (string serviceName in serviceNames)
        {
            if (!WindowsProcessInspector.TryGetRunningServiceProcessId(serviceName, out uint processId))
                continue;

            using var process = PolicyElevationNative.OpenProcess(
                PolicyElevationNative.ProcessQueryLimitedInformation,
                false,
                processId);
            if (process.IsInvalid)
                continue;

            if (ElevatedBrokerTransport.TryReadElevatedImagePath(process.DangerousGetHandle()) is { } imagePath)
                return imagePath;
        }

        return null;
    }

    public void Dispose() => _pin.Dispose();
}
