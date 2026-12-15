using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Devolutions.Now.Policy.Api;
using Devolutions.Now.Policy.Client;
using UniGetUI.PackageEngine.AgentBroker;
using UniGetUI.PackageEngine.AgentBroker.PolicyManagement;
using UniGetUI.PackageEngine.AgentBroker.PolicyWriteElevation;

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
        }, boundedTransport: true);

        Assert.Equal(expectedStatus, status);
    }

    [Theory]
    [InlineData(null, BrokerUnreachableCause.ConnectionClosed)]
    [InlineData("", BrokerUnreachableCause.ConnectionClosed)]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\n{", BrokerUnreachableCause.Unknown)]
    public async Task Reachability_DiagnosesARefusedConnectionOverTheBoundedTransport(
        string? wireResponse,
        BrokerUnreachableCause expectedCause)
    {
        BrokerUnreachableCause cause = await WithPipeAsync(wireResponse, (client, token) =>
            BrokerReachability.DiagnoseAsync(() => true, () => client, token), boundedTransport: true);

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

        // A GET closed before any response byte is retried by the SDK; the test pipe closes every
        // retry the same way, so it ends unreachable. A started response is incomplete.
        if (wireResponse.Length == 0)
            Assert.Equal(BrokerClientErrorKind.BrokerUnavailable, exception.Kind);
        else
            Assert.Equal(BrokerClientErrorKind.InvalidResponse, exception.Kind);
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
        }, boundedTransport: true);

        Assert.Equal("InvalidResponse", status);
    }

    [Fact]
    public async Task PolicyManagementFraming_RejectsActualBodyBeyondDeclaredLength()
    {
        byte[] response = Encoding.UTF8.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\n{}x");
        using var stream = new MemoryStream(response);

        BrokerClientException exception = await Assert.ThrowsAsync<BrokerClientException>(() =>
            BoundedNamedPipeBrokerTransport.ReadResponseAsync(
                stream,
                "/v1/policy/management",
                BrokerPolicyManagementLimits.MaxResponseBodyBytes,
                BrokerClientErrorKind.InvalidResponse,
                CancellationToken.None));

        Assert.Equal(BrokerClientErrorKind.InvalidResponse, exception.Kind);
    }

    [Fact]
    public async Task PolicyManagementFraming_RejectsChunkedBodyBeyondDeclaredLength()
    {
        using var stream = new ChunkedReadStream(
            Encoding.UTF8.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\n{}"),
            Encoding.UTF8.GetBytes("x"));

        BrokerClientException exception = await Assert.ThrowsAsync<BrokerClientException>(() =>
            BoundedNamedPipeBrokerTransport.ReadResponseAsync(
                stream,
                "/v1/policy/management",
                BrokerPolicyManagementLimits.MaxResponseBodyBytes,
                BrokerClientErrorKind.InvalidResponse,
                CancellationToken.None));

        Assert.Equal(BrokerClientErrorKind.InvalidResponse, exception.Kind);
    }

    [Fact]
    public void PolicyManagementResponseBudget_AllowsDuplicatedReplacementContent()
    {
        Assert.True(
            BrokerPolicyManagementLimits.MaxResponseBodyBytes
            > BrokerApi.MaxPolicyManagementBodyBytes * 3);
    }

    private static string HttpResponse(int status, string body) =>
        $"HTTP/1.1 {status} Test\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}";

    private static async Task<T> WithPipeAsync<T>(
        string? wireResponse,
        Func<BrokerClient, CancellationToken, Task<T>> action,
        bool boundedTransport = false)
    {
        string pipeName = $"unigetui-policy-tests-{Guid.NewGuid():N}";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using IBrokerTransport transport = boundedTransport
            ? new BoundedNamedPipeBrokerTransport(
                BrokerPolicyManagementLimits.MaxResponseBodyBytes,
                pipeName)
            : new NamedPipeBrokerTransport(new NamedPipeBrokerTransportOptions
            {
                PipeName = pipeName,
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

        using var stopServing = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        Task<int> serve = ServeAsync();
        Task<T> result = action(client, timeout.Token);
        await Task.WhenAny(serve, result);
        if (result.IsCompleted)
            stopServing.Cancel();
        int connections = await serve;
        Assert.True(connections > 0, "The client finished without ever connecting to the test pipe.");
        return await result;

        async Task<int> ServeAsync()
        {
            int served = 0;
            while (true)
            {
                try
                {
                    await server.WaitForConnectionAsync(stopServing.Token);
                }
                catch (OperationCanceledException) when (!timeout.IsCancellationRequested)
                {
                    return served;
                }

                served++;
                await ExchangeAsync();
            }
        }

        async Task ExchangeAsync()
        {
            if (wireResponse is not null)
            {
                // Drain the ASCII test request so closing the pipe models response EOF, not a write failure.
                using var reader = new StreamReader(server, Encoding.ASCII, leaveOpen: true);
                int contentLength = 0;
                while (true)
                {
                    string? line = await reader.ReadLineAsync(timeout.Token);
                    Assert.NotNull(line);
                    if (line.Length == 0)
                        break;
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        contentLength = int.Parse(line["Content-Length:".Length..].Trim());
                }

                if (contentLength > 0)
                {
                    char[] requestBody = new char[contentLength];
                    Assert.Equal(contentLength, await reader.ReadBlockAsync(requestBody.AsMemory(), timeout.Token));
                }

                if (wireResponse.Length > 0)
                {
                    await server.WriteAsync(Encoding.UTF8.GetBytes(wireResponse), timeout.Token);
                    await server.FlushAsync(timeout.Token);
                    if (OperatingSystem.IsWindows())
                    {
                        try
                        {
                            server.WaitForPipeDrain();
                        }
                        catch (IOException)
                        {
                        }
                    }
                }
            }

            try
            {
                server.Disconnect();
            }
            catch (IOException)
            {
            }
        }
    }

    private sealed class ChunkedReadStream(params byte[][] chunks) : Stream
    {
        private readonly Queue<byte[]> _chunks = new(chunks);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_chunks.Count == 0)
                return ValueTask.FromResult(0);

            byte[] chunk = _chunks.Dequeue();
            Assert.True(chunk.Length <= buffer.Length);
            chunk.CopyTo(buffer);
            return ValueTask.FromResult(chunk.Length);
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
