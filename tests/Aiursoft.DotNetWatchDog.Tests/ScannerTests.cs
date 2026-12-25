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
public class ScannerTests
{
    private string _tempDir = null!;

    [TestInitialize]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "watchdog_scanner_test_" + Guid.NewGuid());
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

    private (Scanner Scanner, StateStore Store, ServiceProvider Provider) CreateScanner(
        string chConnectionString,
        string alertCenterUrl)
    {
        var settings = new Settings(
            NodeName: "node1",
            Database: "AspNetCoreLogs",
            ConnectionString: chConnectionString,
            AlertCenterUrl: alertCenterUrl,
            AlertCenterKey: "test-key",
            DataDirectory: _tempDir,
            PublicUrl: null,
            Source: "clickhouse-app-log-error-monitor");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(settings);
        services.AddSingleton<StateStore>();
        services.AddScoped<ClickHouseLogReader>();
        services.AddScoped<IncidentReporter>();
        services.AddAlertCenterSdk(alertCenterUrl, "test-key");

        var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<StateStore>();
        var scanner = new Scanner(
            provider.GetRequiredService<IServiceScopeFactory>(),
            store,
            settings,
            NullLogger<Scanner>.Instance);
        return (scanner, store, provider);
    }

    private static ClickHouseTableResult StandardClickHouseHandler(
        FakeClickHouseRequest req,
        string[] tables,
        Dictionary<string, (ulong Error, ulong Critical)> errorCountsByTable,
        HashSet<string>? failTables = null)
    {
        if (req.Sql.Contains("system.databases", StringComparison.OrdinalIgnoreCase))
        {
            return new ClickHouseTableResult
            {
                Columns = [("n", "UInt64")],
                Rows = [[1UL]]
            };
        }

        if (req.Sql.Contains("system.tables", StringComparison.OrdinalIgnoreCase))
        {
            return new ClickHouseTableResult
            {
                Columns = [("name", "String")],
                Rows = tables.Select(t => new object?[] { t }).ToArray()
            };
        }

        if (req.Sql.Contains("system.columns", StringComparison.OrdinalIgnoreCase))
        {
            var tbl = req.QueryParams.GetValueOrDefault("param_tbl") ?? "";
            if (failTables != null && failTables.Contains(tbl))
            {
                return new ClickHouseTableResult
                {
                    Columns = [],
                    Rows = [],
                    StatusCode = StatusCodes.Status500InternalServerError,
                    ErrorBody = "Simulated table error"
                };
            }

            if (req.Sql.Contains("SELECT name, type", StringComparison.OrdinalIgnoreCase))
            {
                return new ClickHouseTableResult
                {
                    Columns = [("name", "String"), ("type", "String")],
                    Rows = [["EventTime", "DateTime64(6, 'UTC')"], ["LogLevel", "Int32"]]
                };
            }

            return new ClickHouseTableResult
            {
                Columns = [("name", "String")],
                Rows = [["EventTime"], ["LogLevel"]]
            };
        }

        if (req.Sql.Contains("countIf", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var (tbl, (err, crit)) in errorCountsByTable)
            {
                if (req.Sql.Contains($"`{tbl}`", StringComparison.Ordinal))
                {
                    return new ClickHouseTableResult
                    {
                        Columns = [("error", "UInt64"), ("critical", "UInt64"), ("total", "UInt64")],
                        Rows = [[err, crit, err + crit]]
                    };
                }
            }

            return new ClickHouseTableResult
            {
                Columns = [("error", "UInt64"), ("critical", "UInt64"), ("total", "UInt64")],
                Rows = [[0UL, 0UL, 0UL]]
            };
        }

        // FetchSamplesAsync query
        return new ClickHouseTableResult
        {
            Columns = [("EventTime", "DateTime64(6, 'UTC')"), ("LogLevel", "Int32")],
            Rows = []
        };
    }

    [TestMethod]
    public async Task ScanOnceAsync_SucceedsForDiscoveredTablesAndFiltersActiveIncidents()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        // Add an active incident from another node (should be ignored for known tables)
        var otherNodeIncident = new IncidentDetails
        {
            IncidentId = Guid.NewGuid(),
            ReportId = Guid.NewGuid(),
            Title = "Other node",
            Level = "sev4",
            Status = "new",
            Version = Guid.NewGuid(),
            Metadata = new JObject
            {
                ["source"] = "clickhouse-app-log-error-monitor",
                ["node"] = "other-node",
                ["database"] = "AspNetCoreLogs",
                ["table"] = "OtherTable"
            }
        };
        ac.Incidents[otherNodeIncident.IncidentId] = otherNodeIncident;

        // Also add an active incident matching our node & database (should be remembered in KnownNames)
        var matchingActiveIncident = new IncidentDetails
        {
            IncidentId = Guid.NewGuid(),
            ReportId = Guid.NewGuid(),
            Title = "Matching active",
            Level = "sev4",
            Status = "new",
            Version = Guid.NewGuid(),
            Metadata = new JObject
            {
                ["source"] = "clickhouse-app-log-error-monitor",
                ["node"] = "node1",
                ["database"] = "AspNetCoreLogs",
                ["table"] = "AppALogs"
            }
        };
        ac.Incidents[matchingActiveIncident.IncidentId] = matchingActiveIncident;

        await using var ch = await FakeClickHouseServer.StartAsync(req =>
            StandardClickHouseHandler(
                req,
                ["AppALogs", "AppBLogs"],
                new Dictionary<string, (ulong, ulong)>
                {
                    ["AppALogs"] = (0, 0),
                    ["AppBLogs"] = (3, 2)
                }));

        var (scanner, store, provider) = CreateScanner(ch.ConnectionString, ac.BaseUrl);
        using var _ = store;
        using var __ = provider;

        var errors = await scanner.ScanOnceAsync(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero), CancellationToken.None);

        Assert.AreEqual(0, errors);
        Assert.AreEqual(1, ac.CreatedRequests.Count);
        Assert.AreEqual("sev3", ac.CreatedRequests.Single().Level);
        Assert.IsTrue(store.KnownNames().Contains("AppALogs"));
        Assert.IsTrue(store.KnownNames().Contains("AppBLogs"));
        Assert.IsFalse(store.KnownNames().Contains("OtherTable"));
    }

    [TestMethod]
    public async Task ScanOnceAsync_ReportsMissingTableAndFlushesPendingIncident()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        await using var ch = await FakeClickHouseServer.StartAsync(req =>
            StandardClickHouseHandler(req, ["AppALogs"], new Dictionary<string, (ulong, ulong)>()));

        var (scanner, store, provider) = CreateScanner(ch.ConnectionString, ac.BaseUrl);
        using var _ = store;
        using var __ = provider;

        store.Remember(["MissingLogs"]);
        store.Save("MissingLogs", JsonConvert.SerializeObject(new CreateIncidentRequest
        {
            ReportId = Guid.NewGuid(),
            Title = "Pending for missing table",
            Content = "Saved earlier",
            Level = "sev4",
            OccurredAtUtc = DateTimeOffset.UtcNow,
            Metadata = new JObject
            {
                ["source"] = "clickhouse-app-log-error-monitor",
                ["node"] = "node1",
                ["database"] = "AspNetCoreLogs",
                ["table"] = "MissingLogs"
            }
        }));

        var errors = await scanner.ScanOnceAsync(DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.AreEqual(1, errors);
        Assert.AreEqual(1, ac.CreatedRequests.Count);
        Assert.IsNull(store.Pending("MissingLogs"));
    }

    [TestMethod]
    public async Task ScanOnceAsync_RetriesPendingWhenCountErrorsFailsAndContinuesToNextTable()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        await using var ch = await FakeClickHouseServer.StartAsync(req =>
            StandardClickHouseHandler(
                req,
                ["BadLogs", "GoodLogs"],
                new Dictionary<string, (ulong, ulong)> { ["GoodLogs"] = (4, 0) },
                failTables: ["BadLogs"]));

        var (scanner, store, provider) = CreateScanner(ch.ConnectionString, ac.BaseUrl);
        using var _ = store;
        using var __ = provider;

        store.Save("BadLogs", JsonConvert.SerializeObject(new CreateIncidentRequest
        {
            ReportId = Guid.NewGuid(),
            Title = "Pending for bad table",
            Content = "Saved earlier",
            Level = "sev4",
            OccurredAtUtc = DateTimeOffset.UtcNow,
            Metadata = new JObject
            {
                ["source"] = "clickhouse-app-log-error-monitor",
                ["node"] = "node1",
                ["database"] = "AspNetCoreLogs",
                ["table"] = "BadLogs"
            }
        }));

        var errors = await scanner.ScanOnceAsync(DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.AreEqual(1, errors);
        Assert.AreEqual(2, ac.CreatedRequests.Count);
        Assert.IsNull(store.Pending("BadLogs"));
    }

    [TestMethod]
    public async Task ScanOnceAsync_CountsPendingFailureForMissingTable()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        await using var ch = await FakeClickHouseServer.StartAsync(req =>
            StandardClickHouseHandler(req, [], new Dictionary<string, (ulong, ulong)>()));

        var (scanner, store, provider) = CreateScanner(ch.ConnectionString, ac.BaseUrl);
        using var _ = store;
        using var __ = provider;

        store.Remember(["MissingLogs"]);
        store.Save("MissingLogs", "null"); // corrupted pending payload

        var errors = await scanner.ScanOnceAsync(DateTimeOffset.UtcNow, CancellationToken.None);

        // 1 missing + 1 pendingFailed = 2
        Assert.AreEqual(2, errors);
    }

    [TestMethod]
    public async Task ScanOnceAsync_PropagatesCancellationInTableLoop()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        using var cts = new CancellationTokenSource();

        await using var ch = await FakeClickHouseServer.StartAsync(req =>
        {
            if (req.Sql.Contains("system.columns", StringComparison.OrdinalIgnoreCase))
            {
                cts.Cancel();
            }
            return StandardClickHouseHandler(req, ["AppALogs"], new Dictionary<string, (ulong, ulong)>());
        });

        var (scanner, store, provider) = CreateScanner(ch.ConnectionString, ac.BaseUrl);
        using var _ = store;
        using var __ = provider;

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            scanner.ScanOnceAsync(DateTimeOffset.UtcNow, cts.Token));
    }

    [TestMethod]
    public async Task ExecuteAsync_WritesHealthyFileOnCleanScanAndStopsCleanly()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        await using var ch = await FakeClickHouseServer.StartAsync(req =>
            StandardClickHouseHandler(req, ["AppALogs"], new Dictionary<string, (ulong, ulong)>()));

        var (scanner, store, provider) = CreateScanner(ch.ConnectionString, ac.BaseUrl);
        using var _ = store;
        using var __ = provider;

        var healthyPath = Path.Combine(_tempDir, "healthy");
        await scanner.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (!File.Exists(healthyPath) && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(50);
            }

            Assert.IsTrue(File.Exists(healthyPath), "Expected healthy file to be written after clean scan.");
        }
        finally
        {
            await scanner.StopAsync(CancellationToken.None);
        }
    }

    [TestMethod]
    public async Task ExecuteAsync_HandlesUnhandledScanExceptionWithoutWritingHealthyFile()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        var scanAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var ch = await FakeClickHouseServer.StartAsync(_ =>
        {
            scanAttempted.TrySetResult();
            return new ClickHouseTableResult
            {
                Columns = [],
                Rows = [],
                StatusCode = StatusCodes.Status500InternalServerError,
                ErrorBody = "ClickHouse down"
            };
        });

        var (scanner, store, provider) = CreateScanner(ch.ConnectionString, ac.BaseUrl);
        using var _ = store;
        using var __ = provider;

        var healthyPath = Path.Combine(_tempDir, "healthy");
        await scanner.StartAsync(CancellationToken.None);
        try
        {
            await scanAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(150);
            Assert.IsFalse(File.Exists(healthyPath));
        }
        finally
        {
            await scanner.StopAsync(CancellationToken.None);
        }
    }
}
