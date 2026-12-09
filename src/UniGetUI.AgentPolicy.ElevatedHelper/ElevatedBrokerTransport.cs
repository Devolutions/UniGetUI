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
    /// How long the other services' checks may still run once one service's executable is
    /// verified. A check still running then is left to the connection, in case that service
    /// serves the pipe.
    /// </summary>
    internal static readonly TimeSpan OtherServicesBudget = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Verifies the executable of every running Agent service. Returns null when none runs, which
    /// leaves verification to the connection.
    /// </summary>
    public static VerifiedBrokerExecutable? Create(string path, CancellationToken cancellationToken) =>
        Create(
            () => FindRunningServiceImages(ElevatedBrokerTransport.Options.ServerServiceNames),
            image => ElevatedBrokerTransport.VerifyExecutable(image, path, cancellationToken),
            OtherServicesBudget);

    /// <param name="verifyExecutable">
    /// Returns a pin for a trusted executable, and throws a
    /// <see cref="BrokerClientErrorKind.ServerVerificationFailed"/> failure for an untrusted one.
    /// </param>
    /// <param name="otherServicesBudget">
    /// How long to keep waiting for the remaining checks once one executable is verified.
    /// </param>
    internal static VerifiedBrokerExecutable? Create(
        Func<IReadOnlyList<string>> findServiceImages,
        Func<string, IDisposable> verifyExecutable,
        TimeSpan otherServicesBudget)
    {
        var images = new List<string>();
        foreach (string image in findServiceImages())
        {
            if (!images.Any(known => WindowsProcessInspector.PathsAreEqual(known, image)))
                images.Add(image);
        }

        if (images.Count == 0)
            return null;

        // Checked concurrently, so that a slow revocation check of a service that does not serve
        // the pipe cannot use up the time the one that does needs.
        Task<IDisposable>[] checks =
        [
            .. images.Select(image => Task.Run(() => verifyExecutable(image), CancellationToken.None)),
        ];
        WaitForChecks(checks, otherServicesBudget);

        var verified = new List<(string Path, IDisposable Pin)>();
        var rejected = new List<string>();
        Exception? failure = null;
        for (int index = 0; index < checks.Length; index++)
        {
            Task<IDisposable> check = checks[index];
            // One snapshot: a pending check may complete while it is being classified.
            switch (check.Status)
            {
                case TaskStatus.RanToCompletion:
                    verified.Add((images[index], check.Result));
                    break;
                case TaskStatus.Faulted
                    when check.Exception!.InnerException is BrokerClientException
                    {
                        Kind: BrokerClientErrorKind.ServerVerificationFailed,
                    }:
                    // Only matters if this service serves the pipe; the other one may.
                    rejected.Add(images[index]);
                    break;
                case TaskStatus.Faulted:
                    failure ??= check.Exception!.InnerException ?? check.Exception;
                    break;
                case TaskStatus.Canceled:
                    failure ??= new OperationCanceledException();
                    break;
                default:
                    // Still running: release its pin when it completes, even if that is right
                    // now. The connected server is verified in band if it runs this executable.
                    _ = check.ContinueWith(
                        static late =>
                        {
                            if (late.IsCompletedSuccessfully)
                                late.Result.Dispose();
                            else
                                _ = late.Exception;
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    break;
            }
        }

        if (failure is not null)
        {
            foreach ((_, IDisposable pin) in verified)
                pin.Dispose();
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return new VerifiedBrokerExecutable(verified, rejected);
    }

    /// <summary>
    /// Waits for every check, but no longer than <paramref name="otherServicesBudget"/> after the
    /// first executable is verified.
    /// </summary>
    private static void WaitForChecks(Task<IDisposable>[] checks, TimeSpan otherServicesBudget)
    {
        Task all = Task.WhenAll(checks);
        var firstVerified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (Task<IDisposable> check in checks)
        {
            _ = check.ContinueWith(
                completed =>
                {
                    if (completed.IsCompletedSuccessfully)
                        firstVerified.TrySetResult();
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        Task.WaitAny(all, firstVerified.Task);
        if (!all.IsCompleted)
            Task.WaitAny([all], otherServicesBudget);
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
