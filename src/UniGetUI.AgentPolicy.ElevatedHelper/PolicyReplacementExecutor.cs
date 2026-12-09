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

        try
        {
            using var transport = new NamedPipeBrokerTransport(ElevatedBrokerTransport.Options);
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
            response.Disposition = GetFailureDisposition(ex);
            response.BrokerStatusCode = ex.StatusCode;
            response.BrokerErrorCode = Truncate(
                GetBrokerErrorCode(ex),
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
            response.Disposition = PolicyElevationDisposition.Unknown;
            response.BrokerErrorCode = BrokerClientErrorKind.Timeout.ToString();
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

    internal static PolicyElevationDisposition GetFailureDisposition(BrokerClientException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.Kind is
                BrokerClientErrorKind.BrokerUnavailable
                or BrokerClientErrorKind.Timeout
                or BrokerClientErrorKind.EmptyResponse
                or BrokerClientErrorKind.InvalidResponse
                // Nothing was sent, but the write was not refused by the Agent either.
                or BrokerClientErrorKind.ServerVerificationFailed
                or BrokerClientErrorKind.ServerAuthenticationFailed
            || (exception.Kind == BrokerClientErrorKind.BrokerError
                && exception.BrokerError is null)
                    ? PolicyElevationDisposition.Unknown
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
