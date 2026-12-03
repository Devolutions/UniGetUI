using UniGetUI.PackageEngine.Classes.Manager.ManagerHelpers;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.CargoManager;
using UniGetUI.PackageEngine.Tests.Infrastructure.Helpers;

namespace UniGetUI.PackageEngine.Tests;

[Collection(nameof(OperationOrchestrationTestCollection))]
public sealed class CargoSearchTests : IDisposable
{
    private const string ReplacedError =
        "error: crates-io is replaced with non-remote-registry source registry `mirror`;";
    private const string ReplacedHint = "include `--registry crates-io` to use crates.io";
    private const string ResultLine = "ripgrep = \"16.0.0\"    # ripgrep is a line-oriented search tool";

    public void Dispose()
    {
        CratesIOClient.TEST_ApiUrlOverride = null;
        CratesIOClient.InvalidateCache();
    }

    [Theory]
    [InlineData("error: crates-io is replaced with non-remote-registry source registry `mirror`;\ninclude `--registry crates-io` to use crates.io\n")]
    [InlineData("error: crates-io is replaced with non-remote-registry source dir C:\\vendor;\r\ninclude `--registry crates-io` to use crates.io\r\n")]
    [InlineData("error: crates-io is replaced with remote registry mirror;\ninclude `--registry mirror` or `--registry crates-io`\n")]
    public void SearchRetriesAgainstCratesIoWhenCargoRefusesAReplacedSource(string error)
    {
        Assert.True(Cargo.RequiresCratesIoRegistry(error));
    }

    [Theory]
    [InlineData("")]
    [InlineData("error: failed to retrieve search results from the registry at https://crates.io\n")]
    [InlineData("error: no such registry `crates-io`\n")]
    public void SearchDoesNotRetryOnOtherFailures(string error)
    {
        Assert.False(Cargo.RequiresCratesIoRegistry(error));
    }

    [Fact]
    public void SearchRefusedForAReplacedSourceReturnsTheCratesIoResults()
    {
        using var sandbox = new CargoTestSandbox();
        using var server = CratesIo();
        var manager = Manager(sandbox, refuseWithoutRegistry: true);

        var results = manager.Search("ripgrep");

        Assert.Equal("ripgrep", Assert.Single(results).Id);
        Assert.Equal(
            ["search -q --color=never -- ripgrep", "search -q --color=never --registry crates-io -- ripgrep"],
            Calls(sandbox));
    }

    [Fact]
    public void SearchWithoutAReplacedSourceRunsOnce()
    {
        using var sandbox = new CargoTestSandbox();
        using var server = CratesIo();
        var manager = Manager(sandbox, refuseWithoutRegistry: false);

        var results = manager.Search("--registry foo");

        Assert.Equal("ripgrep", Assert.Single(results).Id);
        Assert.Equal(["search -q --color=never -- --registry foo"], Calls(sandbox));
    }

    [Fact]
    public void FailedSearchThrowsInsteadOfReturningNoResults()
    {
        using var sandbox = new CargoTestSandbox();
        var manager = Manager(sandbox, refuseWithoutRegistry: null);

        var error = Assert.Throws<InvalidOperationException>(() => manager.Search("ripgrep"));

        Assert.Contains("101", error.Message);
        Assert.Equal(["search -q --color=never -- ripgrep"], Calls(sandbox));
    }

    private static TestHttpServer CratesIo()
    {
        var server = new TestHttpServer(request =>
            request.Url?.AbsolutePath == "/api/v1/crates/ripgrep/16.0.0"
                ? (200, """{"version":{"num":"16.0.0","checksum":"fixture","dl_path":"/download","bin_names":["rg"]}}""",
                    "application/json")
                : (404, "", "text/plain"));
        CratesIOClient.InvalidateCache();
        CratesIOClient.TEST_ApiUrlOverride = server.BaseUri.AbsoluteUri.TrimEnd('/') + "/api/v1";
        return server;
    }

    private static SearchableCargo Manager(CargoTestSandbox sandbox, bool? refuseWithoutRegistry)
    {
        string[] refusal = refuseWithoutRegistry switch
        {
            true => [ReplacedError, ReplacedHint],
            false => [],
            null => ["error: failed to retrieve search results from the registry at https://crates.io"],
        };
        bool succeedWithRegistry = refuseWithoutRegistry is not null;
        string script;
        if (OperatingSystem.IsWindows())
        {
            script = sandbox.PathFor("cargo.cmd");
            List<string> lines = ["@echo off", "echo %*>>\"%~dp0calls.txt\""];
            if (succeedWithRegistry)
                lines.AddRange(
                    refusal.Length == 0
                        ? ["goto found"]
                        : ["echo %* | findstr /C:\"--registry crates-io\" >nul", "if not errorlevel 1 goto found"]);
            lines.AddRange(refusal.Select(line => ">&2 echo " + line));
            lines.Add("exit /b 101");
            lines.AddRange([":found", "echo " + ResultLine, "exit /b 0"]);
            File.WriteAllLines(script, lines);
        }
        else
        {
            script = sandbox.PathFor("cargo.sh");
            List<string> lines = ["#!/bin/sh", "echo \"$*\" >> \"$(dirname \"$0\")/calls.txt\""];
            if (succeedWithRegistry)
                lines.Add(refusal.Length == 0
                    ? $"echo '{ResultLine}'; exit 0"
                    : $"case \"$*\" in *\"--registry crates-io\"*) echo '{ResultLine}'; exit 0;; esac");
            lines.AddRange(refusal.Select(line => $"echo '{line}' >&2"));
            lines.Add("exit 101");
            File.WriteAllLines(script, lines);
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return new SearchableCargo
        {
            Status = new ManagerStatus { Found = true, ExecutablePath = script, ExecutableCallArgs = "" },
        };
    }

    private static string[] Calls(CargoTestSandbox sandbox) =>
        File.ReadAllLines(sandbox.PathFor("calls.txt")).Select(line => line.Trim()).ToArray();

    private sealed class SearchableCargo : Cargo
    {
        public IReadOnlyList<IPackage> Search(string query) => FindPackages_UnSafe(query);
    }
}
