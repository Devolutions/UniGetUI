using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.RemoteHosts;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;

namespace UniGetUI.PackageEngine.Tests;

public sealed class RemoteHostTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        Path.GetTempPath(),
        nameof(RemoteHostTests),
        Guid.NewGuid().ToString("N")
    );

    public RemoteHostTests()
    {
        Directory.CreateDirectory(_testRoot);
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        WslDistroCatalog.ListOverride = static () => [];
        Settings.ResetSettings();
        RemoteHostService.Instance.ReloadFromStore();
    }

    public void Dispose()
    {
        Settings.ResetSettings();
        WslDistroCatalog.ListOverride = null;
        CoreData.TEST_DataDirectoryOverride = null;
        if (Directory.Exists(_testRoot))
            Directory.Delete(_testRoot, recursive: true);
    }

    [Theory]
    [InlineData("linux-box")]
    [InlineData("user@server")]
    [InlineData("user@192.168.1.10")]
    [InlineData("tailscale-host")]
    [InlineData("[::1]")]
    [InlineData("user@host:22")]
    public void ValidDestinationsAreAccepted(string destination)
    {
        Assert.True(RemoteHost.IsValidDestination(destination));
        var host = new RemoteHost(destination, "Lab");
        Assert.Equal(destination, host.Destination);
        Assert.Equal("Lab", host.Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-oProxyCommand=evil")]
    [InlineData("-J jump")]
    [InlineData("user@host; rm -rf /")]
    [InlineData("user@host && id")]
    [InlineData("host with spaces")]
    [InlineData("user@host`id`")]
    public void InvalidDestinationsAreRejected(string destination)
    {
        Assert.False(RemoteHost.IsValidDestination(RemoteHost.NormalizeDestination(destination)));
        Assert.Throws<RemoteHostException>(() => new RemoteHost(destination));
    }

    [Fact]
    public void DestinationLongerThanCapIsRejected()
    {
        string destination = new('a', RemoteHost.MaxDestinationLength + 1);
        Assert.False(RemoteHost.IsValidDestination(destination));
    }

    [Fact]
    public void StoreRejectsDuplicateDestinations()
    {
        RemoteHostStore.AddOrUpdate(new RemoteHost("box-a", "A"));
        var duplicate = Assert.Throws<RemoteHostException>(
            () => RemoteHostStore.AddOrUpdate(new RemoteHost("box-a", "B"))
        );
        Assert.Equal(RemoteHostErrorKind.DuplicateDestination, duplicate.Kind);
    }

    [Fact]
    public void StoreRoundTripsHostsAsJson()
    {
        Guid id = Guid.NewGuid();
        RemoteHostStore.AddOrUpdate(new RemoteHost("user@lab", "Lab", id));
        IReadOnlyList<RemoteHost> loaded = RemoteHostStore.Load();
        RemoteHost host = Assert.Single(loaded);
        Assert.Equal(id, host.Id);
        Assert.Equal("user@lab", host.Destination);
        Assert.Equal("Lab", host.Name);
    }

    [Fact]
    public void WslHostUsesDeterministicIdAndDisplayName()
    {
        RemoteHost host = RemoteHost.ForWsl("Ubuntu-24.04");
        Assert.Equal(RemoteHostKind.Wsl, host.Kind);
        Assert.Equal("Ubuntu-24.04", host.Destination);
        Assert.Equal("Ubuntu-24.04 (WSL)", host.DisplayName);
        Assert.Equal(WslDistroCatalog.CreateHostId("Ubuntu-24.04"), host.Id);
        Assert.Equal(host.Id, RemoteHost.ForWsl("Ubuntu-24.04").Id);
    }

    [Fact]
    public void DisabledWslDistrosAreOmittedFromPicker()
    {
        WslDistroCatalog.ListOverride = static () =>
        [
            new WslDistroInfo("Ubuntu", "Running", 2, true),
            new WslDistroInfo("Debian", "Stopped", 2, false),
        ];
        WslDistroCatalog.SetEnabled("Debian", false);
        RemoteHostService.Instance.ReloadFromStore();

        IReadOnlyList<RemoteHostPickerItem> items = RemoteHostService.Instance.GetPickerItems("This PC");
        Assert.Equal(2, items.Count);
        Assert.Null(items[0].HostId);
        Assert.Equal("Ubuntu (WSL)", items[1].DisplayName);
        Assert.True(RemoteHostService.Instance.TryGetHost(items[1].HostId!.Value, out RemoteHost host));
        Assert.Equal(RemoteHostKind.Wsl, host.Kind);
    }

    [Fact]
    public void CatalogSkipsHelpersAndDisabledNames()
    {
        WslDistroCatalog.ListOverride = static () =>
        [
            new WslDistroInfo("Ubuntu", "Running", 2, true),
            new WslDistroInfo("docker-desktop", "Running", 2, false),
        ];

        IReadOnlyList<WslDistroInfo> installed = WslDistroCatalog.ListInstalled();
        Assert.Equal("Ubuntu", Assert.Single(installed).Name);

        WslDistroCatalog.ListOverride = static () => [new WslDistroInfo("Ubuntu", "Stopped", 2, true)];
        WslDistroCatalog.SetEnabled("Ubuntu", false);
        Assert.Empty(WslDistroCatalog.GetEnabledHosts());
        WslDistroCatalog.SetEnabled("Ubuntu", true);
        Assert.Equal("Ubuntu", Assert.Single(WslDistroCatalog.GetEnabledHosts()).Destination);
    }
}

public sealed class RemoteSshClientTests
{
    [Fact]
    public void BuildBaseArgumentsUsesBatchModeAndDoesNotPassShellMetacharactersAsOptions()
    {
        IReadOnlyList<string> args = RemoteSshClient.BuildBaseArguments("user@host");
        Assert.Equal("-T", args[0]);
        Assert.Contains("BatchMode=yes", args);
        Assert.Contains("StrictHostKeyChecking=yes", args);
        Assert.Contains("ConnectTimeout=10", args);
        Assert.Contains("ServerAliveInterval=5", args);
        Assert.Contains("ServerAliveCountMax=3", args);
        Assert.Contains("ForwardAgent=no", args);
        Assert.Contains("ForwardX11=no", args);
        Assert.Contains("ClearAllForwardings=yes", args);
        Assert.Contains("PermitLocalCommand=no", args);
        Assert.Contains("RemoteCommand=none", args);
        Assert.Equal("--", args[^2]);
        Assert.Equal("user@host", args[^1]);

        var client = new RemoteSshClient();
        IReadOnlyList<string> full = client.BuildArguments(new RemoteHost("user@host"), "uname -s");
        Assert.Equal("--", full[^3]);
        Assert.Equal("user@host", full[^2]);
        Assert.Equal("uname -s", full[^1]);
    }

    [Fact]
    public void QuoteForCmdAndWindowsAgentCommandNeutralizeShellMetacharacters()
    {
        Assert.Equal("plain", RemoteSshClient.QuoteForCmd("plain"));
        Assert.Equal("\"foo&calc\"", RemoteSshClient.QuoteForCmd("foo&calc"));
        Assert.Equal("\"a|b>c\"", RemoteSshClient.QuoteForCmd("a|b>c"));
        Assert.Equal("\"\"^%\"OS\"^%\"\"", RemoteSshClient.QuoteForCmd("%OS%"));
        Assert.Equal("\"a\\\\\"^%\"OS\"^%\"\"", RemoteSshClient.QuoteForCmd("a\\%OS%"));
        Assert.Equal("\"\"^!\"VAR\"^!\"\"", RemoteSshClient.QuoteForCmd("!VAR!"));
        Assert.Throws<ArgumentException>(() => RemoteSshClient.QuoteForCmd("\"&calc"));
        Assert.Throws<ArgumentException>(() => RemoteSshClient.QuoteForCmd("say \"hi\""));
        Assert.Throws<ArgumentException>(() => RemoteSshClient.QuoteForCmd("foo\ncalc"));

        string winCmd = RemoteSshClient.BuildWindowsAgentCommand(
            ["remote", "--protocol", "1", "search", "--query", "x\" & whoami & $(id); %OS%"]
        );
        Assert.Contains("--query-b64 ", winCmd);
        Assert.DoesNotContain("\"", winCmd);
        Assert.DoesNotContain("&", winCmd);
        Assert.DoesNotContain("$(", winCmd);
        Assert.DoesNotContain("%", winCmd);
    }

    [Fact]
    public async Task WslInventorySkipsUnameAndElevatesAptRefreshThroughRoot()
    {
        var transport = new FakePosixTransport
        {
            SupportsRootElevation = true,
            UserHandler = (_, cmd) =>
            {
                Assert.NotEqual("uname -s", cmd);
                return new RemoteProcessResult(0, LinuxAgentlessInventoryFixtures.AptReadOnly, "");
            },
            RootHandler = (_, cmd) =>
            {
                Assert.Contains("apt-get", cmd);
                return new RemoteProcessResult(
                    0,
                    "__UGUI_ROOT_OK__\nInst bash [5.2-1] (5.2-2 Ubuntu:24.04/noble [amd64])\nInst libssl3 [3.0.13-0] (3.0.13-1 Ubuntu:24.04/noble [amd64])\n",
                    ""
                );
            },
        };

        var client = new RemoteSshClient(transport);
        RemoteHost wsl = RemoteHost.ForWsl("Ubuntu");
        RemoteControlResponse response = await client.InventoryAsync(wsl);

        Assert.True(response.Ok);
        Assert.True(response.CanElevate);
        Assert.Single(transport.UserCalls);
        Assert.Single(transport.RootCalls);
        Assert.Contains(response.Packages, pkg => pkg.Id == "bash" && pkg.IsUpgradable && pkg.NewVersion == "5.2-2");
        Assert.Contains(response.Packages, pkg => pkg.Id == "libssl3" && pkg.IsUpgradable && pkg.NewVersion == "3.0.13-1");
    }

    [Fact]
    public async Task WslAptOfflineRefreshStillMarksDistroElevatableAndReportsWarning()
    {
        var transport = new FakePosixTransport
        {
            SupportsRootElevation = true,
            UserHandler = (_, _) => new RemoteProcessResult(0, LinuxAgentlessInventoryFixtures.AptReadOnly, ""),
            RootHandler = (_, _) => new RemoteProcessResult(0, "__UGUI_ROOT_OK__\n__UGUI_APT_REFRESH_FAIL__\n", ""),
        };

        var client = new RemoteSshClient(transport);
        RemoteControlResponse response = await client.InventoryAsync(RemoteHost.ForWsl("Ubuntu"));

        Assert.True(response.Ok);
        Assert.True(response.CanElevate);
        Assert.Contains(response.Errors, err => err.Contains("APT could not refresh", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SessionApplyPreservesCachedPackagesOnNonInventoryErrorResponse()
    {
        RemoteHost wsl = RemoteHost.ForWsl("Ubuntu");
        var session = new RemoteHostSession(wsl, new RemoteSshClient(new FakePosixTransport()));
        session.Apply(new RemoteControlResponse
        {
            Ok = true,
            Backend = "linux-agentless",
            Os = "linux",
            HostDescription = "Ubuntu",
            CanElevate = true,
            Packages = [new RemoteInventoryPackageDto { ManagerId = "apt", Id = "curl", Name = "curl", Version = "8.0", Source = "apt" }],
        });

        session.Apply(new RemoteControlResponse
        {
            Ok = false,
            Message = "Multiple installed copies matched curl.",
        });

        Assert.Single(session.Installed);
        Assert.True(session.CanElevate);
        Assert.Equal("Multiple installed copies matched curl.", session.Error);

        session.Apply(
            new RemoteControlResponse
            {
                Ok = true,
                Backend = "agent",
                Os = "windows",
                HostDescription = "WINBOX",
                CanElevate = false,
            },
            replacePackages: false
        );

        Assert.Single(session.Installed);
        Assert.Equal("WINBOX", session.HostDescription);
        Assert.Equal(RemoteHostOsKind.Windows, session.OsKind);
    }

    [Fact]
    public async Task WslRoutesSystemUpdatesToRootAndUserManagersToDefaultUser()
    {
        var transport = new FakePosixTransport
        {
            SupportsRootElevation = true,
            UserHandler = (_, cmd) => cmd.Contains("__UGUI_LINUX_V1__")
                ? new RemoteProcessResult(0, LinuxAgentlessInventoryFixtures.Apt, "")
                : new RemoteProcessResult(0, "\n__UGUI_LINUX_ACTION_OK__\n", ""),
            RootHandler = (_, _) => new RemoteProcessResult(0, "\n__UGUI_LINUX_ACTION_OK__\n", ""),
        };

        var client = new RemoteSshClient(transport);
        RemoteHost wsl = RemoteHost.ForWsl("Ubuntu");

        RemoteControlResponse aptResult = await client.UpdateAsync(wsl, "apt", "bash");
        Assert.True(aptResult.Ok);
        Assert.Single(transport.RootCalls);

        RemoteControlResponse pipResult = await client.UpdateAsync(wsl, "pip", "ruff");
        Assert.True(pipResult.Ok);
        Assert.Single(transport.RootCalls); // pip stayed on default-user WslLaunch
    }

    [Fact]
    public async Task WslRetriesAsRootWhenNpmGlobalPackagesBelongToRoot()
    {
        var transport = new FakePosixTransport
        {
            SupportsRootElevation = true,
            UserHandler = (_, cmd) => cmd.Contains("__UGUI_LINUX_V1__")
                ? new RemoteProcessResult(0, LinuxAgentlessInventoryFixtures.Apt, "")
                : new RemoteProcessResult(77, "", LinuxAgentless.NeedsRootMarker + "\nGlobal npm packages here belong to root.\n"),
            RootHandler = (_, _) => new RemoteProcessResult(0, "\n__UGUI_LINUX_ACTION_OK__\n", ""),
        };

        RemoteControlResponse result = await new RemoteSshClient(transport).UpdateAsync(RemoteHost.ForWsl("Ubuntu"), "npm", "prettier");
        Assert.True(result.Ok);
        string rootScript = Assert.Single(transport.RootCalls);
        Assert.Contains("install -g -- 'prettier@latest'", rootScript);
        Assert.DoesNotContain("command -v unigetui", rootScript);
    }

    [Fact]
    public async Task SshSystemManagerActionsSkipTheAgentAndOtherActionsPreferIt()
    {
        var runner = new FakeRemoteProcessRunner
        {
            Handler = (_, arguments) => arguments[^1] == "uname -s"
                ? new RemoteProcessResult(0, "Linux\n", "")
                : new RemoteProcessResult(0, "\n__UGUI_LINUX_ACTION_OK__\n" + LinuxAgentlessInventoryFixtures.Apt, ""),
        };
        var client = new RemoteSshClient(runner, "ssh");

        await client.UpdateAsync(new RemoteHost("lab"), "apt", "curl");
        string aptScript = runner.Calls[1].StandardInput!;
        Assert.DoesNotContain("command -v unigetui", aptScript);
        Assert.Contains("apt-get", aptScript);

        await client.UpdateAsync(new RemoteHost("lab"), "npm", "prettier");
        Assert.Contains(runner.Calls, call => call.StandardInput?.Contains("command -v unigetui", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void DecodeOrThrowPrefersLinuxMarkersOverStrayBracesAndMapsWslErrorsWithoutSshText()
    {
        var wsl = RemoteHost.ForWsl("Ubuntu");
        RemoteControlResponse action = RemoteSshClient.DecodeOrThrow(
            wsl,
            new RemoteProcessResult(0, "progress {not-json}\n__UGUI_LINUX_ACTION_OK__\n", "")
        );
        Assert.True(action.Ok);
        Assert.Equal(RemoteBackendKind.LinuxAgentless, action.BackendKind);

        RemoteSshException wslErr = RemoteSshClient.MapError(
            wsl,
            new RemoteProcessResult(255, "", "Permission denied")
        );
        Assert.Equal(RemoteSshErrorKind.RemoteCommandFailed, wslErr.Kind);
        Assert.DoesNotContain("SSH", wslErr.Message, StringComparison.OrdinalIgnoreCase);

        RemoteSshException missingSudo = RemoteSshClient.MapError(
            new RemoteHost("lab"),
            new RemoteProcessResult(127, "", "sh: sudo: not found")
        );
        Assert.Equal(RemoteSshErrorKind.RemoteCommandFailed, missingSudo.Kind);
    }

    [Fact]
    public async Task SessionCoalescesConcurrentRefreshesAndRaisesUpdatedEvent()
    {
        var gate = new TaskCompletionSource<RemoteProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var transport = new FakePosixTransport
        {
            SupportsRootElevation = false,
            AsyncUserHandler = (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return gate.Task;
            },
        };

        var session = new RemoteHostSession(RemoteHost.ForWsl("Ubuntu"), new RemoteSshClient(transport));
        int updatedEvents = 0;
        session.SessionUpdated += (_, _) => Interlocked.Increment(ref updatedEvents);

        Task first = session.RefreshAsync();
        Task second = session.RefreshAsync();
        gate.SetResult(new RemoteProcessResult(0, LinuxAgentlessInventoryFixtures.Apt, ""));
        await Task.WhenAll(first, second);

        Assert.Equal(1, calls);
        Assert.Equal(1, updatedEvents);
        Assert.Equal(2, session.Installed.Count);
    }

    [Fact]
    public async Task TestConnectionThrowsWhenAgentReturnsNotOk()
    {
        var transport = new FakePosixTransport
        {
            UserHandler = (_, _) => new RemoteProcessResult(
                1,
                RemoteHostsJson.SerializeResponse(new RemoteControlResponse
                {
                    Protocol = RemoteControlProtocol.Version,
                    Ok = false,
                    Message = "Unknown remote verb 'bad'.",
                }),
                ""
            ),
        };

        var session = new RemoteHostSession(RemoteHost.ForWsl("Ubuntu"), new RemoteSshClient(transport));
        await Assert.ThrowsAsync<RemoteSshException>(() => session.TestConnectionAsync());
    }

    [Fact]
    public void PosixDispatchPrefersUniGetUIThenFallsBackToLinuxScript()
    {
        string command = RemoteSshClient.BuildPosixDispatchCommand(
            RemoteSshClient.AgentArguments("hello"),
            "echo linux"
        );
        Assert.Contains("command -v unigetui", command);
        Assert.Contains("/Applications/UniGetUI.app/Contents/MacOS/UniGetUI", command);
        Assert.Contains("'remote' '--protocol' '1' 'hello'", command);
        Assert.Contains("[ \"$(uname -s 2>/dev/null)\" = Linux ]", command);
        Assert.Contains("echo linux", command);
        // Read whole before it runs, and the PATH cleanup comes before the agent lookup.
        Assert.StartsWith("{\n", command);
        Assert.EndsWith("\n}", command);
        Assert.True(command.IndexOf("_ugui_clean_path\n", StringComparison.Ordinal) < command.IndexOf("command -v unigetui", StringComparison.Ordinal));
    }

    [Fact]
    public void ExtractJsonResponseSkipsBracesPrintedByShellStartupFiles()
    {
        string json = RemoteHostsJson.SerializeResponse(new RemoteControlResponse
        {
            Protocol = RemoteControlProtocol.Version,
            Ok = true,
            Backend = "agent",
            HostDescription = "lab",
        });
        RemoteControlResponse? parsed = RemoteSshClient.ExtractJsonResponse("Welcome {user}!\nquota: {ok}\n" + json + "\n");
        Assert.NotNull(parsed);
        Assert.Equal("lab", parsed.HostDescription);
        Assert.Null(RemoteSshClient.ExtractJsonResponse("motd {not json}\n"));
    }

    [Fact]
    public void FindOnPathSkipsRelativeEntries()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ugui-ssh-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "fake-ssh.exe"), "");
            string path = string.Join(Path.PathSeparator, ".", "relative" + Path.DirectorySeparatorChar + "bin", dir);
            Assert.Equal(Path.Combine(dir, "fake-ssh.exe"), RemoteSshClient.FindOnPath("fake-ssh.exe", path));
            Assert.Null(RemoteSshClient.FindOnPath("fake-ssh.exe", "."));
            if (OperatingSystem.IsWindows())
                Assert.True(Path.IsPathFullyQualified(RemoteSshClient.ResolveSshExecutable()));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task SshTransportStopsCommandsThatOutliveTheirTimeout()
    {
        var runner = new FakeRemoteProcessRunner
        {
            AsyncHandler = async (_, _, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return new RemoteProcessResult(0, "", "");
            },
        };
        var transport = new SshPosixTransport(runner, "ssh", TimeSpan.FromMilliseconds(50));
        RemoteSshException ex = await Assert.ThrowsAsync<RemoteSshException>(
            () => transport.RunAsync(new RemoteHost("lab"), "uname -s"));
        Assert.Equal(RemoteSshErrorKind.TimedOut, ex.Kind);
    }

    [Fact]
    public void OutputCollectorStopsAtItsLimit()
    {
        int limitHits = 0;
        var collector = new RemoteOutputCollector(null, () => limitHits++, maxChars: 10);
        collector.AppendStdOut("12345");
        collector.AppendStdErr("1234567");
        collector.AppendStdOut("more");
        Assert.True(collector.LimitExceeded);
        Assert.Equal(1, limitHits);
        Assert.Equal("12345" + Environment.NewLine, collector.StdOut);
        Assert.Equal("", collector.StdErr);
    }

    [Fact]
    public async Task ProbeUsesInjectedRunnerAndBatchModeFlags()
    {
        var runner = new FakeRemoteProcessRunner
        {
            Handler = (_, arguments) =>
            {
                if (arguments[^1] == "uname -s")
                    return new RemoteProcessResult(0, "Linux\n", "");
                return new RemoteProcessResult(0, LinuxAgentlessInventoryFixtures.Apt, "");
            },
        };

        var client = new RemoteSshClient(runner, "ssh");
        RemoteControlResponse response = await client.ProbeAsync(new RemoteHost("lab"));
        Assert.True(response.Ok);
        Assert.Equal(RemoteBackendKind.LinuxAgentless, response.BackendKind);
        Assert.Contains(runner.Calls, call => call.Arguments.Contains("BatchMode=yes"));
        Assert.All(runner.Calls, call => Assert.Equal("ssh", call.FileName));
        // One uname, then the script goes to sh on stdin: the login shell parses only "/bin/sh -s".
        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal(SshPosixTransport.ScriptShellCommand, runner.Calls[1].Arguments[^1]);
        Assert.Contains("__UGUI_LINUX_V1__", runner.Calls[1].StandardInput);
        Assert.Null(runner.Calls[0].StandardInput);

        // The OS is remembered: the next inventory needs no second uname.
        await client.InventoryAsync(new RemoteHost("lab"));
        Assert.Equal(3, runner.Calls.Count);
    }

    [Fact]
    public void MapErrorDetectsAuthAndHostKeyFailures()
    {
        var host = new RemoteHost("lab");
        RemoteSshException auth = RemoteSshClient.MapError(
            host,
            new RemoteProcessResult(255, "", "Permission denied (publickey).")
        );
        Assert.Equal(RemoteSshErrorKind.AuthenticationFailed, auth.Kind);

        RemoteSshException untrusted = RemoteSshClient.MapError(
            host,
            new RemoteProcessResult(255, "", "Host key verification failed.")
        );
        Assert.Equal(RemoteSshErrorKind.UntrustedHost, untrusted.Kind);
    }

    private sealed class FakeRemoteProcessRunner : IRemoteProcessRunner
    {
        public List<(string FileName, IReadOnlyList<string> Arguments, string? StandardInput)> Calls { get; } = [];
        public Func<string, IReadOnlyList<string>, RemoteProcessResult>? Handler { get; init; }
        public Func<string, IReadOnlyList<string>, CancellationToken, Task<RemoteProcessResult>>? AsyncHandler { get; init; }

        public Task<RemoteProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            Action<string>? onOutput = null,
            CancellationToken cancellationToken = default,
            string? standardInput = null
        )
        {
            Calls.Add((fileName, arguments, standardInput));
            if (AsyncHandler is not null)
                return AsyncHandler(fileName, arguments, cancellationToken);
            return Task.FromResult(Handler!(fileName, arguments));
        }
    }

    private sealed class FakePosixTransport : IRemotePosixTransport
    {
        public bool SupportsRootElevation { get; init; }
        public List<string> UserCalls { get; } = [];
        public List<string> RootCalls { get; } = [];
        public Func<RemoteHost, string, RemoteProcessResult>? UserHandler { get; init; }
        public Func<RemoteHost, string, Task<RemoteProcessResult>>? AsyncUserHandler { get; init; }
        public Func<RemoteHost, string, RemoteProcessResult>? RootHandler { get; init; }

        public Task<RemoteProcessResult> RunAsync(
            RemoteHost host,
            string posixCommand,
            Action<string>? onProgress = null,
            CancellationToken cancellationToken = default
        )
        {
            UserCalls.Add(posixCommand);
            if (AsyncUserHandler is not null)
                return AsyncUserHandler(host, posixCommand);
            return Task.FromResult(UserHandler!(host, posixCommand));
        }

        public Task<RemoteProcessResult> RunAsRootAsync(
            RemoteHost host,
            string posixCommand,
            Action<string>? onProgress = null,
            CancellationToken cancellationToken = default
        )
        {
            RootCalls.Add(posixCommand);
            if (RootHandler is not null)
                return Task.FromResult(RootHandler(host, posixCommand));
            if (AsyncUserHandler is not null)
                return AsyncUserHandler(host, posixCommand);
            return Task.FromResult(UserHandler!(host, posixCommand));
        }
    }
}

public static class LinuxAgentlessInventoryFixtures
{
    public const string AptReadOnly = """
__UGUI_LINUX_V1__
__UGUI_PROFILE__
Ubuntu 24.04	x86_64	0	apt
__UGUI_APT_VERSIONS__
bash	5.2-1
coreutils	9.4-1
libssl3	3.0.13-0
__UGUI_APT_FILES__
bash: /bin/bash
coreutils: /usr/bin/ls
__UGUI_APT_UPDATES__
__UGUI_END__
""";
    public const string Apt = """
__UGUI_LINUX_V1__
__UGUI_PROFILE__
Ubuntu 24.04	x86_64	1	apt
__UGUI_APT_VERSIONS__
bash	5.2-1
coreutils	9.4-1
hidden	1.0
__UGUI_APT_FILES__
bash: /bin/bash
coreutils: /usr/bin/ls
hidden: /usr/share/doc/hidden
__UGUI_APT_UPDATES__
Inst bash [5.2-1] (5.2-2 Ubuntu:24.04/noble [amd64])
__UGUI_END__
""";

    public const string Dnf = """
__UGUI_LINUX_V1__
__UGUI_PROFILE__
Fedora Linux 41	x86_64	0	dnf
__UGUI_RPM_FILES__
bash	0:5.2.21-1.fc41.x86_64	-rwxr-xr-x	/usr/bin/bash
hidden	0:1.0-1.fc41.x86_64	-rw-r--r--	/usr/share/doc/hidden
__UGUI_SYSTEM_UPDATES__
bash	0:5.2.26-1.fc41.x86_64
__UGUI_END__
""";

    public const string Pacman = """
__UGUI_LINUX_V1__
__UGUI_PROFILE__
Arch Linux	x86_64	1	pacman
__UGUI_PACMAN_PACKAGES__
bash	5.2.026-1
hidden	1.0-1
__UGUI_PACMAN_FILES__
bash	/usr/bin/bash
hidden	/usr/share/doc/hidden
__UGUI_PACMAN_UPDATES__
bash	5.2.037-1
__UGUI_END__
""";
}

public sealed class LinuxAgentlessParserTests
{
    [Fact]
    public void ParsesAptPackagesWithBinariesAndUpdates()
    {
        Assert.True(LinuxAgentless.TryParseInventory(LinuxAgentlessInventoryFixtures.Apt, out RemoteControlResponse? response));
        Assert.NotNull(response);
        Assert.True(response.Ok);
        Assert.Equal("apt", response.SystemPackageManager);
        Assert.True(response.CanElevate);
        Assert.Equal(2, response.Packages.Count);
        RemoteInventoryPackageDto bash = Assert.Single(response.Packages, pkg => pkg.Id == "bash");
        Assert.True(bash.IsUpgradable);
        Assert.Equal("5.2-2", bash.NewVersion);
        Assert.Contains(response.Packages, pkg => pkg.Id == "coreutils" && !pkg.IsUpgradable);
        Assert.DoesNotContain(response.Packages, pkg => pkg.Id == "hidden");
    }

    [Fact]
    public void MatchesAptUpdatesForMultiArchPackagesThatDpkgQualifies()
    {
        // dpkg-query prints Multi-Arch: same packages as name:arch; apt-get -s prints native ones bare.
        const string fixture = """
__UGUI_LINUX_V1__
__UGUI_PROFILE__
Ubuntu 24.04	x86_64	1	apt
__UGUI_APT_ARCH__
amd64
__UGUI_APT_VERSIONS__
libc6:amd64	2.39-0ubuntu8.3
libc6:i386	2.39-0ubuntu8.3
nano	7.2-2
__UGUI_APT_FILES__
nano: /usr/bin/nano
__UGUI_APT_UPDATES__
Inst libc6 [2.39-0ubuntu8.3] (2.39-0ubuntu8.4 Ubuntu:24.04/noble-updates [amd64])
Inst libc6:i386 [2.39-0ubuntu8.3] (2.39-0ubuntu8.4 Ubuntu:24.04/noble-updates [i386])
Inst nano [7.2-2] (7.2-3 Ubuntu:24.04/noble-updates [amd64])
__UGUI_END__
""";
        Assert.True(LinuxAgentless.TryParseInventory(fixture, out RemoteControlResponse? response));
        Assert.NotNull(response);
        Assert.Contains(response.Packages, pkg => pkg.Id == "libc6:amd64" && pkg.NewVersion == "2.39-0ubuntu8.4");
        Assert.Contains(response.Packages, pkg => pkg.Id == "libc6:i386" && pkg.NewVersion == "2.39-0ubuntu8.4");
        Assert.Contains(response.Packages, pkg => pkg.Id == "nano" && pkg.NewVersion == "7.2-3");
        Assert.Equal(3, response.Packages.Count);

        // The WSL root refresh path re-keys the same way and does not add a bare duplicate.
        response.Packages = [.. response.Packages.Select(pkg => new RemoteInventoryPackageDto
        {
            ManagerId = pkg.ManagerId, Id = pkg.Id, Name = pkg.Name, Version = pkg.Version, Source = pkg.Source,
        })];
        LinuxAgentless.ApplyAptUpdates(
            response,
            "__UGUI_ROOT_OK__\nInst libc6 [2.39-0ubuntu8.3] (2.39-0ubuntu8.5 Ubuntu:24.04/noble-security [amd64])\n__UGUI_APT_ARCH__\namd64\n"
        );
        Assert.Equal(3, response.Packages.Count);
        Assert.Contains(response.Packages, pkg => pkg.Id == "libc6:amd64" && pkg.NewVersion == "2.39-0ubuntu8.5");
        Assert.DoesNotContain(response.Packages, pkg => pkg.Id == "libc6");
    }

    [Fact]
    public void ParsesDnfExecutablePackagesAndReadOnlyElevation()
    {
        Assert.True(LinuxAgentless.TryParseInventory(LinuxAgentlessInventoryFixtures.Dnf, out RemoteControlResponse? response));
        Assert.NotNull(response);
        Assert.False(response.CanElevate);
        RemoteInventoryPackageDto bash = Assert.Single(response.Packages);
        Assert.Equal("bash", bash.Id);
        Assert.True(bash.IsUpgradable);
    }

    [Fact]
    public void ParsesPacmanPackagesWithBinaries()
    {
        Assert.True(LinuxAgentless.TryParseInventory(LinuxAgentlessInventoryFixtures.Pacman, out RemoteControlResponse? response));
        Assert.NotNull(response);
        RemoteInventoryPackageDto bash = Assert.Single(response.Packages);
        Assert.Equal("bash", bash.Id);
        Assert.Equal("5.2.037-1", bash.NewVersion);
    }

    [Fact]
    public void ParsesScopedNpmOutdatedSnapFlatpakAndUpgradableLibraries()
    {
        const string fixture = """
__UGUI_LINUX_V1__
__UGUI_PROFILE__
Ubuntu 24.04	x86_64	1	apt
__UGUI_APT_VERSIONS__
bash	5.2-1
libssl3	3.0.13-0
__UGUI_APT_FILES__
bash: /bin/bash
__UGUI_APT_UPDATES__
Inst libssl3 [3.0.13-0] (3.0.13-1 Ubuntu:24.04/noble [amd64])
__UGUI_SNAP_LIST__
Name    Version  Rev  Tracking       Publisher   Notes
firefox 130.0    4848 latest/stable  mozilla**   -
__UGUI_SNAP_UPDATES__
Name    Version  Rev  Size   Publisher  Notes
firefox 131.0    4900 280MB  mozilla**  -
__UGUI_FLATPAK_LIST__
org.mozilla.firefox	130.0	Firefox
__UGUI_FLATPAK_UPDATES__
org.mozilla.firefox	131.0
__UGUI_NPM_INSTALLED__
/usr/lib/node_modules/@scope/cli:@scope/cli@1.0.0:
__UGUI_NPM_OUTDATED__
/usr/lib/node_modules/@scope/cli:@scope/cli@2.0.0:@scope/cli@1.0.0:@scope/cli@2.0.0
__UGUI_END__
""";
        Assert.True(LinuxAgentless.TryParseInventory(fixture, out RemoteControlResponse? response));
        Assert.NotNull(response);
        Assert.Contains(response.Packages, pkg => pkg.ManagerId == "apt" && pkg.Id == "libssl3" && pkg.IsUpgradable && pkg.NewVersion == "3.0.13-1");
        Assert.Contains(response.Packages, pkg => pkg.ManagerId == "snap" && pkg.Id == "firefox" && pkg.IsUpgradable && pkg.NewVersion == "131.0");
        Assert.Contains(response.Packages, pkg => pkg.ManagerId == "flatpak" && pkg.Id == "org.mozilla.firefox" && pkg.IsUpgradable && pkg.NewVersion == "131.0");
        Assert.Contains(response.Packages, pkg => pkg.ManagerId == "npm" && pkg.Id == "@scope/cli" && pkg.IsUpgradable && pkg.NewVersion == "2.0.0");
    }

    [Fact]
    public void ActionScriptValidatesPackageIdAvoidsPacmanPartialUpgradeAndUsesLf()
    {
        string invalid = LinuxAgentless.ActionScript("update", "apt", "--evil");
        Assert.Contains("exit 64", invalid);

        // A single-package pacman update must upgrade the whole system (-Syu); syncing or
        // installing one package alone (-Sy or -S) is an unsupported partial upgrade on Arch.
        string pacman = LinuxAgentless.ActionScript("update", "pacman", "ripgrep");
        Assert.Contains("pacman -Syu --noconfirm --needed -- 'ripgrep'", pacman);
        Assert.DoesNotContain("pacman -S ", pacman);
        Assert.DoesNotContain("pacman -Sy ", pacman);
        Assert.DoesNotContain("\r", pacman);

        // The update check refreshes a throwaway database, never the system one.
        Assert.Contains("checkupdates", LinuxAgentless.InventoryScript);
        Assert.Contains("pacman -Sy --dbpath \"$pacman_db\"", LinuxAgentless.InventoryScript);
        Assert.DoesNotContain("pacman -Sy --noconfirm", LinuxAgentless.InventoryScript);

        string apt = LinuxAgentless.ActionScript("update", "apt", "curl");
        // sudo resets the environment, so the variable must be passed through env.
        Assert.Contains("run_root env DEBIAN_FRONTEND=noninteractive apt-get", apt);
        Assert.Contains("-- 'curl'", apt);
        Assert.DoesNotContain("\r", apt);
    }

    [Theory]
    [InlineData("apt", "curl", true)]
    [InlineData("apt", "libc6:amd64", true)]
    [InlineData("apt", "g++-14", true)]
    [InlineData("npm", "@scope/cli", true)]
    [InlineData("npm", "prettier", true)]
    [InlineData("flatpak", "org.mozilla.firefox", true)]
    [InlineData("apt", "/tmp/evil.deb", false)]
    [InlineData("dnf", "https://example.com/evil.rpm", false)]
    [InlineData("apt", "curl=7.0", false)]
    [InlineData("apt", "../evil", false)]
    [InlineData("npm", "file:evil", false)]
    [InlineData("npm", "scope/cli", false)]
    [InlineData("npm", "@a/b/c", false)]
    [InlineData("pip", "x y", false)]
    [InlineData("apt", "-o", false)]
    public void PackageIdsArePlainNames(string managerId, string packageId, bool valid)
    {
        Assert.Equal(valid, LinuxAgentless.IsSafePackageId(managerId, packageId));
        if (!valid)
            Assert.Contains("exit 64", LinuxAgentless.ActionScript("update", managerId, packageId));
    }

    [Fact]
    public void UninstallsRefuseToRemoveDependentPackages()
    {
        string apt = LinuxAgentless.ActionScript("uninstall", "apt", "openssh-client");
        Assert.Contains("apt-get -s remove -- 'openssh-client'", apt);
        Assert.Contains("exit 65", apt);
        Assert.True(apt.IndexOf("apt-get -s remove", StringComparison.Ordinal) < apt.IndexOf("apt-get -y", StringComparison.Ordinal));

        foreach (string manager in new[] { "dnf", "zypper" })
        {
            string script = LinuxAgentless.ActionScript("uninstall", manager, "openssh");
            Assert.Contains("run_root rpm -e --test -- 'openssh'", script);
        }

        Assert.Contains("run_root zypper --non-interactive update 'bash'", LinuxAgentless.ActionScript("update", "zypper", "bash"));
        Assert.Contains("run_root apk upgrade 'musl'", LinuxAgentless.ActionScript("update", "apk", "musl"));
        Assert.Contains("run_root apk del 'musl'", LinuxAgentless.ActionScript("uninstall", "apk", "musl"));
        Assert.Contains("--user", LinuxAgentless.ActionScript("update", "pip", "ruff"));
    }

    [Fact]
    public void ParsesZypperUpdatesInTheirOwnVersionFormat()
    {
        const string fixture = """
__UGUI_LINUX_V1__
__UGUI_PROFILE__
openSUSE Tumbleweed	x86_64	1	zypper
__UGUI_RPM_PACKAGES__
bash	5.2.37-1.1
libz1	1.3.1-1.1
hidden	1.0-1.1
__UGUI_RPM_FILES__
bash	0:5.2.37-1.1.x86_64	-rwxr-xr-x	/usr/bin/bash
__UGUI_SYSTEM_UPDATES__
bash	5.2.37-2.1
libz1	1.3.1-2.1
__UGUI_END__
""";
        Assert.True(LinuxAgentless.TryParseInventory(fixture, out RemoteControlResponse? response));
        Assert.NotNull(response);
        Assert.True(response.Ok);
        Assert.Equal("zypper", response.SystemPackageManager);
        Assert.Contains(response.Packages, pkg => pkg.Id == "bash" && pkg.Version == "5.2.37-1.1" && pkg.NewVersion == "5.2.37-2.1");
        Assert.Contains(response.Packages, pkg => pkg.Id == "libz1" && pkg.NewVersion == "1.3.1-2.1");
        Assert.DoesNotContain(response.Packages, pkg => pkg.Id == "hidden");
        Assert.All(response.Packages, pkg => Assert.Equal("zypper", pkg.ManagerId));
    }

    [Fact]
    public void ParsesApkWorldPackagesAndUpdates()
    {
        const string fixture = """
__UGUI_LINUX_V1__
__UGUI_PROFILE__
Alpine Linux v3.23	x86_64	0	apk
__UGUI_APK_INSTALLED__
musl-1.2.5-r10
py3-pip-25.1-r0
busybox-1.37.0-r18
__UGUI_APK_WORLD__
py3-pip>=25
alpine-base
__UGUI_APK_UPDATES__
musl-1.2.5-r10	1.2.5-r11
__UGUI_END__
""";
        Assert.True(LinuxAgentless.TryParseInventory(fixture, out RemoteControlResponse? response));
        Assert.NotNull(response);
        Assert.True(response.Ok);
        Assert.Equal(2, response.Packages.Count);
        Assert.Contains(response.Packages, pkg => pkg.Id == "py3-pip" && pkg.Version == "25.1-r0" && !pkg.IsUpgradable);
        Assert.Contains(response.Packages, pkg => pkg.Id == "musl" && pkg.NewVersion == "1.2.5-r11");
        Assert.Equal(("py3-pip", "25.1-r0"), LinuxAgentless.SplitApkNameVersion("py3-pip-25.1-r0"));
        Assert.Null(LinuxAgentless.SplitApkNameVersion("noversion"));
    }

    [Fact]
    public void UnsupportedSystemManagersAreReportedWithUserManagersStillListed()
    {
        const string fixture = """
__UGUI_LINUX_V1__
__UGUI_PROFILE__
Fedora Linux 43 (Silverblue)	x86_64	0
__UGUI_ERRORS__
System packages are not listed: rpm-ostree is not supported yet.
__UGUI_FLATPAK_LIST__
org.mozilla.firefox	140.0	Firefox
__UGUI_END__
""";
        Assert.True(LinuxAgentless.TryParseInventory(fixture, out RemoteControlResponse? response));
        Assert.NotNull(response);
        Assert.True(response.Ok);
        Assert.Null(response.SystemPackageManager);
        Assert.Contains(response.Errors, err => err.Contains("rpm-ostree", StringComparison.Ordinal));
        Assert.Single(response.Packages, pkg => pkg.ManagerId == "flatpak");

        Assert.Contains("rpm-ostree", LinuxAgentless.InventoryScript);
        Assert.Contains("zypper", LinuxAgentless.UpdateAllScript);
        Assert.Contains("apk upgrade", LinuxAgentless.UpdateAllScript);
    }
}

public sealed class RemotePackageIdentityTests
{
    [Fact]
    public void HashIncludesRemoteHostId()
    {
        Guid hostA = Guid.NewGuid();
        Guid hostB = Guid.NewGuid();
        var local = new PackageBuilder().WithId("bash").Build();
        var remoteA = new PackageBuilder().WithId("bash").WithRemoteHostId(hostA).Build();
        var remoteB = new PackageBuilder().WithId("bash").WithRemoteHostId(hostB).Build();

        Assert.NotEqual(local.GetHash(), remoteA.GetHash());
        Assert.NotEqual(remoteA.GetHash(), remoteB.GetHash());
        Assert.NotEqual(local.GetInstalledIdentityHash(), remoteA.GetInstalledIdentityHash());
        Assert.NotEqual(remoteA.GetInstalledIdentityHash(), remoteB.GetInstalledIdentityHash());
        Assert.False(local.IsEquivalentTo(remoteA));
        Assert.True(remoteA.IsEquivalentTo(new PackageBuilder().WithId("bash").WithRemoteHostId(hostA).Build()));
    }

    [Fact]
    public void RemotePackageManagerPopulatesSourceDisplayNames()
    {
        RemotePackageManager apt = RemotePackageManager.For("apt");
        Assert.Equal("APT", apt.DefaultSource.AsString);
        Assert.Equal("APT", apt.DefaultSource.AsString_DisplayName);

        RemotePackageManager npm = RemotePackageManager.For("npm");
        Assert.Equal("Npm", npm.DefaultSource.AsString_DisplayName);
    }
}

public sealed class WslListParserTests
{
    private const string VerboseUtf8 = """
  NAME              STATE           VERSION
* Ubuntu            Running         2
  Debian            Stopped         1
  docker-desktop    Running         2
  docker-desktop-data Stopped       2
  podman-data       Stopped         2
""";

    [Fact]
    public void ParseVerboseListReadsDefaultStateAndVersion()
    {
        IReadOnlyList<WslDistroInfo> distros = WslListParser.ParseVerboseList(VerboseUtf8);
        Assert.Equal(5, distros.Count);
        Assert.Equal("Ubuntu", distros[0].Name);
        Assert.True(distros[0].IsDefault);
        Assert.Equal("Running", distros[0].State);
        Assert.Equal(2, distros[0].Version);
        Assert.Equal("Debian", distros[1].Name);
        Assert.False(distros[1].IsDefault);
        Assert.Equal(1, distros[1].Version);
    }

    [Fact]
    public void ParseVerboseListHandlesLocalizedMultiWordStates()
    {
        const string localized = """
  NAME              STATUS           VERSION
* Ubuntu            Wird ausgeführt  2
  Debian            Angehalten       2
  Fedora            En cours d'exécution 2
""";
        IReadOnlyList<WslDistroInfo> distros = WslListParser.ParseVerboseList(localized);
        Assert.Equal(3, distros.Count);
        Assert.Equal("Ubuntu", distros[0].Name);
        Assert.Equal("Wird ausgeführt", distros[0].State);
        Assert.True(distros[0].IsDefault);
        Assert.Equal("Fedora", distros[2].Name);
        Assert.Equal("En cours d'exécution", distros[2].State);
    }

    [Fact]
    public void HelperDistrosAreDetected()
    {
        Assert.True(WslListParser.IsHelperDistro("docker-desktop"));
        Assert.True(WslListParser.IsHelperDistro("docker-desktop-data"));
        Assert.True(WslListParser.IsHelperDistro("rancher-desktop"));
        Assert.True(WslListParser.IsHelperDistro("podman-data"));
        Assert.True(WslListParser.IsHelperDistro("podman-machine-default"));
        Assert.False(WslListParser.IsHelperDistro("Ubuntu"));
        Assert.False(WslListParser.IsHelperDistro("Debian"));
        Assert.False(WslListParser.IsHelperDistro("ubuntu-data"));
    }

    [Fact]
    public void DecodeListOutputHandlesUtf16LeWithBom()
    {
        byte[] raw = System.Text.Encoding.Unicode.GetPreamble()
            .Concat(System.Text.Encoding.Unicode.GetBytes(VerboseUtf8))
            .ToArray();
        string text = WslListParser.DecodeListOutput(raw);
        WslDistroInfo ubuntu = Assert.Single(WslListParser.ParseVerboseList(text), d => d.Name == "Ubuntu");
        Assert.True(ubuntu.IsDefault);
    }

    [Fact]
    public void DecodeListOutputHandlesUtf16LeWithoutBom()
    {
        byte[] raw = System.Text.Encoding.Unicode.GetBytes(VerboseUtf8);
        string text = WslListParser.DecodeListOutput(raw);
        Assert.Contains(WslListParser.ParseVerboseList(text), d => d.Name == "Debian");
    }

    [Fact]
    public void DecodeListOutputHandlesUtf8()
    {
        byte[] raw = System.Text.Encoding.UTF8.GetBytes(VerboseUtf8);
        string text = WslListParser.DecodeListOutput(raw);
        Assert.Equal(5, WslListParser.ParseVerboseList(text).Count);
    }

    [Fact]
    public void WslArgumentsAndDistroNotFoundDetectionWorkForUserAndRoot()
    {
        Assert.Equal(
            ["-d", "Ubuntu", "--cd", "~", "--", "/bin/sh", "-s"],
            WslLaunchTransport.BuildWslArguments("Ubuntu", asRoot: false)
        );
        Assert.Equal(
            ["-d", "Ubuntu", "-u", "root", "--cd", "~", "--exec", "/bin/sh", "-s"],
            WslLaunchTransport.BuildWslArguments("Ubuntu", asRoot: true)
        );

        string utf16Interleaved = string.Join('\0', "Error code: Wsl/Service/WSL_E_DISTRO_NOT_FOUND".ToCharArray());
        Assert.True(WslLaunchTransport.IsDistroNotFoundOutput(-1, utf16Interleaved, ""));
        Assert.True(WslLaunchTransport.IsDistroNotFoundOutput(-1, "", "Wsl/Service/WSL_E_DISTRO_NOT_FOUND"));
        Assert.False(WslLaunchTransport.IsDistroNotFoundOutput(0, utf16Interleaved, ""));
        Assert.False(WslLaunchTransport.IsDistroNotFoundOutput(1, "some other error", ""));
    }
}
