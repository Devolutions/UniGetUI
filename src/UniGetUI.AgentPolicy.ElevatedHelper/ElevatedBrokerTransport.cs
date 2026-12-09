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
    /// Options whose server authentication accepts a pre-verified executable without verifying
    /// it again. The caller keeps <paramref name="verified"/> alive for the whole exchange.
    /// </summary>
    public static NamedPipeBrokerTransportOptions For(VerifiedBrokerExecutable? verified) =>
        verified is null
            ? Options
            : Options with
            {
                ServerAuthenticator = (context, cancellationToken) =>
                    Authenticate(context, verified, cancellationToken),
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
            path,
            image => VerifyExecutable(image, path, cancellationToken)));
    }

    /// <summary>
    /// Accepts a server whose executable was verified before connecting, and refuses one whose
    /// executable failed that verification. Any other executable, for example after an Agent
    /// service restarted from another path, is verified in band.
    /// </summary>
    internal static IDisposable? AuthenticateImage(
        string imagePath,
        VerifiedBrokerExecutable? verified,
        string path,
        Func<string, IDisposable> verifyInBand)
    {
        if (verified?.IsVerified(imagePath) is true)
            return null;

        if (verified?.IsRejected(imagePath) is true)
            throw Failure($"The package broker executable could not be verified for {path}.", path);

        return verifyInBand(imagePath);
    }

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
/// The executables of the running Agent services, verified before the broker pipe is opened, and
/// pinned (with their directories) until this is disposed. Either service may serve the pipe, so
/// every running one is checked; the connected server is then matched against them.
/// </summary>
internal sealed class VerifiedBrokerExecutable : IDisposable
{
    private readonly IReadOnlyList<(string Path, IDisposable Pin)> _verified;
    private readonly IReadOnlyList<string> _rejected;

    private VerifiedBrokerExecutable(
        IReadOnlyList<(string Path, IDisposable Pin)> verified,
        IReadOnlyList<string> rejected)
    {
        _verified = verified;
        _rejected = rejected;
    }

    public bool IsVerified(string imagePath) =>
        _verified.Any(entry => WindowsProcessInspector.PathsAreEqual(entry.Path, imagePath));

    public bool IsRejected(string imagePath) =>
        _rejected.Any(rejected => WindowsProcessInspector.PathsAreEqual(rejected, imagePath));

    /// <summary>
    /// Verifies the executable of every running Agent service. Returns null when none runs, which
    /// leaves verification to the connection.
    /// </summary>
    public static VerifiedBrokerExecutable? Create(string path, CancellationToken cancellationToken) =>
        Create(
            () => FindRunningServiceImages(ElevatedBrokerTransport.Options.ServerServiceNames),
            image => ElevatedBrokerTransport.VerifyExecutable(image, path, cancellationToken));

    /// <param name="verifyExecutable">
    /// Returns a pin for a trusted executable, and throws a
    /// <see cref="BrokerClientErrorKind.ServerVerificationFailed"/> failure for an untrusted one.
    /// </param>
    internal static VerifiedBrokerExecutable? Create(
        Func<IReadOnlyList<string>> findServiceImages,
        Func<string, IDisposable> verifyExecutable)
    {
        IReadOnlyList<string> images = findServiceImages();
        if (images.Count == 0)
            return null;

        var verified = new List<(string Path, IDisposable Pin)>();
        var rejected = new List<string>();
        try
        {
            foreach (string image in images)
            {
                if (verified.Any(entry => WindowsProcessInspector.PathsAreEqual(entry.Path, image))
                    || rejected.Any(path => WindowsProcessInspector.PathsAreEqual(path, image)))
                {
                    continue;
                }

                try
                {
                    verified.Add((image, verifyExecutable(image)));
                }
                catch (BrokerClientException ex) when (ex.Kind == BrokerClientErrorKind.ServerVerificationFailed)
                {
                    // Only matters if this service serves the pipe; the other one may.
                    rejected.Add(image);
                }
            }

            var result = new VerifiedBrokerExecutable(verified, rejected);
            verified = [];
            return result;
        }
        finally
        {
            foreach ((_, IDisposable pin) in verified)
                pin.Dispose();
        }
    }

    private static List<string> FindRunningServiceImages(IReadOnlyList<string> serviceNames)
    {
        var images = new List<string>();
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
                images.Add(imagePath);
        }

        return images;
    }

    public void Dispose()
    {
        foreach ((_, IDisposable pin) in _verified)
            pin.Dispose();
    }
}
