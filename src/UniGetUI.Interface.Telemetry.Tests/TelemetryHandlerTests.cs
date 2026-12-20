using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using UniGetUI.Core.Data;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.PackageClasses;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace UniGetUI.Interface.Telemetry.Tests;

public sealed class TelemetryHandlerTests : IDisposable
{
    private const string KnownInstallId =
        "1234567890abcdef1234567890abcdef1234567890abcdef1234567890abcdef";

    private readonly string _testRoot;
    private readonly bool _originalWasDaemon;

    public TelemetryHandlerTests()
    {
        _testRoot = Path.Combine(
            AppContext.BaseDirectory,
            nameof(TelemetryHandlerTests),
            Guid.NewGuid().ToString("N")
        );
        _originalWasDaemon = CoreData.WasDaemon;

        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);

        ClearSettingsCaches();
        Settings.ResetSettings();
        Settings.Set(Settings.K.DisableTelemetry, false);
        Settings.Set(Settings.K.DisableWaitForInternetConnection, true);
        Settings.SetValue(Settings.K.TelemetryClientToken, KnownInstallId);

        TelemetryHandler.ResetTestState();
        AppPaths.TEST_PortableDataDirectoryOverride = null;
        CoreData.WasDaemon = false;
    }

    public void Dispose()
    {
        TelemetryHandler.ResetTestState();
        ClearSettingsCaches();
        CoreData.TEST_DataDirectoryOverride = null;
        CoreData.WasDaemon = _originalWasDaemon;
        AppPaths.TEST_PortableDataDirectoryOverride = null;

        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, true);
        }
    }

    [Fact]
    public async Task InitializeAsync_WithoutCredentials_DoesNotSendAndLogsOnce()
    {
        int sendCount = 0;
        TelemetryHandler.TestSendAsyncOverride = _ =>
        {
            sendCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        };

        int warningCountBefore = Logger
            .GetLogs()
            .Count(log => log.Content.Contains("OpenSearch credentials are not configured"));

        await TelemetryHandler.InitializeAsync();
        await TelemetryHandler.InitializeAsync();

        int warningCountAfter = Logger
            .GetLogs()
            .Count(log => log.Content.Contains("OpenSearch credentials are not configured"));

        Assert.Equal(0, sendCount);
        Assert.Equal(warningCountBefore + 1, warningCountAfter);
    }

    [Fact]
    public async Task Posts_DisposeResponsesReturnedByInjectionSeam()
    {
        TelemetryHandler.Configure("telemetry-user", "telemetry-pass");
        var activityResponse = new TrackingHttpResponseMessage(HttpStatusCode.OK);
        TelemetryHandler.TestSendAsyncOverride = _ => Task.FromResult<HttpResponseMessage>(activityResponse);

        await TelemetryHandler.InitializeAsync();

        Assert.True(activityResponse.IsDisposed);

        var packageResponse = new TrackingHttpResponseMessage(HttpStatusCode.BadRequest);
        TelemetryHandler.TestSendAsyncOverride = _ => Task.FromResult<HttpResponseMessage>(packageResponse);
        var package = new Package(
            "Telemetry Package",
            "Telemetry.Package",
            "1.0.0",
            new NullSource("Telemetry Source"),
            NullPackageManager.Instance
        );
        TelemetryHandler.UpdatePackage(package, TEL_OP_RESULT.SUCCESS);

        await TelemetryHandler.FlushPackageEventsAsync();

        Assert.True(packageResponse.IsDisposed);
    }

    [Fact]
    public async Task InitializeAsync_NetworkFailure_LogsWarningWithoutHardCrash()
    {
        TelemetryHandler.Configure("telemetry-user", "telemetry-pass");
        TelemetryHandler.TestSendAsyncOverride = _ =>
            Task.FromException<HttpResponseMessage>(
                new HttpRequestException("The SSL connection could not be established.")
            );

        long logStart = Logger.TotalLogged;
        await TelemetryHandler.InitializeAsync();
        LogEntry[] entries = Logger.GetLogsSince(logStart);

        Assert.DoesNotContain(entries, e => e.Content.Contains("Hard crash"));
        Assert.DoesNotContain(entries, e => e.Severity == LogEntry.SeverityLevel.Error);
        Assert.Contains(
            entries,
            e =>
                e.Severity == LogEntry.SeverityLevel.Warning
                && e.Content.Contains("[Telemetry] Failed posting to unigetui_activity_events")
        );
        Assert.Contains(
            entries,
            e =>
                e.Severity == LogEntry.SeverityLevel.Warning
                && e.Content.Contains("The SSL connection could not be established.")
        );

        TelemetryHandler.TestSendAsyncOverride = _ =>
            Task.FromException<HttpResponseMessage>(
                new TaskCanceledException("The request timed out.")
            );

        long timeoutLogStart = Logger.TotalLogged;
        await TelemetryHandler.InitializeAsync();
        LogEntry[] timeoutEntries = Logger.GetLogsSince(timeoutLogStart);

        Assert.DoesNotContain(timeoutEntries, e => e.Content.Contains("Hard crash"));
        Assert.DoesNotContain(timeoutEntries, e => e.Severity == LogEntry.SeverityLevel.Error);
        Assert.Contains(
            timeoutEntries,
            e =>
                e.Severity == LogEntry.SeverityLevel.Warning
                && e.Content.Contains("[Telemetry] Failed posting to unigetui_activity_events")
        );
        Assert.Contains(
            timeoutEntries,
            e =>
                e.Severity == LogEntry.SeverityLevel.Warning
                && e.Content.Contains("The request timed out.")
        );
    }

    [Fact]
    public async Task FlushPackageEventsAsync_NetworkFailure_LogsWarningWithoutHardCrash()
    {
        TelemetryHandler.Configure("telemetry-user", "telemetry-pass");
        TelemetryHandler.TestSendAsyncOverride = _ =>
            Task.FromException<HttpResponseMessage>(
                new HttpRequestException("Connection reset by peer.")
            );

        var package = new Package(
            "Telemetry Package",
            "Telemetry.Package",
            "1.0.0",
            new NullSource("Telemetry Source"),
            NullPackageManager.Instance
        );
        TelemetryHandler.UpdatePackage(package, TEL_OP_RESULT.SUCCESS);

        long logStart = Logger.TotalLogged;
        await TelemetryHandler.FlushPackageEventsAsync();
        LogEntry[] entries = Logger.GetLogsSince(logStart);

        Assert.DoesNotContain(entries, e => e.Content.Contains("Hard crash"));
        Assert.DoesNotContain(entries, e => e.Severity == LogEntry.SeverityLevel.Error);
        Assert.Contains(
            entries,
            e =>
                e.Severity == LogEntry.SeverityLevel.Warning
                && e.Content.Contains("[Telemetry] Failed posting bulk package events")
        );
        Assert.Contains(
            entries,
            e =>
                e.Severity == LogEntry.SeverityLevel.Warning
                && e.Content.Contains("Connection reset by peer.")
        );
    }

    [Fact]
    public void ComputeActiveSettingsBitmask_IncludesDeterministicSettingsAndSpecialPaths()
    {
        Settings.Set(Settings.K.DisableAutoUpdateWingetUI, false);
        Settings.Set(Settings.K.EnableUniGetUIBeta, true);
        Settings.Set(Settings.K.DisableSystemTray, true);
        Settings.Set(Settings.K.DisableNotifications, true);
        Settings.Set(Settings.K.DisableAutoCheckforUpdates, false);
        Settings.Set(Settings.K.AutomaticallyUpdatePackages, true);
        Settings.Set(Settings.K.AskToDeleteNewDesktopShortcuts, false);
        Settings.Set(Settings.K.EnablePackageBackup_LOCAL, false);
        Settings.Set(Settings.K.DoCacheAdminRights, false);
        Settings.Set(Settings.K.DoCacheAdminRightsForBatches, false);
        AppPaths.TEST_PortableDataDirectoryOverride = Path.Combine(_testRoot, "Portable");
        CoreData.WasDaemon = true;

        int activeSettings = TelemetryHandler.ComputeActiveSettingsBitmask();

        Assert.Equal(3123, activeSettings);
    }

    [Fact]
    public async Task InitializeAsync_SendsActivityPayloadWithRequiredFields()
    {
        Settings.Set(Settings.K.DisableAutoUpdateWingetUI, false);
        Settings.Set(Settings.K.EnableUniGetUIBeta, true);
        Settings.Set(Settings.K.DisableSystemTray, true);
        Settings.Set(Settings.K.DisableNotifications, true);
        Settings.Set(Settings.K.DisableAutoCheckforUpdates, false);
        Settings.Set(Settings.K.AutomaticallyUpdatePackages, true);
        AppPaths.TEST_PortableDataDirectoryOverride = Path.Combine(_testRoot, "Portable");
        CoreData.WasDaemon = true;

        TelemetryHandler.Configure("telemetry-user", "telemetry-pass");
        var captured = await CaptureRequestAsync(TelemetryHandler.InitializeAsync);

        using var json = JsonDocument.Parse(captured.Body);
        JsonElement root = json.RootElement;

        Assert.Contains("activity_events", captured.RequestUri.AbsoluteUri);
        Assert.Equal("Basic", captured.Authorization?.Scheme);
        Assert.Equal(
            Convert.ToBase64String(Encoding.UTF8.GetBytes("telemetry-user:telemetry-pass")),
            captured.Authorization?.Parameter
        );
        Assert.False(string.IsNullOrEmpty(root.GetProperty("eventID").GetString()));
        Assert.NotEqual(default, root.GetProperty("eventDate").GetDateTime());
        Assert.Equal(KnownInstallId, root.GetProperty("installID").GetString());
        Assert.True(root.TryGetProperty("enabledManagers", out _));
        Assert.True(root.TryGetProperty("foundManagers", out _));
        Assert.Equal(3123, root.GetProperty("activeSettings").GetInt32());
        Assert.Equal("UniGetUI", root.GetProperty("application").GetProperty("name").GetString());
        Assert.Equal("NotApplicable", root.GetProperty("application").GetProperty("dataSource").GetString());
        Assert.Equal("Free", root.GetProperty("application").GetProperty("pricing").GetString());
        Assert.False(
            string.IsNullOrEmpty(root.GetProperty("platform").GetProperty("name").GetString())
        );
    }

    [Fact]
    public async Task InstallPackage_SendsPackagePayloadWithResultAndReferral()
    {
        TelemetryHandler.Configure("telemetry-user", "telemetry-pass");
        var package = new Package(
            "Telemetry Package",
            "Telemetry.Package",
            "1.0.0",
            new NullSource("Telemetry Source"),
            NullPackageManager.Instance
        );

        var captured = await CaptureRequestAsync(() =>
        {
            TelemetryHandler.InstallPackage(
                package,
                TEL_OP_RESULT.SUCCESS,
                TEL_InstallReferral.FROM_BUNDLE
            );
        });

        // Body is NDJSON: {"index":{}}\n{event}\n
        string[] lines = captured.Body.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        using var json = JsonDocument.Parse(lines[1]);
        JsonElement root = json.RootElement;

        Assert.Contains("package_events/_bulk", captured.RequestUri.AbsoluteUri);
        Assert.Equal("install", root.GetProperty("operation").GetString());
        Assert.Equal(package.Id, root.GetProperty("packageId").GetString());
        Assert.Equal(package.Manager.Name, root.GetProperty("managerName").GetString());
        Assert.Equal(package.Source.Name, root.GetProperty("sourceName").GetString());
        Assert.Equal(TEL_OP_RESULT.SUCCESS.ToString(), root.GetProperty("operationResult").GetString());
        Assert.Equal(
            TEL_InstallReferral.FROM_BUNDLE.ToString(),
            root.GetProperty("eventSource").GetString()
        );
        Assert.Equal(KnownInstallId, root.GetProperty("installID").GetString());
    }

    [Fact]
    public async Task PackageDetails_SendsEventSourceWithoutOperationResult()
    {
        TelemetryHandler.Configure("telemetry-user", "telemetry-pass");
        var package = new Package(
            "Telemetry Package",
            "Telemetry.Package",
            "1.0.0",
            new NullSource("Telemetry Source"),
            NullPackageManager.Instance
        );

        var captured = await CaptureRequestAsync(() =>
        {
            TelemetryHandler.PackageDetails(package, "DIRECT_LINK");
        });

        // Body is NDJSON: {"index":{}}\n{event}\n
        string[] lines = captured.Body.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        using var json = JsonDocument.Parse(lines[1]);
        JsonElement root = json.RootElement;

        Assert.Equal("details", root.GetProperty("operation").GetString());
        Assert.Equal("DIRECT_LINK", root.GetProperty("eventSource").GetString());
        Assert.False(root.TryGetProperty("operationResult", out _));
    }

    [Fact]
    public async Task UpdatePackages_BatchesManyEventsIntoOneBulkRequest()
    {
        TelemetryHandler.Configure("telemetry-user", "telemetry-pass");

        int requestCount = 0;
        string lastBody = string.Empty;
        TaskCompletionSource<string> completionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        TelemetryHandler.TestSendAsyncOverride = async request =>
        {
            Interlocked.Increment(ref requestCount);
            lastBody = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync();
            completionSource.TrySetResult(lastBody);
            return new HttpResponseMessage(HttpStatusCode.OK);
        };

        var packages = Enumerable.Range(1, 5).Select(i => new Package(
            $"Package {i}", $"pkg.{i}", "1.0", new NullSource("src"), NullPackageManager.Instance
        )).ToArray();

        foreach (var pkg in packages)
            TelemetryHandler.UpdatePackage(pkg, TEL_OP_RESULT.SUCCESS);

        await TelemetryHandler.FlushPackageEventsAsync();
        string body = await completionSource.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, requestCount);

        // NDJSON body must have 2 lines per event: action + document
        string[] lines = body.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(10, lines.Length); // 5 events × 2 lines
        for (int i = 0; i < lines.Length; i += 2)
            Assert.Equal("{\"index\":{}}", lines[i]);
    }

    [Fact]
    public async Task BundleOperations_SendExpectedRoutingPayloads()
    {
        TelemetryHandler.Configure("telemetry-user", "telemetry-pass");
        var captured = await CaptureRequestsAsync(
            expectedCount: 3,
            trigger: () =>
            {
                TelemetryHandler.ImportBundle(BundleFormatType.JSON);
                TelemetryHandler.ExportBundle(BundleFormatType.UBUNDLE);
                TelemetryHandler.ExportBatch();
            }
        );

        var actualRoutes = captured
            .Select(request =>
            {
                using JsonDocument json = JsonDocument.Parse(request.Body);
                JsonElement root = json.RootElement;
                return (
                    Operation: root.GetProperty("operation").GetString(),
                    BundleType: root.GetProperty("bundleType").GetString()
                );
            })
            .OrderBy(route => route.Operation, StringComparer.Ordinal)
            .ThenBy(route => route.BundleType, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            [
                ("export", "PS1_SCRIPT"),
                ("export", BundleFormatType.UBUNDLE.ToString()),
                ("import", BundleFormatType.JSON.ToString()),
            ],
            actualRoutes
        );
    }

    private static async Task<CapturedRequest> CaptureRequestAsync(Func<Task> trigger)
    {
        TaskCompletionSource<CapturedRequest> completionSource =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        TelemetryHandler.TestSendAsyncOverride = async request =>
        {
            completionSource.TrySetResult(await CapturedRequest.CreateAsync(request));
            return new HttpResponseMessage(HttpStatusCode.OK);
        };

        await trigger();
        return await completionSource.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static Task<CapturedRequest> CaptureRequestAsync(Action trigger) =>
        CaptureRequestAsync(() =>
        {
            trigger();
            return TelemetryHandler.FlushPackageEventsAsync();
        });

    private static async Task<IReadOnlyList<CapturedRequest>> CaptureRequestsAsync(
        int expectedCount,
        Action trigger
    )
    {
        List<CapturedRequest> captured = [];
        Lock sync = new();
        TaskCompletionSource<IReadOnlyList<CapturedRequest>> completionSource =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        TelemetryHandler.TestSendAsyncOverride = async request =>
        {
            CapturedRequest capturedRequest = await CapturedRequest.CreateAsync(request);
            lock (sync)
            {
                captured.Add(capturedRequest);
                if (captured.Count == expectedCount)
                {
                    completionSource.TrySetResult(captured.ToArray());
                }
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        };

        trigger();
        return await completionSource.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static void ClearSettingsCaches()
    {
        ClearDictionaryField("booleanSettings");
        ClearDictionaryField("valueSettings");
    }

    private static void ClearDictionaryField(string fieldName)
    {
        FieldInfo field = typeof(Settings).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Static)!;
        object dictionary = field.GetValue(null)!;
        dictionary.GetType().GetMethod("Clear")!.Invoke(dictionary, null);
    }

    private sealed class TrackingHttpResponseMessage(HttpStatusCode statusCode)
        : HttpResponseMessage(statusCode)
    {
        public bool IsDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed record CapturedRequest(
        Uri RequestUri,
        string Body,
        System.Net.Http.Headers.AuthenticationHeaderValue? Authorization
    )
    {
        public static async Task<CapturedRequest> CreateAsync(HttpRequestMessage request) =>
            new(
                request.RequestUri!,
                request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(),
                request.Headers.Authorization
            );
    }
}
