#if WINDOWS
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Devolutions.Now.Policy.Api;
using Devolutions.Now.Policy.Client;
using Devolutions.Now.Policy.Model;
using UniGetUI.AgentPolicy.ElevatedHelper;
using UniGetUI.PackageEngine.AgentBroker.PolicyWriteElevation.Interop;
using ApiElevation = Devolutions.Now.Policy.Api.Elevation;
using ModelDecision = Devolutions.Now.Policy.Model.Decision;

namespace UniGetUI.PackageEngine.Tests.PolicyWriteElevation;

public class ElevatedBrokerTransportTests
{
    [Fact]
    public async Task ReplacePolicy_ReachesPutEndpointAndParsesStructuredResponse()
    {
        string pipeName = $"unigetui-policy-broker-{Guid.NewGuid():N}";
        string? requestLine = null;
        string? requestBody = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task server = RunServerAsync(
            pipeName,
            async pipe =>
            {
                (requestLine, requestBody) = await ReadRequestAsync(pipe, timeout.Token);
                await WriteResponseAsync(
                    pipe,
                    200,
                    BrokerSerializer.Serialize(Replacement()),
                    timeout.Token);
            },
            timeout.Token);
        using var transport = TestTransport(pipeName);
        using var client = new BrokerClient(ClientOptions(transport));

        PolicyReplacementResponse response = await client.ReplacePolicy(
            ReplacementRequest(),
            timeout.Token);
        await server;

        Assert.Equal("PUT /v1/policy HTTP/1.1", requestLine);
        using JsonDocument requestJson = JsonDocument.Parse(requestBody!);
        Assert.Equal(
            "Create",
            requestJson.RootElement.GetProperty("Operation").GetString());
        Assert.Equal("new-token", response.Management.StoreToken);
        Assert.Equal(PolicyManagementState.Active, response.Management.State);
    }

    [Fact]
    public async Task ReplacePolicy_MapsStructuredBrokerError()
    {
        string pipeName = $"unigetui-policy-broker-{Guid.NewGuid():N}";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task server = RunServerAsync(
            pipeName,
            async pipe =>
            {
                await ReadRequestAsync(pipe, timeout.Token);
                await WriteResponseAsync(
                    pipe,
                    403,
                    BrokerSerializer.Serialize(new ErrorResponse
                    {
                        Server = Server(),
                        Code = ErrorCode.Forbidden,
                        Message = "forbidden",
                    }),
                    timeout.Token);
            },
            timeout.Token);
        using var transport = TestTransport(pipeName);
        using var client = new BrokerClient(ClientOptions(transport));

        BrokerClientException exception = await Assert.ThrowsAsync<BrokerClientException>(
            () => client.ReplacePolicy(ReplacementRequest(), timeout.Token));
        await server;

        Assert.Equal(BrokerClientErrorKind.BrokerError, exception.Kind);
        Assert.Equal(403, exception.StatusCode);
        Assert.Equal(ErrorCode.Forbidden, exception.BrokerError!.Code);
    }

    [Fact]
    public async Task Transport_EofBeforeHeadersIsUnavailable()
    {
        string pipeName = $"unigetui-policy-broker-{Guid.NewGuid():N}";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task server = RunServerAsync(
            pipeName,
            async pipe =>
            {
                await ReadRequestAsync(pipe, timeout.Token);
            },
            timeout.Token);
        using var transport = TestTransport(pipeName);

        BrokerClientException exception = await Assert.ThrowsAsync<BrokerClientException>(
            () => transport.Send(
                new BrokerTransportRequest
                {
                    Method = "PUT",
                    Path = "/v1/policy",
                    Headers = new Dictionary<string, string>(),
                    Body = "{}",
                },
                timeout.Token));
        await server;

        Assert.Equal(BrokerClientErrorKind.BrokerUnavailable, exception.Kind);
    }

    [Fact]
    public async Task BlockingAuthentication_CancellationReturnsAndDisposesLateResult()
    {
        string pipeName = $"unigetui-policy-broker-{Guid.NewGuid():N}";
        using var release = new ManualResetEventSlim();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task server = RunServerAsync(
            pipeName,
            async _ => await disposed.Task.WaitAsync(timeout.Token),
            timeout.Token);
        using var transport = new NamedPipeBrokerTransport(TestOptions(pipeName) with
        {
            ServerAuthenticator = (_, _) =>
            {
                started.TrySetResult();
                release.Wait(CancellationToken.None);
                return ValueTask.FromResult<IDisposable?>(
                    new CallbackDisposable(() => disposed.TrySetResult()));
            },
        });

        Task<BrokerTransportResponse> pending = transport.Send(
            new BrokerTransportRequest
            {
                Method = "PUT",
                Path = "/v1/policy",
                Headers = new Dictionary<string, string>(),
                Body = "{}",
            },
            cancellation.Token);
        await started.Task.WaitAsync(timeout.Token);
        cancellation.Cancel();

        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await pending.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(disposed.Task.IsCompleted);
        }
        finally
        {
            release.Set();
        }

        await disposed.Task.WaitAsync(timeout.Token);
        await server;
    }

    [Fact]
    public async Task AuthenticationTimeout_IsNotCountedAsAuthenticated()
    {
        string pipeName = $"unigetui-policy-broker-{Guid.NewGuid():N}";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var release = new ManualResetEventSlim();
        Task server = RunServerAsync(pipeName, async _ => await Task.Delay(500, timeout.Token), timeout.Token);
        bool authenticated = false;
        using var transport = new NamedPipeBrokerTransport(TestOptions(pipeName) with
        {
            ServerAuthenticatorTimeout = TimeSpan.FromMilliseconds(100),
            ServerAuthenticator = ElevatedBrokerTransport.NotifyOnSuccess(
                (_, _) =>
                {
                    // An in-band check slower than the transport waits for.
                    release.Wait(TimeSpan.FromSeconds(5));
                    return ValueTask.FromResult<IDisposable?>(new NoopDisposable());
                },
                () => authenticated = true),
        });

        try
        {
            BrokerClientException exception = await Assert.ThrowsAsync<BrokerClientException>(
                () => transport.Send(
                    new BrokerTransportRequest
                    {
                        Method = "PUT",
                        Path = "/v1/policy",
                        Headers = new Dictionary<string, string>(),
                        Body = "{}",
                    },
                    timeout.Token));
            Assert.Equal(BrokerClientErrorKind.Timeout, exception.Kind);
        }
        finally
        {
            release.Set();
        }

        await server;
        await Task.Delay(200);
        Assert.False(authenticated);
    }

    [Fact]
    public async Task SuccessfulAuthentication_IsReportedBeforeTheRequestIsSent()
    {
        string pipeName = $"unigetui-policy-broker-{Guid.NewGuid():N}";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        bool authenticatedBeforeRequest = false;
        bool authenticated = false;
        Task server = RunServerAsync(
            pipeName,
            async pipe =>
            {
                await ReadRequestAsync(pipe, timeout.Token);
                authenticatedBeforeRequest = authenticated;
                await WriteResponseAsync(pipe, 404, "", timeout.Token);
            },
            timeout.Token);
        using var transport = new NamedPipeBrokerTransport(TestOptions(pipeName) with
        {
            ServerAuthenticator = ElevatedBrokerTransport.NotifyOnSuccess(
                (_, _) => ValueTask.FromResult<IDisposable?>(new NoopDisposable()),
                () => authenticated = true),
        });

        await transport.Send(
            new BrokerTransportRequest
            {
                Method = "PUT",
                Path = "/v1/policy",
                Headers = new Dictionary<string, string>(),
                Body = "{}",
            },
            timeout.Token);
        await server;

        Assert.True(authenticatedBeforeRequest);
    }

    [Fact]
    public void Options_VerifyTheAgentAndNeverResendAReplacement()
    {
        NamedPipeBrokerTransportOptions options = ElevatedBrokerTransport.Options;

        Assert.True(options.VerifyServer);
        Assert.Equal<BrokerPipeServerAuthenticator?>(
            ElevatedBrokerTransport.AuthenticateServer,
            options.ServerAuthenticator);
        Assert.Equal(System.Security.Principal.TokenImpersonationLevel.Identification, options.ImpersonationLevel);
        Assert.Equal(0, options.MaxBusyRetries);
        Assert.Equal(BrokerClientErrorKind.BrokerUnavailable, options.IncompleteResponseErrorKind);
        Assert.True(options.MaxResponseBodyBytes > BrokerApi.MaxPolicyManagementBodyBytes * 3);
    }

    private const string AgentImage = @"C:\Program Files\Devolutions\Agent\DevolutionsAgent.exe";
    private const string OtherImage = @"C:\Program Files\Devolutions\Agent2\DevolutionsAgent.exe";

    [Fact]
    public void PreverifiedExecutable_KeepsEverySettingButTheAuthenticator()
    {
        using VerifiedBrokerExecutable verified = Verified(AgentImage);

        NamedPipeBrokerTransportOptions options = ElevatedBrokerTransport.For(verified);

        Assert.Same(ElevatedBrokerTransport.Options, ElevatedBrokerTransport.For(null));
        Assert.NotNull(options.ServerAuthenticator);
        Assert.NotEqual<BrokerPipeServerAuthenticator?>(
            ElevatedBrokerTransport.AuthenticateServer,
            options.ServerAuthenticator);
        Assert.Equal(
            ElevatedBrokerTransport.Options with { ServerAuthenticator = options.ServerAuthenticator },
            options);
    }

    [Theory]
    [InlineData(AgentImage)]
    [InlineData(@"c:\program files\devolutions\agent\devolutionsagent.exe")]
    public void ConnectedServer_RunningThePreverifiedExecutableIsNotVerifiedAgain(string serverImage)
    {
        using VerifiedBrokerExecutable verified = Verified(AgentImage);
        bool verifiedInBand = false;

        IDisposable? pin = ElevatedBrokerTransport.AuthenticateImage(
            serverImage,
            verified,
            _ =>
            {
                verifiedInBand = true;
                return new NoopDisposable();
            });

        Assert.Null(pin);
        Assert.False(verifiedInBand);
    }

    [Fact]
    public void ConnectedServer_FromAnotherExecutableIsVerifiedInBand()
    {
        using VerifiedBrokerExecutable verified = Verified(AgentImage);
        string? verifiedImage = null;
        var inBandPin = new NoopDisposable();

        IDisposable? pin = ElevatedBrokerTransport.AuthenticateImage(
            OtherImage,
            verified,
            image =>
            {
                verifiedImage = image;
                return inBandPin;
            });

        Assert.Same(inBandPin, pin);
        Assert.Equal(OtherImage, verifiedImage);
    }

    [Fact]
    public void Preverification_PinsThePipeServerExecutableUntilDisposed()
    {
        string? verifiedImage = null;
        bool released = false;

        VerifiedBrokerExecutable? verified = VerifiedBrokerExecutable.Create(
            AgentImage,
            image =>
            {
                verifiedImage = image;
                return new CallbackDisposable(() => released = true);
            });

        Assert.NotNull(verified);
        Assert.Equal(AgentImage, verifiedImage);
        Assert.True(verified.IsVerified(AgentImage));
        Assert.False(released);
        verified.Dispose();
        Assert.True(released);
    }

    [Fact]
    public void Preverification_LeavesVerificationToTheConnectionWithoutAnIdentifiedServer()
    {
        bool verified = false;

        Assert.Null(VerifiedBrokerExecutable.Create(
            null,
            _ =>
            {
                verified = true;
                return new NoopDisposable();
            }));
        Assert.False(verified);
    }

    [Fact]
    public void Preverification_OfAnUntrustedPipeServerFailsBeforeConnecting()
    {
        BrokerClientException exception = Assert.Throws<BrokerClientException>(() =>
            VerifiedBrokerExecutable.Create(
                @"C:\Users\Public\DevolutionsAgent.exe",
                _ => throw ElevatedBrokerTransport.Failure("untrusted", "/v1/policy")));

        Assert.Equal(BrokerClientErrorKind.ServerVerificationFailed, exception.Kind);
    }

    [Fact]
    public async Task Preverification_RetriesIdentifyingAPipeServerThatWasBrieflyUnavailable()
    {
        int probes = 0;
        string? verifiedImage = null;

        using VerifiedBrokerExecutable? verified = await VerifiedBrokerExecutable.CreateAsync(
            _ => Task.FromResult(++probes < 3 ? null : AgentImage),
            image =>
            {
                verifiedImage = image;
                return new NoopDisposable();
            },
            attempts: 3,
            retryDelay: TimeSpan.Zero,
            CancellationToken.None);

        Assert.Equal(3, probes);
        Assert.Equal(AgentImage, verifiedImage);
        Assert.True(verified!.IsVerified(AgentImage));
    }

    [Fact]
    public async Task Preverification_GivesUpIdentifyingAfterItsAttempts()
    {
        int probes = 0;

        VerifiedBrokerExecutable? verified = await VerifiedBrokerExecutable.CreateAsync(
            _ =>
            {
                probes++;
                return Task.FromResult<string?>(null);
            },
            _ => throw new InvalidOperationException("Nothing to verify."),
            attempts: 3,
            retryDelay: TimeSpan.Zero,
            CancellationToken.None);

        Assert.Null(verified);
        Assert.Equal(3, probes);
    }

    [Fact]
    public async Task PipeServerProbe_SendsNothing()
    {
        string pipeName = $"unigetui-policy-broker-{Guid.NewGuid():N}";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int received = -1;
        Task server = RunServerAsync(
            pipeName,
            async pipe =>
            {
                byte[] buffer = new byte[1];
                try
                {
                    received = await pipe.ReadAsync(buffer, timeout.Token);
                }
                catch (IOException)
                {
                    received = 0;
                }
            },
            timeout.Token);

        string? image = await ElevatedBrokerTransport.FindPipeServerImageAsync(
            ElevatedBrokerTransport.Options with { PipeName = pipeName, VerifyServer = false },
            timeout.Token);
        await server;

        // The server is this test process: identified only when the tests run elevated.
        Assert.True(
            image is null
            || WindowsProcessInspector.PathsAreEqual(
                image,
                WindowsProcessInspector.TryGetCanonicalPath(Environment.ProcessPath!)),
            image);
        Assert.Equal(0, received);
    }

    [Fact]
    public async Task PipeServerProbe_OfAMissingPipeReturnsNothing()
    {
        string? image = await ElevatedBrokerTransport.FindPipeServerImageAsync(
            ElevatedBrokerTransport.Options with
            {
                PipeName = $"unigetui-policy-broker-missing-{Guid.NewGuid():N}",
                VerifyServer = false,
                ConnectTimeout = TimeSpan.FromMilliseconds(200),
            },
            CancellationToken.None);

        Assert.Null(image);
    }

    private static VerifiedBrokerExecutable Verified(string image) =>
        VerifiedBrokerExecutable.Create(image, _ => new NoopDisposable())!;
    // The production options, against a test pipe server that is not the Agent service.
    private static NamedPipeBrokerTransportOptions TestOptions(string pipeName) =>
        ElevatedBrokerTransport.Options with
        {
            PipeName = pipeName,
            VerifyServer = false,
            ServerAuthenticator = (_, _) => ValueTask.FromResult<IDisposable?>(new NoopDisposable()),
        };

    private static NamedPipeBrokerTransport TestTransport(string pipeName) =>
        new(TestOptions(pipeName));

    private static BrokerClientOptions ClientOptions(IBrokerTransport transport) => new()
    {
        Transport = transport,
        RequestedElevation = ApiElevation.Elevated,
        EffectiveUser = @"CONTOSO\tester",
        ClientExecutablePath = @"C:\Tests\UniGetUI.PolicyElevator.exe",
        ClientVersion = "tests",
    };

    private static PolicyReplacementRequest ReplacementRequest() => new()
    {
        Draft = JsonDocument.Parse(PolicySerializer.Serialize(CanonicalDraft()))
            .RootElement.Clone(),
        Operation = PolicyReplacementOperation.Create,
        ConflictHandling = PolicyConflictHandling.Reject,
        ExpectedStoreToken = "store-token",
        ValidationReceipt = "validation-receipt",
    };

    private static PolicyReplacementResponse Replacement() => new()
    {
        Server = Server(),
        Policy = Policy(),
        Validation = new PolicyValidationResult
        {
            ValidatorVersion = "2026.9.17",
            IsValid = true,
            CanonicalDraft = CanonicalDraft(),
            ValidationReceipt = "new-receipt",
            Findings = [],
        },
        Management = new PolicyManagementSnapshot
        {
            State = PolicyManagementState.Active,
            ConfiguredPath = @"C:\ProgramData\Devolutions\PackageBroker\policy.json",
            StoreToken = "new-token",
            Source = PolicyConfigurationSource.DefaultPath,
            WriteCapability = PolicyWriteCapability.Writable,
            ElevationRequired = true,
            Policy = Policy(),
        },
    };

    private static PolicyDocument Policy() => new()
    {
        Metadata = new PolicyMetadata
        {
            Id = "policy-id",
            Publisher = "publisher",
            Revision = 1,
            PublishedAt = DateTimeOffset.Parse("2026-09-17T00:00:00Z"),
        },
        Enforcement = new PolicyEnforcement { DefaultDecision = ModelDecision.Deny },
        Rules = [],
    };

    private static PolicyDraftDocument CanonicalDraft() => new()
    {
        PolicyFormatVersion = PolicyFormatVersion.Current,
        Metadata = new PolicyDraftMetadata { Id = "policy-id", Publisher = "publisher" },
        Enforcement = new PolicyEnforcement { DefaultDecision = ModelDecision.Deny },
        Rules = [],
    };

    private static ServerContext Server() => new()
    {
        ServerVersion = "2026.9.17",
        Transport = Transport.HttpNamedPipe,
    };

    private static async Task RunServerAsync(
        string pipeName,
        Func<NamedPipeServerStream, Task> handler,
        CancellationToken cancellationToken)
    {
        using var server = new NamedPipeServerStream(
            pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
        await server.WaitForConnectionAsync(cancellationToken);
        await handler(server);
    }

    private static async Task<(string RequestLine, string Body)> ReadRequestAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var bytes = new List<byte>();
        byte[] single = new byte[1];
        while (true)
        {
            int read = await stream.ReadAsync(single, cancellationToken);
            Assert.Equal(1, read);
            bytes.Add(single[0]);
            if (bytes.Count >= 4
                && bytes[^4] == '\r'
                && bytes[^3] == '\n'
                && bytes[^2] == '\r'
                && bytes[^1] == '\n')
            {
                break;
            }
        }

        string headers = Encoding.ASCII.GetString([.. bytes]);
        string[] lines = headers.Split("\r\n", StringSplitOptions.None);
        string contentLengthHeader = Assert.Single(
            lines,
            line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
        int contentLength = int.Parse(
            contentLengthHeader.Split(':', 2)[1],
            System.Globalization.CultureInfo.InvariantCulture);
        byte[] body = new byte[contentLength];
        await stream.ReadExactlyAsync(body, cancellationToken);
        return (lines[0], Encoding.UTF8.GetString(body));
    }

    private static async Task WriteResponseAsync(
        Stream stream,
        int statusCode,
        string body,
        CancellationToken cancellationToken)
    {
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
        byte[] headers = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {statusCode} Result\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(headers, cancellationToken);
        await stream.WriteAsync(bodyBytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private sealed class CallbackDisposable(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
#endif
