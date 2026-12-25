using Aiursoft.AlertCenter.SDK;
using Aiursoft.AlertCenter.SDK.Models;
using Aiursoft.DotNetWatchDog.Tests.TestHelpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DotNetWatchDog.Tests;

[TestClass]
public class IncidentReporterTests
{
    private string _tempDir = null!;

    [TestInitialize]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "watchdog_reporter_test_" + Guid.NewGuid());
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private (IncidentReporter Reporter, StateStore Store, ServiceProvider Provider) CreateReporter(
        string alertCenterUrl,
        string chConnectionString = "Host=127.0.0.1;Port=1;Database=AspNetCoreLogs;Username=default;Password=",
        string source = "clickhouse-app-log-error-monitor",
        string? publicUrl = "https://clickhouse.example.com")
    {
        var settings = new Settings(
            NodeName: "node1",
            Database: "AspNetCoreLogs",
            ConnectionString: chConnectionString,
            AlertCenterUrl: alertCenterUrl,
            AlertCenterKey: "test-key",
            DataDirectory: _tempDir,
            PublicUrl: publicUrl,
            Source: source);
        var store = new StateStore(settings);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAlertCenterSdk(alertCenterUrl, "test-key");
        var provider = services.BuildServiceProvider();
        var reporter = new IncidentReporter(
            provider.GetRequiredService<AlertCenterApiClient>(),
            settings,
            store,
            new ClickHouseLogReader(settings),
            NullLogger<IncidentReporter>.Instance);
        return (reporter, store, provider);
    }

    private static IncidentDetails MakeIncident(
        string table,
        string level = "sev4",
        string status = "new",
        string source = "clickhouse-app-log-error-monitor",
        JObject? context = null,
        DateTimeOffset? occurredAtUtc = null)
    {
        return new IncidentDetails
        {
            IncidentId = Guid.NewGuid(),
            ReportId = Guid.NewGuid(),
            Title = $"[node1] {table}: errors",
            Content = "content",
            Level = level,
            Status = status,
            Context = context,
            OccurredAtUtc = occurredAtUtc ?? DateTimeOffset.UtcNow.AddMinutes(-10),
            ReceivedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-10),
            Version = Guid.NewGuid(),
            Metadata = new JObject
            {
                ["source"] = source,
                ["node"] = "node1",
                ["database"] = "AspNetCoreLogs",
                ["table"] = table
            }
        };
    }

    [TestMethod]
    public async Task GetActiveIncidentsAsync_QueriesBothCustomAndDefaultSourceAndDeduplicates()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        var sharedIncident = MakeIncident("AppLogs", source: "custom-source");
        var legacyIncident = MakeIncident("LegacyLogs", source: "clickhouse-app-log-error-monitor");
        ac.Incidents[sharedIncident.IncidentId] = sharedIncident;
        ac.Incidents[legacyIncident.IncidentId] = legacyIncident;

        var (reporter, store, provider) = CreateReporter(ac.BaseUrl, source: "custom-source");
        using var _ = store;
        using var __ = provider;

        var active = await reporter.GetActiveIncidentsAsync(CancellationToken.None);

        Assert.AreEqual(2, active.Count);
        Assert.IsTrue(ac.QueriedSources.Contains("custom-source"));
        Assert.IsTrue(ac.QueriedSources.Contains("clickhouse-app-log-error-monitor"));
    }

    [TestMethod]
    public async Task ProcessTableAsync_ThrowsOnDuplicateActiveIncidents()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        var (reporter, store, provider) = CreateReporter(ac.BaseUrl);
        using var _ = store;
        using var __ = provider;

        var inc1 = MakeIncident("AppLogs");
        var inc2 = MakeIncident("AppLogs");

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            reporter.ProcessTableAsync("AppLogs", new ErrorCounts(3, 0, 3), [inc1, inc2], DateTimeOffset.UtcNow, CancellationToken.None));
    }

    [TestMethod]
    public async Task ProcessTableAsync_ThrowsOnCorruptedPendingPayload()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        var (reporter, store, provider) = CreateReporter(ac.BaseUrl);
        using var _ = store;
        using var __ = provider;

        store.Save("AppLogs", "null");

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            reporter.ProcessTableAsync("AppLogs", null, [], DateTimeOffset.UtcNow, CancellationToken.None));
    }

    [TestMethod]
    public async Task ProcessTableAsync_ThrowsWhenPendingConflictsWithActiveIncident()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        var (reporter, store, provider) = CreateReporter(ac.BaseUrl);
        using var _ = store;
        using var __ = provider;

        var active = MakeIncident("AppLogs");
        var pending = new CreateIncidentRequest
        {
            ReportId = Guid.NewGuid(),
            Title = "Pending",
            Content = "Pending",
            Level = "sev4",
            OccurredAtUtc = DateTimeOffset.UtcNow
        };
        store.Save("AppLogs", JsonConvert.SerializeObject(pending));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            reporter.ProcessTableAsync("AppLogs", null, [active], DateTimeOffset.UtcNow, CancellationToken.None));
    }

    [TestMethod]
    public async Task ProcessTableAsync_ThrowsWhenPendingReceiptIdentityMismatches()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        ac.OnGet = id => Results.Text(JsonConvert.SerializeObject(new
        {
            Code = 2,
            Message = "Found",
            Incident = new IncidentDetails
            {
                IncidentId = id,
                ReportId = Guid.NewGuid(), // mismatched ReportId
                Title = "Mismatch",
                Level = "sev4",
                Status = "new",
                Version = Guid.NewGuid(),
                Metadata = new JObject()
            }
        }), "application/json");

        var (reporter, store, provider) = CreateReporter(ac.BaseUrl);
        using var _ = store;
        using var __ = provider;

        var pending = new CreateIncidentRequest
        {
            ReportId = Guid.NewGuid(),
            Title = "Pending",
            Content = "Pending",
            Level = "sev4",
            OccurredAtUtc = DateTimeOffset.UtcNow
        };
        store.Save("AppLogs", JsonConvert.SerializeObject(pending));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            reporter.ProcessTableAsync("AppLogs", null, [], DateTimeOffset.UtcNow, CancellationToken.None));
    }

    [TestMethod]
    public async Task ProcessTableAsync_CreatesNewIncidentWithSamplesAndTruncatesLongTitle()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        var sampleTime = new DateTimeOffset(2026, 12, 1, 11, 55, 0, TimeSpan.Zero);
        await using var ch = await FakeClickHouseServer.StartAsync(req =>
        {
            if (req.Sql.Contains("system.columns", StringComparison.OrdinalIgnoreCase))
            {
                return new ClickHouseTableResult
                {
                    Columns = [("name", "String")],
                    Rows = [["EventTime"], ["LogLevel"], ["Message"]]
                };
            }
            return new ClickHouseTableResult
            {
                Columns = [("EventTime", "DateTime64(6, 'UTC')"), ("LogLevel", "Int32"), ("Message", "String")],
                Rows = [[sampleTime, 4, "Database timeout"]]
            };
        });

        var (reporter, store, provider) = CreateReporter(ac.BaseUrl, ch.ConnectionString);
        using var _ = store;
        using var __ = provider;

        var longTable = new string('T', 210);
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        await reporter.ProcessTableAsync(longTable, new ErrorCounts(3, 2, 5), [], now, CancellationToken.None);

        Assert.AreEqual(1, ac.CreatedRequests.Count);
        var created = ac.CreatedRequests.Single();
        Assert.AreEqual(200, created.Title.Length);
        Assert.AreEqual("sev3", created.Level);
        Assert.IsNotNull(created.Content);
        Assert.IsTrue(created.Content.Contains("Database timeout"));
        Assert.IsNull(store.Pending(longTable));
    }

    [TestMethod]
    public async Task ProcessTableAsync_CreatesNewIncidentEvenWhenSampleFetchFails()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        await using var ch = await FakeClickHouseServer.StartAsync(_ => new ClickHouseTableResult
        {
            Columns = [],
            Rows = [],
            StatusCode = StatusCodes.Status500InternalServerError,
            ErrorBody = "Simulated ClickHouse failure"
        });

        var (reporter, store, provider) = CreateReporter(ac.BaseUrl, ch.ConnectionString);
        using var _ = store;
        using var __ = provider;

        await reporter.ProcessTableAsync("AppLogs", new ErrorCounts(3, 0, 3), [], DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.AreEqual(1, ac.CreatedRequests.Count);
        Assert.AreEqual("sev4", ac.CreatedRequests.Single().Level);
        Assert.IsNull(store.Pending("AppLogs"));
    }

    [TestMethod]
    public async Task ProcessTableAsync_ThrowsWhenNewIncidentReceiptIdentityMismatches()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        ac.OnGet = id => Results.Text(JsonConvert.SerializeObject(new
        {
            Code = 2,
            Message = "Found",
            Incident = new IncidentDetails
            {
                IncidentId = id,
                ReportId = Guid.NewGuid(),
                Title = "Mismatch",
                Level = "sev4",
                Status = "new",
                Version = Guid.NewGuid(),
                Metadata = new JObject()
            }
        }), "application/json");

        await using var ch = await FakeClickHouseServer.StartAsync(_ => new ClickHouseTableResult
        {
            Columns = [("name", "String")],
            Rows = []
        });

        var (reporter, store, provider) = CreateReporter(ac.BaseUrl, ch.ConnectionString);
        using var _ = store;
        using var __ = provider;

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            reporter.ProcessTableAsync("AppLogs", new ErrorCounts(3, 0, 3), [], DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.IsNotNull(store.Pending("AppLogs"));
    }

    [TestMethod]
    public async Task ProcessTableAsync_DoesNothingWhenBelowThresholdAndNoActiveIncident()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        var (reporter, store, provider) = CreateReporter(ac.BaseUrl);
        using var _ = store;
        using var __ = provider;

        await reporter.ProcessTableAsync("AppLogs", new ErrorCounts(2, 0, 2), [], DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.AreEqual(0, ac.CreatedRequests.Count);
        Assert.AreEqual(0, ac.MitigatedRequests.Count);
        Assert.AreEqual(0, ac.SeverityRequests.Count);
    }

    [TestMethod]
    public async Task ProcessTableAsync_CreatesNewIncidentWhenExistingWasResolvedOnServer()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        var staleActive = MakeIncident("AppLogs", level: "sev4", status: "new");
        var resolvedOnServer = MakeIncident("AppLogs", level: "sev4", status: "resolved");
        resolvedOnServer.IncidentId = staleActive.IncidentId;
        resolvedOnServer.ReportId = staleActive.ReportId;
        ac.Incidents[staleActive.IncidentId] = resolvedOnServer;

        await using var ch = await FakeClickHouseServer.StartAsync(_ => new ClickHouseTableResult
        {
            Columns = [("name", "String")],
            Rows = []
        });

        var (reporter, store, provider) = CreateReporter(ac.BaseUrl, ch.ConnectionString);
        using var _ = store;
        using var __ = provider;

        await reporter.ProcessTableAsync("AppLogs", new ErrorCounts(5, 0, 5), [staleActive], DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.AreEqual(1, ac.CreatedRequests.Count);
        Assert.AreEqual("sev3", ac.CreatedRequests.Single().Level);
    }

    [TestMethod]
    public async Task ProcessTableAsync_UpgradesSeverityWhenHigherAndSkipsWhenSameOrLower()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        var active = MakeIncident("AppLogs", level: "sev4", status: "new");
        ac.Incidents[active.IncidentId] = active;

        await using var ch = await FakeClickHouseServer.StartAsync(_ => new ClickHouseTableResult
        {
            Columns = [("name", "String")],
            Rows = []
        });

        var (reporter, store, provider) = CreateReporter(ac.BaseUrl, ch.ConnectionString);
        using var _ = store;
        using var __ = provider;

        // Same severity (sev4 -> sev4): no change
        await reporter.ProcessTableAsync("AppLogs", new ErrorCounts(3, 0, 3), [active], DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.AreEqual(0, ac.SeverityRequests.Count);

        // Higher severity (sev4 -> sev2): upgrades
        await reporter.ProcessTableAsync("AppLogs", new ErrorCounts(10, 5, 15), [active], DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.AreEqual(1, ac.SeverityRequests.Count);
        Assert.AreEqual("sev2", ac.SeverityRequests.Single().Request.Level);
    }

    [TestMethod]
    public async Task ProcessTableAsync_MitigatesUsingOccurredAtFallbackAndNullTriggerEndFallback()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        // Case 1: Context is null, OccurredAtUtc is set
        var inc1 = MakeIncident("AppA", level: "sev4", context: null, occurredAtUtc: now.AddMinutes(-20));
        ac.Incidents[inc1.IncidentId] = inc1;

        // Case 2: Context is null and OccurredAtUtc is default
        var inc2 = MakeIncident("AppB", level: "sev4", context: null);
        inc2.OccurredAtUtc = default;
        ac.Incidents[inc2.IncidentId] = inc2;

        var (reporter, store, provider) = CreateReporter(ac.BaseUrl);
        using var _ = store;
        using var __ = provider;

        await reporter.ProcessTableAsync("AppA", new ErrorCounts(0, 0, 0), [inc1], now, CancellationToken.None);
        await reporter.ProcessTableAsync("AppB", new ErrorCounts(0, 0, 0), [inc2], now, CancellationToken.None);

        var reqA = ac.MitigatedRequests.Single(x => x.Id == inc1.IncidentId).Request;
        var reqB = ac.MitigatedRequests.Single(x => x.Id == inc2.IncidentId).Request;

        Assert.IsTrue(reqA.Reason.Contains("Original incident trigger window"));
        Assert.IsTrue(reqB.Reason.Contains("Original trigger window unavailable."));
    }

    [TestMethod]
    public async Task ProcessTableAsync_RetriesMitigateAndSucceedsOnSecondAttempt()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        var active = MakeIncident("AppLogs", level: "sev4");
        ac.Incidents[active.IncidentId] = active;

        var calls = 0;
        ac.OnMitigate = (id, _) =>
        {
            calls++;
            if (calls == 1)
            {
                return Results.StatusCode(StatusCodes.Status409Conflict);
            }

            return Results.Text(JsonConvert.SerializeObject(new
            {
                Code = 2,
                Message = "Mitigated",
                IncidentId = id,
                Status = "mitigated",
                Version = Guid.NewGuid()
            }), "application/json");
        };

        var (reporter, store, provider) = CreateReporter(ac.BaseUrl);
        using var _ = store;
        using var __ = provider;

        await reporter.ProcessTableAsync("AppLogs", new ErrorCounts(0, 0, 0), [active], DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.AreEqual(2, calls);
    }

    [TestMethod]
    public async Task ProcessTableAsync_StopsRetryWhenIncidentResolvedBetweenAttempts()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        var active = MakeIncident("AppLogs", level: "sev4");
        ac.Incidents[active.IncidentId] = active;

        var calls = 0;
        ac.OnMitigate = (_, _) =>
        {
            calls++;
            active.Status = "resolved";
            return Results.StatusCode(StatusCodes.Status409Conflict);
        };

        var (reporter, store, provider) = CreateReporter(ac.BaseUrl);
        using var _ = store;
        using var __ = provider;

        await reporter.ProcessTableAsync("AppLogs", new ErrorCounts(0, 0, 0), [active], DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task ProcessTableAsync_ThrowsWhenIdentityChangesDuringRetry()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        var active = MakeIncident("AppLogs", level: "sev4");
        ac.Incidents[active.IncidentId] = active;

        ac.OnMitigate = (_, _) =>
        {
            active.ReportId = Guid.NewGuid();
            return Results.StatusCode(StatusCodes.Status409Conflict);
        };

        var (reporter, store, provider) = CreateReporter(ac.BaseUrl);
        using var _ = store;
        using var __ = provider;

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            reporter.ProcessTableAsync("AppLogs", new ErrorCounts(0, 0, 0), [active], DateTimeOffset.UtcNow, CancellationToken.None));
    }

    [TestMethod]
    public async Task ProcessTableAsync_ThrowsAfterThreeFailedUpdateAttempts()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        var active = MakeIncident("AppLogs", level: "sev4");
        ac.Incidents[active.IncidentId] = active;

        var calls = 0;
        ac.OnMitigate = (_, _) =>
        {
            calls++;
            return Results.StatusCode(StatusCodes.Status409Conflict);
        };

        var (reporter, store, provider) = CreateReporter(ac.BaseUrl);
        using var _ = store;
        using var __ = provider;

        await Assert.ThrowsAsync<Exception>(() =>
            reporter.ProcessTableAsync("AppLogs", new ErrorCounts(0, 0, 0), [active], DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.AreEqual(3, calls);
    }
}
