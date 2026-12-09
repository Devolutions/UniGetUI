using System.Text.Json;
using Devolutions.Now.Policy.Api;
using Devolutions.Now.Policy.Client;
using UniGetUI.PackageEngine.AgentBroker.PolicyWriteElevation;
using UniGetUI.PackageEngine.AgentBroker.PolicyWriteElevation.Interop;

namespace UniGetUI.AgentPolicy.ElevatedHelper;

/// <summary>
/// Turns the single broker replacement call into the bounded response frame contract.
/// </summary>
internal static class PolicyReplacementExecutor
{
    public static async Task<PolicyElevationResponseMessage> ExecuteAsync(
        PolicyElevationRequestMessage request,
        string effectiveUser,
        CancellationToken cancellationToken)
    {
        var response = new PolicyElevationResponseMessage
        {
            ProtocolVersion = PolicyElevationProtocol.Version,
            RequestId = request.RequestId,
        };

        // The request is written only once the server is authenticated; before that, nothing was sent.
        int authenticated = 0;
        try
        {
            using VerifiedBrokerExecutable? verified = await VerifyBrokerExecutableAsync(cancellationToken)
                .ConfigureAwait(false);
            using var transport = new NamedPipeBrokerTransport(ElevatedBrokerTransport.For(
                verified,
                () => Volatile.Write(ref authenticated, 1)));
            BrokerClientOptions options = CreateClientOptions(effectiveUser, transport);
            using var client = new BrokerClient(options);

            PolicyReplacementResponse replacement =
                await PolicyElevationReplacementDispatcher.DispatchAsync(
                    request,
                    client.ReplacePolicy,
                    cancellationToken).ConfigureAwait(false);

            response.Disposition = PolicyElevationDisposition.Committed;
            response.CommittedStoreToken = replacement.Management.StoreToken;
            PolicyElevationFrame.ValidateResponse(response);
            return response;
        }
        catch (BrokerClientException ex)
        {
            response.Disposition = GetFailureDisposition(ex, Volatile.Read(ref authenticated) == 1);
            response.BrokerStatusCode = ex.StatusCode;
            response.BrokerErrorCode = Truncate(
                GetFailureCode(ex, Volatile.Read(ref authenticated) == 1),
                PolicyElevationProtocol.MaxBrokerErrorCodeCharacters);
            if (response.Disposition == PolicyElevationDisposition.Rejected
                && ex.BrokerError is
                {
                    Code: ErrorCode.StalePolicyStoreToken,
                    Management: not null,
                } stale)
            {
                response.ConflictStoreToken = stale.Management.StoreToken;
                response.ConflictState = stale.Management.State switch
                {
                    PolicyManagementState.Active => PolicyElevationManagementState.Active,
                    PolicyManagementState.Missing => PolicyElevationManagementState.Missing,
                    PolicyManagementState.Invalid => PolicyElevationManagementState.Invalid,
                    _ => throw new InvalidDataException("The stale response carried an invalid management state."),
                };
                response.ConflictPolicyId = stale.Management.Policy?.Metadata.Id;
            }
            return response;
        }
        catch (OperationCanceledException)
        {
            bool mayHaveBeenSent = Volatile.Read(ref authenticated) == 1;
            response.Disposition = mayHaveBeenSent
                ? PolicyElevationDisposition.Unknown
                : PolicyElevationDisposition.Rejected;
            response.BrokerErrorCode = mayHaveBeenSent
                ? BrokerClientErrorKind.Timeout.ToString()
                : PolicyElevationProtocol.BrokerNotReachedErrorCode;
            return response;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException)
        {
            response.Disposition = PolicyElevationDisposition.Unknown;
            response.BrokerErrorCode = BrokerClientErrorKind.InvalidResponse.ToString();
            return response;
        }
    }

    /// <summary>
    /// Verifies the executable serving the broker pipe before the request connection is opened,
    /// within the exchange budget rather than the few seconds the broker waits for a request.
    /// </summary>
    private static async Task<VerifiedBrokerExecutable?> VerifyBrokerExecutableAsync(
        CancellationToken cancellationToken)
    {
        const string path = "/v1/policy";
        PolicyElevationHelperSynchronousStageResult<VerifiedBrokerExecutable?> verification =
            await PolicyElevationHelperSynchronousStageRunner.RunAsync(
                // WinVerifyTrust cannot be cancelled, so it runs where it can be abandoned.
                () => VerifiedBrokerExecutable.CreateAsync(path, cancellationToken).GetAwaiter().GetResult(),
                cancellationToken,
                static abandoned => abandoned?.Dispose()).ConfigureAwait(false);
        return verification.Completed
            ? verification.Value
            : throw ElevatedBrokerTransport.Failure(
                $"Verifying the package broker executable did not finish in time for {path}; nothing was sent.",
                path);
    }

    /// <summary>
    /// The code reported for a failed write. A transport failure before the server was
    /// authenticated is reported as <see cref="PolicyElevationProtocol.BrokerNotReachedErrorCode"/>,
    /// so that it cannot be mistaken for the broker's own rejection codes.
    /// </summary>
    internal static string GetFailureCode(BrokerClientException exception, bool requestMayHaveBeenSent) =>
        !requestMayHaveBeenSent
        && exception.BrokerError is null
        && exception.Kind is not (BrokerClientErrorKind.ServerVerificationFailed or BrokerClientErrorKind.ServerAuthenticationFailed)
            ? PolicyElevationProtocol.BrokerNotReachedErrorCode
            : GetBrokerErrorCode(exception);

    /// <summary>
    /// The code the unelevated editor receives. Only the code crosses the elevation channel, so an
    /// older broker's busy reply, which reuses BrokerPaused, is reported as BrokerBusy here while
    /// its message is still available.
    /// </summary>
    internal static string GetBrokerErrorCode(BrokerClientException exception) =>
        exception.BrokerError is null
            ? exception.Kind.ToString()
            : BrokerBusyReply.Is(exception)
                ? nameof(ErrorCode.BrokerBusy)
                : exception.BrokerError.Code.ToString();

    /// <param name="requestMayHaveBeenSent">
    /// False when the server was never authenticated, so no request byte was written: whatever the
    /// failure (a timeout connecting or verifying the server, for example), nothing was saved.
    /// </param>
    internal static PolicyElevationDisposition GetFailureDisposition(
        BrokerClientException exception,
        bool requestMayHaveBeenSent = true)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (!requestMayHaveBeenSent)
            return PolicyElevationDisposition.Rejected;

        return exception.Kind is
                BrokerClientErrorKind.BrokerUnavailable
                or BrokerClientErrorKind.Timeout
                or BrokerClientErrorKind.EmptyResponse
                or BrokerClientErrorKind.InvalidResponse
            || (exception.Kind == BrokerClientErrorKind.BrokerError
                && exception.BrokerError is null)
                    ? PolicyElevationDisposition.Unknown
                    // Includes a pipe server that failed verification: that is checked before any
                    // request byte is written, so nothing was sent and nothing was saved.
                    : PolicyElevationDisposition.Rejected;
    }

    internal static BrokerClientOptions CreateClientOptions(
        string effectiveUser,
        IBrokerTransport? transport = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(effectiveUser);
        if (!WindowsProcessInspector.IsValidEffectiveUser(effectiveUser))
        {
            throw new ArgumentException("The effective user is not a bounded Windows account name.", nameof(effectiveUser));
        }

        return new BrokerClientOptions
        {
            Transport = transport!,
            RequestedElevation = Elevation.Elevated,
            EffectiveUser = effectiveUser,
            ClientExecutablePath = Environment.ProcessPath,
            ClientVersion = typeof(PolicyReplacementExecutor).Assembly.GetName().Version?.ToString(),
        };
    }

    private static string? Truncate(string? value, int maxCharacters)
    {
        if (value is null)
        {
            return null;
        }

        return value.Length <= maxCharacters ? value : value[..maxCharacters];
    }
}
