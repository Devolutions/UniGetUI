using System.IO.Pipes;
#if WINDOWS
using System.Security.AccessControl;
using System.Security.Principal;
#endif
using System.Text;
using System.Text.Json;
using Devolutions.Now.Policy.Api;
using Devolutions.Now.Policy.Client;
using UniGetUI.PackageEngine.AgentBroker;
using UniGetUI.PackageEngine.AgentBroker.PolicyManagement;

namespace UniGetUI.PackageEngine.Tests;

public class BrokerPolicyTransportTests
{
    public static IEnumerable<object?[]> WireResponses()
    {
        foreach (string endpoint in new[] { "inspection", "management", "validation" })
        {
            // Disconnect before reading the request, EOF before headers, and truncated headers/body.
            yield return [endpoint, null, "AgentUnavailable"];
            yield return [endpoint, "", "AgentUnavailable"];
            yield return [endpoint, "HTTP/1.1 200 OK\r\nContent-Length:", "AgentUnavailable"];
            yield return [endpoint, "HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\n", "AgentUnavailable"];
            yield return [endpoint, "HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\n{", "AgentUnavailable"];
            yield return [endpoint, "HTTP/1.1 403 Forbidden\r\nContent-Length: 10\r\n\r\n{", "AgentUnavailable"];

            foreach (string body in new[] { "", "{", "null", "{}" })
            {
                yield return [endpoint, HttpResponse(200, body), "InvalidResponse"];
            }

            foreach (int status in new[] { 401, 403 })
            {
                yield return [endpoint, HttpResponse(status, "{"), "InvalidResponse"];
                yield return [endpoint, HttpResponse(status, ""), "InvalidResponse"];
                string body = BrokerSerializer.Serialize(new ErrorResponse
                {
                    Server = new ServerContext { ServerVersion = "tests", Transport = Transport.HttpNamedPipe },
                    Code = status == 401 ? ErrorCode.Unauthorized : ErrorCode.Forbidden,
                    Message = "structured denial",
                });
                yield return [
                    endpoint,
                    HttpResponse(status, body),
                    endpoint == "management" && status == 401 ? "ClientNotAuthorized" : "AccessDenied",
                ];
            }
        }
    }

    [Theory]
    [MemberData(nameof(WireResponses))]
    public async Task PolicyAdapters_DistinguishDisconnectsFromReceivedResponses(
        string endpoint,
        string? wireResponse,
        string expectedStatus)
    {
        string status = await WithPipeAsync(wireResponse, async (client, token) =>
        {
            if (endpoint == "inspection")
            {
                var inspector = new BrokerPolicyInspector(() => client, () => true);
                return (await inspector.InspectAsync(token)).Status.ToString();
            }

            var service = new BrokerPolicyManagementService(() => client, () => true);
            if (endpoint == "management")
            {
                return (await service.GetManagementAsync(token)).Status.ToString();
            }

            using JsonDocument draft = JsonDocument.Parse("{}");
            return (await service.ValidateAsync(draft.RootElement, token)).Status.ToString();
        });

        Assert.Equal(expectedStatus, status);
    }

    [Theory]
    [InlineData(null, true, "ClientRejected")]
    [InlineData("", true, "ClientRejected")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length:", true, "AgentUnavailable")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\n{", true, "AgentUnavailable")]
    [InlineData("", false, "BrokerNotRunning")]
    public async Task PolicyManagementTransport_TellsARefusedConnectionFromATruncatedResponse(
        string? wireResponse,
        bool brokerPipeExists,
        string expectedStatus)
    {
        string status = await WithPipeAsync(wireResponse, async (client, token) =>
        {
            var service = new BrokerPolicyManagementService(() => client, () => true, () => brokerPipeExists);
            return (await service.GetManagementAsync(token)).Status.ToString();
        }, BrokerPolicyManagementService.TransportOptions);

        Assert.Equal(expectedStatus, status);
    }

    [Theory]
    [InlineData(null, BrokerUnreachableCause.ConnectionClosed)]
    [InlineData("", BrokerUnreachableCause.ConnectionClosed)]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\n{", BrokerUnreachableCause.Unknown)]
    public async Task Reachability_DiagnosesARefusedConnection(
        string? wireResponse,
        BrokerUnreachableCause expectedCause)
    {
        BrokerUnreachableCause cause = await WithPipeAsync(wireResponse, (client, token) =>
            BrokerReachability.DiagnoseAsync(() => true, () => client, token),
            BrokerReachability.DiagnosticTransportOptions);

        Assert.Equal(expectedCause, cause);
    }

    [Fact]
    public async Task Reachability_ReportsAMissingPipeWithoutConnecting()
    {
        bool connected = false;

        BrokerUnreachableCause cause = await BrokerReachability.DiagnoseAsync(
            () => false,
            () =>
            {
                connected = true;
                throw new InvalidOperationException();
            },
            CancellationToken.None);

        Assert.Equal(BrokerUnreachableCause.NotListening, cause);
        Assert.False(connected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\n{")]
    public async Task PinnedClient_ReportsEofWithoutHttpStatus(string wireResponse)
    {
        BrokerClientException exception = await WithPipeAsync(wireResponse, (client, token) =>
            Assert.ThrowsAsync<BrokerClientException>(() => client.GetPolicyManagement(token)));

        // A GET closed before any response byte is retried, then reported unavailable. A started
        // response is incomplete.
        Assert.Equal(
            wireResponse.Length == 0
                ? BrokerClientErrorKind.BrokerUnavailable
                : BrokerClientErrorKind.InvalidResponse,
            exception.Kind);
        Assert.Null(exception.StatusCode);
        Assert.Null(exception.BrokerError);
    }

    [Theory]
    [InlineData("management")]
    [InlineData("validation")]
    public async Task PolicyManagementTransport_MapsAnnouncedOversizeToInvalidResponse(
        string endpoint)
    {
        string response =
            $"HTTP/1.1 200 OK\r\nContent-Length: {BrokerPolicyManagementLimits.MaxResponseBodyBytes + 1}\r\n\r\n";

        string status = await WithPipeAsync(response, async (client, token) =>
        {
            var service = new BrokerPolicyManagementService(() => client, () => true);
            if (endpoint == "management")
                return (await service.GetManagementAsync(token)).Status.ToString();

            using JsonDocument draft = JsonDocument.Parse("{}");
            return (await service.ValidateAsync(draft.RootElement, token)).Status.ToString();
        }, BrokerPolicyManagementService.TransportOptions);

        Assert.Equal("InvalidResponse", status);
    }

    [Theory]
    [InlineData(null, null, "AccessDenied")]
    [InlineData(" ", null, "InvalidResponse")]
    [InlineData(null, " ", "InvalidResponse")]
    public async Task PolicyManagementTransport_RejectsBodyBeyondDeclaredLength(
        string? sameWrite,
        string? trailing,
        string expectedStatus)
    {
        // A valid structured denial, so that only data beyond Content-Length, in the same write as
        // the body or after it was read, can make the response invalid.
        string body = BrokerSerializer.Serialize(new ErrorResponse
        {
            Server = new ServerContext { ServerVersion = "tests", Transport = Transport.HttpNamedPipe },
            Code = ErrorCode.Forbidden,
            Message = "structured denial",
        });
        string response = HttpResponse(403, body) + sameWrite;

        string status = await WithPipeAsync(response, async (client, token) =>
        {
            var service = new BrokerPolicyManagementService(() => client, () => true);
            return (await service.GetManagementAsync(token)).Status.ToString();
        }, BrokerPolicyManagementService.TransportOptions, trailing);

        Assert.Equal(expectedStatus, status);
    }

    [Fact]
    public void PolicyManagementResponseBudget_AllowsDuplicatedReplacementContent()
    {
        Assert.True(
            BrokerPolicyManagementLimits.MaxResponseBodyBytes
            > BrokerApi.MaxPolicyManagementBodyBytes * 3);
    }

    [Fact]
    public void StandardPolicyClients_VerifyTheAgentServiceAndBoundResponses()
    {
        Assert.True(BrokerPolicyManagementService.TransportOptions.VerifyServer);
        Assert.Equal(
            BrokerPolicyManagementLimits.MaxResponseBodyBytes,
            BrokerPolicyManagementService.TransportOptions.MaxResponseBodyBytes);
        Assert.True(BrokerReachability.DiagnosticTransportOptions.VerifyServer);
        Assert.Equal(65536, BrokerReachability.DiagnosticTransportOptions.MaxResponseBodyBytes);
    }

    [Fact]
    public void BrokerPipesAreOnlyOpenedByTheSdkTransport()
    {
        // A client stream opened here with PipeDirection.InOut asks for GENERIC_WRITE, which the
        // Agent's pipe ACL denies to standard users (UNI-44). The helper's
        // Program.cs connects to UniGetUI's own elevation channel, not to the broker.
        string src = Path.Combine(FindRepositoryRoot(), "src");
        string elevationChannel = Path.Combine(src, "UniGetUI.AgentPolicy.ElevatedHelper", "Program.cs");
        string[] offenders =
        [
            .. new[] { "UniGetUI.PackageEngine.AgentBroker", "UniGetUI.AgentPolicy.ElevatedHelper" }
                .SelectMany(project => Directory.EnumerateFiles(
                    Path.Combine(src, project), "*.cs", SearchOption.AllDirectories))
                .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                    && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                    && !string.Equals(file, elevationChannel, StringComparison.OrdinalIgnoreCase))
                .Where(file => File.ReadAllText(file).Contains("NamedPipeClientStream", StringComparison.Ordinal)),
        ];

        Assert.Empty(offenders);
    }

#if WINDOWS
    public static IEnumerable<object[]> StandardClientTransports()
    {
        yield return ["management"];
        yield return ["reachability"];
    }

    [Theory]
    [MemberData(nameof(StandardClientTransports))]
    public async Task StandardClient_ReachesAPipeThatDeniesCreatingInstances(string client)
    {
        NamedPipeBrokerTransportOptions options = client == "management"
            ? BrokerPolicyManagementService.TransportOptions
            : BrokerReachability.DiagnosticTransportOptions;
        string pipeName = $"unigetui-policy-tests-{Guid.NewGuid():N}";

        // The Agent's pipe DACL for BUILTIN\Users (Gateway #2029): FILE_GENERIC_READ, FILE_WRITE_DATA
        // and FILE_WRITE_ATTRIBUTES, which GENERIC_WRITE exceeds.
        SecurityIdentifier user = WindowsIdentity.GetCurrent().User!;
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            user,
            PipeAccessRights.Read | PipeAccessRights.WriteData | PipeAccessRights.WriteAttributes
                | PipeAccessRights.Synchronize,
            AccessControlType.Allow));

        BrokerClientException exception = await WithPipeAsync(
            HttpResponse(404, ""),
            async (brokerClient, token) =>
            {
                // The legacy transport's open is refused, as it was for standard users.
                using (var legacy = new NamedPipeClientStream(
                           ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
                {
                    await Assert.ThrowsAsync<UnauthorizedAccessException>(() => legacy.ConnectAsync(2000, token));
                }

                return await Assert.ThrowsAsync<BrokerClientException>(
                    () => brokerClient.GetPolicyManagement(token));
            },
            options,
            createServer: name => NamedPipeServerStreamAcl.Create(
                name,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                0,
                0,
                security),
            pipeName: pipeName);

        // The request reached the server, which answered.
        Assert.Equal(404, exception.StatusCode);
    }
#endif

    private static string HttpResponse(int status, string body) =>
        $"HTTP/1.1 {status} Test\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}";

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "src", "UniGetUI.Windows.slnx")))
                return directory.FullName;
        }

        throw new DirectoryNotFoundException("Repository root was not found.");
    }

    /// <summary>
    /// Serves <paramref name="wireResponse"/> on every connection until <paramref name="action"/>
    /// completes, since the SDK resends a request that the broker closed without answering. A null
    /// response disconnects before reading the request; <paramref name="trailing"/> is written after
    /// the client has read the response.
    /// </summary>
    private static async Task<T> WithPipeAsync<T>(
        string? wireResponse,
        Func<BrokerClient, CancellationToken, Task<T>> action,
        NamedPipeBrokerTransportOptions? options = null,
        string? trailing = null,
        Func<string, NamedPipeServerStream>? createServer = null,
        string? pipeName = null)
    {
        pipeName ??= $"unigetui-policy-tests-{Guid.NewGuid():N}";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var server = createServer?.Invoke(pipeName) ?? new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var transport = new NamedPipeBrokerTransport(
            (options ?? new NamedPipeBrokerTransportOptions()) with
            {
                PipeName = pipeName,
                // The test pipe server is not the Agent service.
                VerifyServer = false,
            });
        using var client = new BrokerClient(new BrokerClientOptions
        {
            Transport = transport,
            RequestedElevation = Elevation.Standard,
            EffectiveUser = "CONTOSO\\tester",
            ClientExecutablePath = @"C:\Tests\UniGetUI.exe",
            ClientVersion = "tests",
        });

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        Task serve = ServeAsync(stop.Token);
        bool completed = false;
        try
        {
            T result = await action(client, timeout.Token);
            completed = true;
            return result;
        }
        finally
        {
            stop.Cancel();
            try
            {
                await serve;
            }
            // A failure of the action is the one to report, not how the server noticed it.
            catch (Exception ex) when (!completed || ex is OperationCanceledException or IOException)
            {
            }
        }

        async Task ServeAsync(CancellationToken token)
        {
            while (true)
            {
                await server.WaitForConnectionAsync(token);
                if (wireResponse is not null)
                {
                    // Drain the ASCII test request so closing the pipe models response EOF, not a write failure.
                    using var reader = new StreamReader(server, Encoding.ASCII, leaveOpen: true);
                    int contentLength = 0;
                    while (true)
                    {
                        string? line = await reader.ReadLineAsync(token);
                        Assert.NotNull(line);
                        if (line.Length == 0)
                            break;
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                            contentLength = int.Parse(line["Content-Length:".Length..].Trim());
                    }

                    if (contentLength > 0)
                    {
                        char[] requestBody = new char[contentLength];
                        Assert.Equal(contentLength, await reader.ReadBlockAsync(requestBody.AsMemory(), token));
                    }

                    if (wireResponse.Length > 0)
                    {
                        await server.WriteAsync(Encoding.UTF8.GetBytes(wireResponse), token);
                        await server.FlushAsync(token);
                        if (OperatingSystem.IsWindows())
                            server.WaitForPipeDrain();
                    }

                    if (trailing is not null)
                    {
                        await server.WriteAsync(Encoding.UTF8.GetBytes(trailing), token);
                        await server.FlushAsync(token);
                        if (OperatingSystem.IsWindows())
                            server.WaitForPipeDrain();
                    }
                }

                server.Disconnect();
            }
        }
    }
}
