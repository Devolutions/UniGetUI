using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;

namespace UniGetUI.PackageEngine.Managers.Generic.NuGet.Internal
{
    internal sealed record NuGetPluginAcquisitionResult(
        AuthenticationHeaderValue? Header,
        string? DiagnosticMessage,
        bool AnyPluginTried
    );

    internal sealed record NuGetPluginSessionResult(
        AuthenticationHeaderValue? Header,
        string? DiagnosticMessage,
        bool? SupportsAuthentication,
        bool ProtocolFailed
    );

    internal sealed class NuGetPluginSessionOptions
    {
        public static NuGetPluginSessionOptions Default { get; } = new();

        public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(5);
        public TimeSpan SetupRequestTimeout { get; init; } = TimeSpan.FromSeconds(10);
        public TimeSpan AuthRequestTimeout { get; init; } = TimeSpan.FromSeconds(30);
        public TimeSpan CloseGraceTimeout { get; init; } = TimeSpan.FromSeconds(2);
        public Func<string> NextRequestId { get; init; } = () => Guid.NewGuid().ToString("D");
        public int ClientProcessId { get; init; } = Environment.ProcessId;
        public string ClientVersion { get; init; } = "6.0.0";
        public string Culture { get; init; } = ResolveCultureName();

        private static string ResolveCultureName()
        {
            string name = CultureInfo.CurrentUICulture.Name;
            return string.IsNullOrWhiteSpace(name) ? "en" : name;
        }
    }

    internal sealed class NuGetPluginSession
    {
        private static readonly SemanticVersion LocalMinProtocolVersion = ParseVersion("1.0.0");
        private static readonly SemanticVersion LocalMaxProtocolVersion = ParseVersion("2.0.0");
        private static readonly SemanticVersion MinAuthProtocolVersion = ParseVersion("2.0.0");

        private readonly TextReader _input;
        private readonly TextWriter _output;
        private readonly NuGetPluginSessionOptions _options;
        private readonly string _pluginDisplayName;

        public NuGetPluginSession(
            TextReader input,
            TextWriter output,
            NuGetPluginSessionOptions? options = null,
            string pluginDisplayName = "NuGet plugin"
        )
        {
            _input = input;
            _output = output;
            _options = options ?? NuGetPluginSessionOptions.Default;
            _pluginDisplayName = pluginDisplayName;
        }

        public async Task<NuGetPluginSessionResult> RunAsync(
            Uri feedUri,
            bool isRetry,
            CancellationToken cancellationToken = default
        )
        {
            bool handshakeCompleted = false;
            try
            {
                SemanticVersion? negotiated = await PerformHandshakeAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (negotiated is not { IsValid: true })
                {
                    return new NuGetPluginSessionResult(
                        Header: null,
                        DiagnosticMessage: $"Handshake failed with credential plugin {_pluginDisplayName}.",
                        SupportsAuthentication: null,
                        ProtocolFailed: true
                    );
                }

                handshakeCompleted = true;

                if (negotiated.Value.CompareTo(MinAuthProtocolVersion) < 0)
                {
                    Logger.Debug(
                        $"NuGet plugin '{_pluginDisplayName}' negotiated protocol {negotiated.Value.Original}; authentication requires >= 2.0.0."
                    );
                    return new NuGetPluginSessionResult(
                        Header: null,
                        DiagnosticMessage: null,
                        SupportsAuthentication: false,
                        ProtocolFailed: false
                    );
                }

                NuGetPluginResponseCodePayload? monitorResponse = await SendRequestAsync(
                        NuGetPluginMethods.MonitorNuGetProcessExit,
                        new NuGetPluginMonitorProcessExitRequest
                        {
                            ProcessId = _options.ClientProcessId,
                        },
                        NuGetPluginJsonContext.Default.NuGetPluginMonitorProcessExitRequest,
                        NuGetPluginJsonContext.Default.NuGetPluginResponseCodePayload,
                        _options.SetupRequestTimeout,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (!IsSuccessResponse(monitorResponse?.ResponseCode))
                {
                    Logger.Debug(
                        $"NuGet plugin '{_pluginDisplayName}' MonitorNuGetProcessExit returned '{monitorResponse?.ResponseCode ?? "<none>"}'."
                    );
                }

                NuGetPluginResponseCodePayload? initResponse = await SendRequestAsync(
                        NuGetPluginMethods.Initialize,
                        new NuGetPluginInitializeRequest
                        {
                            ClientVersion = _options.ClientVersion,
                            Culture = _options.Culture,
                            RequestTimeout = _options.AuthRequestTimeout.ToString(
                                "c",
                                CultureInfo.InvariantCulture
                            ),
                        },
                        NuGetPluginJsonContext.Default.NuGetPluginInitializeRequest,
                        NuGetPluginJsonContext.Default.NuGetPluginResponseCodePayload,
                        _options.SetupRequestTimeout,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (!IsSuccessResponse(initResponse?.ResponseCode))
                {
                    return new NuGetPluginSessionResult(
                        Header: null,
                        DiagnosticMessage: $"Failed to initialize credential plugin {_pluginDisplayName}.",
                        SupportsAuthentication: null,
                        ProtocolFailed: true
                    );
                }

                // Both PackageSourceRepository and ServiceIndex must remain omitted so plugins
                // advertise source-agnostic Authentication claims (protocol v2.0.0).
                NuGetPluginOperationClaimsResponse? claimsResponse = await SendRequestAsync(
                        NuGetPluginMethods.GetOperationClaims,
                        new NuGetPluginOperationClaimsRequest(),
                        NuGetPluginJsonContext.Default.NuGetPluginOperationClaimsRequest,
                        NuGetPluginJsonContext.Default.NuGetPluginOperationClaimsResponse,
                        _options.SetupRequestTimeout,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (claimsResponse is null)
                {
                    return new NuGetPluginSessionResult(
                        Header: null,
                        DiagnosticMessage: $"Failed to query capabilities of credential plugin {_pluginDisplayName}.",
                        SupportsAuthentication: null,
                        ProtocolFailed: true
                    );
                }

                bool supportsAuthentication =
                    claimsResponse.Claims?.Any(claim =>
                        string.Equals(
                            claim,
                            NuGetPluginOperationClaims.Authentication,
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    is true;

                if (!supportsAuthentication)
                {
                    return new NuGetPluginSessionResult(
                        Header: null,
                        DiagnosticMessage: null,
                        SupportsAuthentication: false,
                        ProtocolFailed: false
                    );
                }

                _ = await SendRequestAsync(
                        NuGetPluginMethods.SetLogLevel,
                        new NuGetPluginSetLogLevelRequest { LogLevel = "Information" },
                        NuGetPluginJsonContext.Default.NuGetPluginSetLogLevelRequest,
                        NuGetPluginJsonContext.Default.NuGetPluginResponseCodePayload,
                        _options.SetupRequestTimeout,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                NuGetPluginAuthCredentialsResponse? authResponse = await SendRequestAsync(
                        NuGetPluginMethods.GetAuthenticationCredentials,
                        new NuGetPluginAuthCredentialsRequest
                        {
                            Uri = feedUri.AbsoluteUri,
                            IsRetry = isRetry,
                            IsNonInteractive = true,
                            CanShowDialog = false,
                        },
                        NuGetPluginJsonContext.Default.NuGetPluginAuthCredentialsRequest,
                        NuGetPluginJsonContext.Default.NuGetPluginAuthCredentialsResponse,
                        _options.AuthRequestTimeout,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (authResponse is null)
                {
                    return new NuGetPluginSessionResult(
                        Header: null,
                        DiagnosticMessage: $"Credential plugin {_pluginDisplayName} did not return a valid authentication response.",
                        SupportsAuthentication: true,
                        ProtocolFailed: true
                    );
                }

                if (
                    IsSuccessResponse(authResponse.ResponseCode)
                    && TryCreateBasicHeader(authResponse, out AuthenticationHeaderValue? header)
                )
                {
                    return new NuGetPluginSessionResult(
                        Header: header,
                        DiagnosticMessage: authResponse.Message,
                        SupportsAuthentication: true,
                        ProtocolFailed: false
                    );
                }

                string? diagnostic = string.IsNullOrWhiteSpace(authResponse.Message)
                    ? null
                    : authResponse.Message.Trim();
                if (
                    diagnostic is null
                    && IsSuccessResponse(authResponse.ResponseCode)
                    && authResponse.AuthenticationTypes is { Count: > 0 } types
                )
                {
                    diagnostic =
                        $"Plugin returned unsupported authentication types ({string.Join(", ", types)}).";
                }

                return new NuGetPluginSessionResult(
                    Header: null,
                    DiagnosticMessage: diagnostic,
                    SupportsAuthentication: true,
                    ProtocolFailed: false
                );
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new NuGetPluginSessionResult(
                    Header: null,
                    DiagnosticMessage: $"Credential plugin {_pluginDisplayName} timed out.",
                    SupportsAuthentication: null,
                    ProtocolFailed: true
                );
            }
            catch (Exception ex) when (ex is IOException or JsonException or ObjectDisposedException)
            {
                Logger.Debug(
                    $"NuGet plugin '{_pluginDisplayName}' protocol error: {ex.Message}"
                );
                return new NuGetPluginSessionResult(
                    Header: null,
                    DiagnosticMessage: $"Credential plugin {_pluginDisplayName} closed unexpectedly.",
                    SupportsAuthentication: null,
                    ProtocolFailed: true
                );
            }
            finally
            {
                if (handshakeCompleted)
                    await TrySendCloseAsync().ConfigureAwait(false);
            }
        }

        private async Task<SemanticVersion?> PerformHandshakeAsync(
            CancellationToken cancellationToken
        )
        {
            string outboundRequestId = _options.NextRequestId();
            string handshakeLine = NuGetPluginJson.SerializeMessage(
                outboundRequestId,
                NuGetPluginMessageTypes.Request,
                NuGetPluginMethods.Handshake,
                new NuGetPluginHandshakeRequest
                {
                    ProtocolVersion = LocalMaxProtocolVersion.Original,
                    MinimumProtocolVersion = LocalMinProtocolVersion.Original,
                },
                NuGetPluginJsonContext.Default.NuGetPluginHandshakeRequest
            );
            await WriteLineAsync(handshakeLine, cancellationToken).ConfigureAwait(false);

            bool outboundCompleted = false;
            bool inboundCompleted = false;
            SemanticVersion outboundNegotiated = default;
            SemanticVersion inboundNegotiated = default;

            DateTime deadline = DateTime.UtcNow + _options.HandshakeTimeout;

            while (!outboundCompleted || !inboundCompleted)
            {
                NuGetPluginInboundMessage? message = await ReadNextMessageAsync(
                        deadline,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                if (message is null)
                    return null;

                if (
                    string.Equals(
                        message.Type,
                        NuGetPluginMessageTypes.Request,
                        StringComparison.OrdinalIgnoreCase
                    )
                    && string.Equals(
                        message.Method,
                        NuGetPluginMethods.Handshake,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                {
                    if (string.IsNullOrWhiteSpace(message.RequestId))
                        return null;

                    NuGetPluginHandshakeRequest? remote = NuGetPluginJson.DeserializePayload(
                        message.Payload,
                        NuGetPluginJsonContext.Default.NuGetPluginHandshakeRequest
                    );
                    if (
                        remote is not null
                        && TryNegotiateVersion(
                            remote.ProtocolVersion,
                            remote.MinimumProtocolVersion,
                            out SemanticVersion negotiated
                        )
                    )
                    {
                        string reply = NuGetPluginJson.SerializeMessage(
                            message.RequestId,
                            NuGetPluginMessageTypes.Response,
                            NuGetPluginMethods.Handshake,
                            new NuGetPluginHandshakeResponse
                            {
                                ResponseCode = NuGetPluginResponseCodes.Success,
                                ProtocolVersion = negotiated.Original,
                            },
                            NuGetPluginJsonContext.Default.NuGetPluginHandshakeResponse
                        );
                        await WriteLineAsync(reply, cancellationToken).ConfigureAwait(false);
                        inboundNegotiated = negotiated;
                        inboundCompleted = true;
                    }
                    else
                    {
                        string errorReply = NuGetPluginJson.SerializeMessage(
                            message.RequestId,
                            NuGetPluginMessageTypes.Response,
                            NuGetPluginMethods.Handshake,
                            new NuGetPluginHandshakeResponse
                            {
                                ResponseCode = NuGetPluginResponseCodes.Error,
                            },
                            NuGetPluginJsonContext.Default.NuGetPluginHandshakeResponse
                        );
                        await WriteLineAsync(errorReply, cancellationToken).ConfigureAwait(false);
                        return null;
                    }

                    continue;
                }

                if (
                    string.Equals(
                        message.Type,
                        NuGetPluginMessageTypes.Response,
                        StringComparison.OrdinalIgnoreCase
                    )
                    && string.Equals(
                        message.Method,
                        NuGetPluginMethods.Handshake,
                        StringComparison.OrdinalIgnoreCase
                    )
                    && string.Equals(
                        message.RequestId,
                        outboundRequestId,
                        StringComparison.Ordinal
                    )
                )
                {
                    NuGetPluginHandshakeResponse? response = NuGetPluginJson.DeserializePayload(
                        message.Payload,
                        NuGetPluginJsonContext.Default.NuGetPluginHandshakeResponse
                    );
                    if (
                        response is null
                        || !IsSuccessResponse(response.ResponseCode)
                        || !SemanticVersion.TryParse(
                            response.ProtocolVersion,
                            SemVerLabels.CaseInsensitive,
                            out SemanticVersion negotiated
                        )
                        || negotiated.CompareTo(LocalMinProtocolVersion) < 0
                        || negotiated.CompareTo(LocalMaxProtocolVersion) > 0
                    )
                    {
                        return null;
                    }

                    outboundNegotiated = negotiated;
                    outboundCompleted = true;
                    continue;
                }

                if (
                    string.Equals(
                        message.Type,
                        NuGetPluginMessageTypes.Fault,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                {
                    LogFault(message);
                    return null;
                }

                if (
                    string.Equals(
                        message.Type,
                        NuGetPluginMessageTypes.Request,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                {
                    await HandleInboundRequestAsync(message, cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            if (outboundNegotiated.CompareTo(inboundNegotiated) != 0)
                return null;

            return outboundNegotiated;
        }

        private async Task<TResponse?> SendRequestAsync<TRequest, TResponse>(
            string method,
            TRequest payload,
            JsonTypeInfo<TRequest> requestTypeInfo,
            JsonTypeInfo<TResponse> responseTypeInfo,
            TimeSpan timeout,
            CancellationToken cancellationToken
        )
        {
            string requestId = _options.NextRequestId();
            string line = NuGetPluginJson.SerializeMessage(
                requestId,
                NuGetPluginMessageTypes.Request,
                method,
                payload,
                requestTypeInfo
            );
            await WriteLineAsync(line, cancellationToken).ConfigureAwait(false);

            DateTime deadline = DateTime.UtcNow + timeout;

            while (true)
            {
                NuGetPluginInboundMessage? message = await ReadNextMessageAsync(
                        deadline,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                if (message is null)
                    return default;

                if (
                    string.Equals(
                        message.Type,
                        NuGetPluginMessageTypes.Progress,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                {
                    continue;
                }

                if (
                    string.Equals(
                        message.Type,
                        NuGetPluginMessageTypes.Request,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                {
                    await HandleInboundRequestAsync(message, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                if (
                    string.Equals(
                        message.Type,
                        NuGetPluginMessageTypes.Fault,
                        StringComparison.OrdinalIgnoreCase
                    )
                    && string.Equals(message.RequestId, requestId, StringComparison.Ordinal)
                )
                {
                    LogFault(message);
                    return default;
                }

                if (
                    string.Equals(
                        message.Type,
                        NuGetPluginMessageTypes.Response,
                        StringComparison.OrdinalIgnoreCase
                    )
                    && string.Equals(message.RequestId, requestId, StringComparison.Ordinal)
                )
                {
                    return NuGetPluginJson.DeserializePayload(message.Payload, responseTypeInfo);
                }
            }
        }

        private async Task HandleInboundRequestAsync(
            NuGetPluginInboundMessage message,
            CancellationToken cancellationToken
        )
        {
            if (string.IsNullOrWhiteSpace(message.RequestId))
                return;

            if (
                string.Equals(
                    message.Method,
                    NuGetPluginMethods.Log,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            {
                NuGetPluginLogRequest? logRequest = NuGetPluginJson.DeserializePayload(
                    message.Payload,
                    NuGetPluginJsonContext.Default.NuGetPluginLogRequest
                );
                if (!string.IsNullOrWhiteSpace(logRequest?.Message))
                {
                    string entry = $"[NuGetPlugin:{_pluginDisplayName}] {logRequest.Message.Trim()}";
                    if (
                        string.Equals(logRequest.LogLevel, "Warning", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(logRequest.LogLevel, "Error", StringComparison.OrdinalIgnoreCase)
                    )
                        Logger.Warn(entry);
                    else
                        Logger.Debug(entry);
                }

                string ack = NuGetPluginJson.SerializeMessage(
                    message.RequestId,
                    NuGetPluginMessageTypes.Response,
                    NuGetPluginMethods.Log,
                    new NuGetPluginResponseCodePayload
                    {
                        ResponseCode = NuGetPluginResponseCodes.Success,
                    },
                    NuGetPluginJsonContext.Default.NuGetPluginResponseCodePayload
                );
                await WriteLineAsync(ack, cancellationToken).ConfigureAwait(false);
                return;
            }

            string fault = NuGetPluginJson.SerializeMessage(
                message.RequestId,
                NuGetPluginMessageTypes.Fault,
                message.Method ?? string.Empty,
                new NuGetPluginFaultPayload
                {
                    Message = $"Unsupported plugin request method '{message.Method}'.",
                },
                NuGetPluginJsonContext.Default.NuGetPluginFaultPayload
            );
            await WriteLineAsync(fault, cancellationToken).ConfigureAwait(false);
        }

        private async Task TrySendCloseAsync()
        {
            try
            {
                string closeLine = NuGetPluginJson.SerializeMessageWithoutPayload(
                    _options.NextRequestId(),
                    NuGetPluginMessageTypes.Request,
                    NuGetPluginMethods.Close
                );
                await _output.WriteLineAsync(closeLine).ConfigureAwait(false);
                await _output.FlushAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // Plugin already exited or closed stdin.
            }
        }

        private async Task WriteLineAsync(string line, CancellationToken cancellationToken)
        {
            await _output.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        private async Task<NuGetPluginInboundMessage?> ReadNextMessageAsync(
            DateTime deadlineUtc,
            CancellationToken cancellationToken
        )
        {
            while (true)
            {
                TimeSpan remaining = deadlineUtc - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                    throw new OperationCanceledException("NuGet plugin request timed out.");

                string? line = await ReadLineWithTimeoutAsync(remaining, cancellationToken)
                    .ConfigureAwait(false);
                if (line is null)
                    return null;

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                return NuGetPluginJson.DeserializeMessage(line);
            }
        }

        private async Task<string?> ReadLineWithTimeoutAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken
        )
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken
            );
            timeoutCts.CancelAfter(timeout);

            // StandardOutput on Windows can ignore CancellationToken on synchronous pipe handles,
            // so race the read against a timer via WaitAsync and observe any trailing fault when
            // process teardown closes the pipe.
            Task<string?> readTask = _input.ReadLineAsync(timeoutCts.Token).AsTask();
            try
            {
                return await readTask.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _ = readTask.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                );
                throw new OperationCanceledException("NuGet plugin read timed out.");
            }
        }

        private void LogFault(NuGetPluginInboundMessage message)
        {
            NuGetPluginFaultPayload? fault = NuGetPluginJson.DeserializePayload(
                message.Payload,
                NuGetPluginJsonContext.Default.NuGetPluginFaultPayload
            );
            if (!string.IsNullOrWhiteSpace(fault?.Message))
            {
                Logger.Warn(
                    $"[NuGetPlugin:{_pluginDisplayName}] Fault on {message.Method}: {fault.Message.Trim()}"
                );
            }
        }

        internal static bool TryNegotiateVersion(
            string? remoteProtocolVersion,
            string? remoteMinimumProtocolVersion,
            out SemanticVersion negotiated
        )
        {
            negotiated = default;
            if (
                !SemanticVersion.TryParse(
                    remoteProtocolVersion,
                    SemVerLabels.CaseInsensitive,
                    out SemanticVersion remoteMax
                )
                || !SemanticVersion.TryParse(
                    remoteMinimumProtocolVersion,
                    SemVerLabels.CaseInsensitive,
                    out SemanticVersion remoteMin
                )
            )
            {
                return false;
            }

            if (
                remoteMin.CompareTo(remoteMax) > 0
                || remoteMax.CompareTo(LocalMinProtocolVersion) < 0
                || remoteMin.CompareTo(LocalMaxProtocolVersion) > 0
            )
            {
                return false;
            }

            negotiated =
                remoteMax.CompareTo(LocalMaxProtocolVersion) <= 0
                    ? remoteMax
                    : LocalMaxProtocolVersion;
            return true;
        }

        internal static bool TryCreateBasicHeader(
            NuGetPluginAuthCredentialsResponse response,
            out AuthenticationHeaderValue? header
        )
        {
            header = null;
            if (
                string.IsNullOrEmpty(response.Username)
                && string.IsNullOrEmpty(response.Password)
            )
            {
                return false;
            }

            if (response.AuthenticationTypes is { } authTypes)
            {
                if (
                    authTypes.Count is 0
                    || !authTypes.Any(type =>
                        string.Equals(type, "Basic", StringComparison.OrdinalIgnoreCase)
                    )
                )
                {
                    return false;
                }
            }

            string token = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{response.Username ?? string.Empty}:{response.Password ?? string.Empty}")
            );
            header = new AuthenticationHeaderValue("Basic", token);
            return true;
        }

        private static bool IsSuccessResponse(string? responseCode) =>
            string.Equals(
                responseCode,
                NuGetPluginResponseCodes.Success,
                StringComparison.OrdinalIgnoreCase
            );

        private static SemanticVersion ParseVersion(string value)
        {
            _ = SemanticVersion.TryParse(value, SemVerLabels.CaseInsensitive, out SemanticVersion parsed);
            return parsed;
        }
    }

    internal static class NuGetCredentialPluginClient
    {
        private sealed record PluginClaimCacheKey(
            string NormalizedPath,
            DateTime LastWriteTimeUtc,
            long Length
        );

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        private static readonly ConcurrentDictionary<PluginClaimCacheKey, bool> AuthClaimCache =
            new();

        public static NuGetPluginAcquisitionResult AcquireCredentials(
            Uri feedUri,
            bool isRetry,
            NuGetPluginDiscoveryEnvironment? discoveryEnvironment = null,
            NuGetPluginSessionOptions? sessionOptions = null
        ) =>
            AcquireCredentialsAsync(
                    feedUri,
                    isRetry,
                    discoveryEnvironment,
                    sessionOptions,
                    CancellationToken.None
                )
                .GetAwaiter()
                .GetResult();

        internal static async Task<NuGetPluginAcquisitionResult> AcquireCredentialsAsync(
            Uri feedUri,
            bool isRetry,
            NuGetPluginDiscoveryEnvironment? discoveryEnvironment = null,
            NuGetPluginSessionOptions? sessionOptions = null,
            CancellationToken cancellationToken = default
        )
        {
            NuGetPluginDiscoveryEnvironment env =
                discoveryEnvironment ?? NuGetPluginDiscoveryEnvironment.Default;
            NuGetPluginSessionOptions options = sessionOptions ?? NuGetPluginSessionOptions.Default;

            IReadOnlyList<NuGetPluginDescriptor> plugins = NuGetPluginDiscovery.Discover(env);
            if (plugins.Count is 0)
            {
                return new NuGetPluginAcquisitionResult(
                    Header: null,
                    DiagnosticMessage: "No NuGet credential provider plugins were discovered.",
                    AnyPluginTried: false
                );
            }

            string? dotnetHost = null;
            bool resolvedDotnet = false;
            bool anyTried = false;
            string? lastDiagnostic = null;

            foreach (NuGetPluginDescriptor plugin in plugins)
            {
                PluginClaimCacheKey? claimKey = TryCreateClaimCacheKey(plugin.FilePath);
                if (
                    claimKey is not null
                    && AuthClaimCache.TryGetValue(claimKey, out bool supportsAuth)
                    && !supportsAuth
                )
                {
                    continue;
                }

                if (plugin.RequiresDotnetHost)
                {
                    if (!resolvedDotnet)
                    {
                        dotnetHost = NuGetPluginDiscovery.ResolveDotnetHost(env);
                        resolvedDotnet = true;
                    }

                    if (string.IsNullOrWhiteSpace(dotnetHost))
                        continue;
                }

                anyTried = true;
                NuGetPluginSessionResult result = await RunPluginProcessAsync(
                        plugin,
                        dotnetHost,
                        feedUri,
                        isRetry,
                        options,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (claimKey is not null && result.SupportsAuthentication is { } declaredSupport)
                    AuthClaimCache[claimKey] = declaredSupport;

                if (result.Header is not null)
                {
                    return new NuGetPluginAcquisitionResult(
                        Header: result.Header,
                        DiagnosticMessage: result.DiagnosticMessage,
                        AnyPluginTried: true
                    );
                }

                if (!string.IsNullOrWhiteSpace(result.DiagnosticMessage))
                    lastDiagnostic = result.DiagnosticMessage;
            }

            return new NuGetPluginAcquisitionResult(
                Header: null,
                DiagnosticMessage: lastDiagnostic,
                AnyPluginTried: anyTried
            );
        }

        internal static async Task<NuGetPluginSessionResult> RunPluginProcessAsync(
            NuGetPluginDescriptor plugin,
            string? dotnetHost,
            Uri feedUri,
            bool isRetry,
            NuGetPluginSessionOptions? sessionOptions = null,
            CancellationToken cancellationToken = default
        )
        {
            NuGetPluginSessionOptions options = sessionOptions ?? NuGetPluginSessionOptions.Default;
            string pluginName = Path.GetFileName(plugin.FilePath);

            if (plugin.RequiresDotnetHost && string.IsNullOrWhiteSpace(dotnetHost))
            {
                return new NuGetPluginSessionResult(
                    Header: null,
                    DiagnosticMessage: $"No dotnet host was available to run credential plugin {pluginName}.",
                    SupportsAuthentication: null,
                    ProtocolFailed: true
                );
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = plugin.RequiresDotnetHost ? dotnetHost! : plugin.FilePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = Utf8NoBom,
                StandardOutputEncoding = Utf8NoBom,
                StandardErrorEncoding = Utf8NoBom,
            };

            if (plugin.RequiresDotnetHost)
                startInfo.ArgumentList.Add(plugin.FilePath);
            startInfo.ArgumentList.Add("-Plugin");

            using var process = new Process { StartInfo = startInfo };
            try
            {
                if (!process.Start())
                {
                    return new NuGetPluginSessionResult(
                        Header: null,
                        DiagnosticMessage: $"Failed to start credential plugin {pluginName}.",
                        SupportsAuthentication: null,
                        ProtocolFailed: true
                    );
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not start NuGet credential plugin '{plugin.FilePath}': {ex.Message}");
                return new NuGetPluginSessionResult(
                    Header: null,
                    DiagnosticMessage: $"Failed to start credential plugin {pluginName}: {ex.Message}",
                    SupportsAuthentication: null,
                    ProtocolFailed: true
                );
            }

            Task<string> stderrTask = DrainStderrAsync(process.StandardError);
            try
            {
                var session = new NuGetPluginSession(
                    process.StandardOutput,
                    process.StandardInput,
                    options,
                    pluginName
                );

                NuGetPluginSessionResult result = await session
                    .RunAsync(feedUri, isRetry, cancellationToken)
                    .ConfigureAwait(false);

                return result;
            }
            finally
            {
                await TerminateProcessCleanlyAsync(process, options.CloseGraceTimeout)
                    .ConfigureAwait(false);

                string stderr = await ObserveStderrAsync(stderrTask).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(stderr))
                {
                    Logger.Debug($"[NuGetPlugin:{pluginName}] stderr: {stderr}");
                }
            }
        }

        internal static void ClearClaimCache() => AuthClaimCache.Clear();

        private static PluginClaimCacheKey? TryCreateClaimCacheKey(string filePath)
        {
            try
            {
                var info = new FileInfo(filePath);
                if (!info.Exists)
                    return null;

                return new PluginClaimCacheKey(
                    info.FullName,
                    info.LastWriteTimeUtc,
                    info.Length
                );
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static async Task<string> DrainStderrAsync(StreamReader stderr)
        {
            const int maxChars = 4096;
            var builder = new StringBuilder();
            try
            {
                string? line;
                while ((line = await stderr.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    if (builder.Length >= maxChars)
                        continue;

                    if (builder.Length > 0)
                        builder.Append('\n');
                    int remaining = maxChars - builder.Length;
                    builder.Append(line.Length <= remaining ? line : line[..remaining]);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // Process exited and closed stderr.
            }

            return builder.ToString();
        }

        private static async Task TerminateProcessCleanlyAsync(
            Process process,
            TimeSpan closeGraceTimeout
        )
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
            {
            }

            try
            {
                if (!process.HasExited)
                {
                    using var waitCts = new CancellationTokenSource(closeGraceTimeout);
                    try
                    {
                        await process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        if (!process.HasExited)
                            process.Kill(entireProcessTree: true);
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Process exited concurrently or cannot be terminated further.
            }
        }

        private static async Task<string> ObserveStderrAsync(Task<string> stderrTask)
        {
            try
            {
                return await stderrTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                _ = stderrTask.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                );
                return string.Empty;
            }
        }
    }
}
