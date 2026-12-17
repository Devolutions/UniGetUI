using System.IO.Pipes;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.ManagerClasses.Classes;
using UniGetUI.PackageEngine.ManagerClasses.Manager;
using UniGetUI.PackageEngine.Managers.Generic.NuGet;
using UniGetUI.PackageEngine.Managers.Generic.NuGet.Internal;
using UniGetUI.PackageEngine.Managers.PowerShellManager;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Structs;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;
using UniGetUI.PackageEngine.Tests.Infrastructure.Helpers;

namespace UniGetUI.PackageEngine.Tests;

public sealed class NuGetCredentialPluginTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "UniGetUI.NuGetPluginTests",
        Guid.NewGuid().ToString("N")
    );

    public NuGetCredentialPluginTests()
    {
        Directory.CreateDirectory(_tempRoot);
        NuGetFeedCredentials.Replace([]);
        NuGetFeedCredentials.ResetPluginStateForTests();
        NuGetV3ServiceIndex.ClearCache();
        NuGetV3Client.ClearCaches();
    }

    public void Dispose()
    {
        NuGetFeedCredentials.Replace([]);
        NuGetFeedCredentials.ResetPluginStateForTests();
        NuGetV3ServiceIndex.ClearCache();
        NuGetV3Client.ClearCaches();

        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    // -------------------------------------------------------------------------
    // Plugin Discovery
    // -------------------------------------------------------------------------

    [Fact]
    public void DiscoverPrefersNetCoreEnvVarOverPluginPathsAndNetFx()
    {
        string netCoreDll = TouchFile(
            Path.Combine("override", "netcore", "CredentialProvider.Microsoft.dll")
        );
        string pluginPathsExe = TouchFile(
            Path.Combine("override", "generic", "CredentialProvider.Microsoft.exe")
        );
        string netFxExe = TouchFile(
            Path.Combine("override", "netfx", "CredentialProvider.Microsoft.exe")
        );

        var env = CreateEnv(
            isWindows: true,
            dotnetHost: @"C:\dotnet\dotnet.exe",
            envVars: new Dictionary<string, string?>
            {
                [NuGetPluginDiscovery.NetCorePluginPathsEnvVar] = netCoreDll,
                [NuGetPluginDiscovery.PluginPathsEnvVar] = pluginPathsExe,
                [NuGetPluginDiscovery.NetFxPluginPathsEnvVar] = netFxExe,
            }
        );

        IReadOnlyList<NuGetPluginDescriptor> plugins = NuGetPluginDiscovery.Discover(env);

        NuGetPluginDescriptor plugin = Assert.Single(plugins);
        Assert.Equal(Path.GetFullPath(netCoreDll), plugin.FilePath);
        Assert.True(plugin.RequiresDotnetHost);
    }

    [Fact]
    public void DiscoverFallsBackFromNetCoreDllToNetFxExeWhenDotnetHostIsUnavailable()
    {
        string netCoreDll = TouchFile(
            Path.Combine("override", "netcore", "CredentialProvider.Microsoft.dll")
        );
        string netFxExe = TouchFile(
            Path.Combine("override", "netfx", "CredentialProvider.Microsoft.exe")
        );

        var env = CreateEnv(
            isWindows: true,
            dotnetHost: null,
            envVars: new Dictionary<string, string?>
            {
                [NuGetPluginDiscovery.NetCorePluginPathsEnvVar] = netCoreDll,
                [NuGetPluginDiscovery.NetFxPluginPathsEnvVar] = netFxExe,
            }
        );

        IReadOnlyList<NuGetPluginDescriptor> plugins = NuGetPluginDiscovery.Discover(env);

        NuGetPluginDescriptor plugin = Assert.Single(plugins);
        Assert.Equal(Path.GetFullPath(netFxExe), plugin.FilePath);
        Assert.False(plugin.RequiresDotnetHost);
    }

    [Fact]
    public void DiscoverResolvesDirectFilesAndPrefixDirectoriesFromNuGetPluginPaths()
    {
        string directExe = TouchFile(Path.Combine("custom", "direct", "MyCredProvider.exe"));
        string dirPlugin = TouchFile(Path.Combine("custom", "dir", "nuget-plugin-acme.exe"));
        _ = TouchFile(Path.Combine("custom", "dir", "not-a-plugin.exe"));
        string dirPath = Path.GetDirectoryName(dirPlugin)!;

        var env = CreateEnv(
            isWindows: true,
            dotnetHost: @"C:\dotnet\dotnet.exe",
            envVars: new Dictionary<string, string?>
            {
                [NuGetPluginDiscovery.PluginPathsEnvVar] = $"{directExe};{dirPath}",
            }
        );

        IReadOnlyList<NuGetPluginDescriptor> plugins = NuGetPluginDiscovery.Discover(env);

        Assert.Equal(2, plugins.Count);
        Assert.Contains(plugins, p => p.FilePath == Path.GetFullPath(directExe) && !p.RequiresDotnetHost);
        Assert.Contains(plugins, p => p.FilePath == Path.GetFullPath(dirPlugin) && !p.RequiresDotnetHost);
    }

    [Fact]
    public void DiscoverDoesNotFallThroughToStandardLocationsWhenExplicitOverrideIsInvalid()
    {
        string userProfile = Path.Combine(_tempRoot, "profile");
        _ = TouchFile(
            Path.Combine(
                "profile",
                ".nuget",
                "plugins",
                "netcore",
                "CredentialProvider.Microsoft",
                "CredentialProvider.Microsoft.dll"
            )
        );

        var env = CreateEnv(
            isWindows: true,
            dotnetHost: @"C:\dotnet\dotnet.exe",
            userProfile: userProfile,
            envVars: new Dictionary<string, string?>
            {
                [NuGetPluginDiscovery.PluginPathsEnvVar] = Path.Combine(_tempRoot, "missing.exe"),
            }
        );

        Assert.Empty(NuGetPluginDiscovery.Discover(env));
    }

    [Fact]
    public void DiscoverFromStandardLocationsDeduplicatesNetCoreNetFxAndVisualStudioByName()
    {
        string userProfile = Path.Combine(_tempRoot, "home");
        string programFiles = Path.Combine(_tempRoot, "pf");
        string pathDir = Path.Combine(_tempRoot, "bin");

        string netCoreCred = TouchFile(
            Path.Combine(
                "home",
                ".nuget",
                "plugins",
                "netcore",
                "CredentialProvider.Microsoft",
                "CredentialProvider.Microsoft.dll"
            )
        );
        _ = TouchFile(
            Path.Combine(
                "home",
                ".nuget",
                "plugins",
                "netfx",
                "CredentialProvider.Microsoft",
                "CredentialProvider.Microsoft.exe"
            )
        );
        string netFxOnly = TouchFile(
            Path.Combine("home", ".nuget", "plugins", "netfx", "OnlyNetFx", "OnlyNetFx.exe")
        );
        _ = TouchFile(
            Path.Combine(
                "pf",
                "Microsoft Visual Studio",
                "18",
                "Enterprise",
                "Common7",
                "IDE",
                "CommonExtensions",
                "Microsoft",
                "NuGet",
                "Plugins",
                "CredentialProvider.Microsoft",
                "CredentialProvider.Microsoft.exe"
            )
        );
        string vsOnly = TouchFile(
            Path.Combine(
                "pf",
                "Microsoft Visual Studio",
                "18",
                "Enterprise",
                "Common7",
                "IDE",
                "CommonExtensions",
                "Microsoft",
                "NuGet",
                "Plugins",
                "VsBundled",
                "VsBundled.exe"
            )
        );
        string pathPlugin = TouchFile(Path.Combine("bin", "nuget-plugin-tool.bat"));
        _ = TouchFile(Path.Combine("bin", "nuget-plugin-readme.txt"));

        var env = CreateEnv(
            isWindows: true,
            dotnetHost: @"C:\dotnet\dotnet.exe",
            userProfile: userProfile,
            programFiles: programFiles,
            envVars: new Dictionary<string, string?> { ["PATH"] = pathDir }
        );

        IReadOnlyList<NuGetPluginDescriptor> plugins = NuGetPluginDiscovery.Discover(env);

        Assert.Equal(4, plugins.Count);
        Assert.Equal(Path.GetFullPath(netCoreCred), plugins[0].FilePath);
        Assert.True(plugins[0].RequiresDotnetHost);
        Assert.Equal(Path.GetFullPath(netFxOnly), plugins[1].FilePath);
        Assert.False(plugins[1].RequiresDotnetHost);
        Assert.Equal(Path.GetFullPath(vsOnly), plugins[2].FilePath);
        Assert.False(plugins[2].RequiresDotnetHost);
        Assert.Equal(Path.GetFullPath(pathPlugin), plugins[3].FilePath);
        Assert.False(plugins[3].RequiresDotnetHost);
    }

    [Fact]
    public void DiscoverOnUnixRequiresExecuteBitForPathPluginsAndIgnoresNetFx()
    {
        string userProfile = Path.Combine(_tempRoot, "unixhome");
        string pathDir = Path.Combine(_tempRoot, "unixbin");

        string netCoreDll = TouchFile(
            Path.Combine("unixhome", ".nuget", "plugins", "netcore", "Acme", "Acme.dll")
        );
        _ = TouchFile(
            Path.Combine("unixhome", ".nuget", "plugins", "netfx", "WinOnly", "WinOnly.exe")
        );
        string executablePlugin = TouchFile(Path.Combine("unixbin", "nuget-plugin-exec"));
        string nonExecutablePlugin = TouchFile(Path.Combine("unixbin", "nuget-plugin-noexec"));

        var env = CreateEnv(
            isWindows: false,
            // pathDir lives on the host filesystem, so use the host separator to avoid splitting
            // Windows drive prefixes (e.g. "C:\...") when the test runner runs on another drive.
            pathSeparator: Path.PathSeparator,
            dotnetHost: "/usr/bin/dotnet",
            userProfile: userProfile,
            isUnixExecutable: path =>
                string.Equals(
                    Path.GetFullPath(path),
                    Path.GetFullPath(executablePlugin),
                    StringComparison.OrdinalIgnoreCase
                ),
            envVars: new Dictionary<string, string?> { ["PATH"] = pathDir }
        );

        IReadOnlyList<NuGetPluginDescriptor> plugins = NuGetPluginDiscovery.Discover(env);

        Assert.Equal(2, plugins.Count);
        Assert.Contains(plugins, p => p.FilePath == Path.GetFullPath(netCoreDll) && p.RequiresDotnetHost);
        Assert.Contains(
            plugins,
            p => p.FilePath == Path.GetFullPath(executablePlugin) && !p.RequiresDotnetHost
        );
        Assert.DoesNotContain(
            plugins,
            p => p.FilePath == Path.GetFullPath(nonExecutablePlugin)
        );
    }

    // -------------------------------------------------------------------------
    // Protocol Framing, Handshake & Session State Machine
    // -------------------------------------------------------------------------

    [Fact]
    public async Task SessionCompletesSymmetricHandshakeHandlesProgressLogFaultAndAcquiresCredentials()
    {
        Uri feedUri = new("https://pkgs.dev.azure.com/contoso/_packaging/internal/nuget/v3/index.json");
        bool sawEmptyClaimsPayload = false;
        bool sawNonInteractiveAuthRequest = false;
        bool sawLogResponse = false;
        bool sawFaultForUnexpectedRequest = false;
        bool sawCloseWithoutPayload = false;

        NuGetPluginSessionResult result = await RunWithMockPluginAsync(
            feedUri,
            isRetry: false,
            async (reader, writer) =>
            {
                // Read client's Handshake request, but send plugin's own Handshake request FIRST
                // to verify symmetric ordering independence.
                NuGetPluginInboundMessage clientHandshake = ReadRequired(await reader.ReadLineAsync());
                Assert.Equal(NuGetPluginMessageTypes.Request, clientHandshake.Type);
                Assert.Equal(NuGetPluginMethods.Handshake, clientHandshake.Method);

                await WriteJsonAsync(
                    writer,
                    NuGetPluginJson.SerializeMessage(
                        "plugin-hs-1",
                        NuGetPluginMessageTypes.Request,
                        NuGetPluginMethods.Handshake,
                        new NuGetPluginHandshakeRequest
                        {
                            ProtocolVersion = "2.0.0",
                            MinimumProtocolVersion = "1.0.0",
                        },
                        NuGetPluginJsonContext.Default.NuGetPluginHandshakeRequest
                    )
                );

                NuGetPluginInboundMessage clientHsReply = ReadRequired(await reader.ReadLineAsync());
                Assert.Equal("plugin-hs-1", clientHsReply.RequestId);
                Assert.Equal(NuGetPluginMessageTypes.Response, clientHsReply.Type);
                NuGetPluginHandshakeResponse? hsPayload = NuGetPluginJson.DeserializePayload(
                    clientHsReply.Payload,
                    NuGetPluginJsonContext.Default.NuGetPluginHandshakeResponse
                );
                Assert.Equal("Success", hsPayload?.ResponseCode);
                Assert.Equal("2.0.0", hsPayload?.ProtocolVersion);

                await WriteJsonAsync(
                    writer,
                    NuGetPluginJson.SerializeMessage(
                        clientHandshake.RequestId!,
                        NuGetPluginMessageTypes.Response,
                        NuGetPluginMethods.Handshake,
                        new NuGetPluginHandshakeResponse
                        {
                            ResponseCode = "Success",
                            ProtocolVersion = "2.0.0",
                        },
                        NuGetPluginJsonContext.Default.NuGetPluginHandshakeResponse
                    )
                );

                // MonitorNuGetProcessExit
                NuGetPluginInboundMessage monitorReq = ReadRequired(await reader.ReadLineAsync());
                Assert.Equal(NuGetPluginMethods.MonitorNuGetProcessExit, monitorReq.Method);
                await WriteSuccessAsync(writer, monitorReq);

                // Initialize
                NuGetPluginInboundMessage initReq = ReadRequired(await reader.ReadLineAsync());
                Assert.Equal(NuGetPluginMethods.Initialize, initReq.Method);
                NuGetPluginInitializeRequest? initPayload = NuGetPluginJson.DeserializePayload(
                    initReq.Payload,
                    NuGetPluginJsonContext.Default.NuGetPluginInitializeRequest
                );
                Assert.False(string.IsNullOrWhiteSpace(initPayload?.Culture));
                Assert.False(string.IsNullOrWhiteSpace(initPayload?.RequestTimeout));
                await WriteSuccessAsync(writer, initReq);

                // GetOperationClaims: MUST omit PackageSourceRepository and ServiceIndex
                NuGetPluginInboundMessage claimsReq = ReadRequired(await reader.ReadLineAsync());
                Assert.Equal(NuGetPluginMethods.GetOperationClaims, claimsReq.Method);
                sawEmptyClaimsPayload =
                    claimsReq.Payload is { ValueKind: JsonValueKind.Object } obj
                    && !obj.EnumerateObject().Any();
                await WriteJsonAsync(
                    writer,
                    NuGetPluginJson.SerializeMessage(
                        claimsReq.RequestId!,
                        NuGetPluginMessageTypes.Response,
                        NuGetPluginMethods.GetOperationClaims,
                        new NuGetPluginOperationClaimsResponse
                        {
                            Claims = [NuGetPluginOperationClaims.Authentication],
                        },
                        NuGetPluginJsonContext.Default.NuGetPluginOperationClaimsResponse
                    )
                );

                // SetLogLevel
                NuGetPluginInboundMessage logLevelReq = ReadRequired(await reader.ReadLineAsync());
                Assert.Equal(NuGetPluginMethods.SetLogLevel, logLevelReq.Method);
                await WriteSuccessAsync(writer, logLevelReq);

                // GetAuthenticationCredentials
                NuGetPluginInboundMessage authReq = ReadRequired(await reader.ReadLineAsync());
                Assert.Equal(NuGetPluginMethods.GetAuthenticationCredentials, authReq.Method);
                NuGetPluginAuthCredentialsRequest? authPayload = NuGetPluginJson.DeserializePayload(
                    authReq.Payload,
                    NuGetPluginJsonContext.Default.NuGetPluginAuthCredentialsRequest
                );
                sawNonInteractiveAuthRequest =
                    authPayload is not null
                    && authPayload.Uri == feedUri.AbsoluteUri
                    && !authPayload.IsRetry
                    && authPayload.IsNonInteractive
                    && !authPayload.CanShowDialog;

                // Emit Progress keep-alive frame, an inbound Log request, and an unsupported inbound
                // request before replying with the credentials.
                await WriteJsonAsync(
                    writer,
                    NuGetPluginJson.SerializeMessageWithoutPayload(
                        authReq.RequestId!,
                        NuGetPluginMessageTypes.Progress,
                        NuGetPluginMethods.GetAuthenticationCredentials
                    )
                );

                await WriteJsonAsync(
                    writer,
                    NuGetPluginJson.SerializeMessage(
                        "plugin-log-1",
                        NuGetPluginMessageTypes.Request,
                        NuGetPluginMethods.Log,
                        new NuGetPluginLogRequest
                        {
                            LogLevel = "Information",
                            Message = "Acquired token from MSAL cache",
                        },
                        NuGetPluginJsonContext.Default.NuGetPluginLogRequest
                    )
                );
                NuGetPluginInboundMessage logAck = ReadRequired(await reader.ReadLineAsync());
                sawLogResponse =
                    logAck.RequestId == "plugin-log-1"
                    && logAck.Type == NuGetPluginMessageTypes.Response
                    && logAck.Method == NuGetPluginMethods.Log;

                await WriteJsonAsync(
                    writer,
                    NuGetPluginJson.SerializeMessageWithoutPayload(
                        "plugin-unknown-1",
                        NuGetPluginMessageTypes.Request,
                        "GetCredentials"
                    )
                );
                NuGetPluginInboundMessage faultReply = ReadRequired(await reader.ReadLineAsync());
                sawFaultForUnexpectedRequest =
                    faultReply.RequestId == "plugin-unknown-1"
                    && faultReply.Type == NuGetPluginMessageTypes.Fault;

                await WriteJsonAsync(
                    writer,
                    NuGetPluginJson.SerializeMessage(
                        authReq.RequestId!,
                        NuGetPluginMessageTypes.Response,
                        NuGetPluginMethods.GetAuthenticationCredentials,
                        new NuGetPluginAuthCredentialsResponse
                        {
                            Username = "VssSessionToken",
                            Password = "eyJ0eXAiOiJKV1QiLCJhbGciOiJSUzI1NiJ9",
                            AuthenticationTypes = ["Basic"],
                            ResponseCode = NuGetPluginResponseCodes.Success,
                        },
                        NuGetPluginJsonContext.Default.NuGetPluginAuthCredentialsResponse
                    )
                );

                // Close
                NuGetPluginInboundMessage closeReq = ReadRequired(await reader.ReadLineAsync());
                sawCloseWithoutPayload =
                    closeReq.Type == NuGetPluginMessageTypes.Request
                    && closeReq.Method == NuGetPluginMethods.Close
                    && closeReq.Payload is null;
            }
        );

        Assert.True(sawEmptyClaimsPayload);
        Assert.True(sawNonInteractiveAuthRequest);
        Assert.True(sawLogResponse);
        Assert.True(sawFaultForUnexpectedRequest);
        Assert.True(sawCloseWithoutPayload);
        Assert.True(result.SupportsAuthentication);
        Assert.False(result.ProtocolFailed);
        Assert.NotNull(result.Header);
        Assert.Equal("Basic", result.Header.Scheme);
        Assert.Equal(
            Convert.ToBase64String(
                Encoding.UTF8.GetBytes("VssSessionToken:eyJ0eXAiOiJKV1QiLCJhbGciOiJSUzI1NiJ9")
            ),
            result.Header.Parameter
        );
    }

    [Fact]
    public async Task SessionMarksV1ProtocolPluginAsNotSupportingAuthentication()
    {
        bool sawClose = false;
        NuGetPluginSessionResult result = await RunWithMockPluginAsync(
            new Uri("https://pkgs.example.test/v3/index.json"),
            isRetry: false,
            async (reader, writer) =>
            {
                NuGetPluginInboundMessage clientHandshake = ReadRequired(await reader.ReadLineAsync());
                await WriteJsonAsync(
                    writer,
                    NuGetPluginJson.SerializeMessage(
                        clientHandshake.RequestId!,
                        NuGetPluginMessageTypes.Response,
                        NuGetPluginMethods.Handshake,
                        new NuGetPluginHandshakeResponse
                        {
                            ResponseCode = "Success",
                            ProtocolVersion = "1.0.0",
                        },
                        NuGetPluginJsonContext.Default.NuGetPluginHandshakeResponse
                    )
                );
                await WriteJsonAsync(
                    writer,
                    NuGetPluginJson.SerializeMessage(
                        "v1-hs",
                        NuGetPluginMessageTypes.Request,
                        NuGetPluginMethods.Handshake,
                        new NuGetPluginHandshakeRequest
                        {
                            ProtocolVersion = "1.0.0",
                            MinimumProtocolVersion = "1.0.0",
                        },
                        NuGetPluginJsonContext.Default.NuGetPluginHandshakeRequest
                    )
                );
                _ = await reader.ReadLineAsync(); // client reply to v1-hs

                NuGetPluginInboundMessage closeReq = ReadRequired(await reader.ReadLineAsync());
                sawClose = closeReq.Method == NuGetPluginMethods.Close;
            }
        );

        Assert.True(sawClose);
        Assert.Null(result.Header);
        Assert.False(result.SupportsAuthentication);
        Assert.False(result.ProtocolFailed);
    }

    [Fact]
    public async Task SessionSkipsPluginWithoutAuthenticationClaim()
    {
        bool askedForCredentials = false;
        NuGetPluginSessionResult result = await RunWithMockPluginAsync(
            new Uri("https://pkgs.example.test/v3/index.json"),
            isRetry: false,
            async (reader, writer) =>
            {
                await CompleteV2HandshakeAndSetupAsync(reader, writer, claims: ["DownloadPackage"]);
                string? nextLine = await reader.ReadLineAsync();
                NuGetPluginInboundMessage next = ReadRequired(nextLine);
                if (next.Method == NuGetPluginMethods.GetAuthenticationCredentials)
                    askedForCredentials = true;
                Assert.Equal(NuGetPluginMethods.Close, next.Method);
            }
        );

        Assert.False(askedForCredentials);
        Assert.Null(result.Header);
        Assert.False(result.SupportsAuthentication);
        Assert.False(result.ProtocolFailed);
    }

    [Theory]
    [InlineData("Success", "user", "secret", null, true)]
    [InlineData("Success", "", "pat-only", "Basic", true)]
    [InlineData("Success", "user", "secret", "Negotiate,Basic", true)]
    [InlineData("Success", "user", "secret", "", false)]
    [InlineData("Success", "user", "secret", "Negotiate", false)]
    [InlineData("Success", "", "", "Basic", false)]
    [InlineData("NotFound", "user", "secret", "Basic", false)]
    [InlineData("Error", "user", "secret", "Basic", false)]
    public async Task SessionValidatesAuthResponseCodesAndAuthenticationTypes(
        string responseCode,
        string username,
        string password,
        string? authTypesCsv,
        bool expectHeader
    )
    {
        List<string>? authTypes = authTypesCsv is null
            ? null
            : authTypesCsv.Length is 0
                ? []
                : [.. authTypesCsv.Split(',')];

        NuGetPluginSessionResult result = await RunWithMockPluginAsync(
            new Uri("https://pkgs.example.test/v3/index.json"),
            isRetry: true,
            async (reader, writer) =>
            {
                await CompleteV2HandshakeAndSetupAsync(
                    reader,
                    writer,
                    claims: [NuGetPluginOperationClaims.Authentication]
                );
                NuGetPluginInboundMessage logLevel = ReadRequired(await reader.ReadLineAsync());
                await WriteSuccessAsync(writer, logLevel);

                NuGetPluginInboundMessage authReq = ReadRequired(await reader.ReadLineAsync());
                NuGetPluginAuthCredentialsRequest? payload = NuGetPluginJson.DeserializePayload(
                    authReq.Payload,
                    NuGetPluginJsonContext.Default.NuGetPluginAuthCredentialsRequest
                );
                Assert.True(payload?.IsRetry);

                await WriteJsonAsync(
                    writer,
                    NuGetPluginJson.SerializeMessage(
                        authReq.RequestId!,
                        NuGetPluginMessageTypes.Response,
                        NuGetPluginMethods.GetAuthenticationCredentials,
                        new NuGetPluginAuthCredentialsResponse
                        {
                            ResponseCode = responseCode,
                            Username = username,
                            Password = password,
                            AuthenticationTypes = authTypes,
                            Message = responseCode == "NotFound" ? "User interaction is required." : null,
                        },
                        NuGetPluginJsonContext.Default.NuGetPluginAuthCredentialsResponse
                    )
                );
                _ = await reader.ReadLineAsync(); // Close
            }
        );

        Assert.True(result.SupportsAuthentication);
        Assert.False(result.ProtocolFailed);
        Assert.Equal(expectHeader, result.Header is not null);
        if (responseCode == "NotFound")
            Assert.Contains("User interaction is required", result.DiagnosticMessage);
    }

    [Fact]
    public async Task SessionTimesOutCleanlyWhenPluginStalls()
    {
        var fastTimeouts = new NuGetPluginSessionOptions
        {
            HandshakeTimeout = TimeSpan.FromMilliseconds(150),
            SetupRequestTimeout = TimeSpan.FromMilliseconds(150),
            AuthRequestTimeout = TimeSpan.FromMilliseconds(150),
        };

        NuGetPluginSessionResult result = await RunWithMockPluginAsync(
            new Uri("https://pkgs.example.test/v3/index.json"),
            isRetry: false,
            async (reader, _, ct) =>
            {
                await reader.ReadLineAsync(ct);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                }
            },
            fastTimeouts
        );

        Assert.Null(result.Header);
        Assert.True(result.ProtocolFailed);
        Assert.Contains("timed out", result.DiagnosticMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SessionHandlesPrematureEofAndMalformedJsonCleanly()
    {
        NuGetPluginSessionResult eofResult = await RunWithMockPluginAsync(
            new Uri("https://pkgs.example.test/v3/index.json"),
            isRetry: false,
            async (reader, _) =>
            {
                await reader.ReadLineAsync();
                // Close stdout immediately without replying.
            }
        );

        Assert.Null(eofResult.Header);
        Assert.True(eofResult.ProtocolFailed);

        NuGetPluginSessionResult malformedResult = await RunWithMockPluginAsync(
            new Uri("https://pkgs.example.test/v3/index.json"),
            isRetry: false,
            async (reader, writer) =>
            {
                await reader.ReadLineAsync();
                await WriteJsonAsync(writer, "not valid json {{{");
            }
        );

        Assert.Null(malformedResult.Header);
        Assert.True(malformedResult.ProtocolFailed);
    }

    [Fact]
    public async Task RunPluginProcessDrainsStderrPassesPluginFlagAndTerminatesStalledChild()
    {
        string argCapturePath = Path.Combine(_tempRoot, "captured-args.txt");
        string scriptPath = CreateStallingScript(argCapturePath);

        var options = new NuGetPluginSessionOptions
        {
            HandshakeTimeout = TimeSpan.FromMilliseconds(250),
            CloseGraceTimeout = TimeSpan.FromMilliseconds(150),
        };

        NuGetPluginSessionResult result = await NuGetCredentialPluginClient.RunPluginProcessAsync(
            new NuGetPluginDescriptor(scriptPath, RequiresDotnetHost: false),
            dotnetHost: null,
            new Uri("https://pkgs.example.test/v3/index.json"),
            isRetry: false,
            options
        );

        Assert.Null(result.Header);
        Assert.True(result.ProtocolFailed);
        Assert.True(File.Exists(argCapturePath));
        Assert.Contains("-Plugin", File.ReadAllText(argCapturePath), StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // 401-Triggered Acquisition, Caching, Single-Flight, Retry & Same-Origin
    // -------------------------------------------------------------------------

    [Fact]
    public void AnonymousFeedNeverInvokesCredentialPlugins()
    {
        int pluginCalls = 0;
        NuGetFeedCredentials.PluginCredentialAcquirer = (_, _) =>
        {
            Interlocked.Increment(ref pluginCalls);
            return new NuGetPluginAcquisitionResult(Basic("u", "p"), null, true);
        };

        using var server = new TestHttpServer(_ => (200, "ok", "text/plain"));
        Uri feed = new(server.BaseUri, "v3/index.json");

        using HttpClient client = new();
        using HttpResponseMessage response = NuGetFeedCredentials.Send(
            client,
            () => new HttpRequestMessage(HttpMethod.Get, feed),
            feed,
            out bool sentCredentials
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(sentCredentials);
        Assert.Equal(0, pluginCalls);
    }

    [Fact]
    public void StaticNuGetConfigCredentialsSucceedWithoutInvokingPlugins()
    {
        int pluginCalls = 0;
        NuGetFeedCredentials.PluginCredentialAcquirer = (_, _) =>
        {
            Interlocked.Increment(ref pluginCalls);
            return new NuGetPluginAcquisitionResult(Basic("plugin", "tok"), null, true);
        };

        AuthenticationHeaderValue expected = Basic("alice", "static-secret");
        using var server = new TestHttpServer(req =>
            req.Headers["Authorization"] == expected.ToString()
                ? (200, "ok", "text/plain")
                : (401, "unauthorized", "text/plain")
        );
        Uri feed = new(server.BaseUri, "v3/index.json");
        NuGetFeedCredentials.Replace([(feed, expected)]);

        using HttpClient client = new();
        using HttpResponseMessage response = NuGetFeedCredentials.Send(
            client,
            () => new HttpRequestMessage(HttpMethod.Get, feed),
            feed,
            out bool sentCredentials
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(sentCredentials);
        Assert.Equal(0, pluginCalls);
    }

    [Fact]
    public void UnauthorizedAcquiresCachesRefreshesWithIsRetryAndExpiresOnTtl()
    {
        DateTime now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        NuGetFeedCredentials.UtcNow = () => now;
        NuGetFeedCredentials.PluginCredentialTtl = TimeSpan.FromMinutes(10);

        AuthenticationHeaderValue token1 = Basic("vss", "token-1");
        AuthenticationHeaderValue token2 = Basic("vss", "token-2");
        AuthenticationHeaderValue token3 = Basic("vss", "token-3");
        AuthenticationHeaderValue accepted = token1;

        List<(Uri Feed, bool IsRetry)> calls = [];
        NuGetFeedCredentials.PluginCredentialAcquirer = (feedUri, isRetry) =>
        {
            calls.Add((feedUri, isRetry));
            AuthenticationHeaderValue next = calls.Count switch
            {
                1 => token1,
                2 => token2,
                _ => token3,
            };
            return new NuGetPluginAcquisitionResult(next, null, AnyPluginTried: true);
        };

        using var server = new TestHttpServer(req =>
            req.Headers["Authorization"] == accepted.ToString()
                ? (200, "ok", "text/plain")
                : (401, "unauthorized", "text/plain")
        );

        Uri feedWithIndex = new(server.BaseUri, "org/_packaging/feed/nuget/v3/index.json");
        Uri feedWithoutIndex = new(server.BaseUri, "org/_packaging/feed/nuget/v3");
        Uri resourceUrl = new(server.BaseUri, "org/_packaging/feed/nuget/v3/flat2/tool/index.json");

        using HttpClient client = new();

        // 1. Initial 401 -> acquires token1 with isRetry=false and retries successfully.
        using (
            HttpResponseMessage r1 = NuGetFeedCredentials.Send(
                client,
                () => new HttpRequestMessage(HttpMethod.Get, feedWithIndex),
                feedWithIndex,
                out bool sent1
            )
        )
        {
            Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
            Assert.True(sent1);
        }

        Assert.Single(calls);
        Assert.Equal((feedWithIndex, false), calls[0]);

        // 2. Subsequent call (even without /index.json suffix) hits the cache directly.
        using (
            HttpResponseMessage r2 = NuGetFeedCredentials.Send(
                client,
                () => new HttpRequestMessage(HttpMethod.Get, resourceUrl),
                feedWithoutIndex,
                out bool sent2
            )
        )
        {
            Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
            Assert.True(sent2);
        }

        Assert.Single(calls);

        // 3. Server rejects cached token1 before TTL -> refreshes with isRetry=true.
        accepted = token2;
        using (
            HttpResponseMessage r3 = NuGetFeedCredentials.Send(
                client,
                () => new HttpRequestMessage(HttpMethod.Get, resourceUrl),
                feedWithIndex
            )
        )
        {
            Assert.Equal(HttpStatusCode.OK, r3.StatusCode);
        }

        Assert.Equal(2, calls.Count);
        Assert.True(calls[1].IsRetry);

        // 4. Advance past TTL -> local cache expires and next 401 acquires fresh token with isRetry=false.
        now = now.AddMinutes(11);
        accepted = token3;
        using (
            HttpResponseMessage r4 = NuGetFeedCredentials.Send(
                client,
                () => new HttpRequestMessage(HttpMethod.Get, resourceUrl),
                feedWithIndex
            )
        )
        {
            Assert.Equal(HttpStatusCode.OK, r4.StatusCode);
        }

        Assert.Equal(3, calls.Count);
        Assert.False(calls[2].IsRetry);
    }

    [Fact]
    public void StaleDiskCachedPluginTokenTriggersImmediateIsRetryRefresh()
    {
        AuthenticationHeaderValue staleToken = Basic("vss", "stale-from-disk");
        AuthenticationHeaderValue freshToken = Basic("vss", "fresh-from-msal");
        List<bool> retryFlags = [];

        NuGetFeedCredentials.PluginCredentialAcquirer = (_, isRetry) =>
        {
            retryFlags.Add(isRetry);
            return new NuGetPluginAcquisitionResult(
                isRetry ? freshToken : staleToken,
                null,
                AnyPluginTried: true
            );
        };

        using var server = new TestHttpServer(req =>
            req.Headers["Authorization"] == freshToken.ToString()
                ? (200, "ok", "text/plain")
                : (401, "unauthorized", "text/plain")
        );
        Uri feed = new(server.BaseUri, "v3/index.json");

        using HttpClient client = new();
        using HttpResponseMessage response = NuGetFeedCredentials.Send(
            client,
            () => new HttpRequestMessage(HttpMethod.Get, feed),
            feed,
            out bool sentCredentials
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(sentCredentials);
        Assert.Equal([false, true], retryFlags);
    }

    [Fact]
    public async Task ConcurrentUnauthorizedRequestsShareOneSingleFlightPluginAcquisition()
    {
        const int concurrency = 8;
        int pluginCalls = 0;
        AuthenticationHeaderValue token = Basic("vss", "shared-token");

        NuGetFeedCredentials.PluginCredentialAcquirer = (_, _) =>
        {
            Interlocked.Increment(ref pluginCalls);
            Thread.Sleep(100);
            return new NuGetPluginAcquisitionResult(token, null, AnyPluginTried: true);
        };

        using var server = new TestHttpServer(
            req =>
                req.Headers["Authorization"] == token.ToString()
                    ? (200, "ok", "text/plain")
                    : (401, "unauthorized", "text/plain"),
            handleConcurrently: true
        );
        Uri feed = new(server.BaseUri, "v3/index.json");

        using var startBarrier = new Barrier(concurrency);
        Task<HttpStatusCode>[] tasks = Enumerable
            .Range(0, concurrency)
            .Select(i =>
                Task.Run(() =>
                {
                    using HttpClient client = new();
                    Uri pkgUrl = new(server.BaseUri, $"flat/pkg-{i}/index.json");
                    startBarrier.SignalAndWait();
                    using HttpResponseMessage response = NuGetFeedCredentials.Send(
                        client,
                        () => new HttpRequestMessage(HttpMethod.Get, pkgUrl),
                        feed
                    );
                    return response.StatusCode;
                })
            )
            .ToArray();

        HttpStatusCode[] statuses = await Task.WhenAll(tasks);

        Assert.Equal(1, pluginCalls);
        Assert.All(statuses, status => Assert.Equal(HttpStatusCode.OK, status));
    }

    [Fact]
    public void NonInteractiveAuthFailureEntersCooldownAndRecoversAfterCooldownExpires()
    {
        DateTime now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        NuGetFeedCredentials.UtcNow = () => now;
        NuGetFeedCredentials.FailureCooldown = TimeSpan.FromMinutes(2);

        int pluginCalls = 0;
        bool signedIn = false;
        AuthenticationHeaderValue token = Basic("vss", "after-signin");

        NuGetFeedCredentials.PluginCredentialAcquirer = (_, _) =>
        {
            Interlocked.Increment(ref pluginCalls);
            return signedIn
                ? new NuGetPluginAcquisitionResult(token, null, AnyPluginTried: true)
                : new NuGetPluginAcquisitionResult(
                    Header: null,
                    DiagnosticMessage: "User interaction is required to acquire a token.",
                    AnyPluginTried: true
                );
        };

        using var server = new TestHttpServer(req =>
            req.Headers["Authorization"] == token.ToString()
                ? (200, "ok", "text/plain")
                : (401, "unauthorized", "text/plain")
        );
        Uri feed = new(server.BaseUri, "v3/index.json");
        using HttpClient client = new();

        using (
            HttpResponseMessage r1 = NuGetFeedCredentials.Send(
                client,
                () => new HttpRequestMessage(HttpMethod.Get, feed),
                feed
            )
        )
            Assert.Equal(HttpStatusCode.Unauthorized, r1.StatusCode);

        // Within cooldown: must NOT invoke the plugin again.
        now = now.AddSeconds(30);
        using (
            HttpResponseMessage r2 = NuGetFeedCredentials.Send(
                client,
                () => new HttpRequestMessage(HttpMethod.Get, feed),
                feed
            )
        )
            Assert.Equal(HttpStatusCode.Unauthorized, r2.StatusCode);

        Assert.Equal(1, pluginCalls);

        // After cooldown expires and user signs in interactively: recovers cleanly.
        signedIn = true;
        now = now.AddMinutes(3);
        using (
            HttpResponseMessage r3 = NuGetFeedCredentials.Send(
                client,
                () => new HttpRequestMessage(HttpMethod.Get, feed),
                feed
            )
        )
            Assert.Equal(HttpStatusCode.OK, r3.StatusCode);

        Assert.Equal(2, pluginCalls);
    }

    [Fact]
    public void RejectedPluginTokenEntersCooldownInsteadOfRetryingEveryRequest()
    {
        DateTime now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        NuGetFeedCredentials.UtcNow = () => now;
        NuGetFeedCredentials.FailureCooldown = TimeSpan.FromMinutes(2);

        int pluginCalls = 0;
        NuGetFeedCredentials.PluginCredentialAcquirer = (_, _) =>
        {
            Interlocked.Increment(ref pluginCalls);
            return new NuGetPluginAcquisitionResult(
                Basic("vss", "no-feed-permission"),
                null,
                AnyPluginTried: true
            );
        };

        using var server = new TestHttpServer(_ => (401, "unauthorized", "text/plain"));
        Uri feed = new(server.BaseUri, "v3/index.json");
        using HttpClient client = new();

        using (
            HttpResponseMessage r1 = NuGetFeedCredentials.Send(
                client,
                () => new HttpRequestMessage(HttpMethod.Get, feed),
                feed
            )
        )
            Assert.Equal(HttpStatusCode.Unauthorized, r1.StatusCode);

        int callsAfterFirst = pluginCalls;
        Assert.Equal(2, callsAfterFirst); // initial isRetry=false + single isRetry=true check

        using (
            HttpResponseMessage r2 = NuGetFeedCredentials.Send(
                client,
                () => new HttpRequestMessage(HttpMethod.Get, feed),
                feed
            )
        )
            Assert.Equal(HttpStatusCode.Unauthorized, r2.StatusCode);

        Assert.Equal(callsAfterFirst, pluginCalls);
    }

    [Fact]
    public async Task ConcurrentStalePluginTokenRefreshFailureEntersCooldownAtomically()
    {
        AuthenticationHeaderValue staleToken = Basic("vss", "stuck-token");
        bool acceptToken = true;
        int retryCalls = 0;
        using var enteredRetry = new ManualResetEventSlim();
        using var releaseRetry = new ManualResetEventSlim();

        NuGetFeedCredentials.PluginCredentialAcquirer = (_, isRetry) =>
        {
            if (isRetry)
            {
                Interlocked.Increment(ref retryCalls);
                enteredRetry.Set();
                releaseRetry.Wait(TimeSpan.FromSeconds(10));
            }

            return new NuGetPluginAcquisitionResult(staleToken, null, AnyPluginTried: true);
        };

        using var server = new TestHttpServer(req =>
            Volatile.Read(ref acceptToken)
            && req.Headers["Authorization"] == staleToken.ToString()
                ? (200, "ok", "text/plain")
                : (401, "unauthorized", "text/plain")
        );
        Uri feed = new(server.BaseUri, "v3/index.json");
        using HttpClient client = new();

        // Populate the plugin cache with staleToken.
        using (
            HttpResponseMessage seed = NuGetFeedCredentials.Send(
                client,
                () => new HttpRequestMessage(HttpMethod.Get, feed),
                feed
            )
        )
            Assert.Equal(HttpStatusCode.OK, seed.StatusCode);

        // Now the server rejects staleToken and the provider keeps returning the same rejected token.
        Volatile.Write(ref acceptToken, false);

        Task<HttpStatusCode> first = Task.Run(() =>
        {
            using HttpResponseMessage resp = NuGetFeedCredentials.Send(
                client,
                () => new HttpRequestMessage(HttpMethod.Get, feed),
                feed
            );
            return resp.StatusCode;
        });

        Assert.True(enteredRetry.Wait(TimeSpan.FromSeconds(10)));

        Task<HttpStatusCode> second = Task.Run(() =>
        {
            using HttpResponseMessage resp = NuGetFeedCredentials.Send(
                client,
                () => new HttpRequestMessage(HttpMethod.Get, feed),
                feed
            );
            return resp.StatusCode;
        });

        // Wait until the second request is blocked on the feed lock while the first holds it.
        Assert.NotSame(second, await Task.WhenAny(second, Task.Delay(150)));
        releaseRetry.Set();

        HttpStatusCode[] statuses = await Task.WhenAll(first, second);
        Assert.All(statuses, s => Assert.Equal(HttpStatusCode.Unauthorized, s));
        Assert.Equal(1, Volatile.Read(ref retryCalls));
    }

    [Fact]
    public void CrossOriginRequestsNeverReceiveFeedCredentialsOrInvokePlugins()
    {
        int pluginCalls = 0;
        AuthenticationHeaderValue token = Basic("vss", "feed-secret");
        NuGetFeedCredentials.PluginCredentialAcquirer = (_, _) =>
        {
            Interlocked.Increment(ref pluginCalls);
            return new NuGetPluginAcquisitionResult(token, null, AnyPluginTried: true);
        };

        using var feedServer = new TestHttpServer(req =>
            req.Headers["Authorization"] == token.ToString()
                ? (200, "ok", "text/plain")
                : (401, "unauthorized", "text/plain")
        );

        string? foreignAuthHeader = null;
        using var foreignServer = new TestHttpServer(req =>
        {
            foreignAuthHeader = req.Headers["Authorization"];
            return (401, "foreign unauthorized", "text/plain");
        });

        Uri feed = new(feedServer.BaseUri, "v3/index.json");
        using HttpClient client = new();

        // Populate plugin cache for feedServer first.
        using (
            HttpResponseMessage prime = NuGetFeedCredentials.Send(
                client,
                () => new HttpRequestMessage(HttpMethod.Get, feed),
                feed
            )
        )
            Assert.Equal(HttpStatusCode.OK, prime.StatusCode);

        Assert.Equal(1, pluginCalls);

        // Request to a different origin (different port) must never leak feedServer's token or
        // trigger another plugin lookup.
        Uri foreignResource = new(foreignServer.BaseUri, "blobs/package.nupkg");
        using (
            HttpResponseMessage foreign = NuGetFeedCredentials.Send(
                client,
                () => new HttpRequestMessage(HttpMethod.Get, foreignResource),
                feed,
                out bool sentCredentials
            )
        )
        {
            Assert.Equal(HttpStatusCode.Unauthorized, foreign.StatusCode);
            Assert.False(sentCredentials);
        }

        Assert.Null(foreignAuthHeader);
        Assert.Equal(1, pluginCalls);
    }

    [Fact]
    public void ReplacePreservesPluginCacheWhenStaticCredsAreUnchangedAndEvictsWhenChanged()
    {
        AuthenticationHeaderValue pluginToken = Basic("vss", "plugin-tok");
        AuthenticationHeaderValue newStatic = Basic("alice", "new-pat");
        int pluginCalls = 0;
        NuGetFeedCredentials.PluginCredentialAcquirer = (_, _) =>
        {
            Interlocked.Increment(ref pluginCalls);
            return new NuGetPluginAcquisitionResult(pluginToken, null, AnyPluginTried: true);
        };

        string? lastAuth = null;
        using var server = new TestHttpServer(req =>
        {
            lastAuth = req.Headers["Authorization"];
            return lastAuth is not null
                ? (200, "ok", "text/plain")
                : (401, "unauthorized", "text/plain");
        });

        Uri feed = new(server.BaseUri, "v3/index.json");
        using HttpClient client = new();

        using (
            HttpResponseMessage r1 = NuGetFeedCredentials.Send(
                client,
                () => new HttpRequestMessage(HttpMethod.Get, feed),
                feed
            )
        )
            Assert.Equal(HttpStatusCode.OK, r1.StatusCode);

        Assert.Equal(1, pluginCalls);
        Assert.Equal(pluginToken.ToString(), lastAuth);

        // Reloading unchanged empty static config preserves the cached plugin token.
        NuGetFeedCredentials.Replace([]);
        using (
            HttpResponseMessage r2 = NuGetFeedCredentials.Send(
                client,
                () => new HttpRequestMessage(HttpMethod.Get, feed),
                feed
            )
        )
            Assert.Equal(HttpStatusCode.OK, r2.StatusCode);

        Assert.Equal(1, pluginCalls);
        Assert.Equal(pluginToken.ToString(), lastAuth);

        // Adding a static credential for that feed evicts the plugin cache so the new PAT is used.
        NuGetFeedCredentials.Replace([(feed, newStatic)]);
        using (
            HttpResponseMessage r3 = NuGetFeedCredentials.Send(
                client,
                () => new HttpRequestMessage(HttpMethod.Get, feed),
                feed
            )
        )
            Assert.Equal(HttpStatusCode.OK, r3.StatusCode);

        Assert.Equal(1, pluginCalls);
        Assert.Equal(newStatic.ToString(), lastAuth);
    }

    // -------------------------------------------------------------------------
    // End-to-End NuGet V3 & V2 Manager Flows
    // -------------------------------------------------------------------------

    [Fact]
    public void V3ServiceIndexAndUpdatesAuthenticateViaPluginWithoutPoisoningCacheOn401()
    {
        DateTime now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        NuGetFeedCredentials.UtcNow = () => now;
        NuGetFeedCredentials.FailureCooldown = TimeSpan.FromMinutes(2);

        AuthenticationHeaderValue token = Basic("VssSessionToken", "ado-token");
        bool canAuthenticate = false;
        NuGetFeedCredentials.PluginCredentialAcquirer = (_, _) =>
            canAuthenticate
                ? new NuGetPluginAcquisitionResult(token, null, AnyPluginTried: true)
                : new NuGetPluginAcquisitionResult(
                    null,
                    "User interaction is required.",
                    AnyPluginTried: true
                );

        TestHttpServer? server = null;
        server = new TestHttpServer(req =>
        {
            if (req.Headers["Authorization"] != token.ToString())
                return (401, "unauthorized", "text/plain");

            string path = req.Url?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/v3/index.json", StringComparison.OrdinalIgnoreCase))
            {
                string body =
                    $$"""
                    {
                      "version": "3.0.0",
                      "resources": [
                        { "@id": "{{server!.BaseUri}}flat/", "@type": "PackageBaseAddress/3.0.0" },
                        { "@id": "{{server.BaseUri}}reg/", "@type": "RegistrationsBaseUrl/3.6.0" }
                      ]
                    }
                    """;
                return (200, body, "application/json");
            }

            if (path.Equals("/flat/contoso.tool/index.json", StringComparison.OrdinalIgnoreCase))
                return (200, """{"versions":["1.0.0","2.0.0"]}""", "application/json");

            if (path.Equals("/reg/contoso.tool/2.0.0.json", StringComparison.OrdinalIgnoreCase))
                return (
                    200,
                    """{"catalogEntry":{"id":"Contoso.Tool","version":"2.0.0","listed":true}}""",
                    "application/json"
                );

            return (404, "not found", "text/plain");
        });

        using (server)
        {
            Uri feedUrl = new(server.BaseUri, "v3/index.json");
            IManagerSource source = new SourceBuilder().WithName("PrivateAdo").WithUrl(feedUrl.AbsoluteUri).Build();

            // Failed non-interactive auth returns null and does NOT poison the V3 index cache.
            Assert.Null(NuGetV3ServiceIndex.Resolve(source));

            // Once signed in and past cooldown, V3 service index and update check succeed.
            canAuthenticate = true;
            now = now.AddMinutes(3);

            NuGetV3ServiceIndex? index = NuGetV3ServiceIndex.Resolve(source);
            Assert.NotNull(index);

            string? update = NuGetV3Client.GetUpdateCandidate(
                index,
                "Contoso.Tool",
                "1.0.0",
                includePreRelease: false,
                out bool requestFailed
            );
            Assert.False(requestFailed);
            Assert.Equal("2.0.0", update);
        }
    }

    [Fact]
    public void FailingPrivateV3SourceDoesNotDegradeHealthyPublicSourceDuringUpdateCheck()
    {
        NuGetFeedCredentials.PluginCredentialAcquirer = (_, _) =>
            new NuGetPluginAcquisitionResult(
                null,
                "User interaction is required.",
                AnyPluginTried: true
            );

        using var privateServer = new TestHttpServer(_ => (401, "unauthorized", "text/plain"));

        TestHttpServer? publicServer = null;
        publicServer = new TestHttpServer(req =>
        {
            string path = req.Url?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/v3/index.json", StringComparison.OrdinalIgnoreCase))
            {
                string body =
                    $$"""
                    {
                      "version": "3.0.0",
                      "resources": [
                        { "@id": "{{publicServer!.BaseUri}}flat/", "@type": "PackageBaseAddress/3.0.0" },
                        { "@id": "{{publicServer.BaseUri}}reg/", "@type": "RegistrationsBaseUrl/3.6.0" }
                      ]
                    }
                    """;
                return (200, body, "application/json");
            }

            if (path.Equals("/flat/public.tool/index.json", StringComparison.OrdinalIgnoreCase))
                return (200, """{"versions":["1.0.0","1.5.0"]}""", "application/json");

            if (path.Equals("/reg/public.tool/1.5.0.json", StringComparison.OrdinalIgnoreCase))
                return (
                    200,
                    """{"catalogEntry":{"id":"Public.Tool","version":"1.5.0","listed":true}}""",
                    "application/json"
                );

            return (404, "not found", "text/plain");
        });

        using (publicServer)
        {
            var manager = new MultiSourceNuGetManager(
                new Uri(publicServer.BaseUri, "v3/index.json"),
                new Uri(privateServer.BaseUri, "v3/index.json")
            );
            var installed = new PackageBuilder()
                .WithManager(manager)
                .WithSource(manager.PublicSource)
                .WithName("Public.Tool")
                .WithId("Public.Tool")
                .WithVersion("1.0.0")
                .Build();
            manager.Installed = [installed];

            IReadOnlyList<Package> updates = manager.RunGetAvailableUpdates();

            Package update = Assert.Single(updates);
            Assert.Equal("Public.Tool", update.Id);
            Assert.Equal("1.5.0", update.NewVersionString);
            Assert.Same(manager.PublicSource, update.Source);
        }
    }

    [Fact]
    public void V2SearchAndUpdateCheckAuthenticateViaPlugin()
    {
        AuthenticationHeaderValue token = Basic("VssSessionToken", "v2-token");
        int pluginCalls = 0;
        NuGetFeedCredentials.PluginCredentialAcquirer = (_, _) =>
        {
            Interlocked.Increment(ref pluginCalls);
            return new NuGetPluginAcquisitionResult(token, null, AnyPluginTried: true);
        };

        const string entryXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom" xmlns:d="http://schemas.microsoft.com/ado/2007/08/dataservices" xmlns:m="http://schemas.microsoft.com/ado/2007/08/dataservices/metadata">
              <entry>
                <id>https://feed.example.test/Packages(Id='Internal.Pkg',Version='2.0.0')</id>
                <m:properties>
                  <d:Id>Internal.Pkg</d:Id>
                  <d:Version>2.0.0</d:Version>
                  <d:Published>2026-01-15T00:00:00Z</d:Published>
                </m:properties>
              </entry>
            </feed>
            """;

        using var server = new TestHttpServer(req =>
            req.Headers["Authorization"] == token.ToString()
                ? (200, entryXml, "application/atom+xml")
                : (401, "unauthorized", "text/plain")
        );

        Uri feedUrl = new(server.BaseUri, "api/v2");
        var manager = new MultiSourceNuGetManager(feedUrl);
        var installed = new PackageBuilder()
            .WithManager(manager)
            .WithSource(manager.PublicSource)
            .WithName("Internal.Pkg")
            .WithId("Internal.Pkg")
            .WithVersion("1.0.0")
            .Build();
        manager.Installed = [installed];

        IReadOnlyList<Package> found = manager.RunFindPackages("Internal.Pkg");
        IReadOnlyList<Package> updates = manager.RunGetAvailableUpdates();

        Assert.Single(found, p => p.Id == "Internal.Pkg" && p.VersionString == "2.0.0");
        Assert.Single(updates, p => p.Id == "Internal.Pkg" && p.NewVersionString == "2.0.0");
        Assert.Equal(1, pluginCalls);
    }

    [Fact]
    public void ManifestLoaderAndV2DetailsVersionListAuthenticateViaPlugin()
    {
        AuthenticationHeaderValue token = Basic("VssSessionToken", "manifest-v2-token");
        int pluginCalls = 0;
        NuGetFeedCredentials.PluginCredentialAcquirer = (_, _) =>
        {
            Interlocked.Increment(ref pluginCalls);
            return new NuGetPluginAcquisitionResult(token, null, AnyPluginTried: true);
        };

        const string manifestXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <entry xmlns="http://www.w3.org/2005/Atom" xmlns:d="http://schemas.microsoft.com/ado/2007/08/dataservices" xmlns:m="http://schemas.microsoft.com/ado/2007/08/dataservices/metadata">
              <m:properties>
                <d:Id>Manifest.Pkg</d:Id>
                <d:Version>1.2.3</d:Version>
                <d:Description>Private internal package</d:Description>
              </m:properties>
            </entry>
            """;

        const string versionsXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom" xmlns:d="http://schemas.microsoft.com/ado/2007/08/dataservices" xmlns:m="http://schemas.microsoft.com/ado/2007/08/dataservices/metadata">
              <entry><id>https://feed.example.test/Packages(Id='Manifest.Pkg',Version='1.2.3')</id><m:properties><d:Version>1.2.3</d:Version></m:properties></entry>
              <entry><id>https://feed.example.test/Packages(Id='Manifest.Pkg',Version='1.2.0')</id><m:properties><d:Version>1.2.0</d:Version></m:properties></entry>
            </feed>
            """;

        using var server = new TestHttpServer(req =>
        {
            if (req.Headers["Authorization"] != token.ToString())
                return (401, "unauthorized", "text/plain");

            string path = req.Url?.PathAndQuery ?? string.Empty;
            if (path.Contains("FindPackagesById", StringComparison.OrdinalIgnoreCase))
                return (200, versionsXml, "application/atom+xml");
            if (path.Contains("Packages(Id='Manifest.Pkg',Version='1.2.3')", StringComparison.OrdinalIgnoreCase))
                return (200, manifestXml, "application/atom+xml");

            return (404, "not found", "text/plain");
        });

        Uri feedUrl = new(server.BaseUri, "api/v2");
        var manager = new MultiSourceNuGetManager(feedUrl);
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithSource(manager.PublicSource)
            .WithName("Manifest.Pkg")
            .WithId("Manifest.Pkg")
            .WithVersion("1.2.3")
            .Build();

        string? manifest = NuGetManifestLoader.GetManifestContent(package);
        IReadOnlyList<string> versions = manager.DetailsHelper.GetVersions(package);

        Assert.NotNull(manifest);
        Assert.Contains("Private internal package", manifest);
        Assert.Equal(["1.2.0", "1.2.3"], versions);
        Assert.Equal(1, pluginCalls);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private string TouchFile(string relativePath)
    {
        string fullPath = Path.Combine(_tempRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, string.Empty);
        return fullPath;
    }

    private static NuGetPluginDiscoveryEnvironment CreateEnv(
        bool isWindows,
        string? dotnetHost,
        char? pathSeparator = null,
        string? userProfile = null,
        string? programFiles = null,
        string? programFilesX86 = null,
        Func<string, bool>? isUnixExecutable = null,
        IReadOnlyDictionary<string, string?>? envVars = null
    ) =>
        new()
        {
            IsWindows = isWindows,
            PathSeparator = pathSeparator ?? (isWindows ? ';' : ':'),
            GetEnvironmentVariable = name =>
                envVars is not null && envVars.TryGetValue(name, out string? value) ? value : null,
            GetUserProfile = () => userProfile,
            GetProgramFiles = () => programFiles,
            GetProgramFilesX86 = () => programFilesX86,
            IsUnixExecutable = isUnixExecutable ?? (_ => false),
            ResolveDotnetHost = _ => dotnetHost,
        };

    private static AuthenticationHeaderValue Basic(string user, string password) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));

    private static Task<NuGetPluginSessionResult> RunWithMockPluginAsync(
        Uri feedUri,
        bool isRetry,
        Func<StreamReader, StreamWriter, Task> pluginScript,
        NuGetPluginSessionOptions? options = null
    ) =>
        RunWithMockPluginAsync(
            feedUri,
            isRetry,
            (reader, writer, _) => pluginScript(reader, writer),
            options
        );

    private static async Task<NuGetPluginSessionResult> RunWithMockPluginAsync(
        Uri feedUri,
        bool isRetry,
        Func<StreamReader, StreamWriter, CancellationToken, Task> pluginScript,
        NuGetPluginSessionOptions? options = null
    )
    {
        using var clientToPluginServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var clientToPluginClient = new AnonymousPipeClientStream(
            PipeDirection.In,
            clientToPluginServer.ClientSafePipeHandle
        );
        using var pluginToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var pluginToClientClient = new AnonymousPipeClientStream(
            PipeDirection.In,
            pluginToClientServer.ClientSafePipeHandle
        );
        using var pluginCts = new CancellationTokenSource();

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var clientWriter = new StreamWriter(clientToPluginServer, utf8NoBom, leaveOpen: true);
        using var clientReader = new StreamReader(pluginToClientClient, utf8NoBom, leaveOpen: true);

        Task pluginTask = Task.Run(async () =>
        {
            using var pluginReader = new StreamReader(
                clientToPluginClient,
                utf8NoBom,
                leaveOpen: true
            );
            var pluginWriter = new StreamWriter(pluginToClientServer, utf8NoBom, leaveOpen: true);
            try
            {
                await pluginScript(pluginReader, pluginWriter, pluginCts.Token);
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                try
                {
                    pluginWriter.Dispose();
                }
                catch (IOException)
                {
                }
                catch (ObjectDisposedException)
                {
                }

                pluginToClientServer.Dispose();
            }
        });

        NuGetPluginSessionResult result;
        try
        {
            var session = new NuGetPluginSession(
                clientReader,
                clientWriter,
                options ?? NuGetPluginSessionOptions.Default,
                "MockPlugin"
            );
            result = await session.RunAsync(feedUri, isRetry);
        }
        finally
        {
            pluginCts.Cancel();
            try
            {
                clientWriter.Dispose();
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }

            clientToPluginServer.Dispose();
        }

        await pluginTask.WaitAsync(TimeSpan.FromSeconds(5));
        return result;
    }

    private static async Task CompleteV2HandshakeAndSetupAsync(
        StreamReader reader,
        StreamWriter writer,
        List<string> claims
    )
    {
        NuGetPluginInboundMessage clientHandshake = ReadRequired(await reader.ReadLineAsync());
        await WriteJsonAsync(
            writer,
            NuGetPluginJson.SerializeMessage(
                clientHandshake.RequestId!,
                NuGetPluginMessageTypes.Response,
                NuGetPluginMethods.Handshake,
                new NuGetPluginHandshakeResponse
                {
                    ResponseCode = "Success",
                    ProtocolVersion = "2.0.0",
                },
                NuGetPluginJsonContext.Default.NuGetPluginHandshakeResponse
            )
        );
        await WriteJsonAsync(
            writer,
            NuGetPluginJson.SerializeMessage(
                "plugin-hs",
                NuGetPluginMessageTypes.Request,
                NuGetPluginMethods.Handshake,
                new NuGetPluginHandshakeRequest
                {
                    ProtocolVersion = "2.0.0",
                    MinimumProtocolVersion = "1.0.0",
                },
                NuGetPluginJsonContext.Default.NuGetPluginHandshakeRequest
            )
        );
        _ = await reader.ReadLineAsync(); // client reply

        NuGetPluginInboundMessage monitorReq = ReadRequired(await reader.ReadLineAsync());
        await WriteSuccessAsync(writer, monitorReq);

        NuGetPluginInboundMessage initReq = ReadRequired(await reader.ReadLineAsync());
        await WriteSuccessAsync(writer, initReq);

        NuGetPluginInboundMessage claimsReq = ReadRequired(await reader.ReadLineAsync());
        await WriteJsonAsync(
            writer,
            NuGetPluginJson.SerializeMessage(
                claimsReq.RequestId!,
                NuGetPluginMessageTypes.Response,
                NuGetPluginMethods.GetOperationClaims,
                new NuGetPluginOperationClaimsResponse { Claims = claims },
                NuGetPluginJsonContext.Default.NuGetPluginOperationClaimsResponse
            )
        );
    }

    private static NuGetPluginInboundMessage ReadRequired(string? line)
    {
        Assert.NotNull(line);
        NuGetPluginInboundMessage? message = NuGetPluginJson.DeserializeMessage(line);
        Assert.NotNull(message);
        return message;
    }

    private static async Task WriteSuccessAsync(
        StreamWriter writer,
        NuGetPluginInboundMessage request
    ) =>
        await WriteJsonAsync(
            writer,
            NuGetPluginJson.SerializeMessage(
                request.RequestId!,
                NuGetPluginMessageTypes.Response,
                request.Method!,
                new NuGetPluginResponseCodePayload
                {
                    ResponseCode = NuGetPluginResponseCodes.Success,
                },
                NuGetPluginJsonContext.Default.NuGetPluginResponseCodePayload
            )
        );

    private static async Task WriteJsonAsync(StreamWriter writer, string json)
    {
        await writer.WriteLineAsync(json);
        await writer.FlushAsync();
    }

    private string CreateStallingScript(string argCapturePath)
    {
        if (OperatingSystem.IsWindows())
        {
            string scriptPath = Path.Combine(_tempRoot, "fake-plugin.cmd");
            File.WriteAllLines(
                scriptPath,
                [
                    "@echo off",
                    $"echo %* > \"{argCapturePath}\"",
                    "echo plugin stderr noise 1>&2",
                    "ping -n 30 127.0.0.1 >nul",
                ]
            );
            return scriptPath;
        }
        else
        {
            string scriptPath = Path.Combine(_tempRoot, "fake-plugin.sh");
            File.WriteAllLines(
                scriptPath,
                [
                    "#!/bin/sh",
                    $"echo \"$*\" > \"{argCapturePath}\"",
                    "echo 'plugin stderr noise' >&2",
                    "sleep 30",
                ]
            );
            File.SetUnixFileMode(
                scriptPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
            return scriptPath;
        }
    }

    private sealed class MultiSourceNuGetManager : BaseNuGet
    {
        private readonly IReadOnlyList<IManagerSource> _allSources;

        public IManagerSource PublicSource { get; }
        public IReadOnlyList<Package> Installed { get; set; } = [];

        public MultiSourceNuGetManager(Uri primaryUrl, Uri? secondaryUrl = null)
        {
            Capabilities = new ManagerCapabilities
            {
                CanRunAsAdmin = false,
                SupportsCustomVersions = true,
                SupportsCustomSources = false,
                SupportsCustomPackageIcons = true,
                CanListDependencies = true,
                Sources = new SourceCapabilities { KnowsPackageCount = false },
            };

            PublicSource = new ManagerSource(this, "Public", primaryUrl);
            List<IManagerSource> sources = [PublicSource];
            if (secondaryUrl is not null)
                sources.Add(new ManagerSource(this, "Private", secondaryUrl));
            _allSources = sources;

            Properties = new ManagerProperties
            {
                Id = "test-nuget-plugin",
                Name = "TestNuGet",
                DisplayName = "TestNuGet",
                DefaultSource = PublicSource,
                KnownSources = [.. _allSources],
            };

            DetailsHelper = new TestDetailsHelper(this);
            Initialize();
        }

        public IReadOnlyList<Package> RunFindPackages(string query) => FindPackages_UnSafe(query);

        public IReadOnlyList<Package> RunGetAvailableUpdates() => GetAvailableUpdates_UnSafe();

        protected override IReadOnlyList<IManagerSource> GetUpdateSources(
            IManagerSource installedSource
        ) => _allSources;

        protected override IReadOnlyList<Package> _getInstalledPackages_UnSafe() => Installed;

        public override IReadOnlyList<string> FindCandidateExecutableFiles() => [];

        protected override void _loadManagerExecutableFile(
            out bool found,
            out string executablePath,
            out string callArgs
        )
        {
            found = true;
            executablePath = "testnuget";
            callArgs = string.Empty;
        }

        protected override void _loadManagerVersion(out string version) => version = "1.0.0";

        private sealed class TestDetailsHelper(BaseNuGet manager) : BaseNuGetDetailsHelper(manager)
        {
            protected override string? GetInstallLocation_UnSafe(IPackage package) => null;
        }
    }
}
