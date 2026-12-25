using Aiursoft.DotNetWatchDog.Tests.TestHelpers;

namespace Aiursoft.DotNetWatchDog.Tests;

[TestClass]
public class ClickHouseLogReaderTests
{
    private static Settings CreateSettings(string connectionString, string db = "AspNetCoreLogs") => new(
        NodeName: "test-node",
        Database: db,
        ConnectionString: connectionString,
        AlertCenterUrl: "http://127.0.0.1:9999",
        AlertCenterKey: "test-key",
        DataDirectory: Path.GetTempPath(),
        PublicUrl: null,
        Source: "clickhouse-app-log-error-monitor");

    [TestMethod]
    public async Task DiscoverTablesAsync_ReturnsTablesWhenDatabaseExists()
    {
        await using var ch = await FakeClickHouseServer.StartAsync(req =>
        {
            if (req.Sql.Contains("system.databases", StringComparison.OrdinalIgnoreCase))
            {
                return new ClickHouseTableResult
                {
                    Columns = [("n", "UInt64")],
                    Rows = [[1UL]]
                };
            }

            return new ClickHouseTableResult
            {
                Columns = [("name", "String")],
                Rows = [["AppALogs"], ["AppBLogs"]]
            };
        });

        var reader = new ClickHouseLogReader(CreateSettings(ch.ConnectionString));
        var tables = await reader.DiscoverTablesAsync(CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "AppALogs", "AppBLogs" }, tables);
    }

    [TestMethod]
    public async Task DiscoverTablesAsync_ThrowsWhenDatabaseMissing()
    {
        await using var ch = await FakeClickHouseServer.StartAsync(_ => new ClickHouseTableResult
        {
            Columns = [("n", "UInt64")],
            Rows = [[0UL]]
        });

        var reader = new ClickHouseLogReader(CreateSettings(ch.ConnectionString));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            reader.DiscoverTablesAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task DiscoverTablesAsync_ThrowsWhenDuplicateTablesReturned()
    {
        await using var ch = await FakeClickHouseServer.StartAsync(req =>
        {
            if (req.Sql.Contains("system.databases", StringComparison.OrdinalIgnoreCase))
            {
                return new ClickHouseTableResult
                {
                    Columns = [("n", "UInt64")],
                    Rows = [[1UL]]
                };
            }

            return new ClickHouseTableResult
            {
                Columns = [("name", "String")],
                Rows = [["DupLogs"], ["DupLogs"]]
            };
        });

        var reader = new ClickHouseLogReader(CreateSettings(ch.ConnectionString));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            reader.DiscoverTablesAsync(CancellationToken.None));
    }

    [TestMethod]
    [DataRow("Int32", "DateTime")]
    [DataRow("String", "DateTime64(6, 'UTC')")]
    [DataRow("Int32", "DateTime('UTC')")]
    public async Task VerifySchemaAsync_SucceedsForSupportedTypes(string logLevelType, string eventTimeType)
    {
        await using var ch = await FakeClickHouseServer.StartAsync(_ => new ClickHouseTableResult
        {
            Columns = [("name", "String"), ("type", "String")],
            Rows = [["EventTime", eventTimeType], ["LogLevel", logLevelType]]
        });

        var reader = new ClickHouseLogReader(CreateSettings(ch.ConnectionString));
        var actual = await reader.VerifySchemaAsync("AppLogs", CancellationToken.None);
        Assert.AreEqual(logLevelType, actual);
    }

    [TestMethod]
    [DataRow("UInt8", "DateTime")]
    [DataRow("Int32", "String")]
    public async Task VerifySchemaAsync_ThrowsForUnsupportedColumnTypes(string logLevelType, string eventTimeType)
    {
        await using var ch = await FakeClickHouseServer.StartAsync(_ => new ClickHouseTableResult
        {
            Columns = [("name", "String"), ("type", "String")],
            Rows = [["EventTime", eventTimeType], ["LogLevel", logLevelType]]
        });

        var reader = new ClickHouseLogReader(CreateSettings(ch.ConnectionString));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            reader.VerifySchemaAsync("AppLogs", CancellationToken.None));
    }

    [TestMethod]
    public async Task VerifySchemaAsync_ThrowsWhenColumnsMissing()
    {
        await using var ch = await FakeClickHouseServer.StartAsync(_ => new ClickHouseTableResult
        {
            Columns = [("name", "String"), ("type", "String")],
            Rows = [["EventTime", "DateTime"]]
        });

        var reader = new ClickHouseLogReader(CreateSettings(ch.ConnectionString));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            reader.VerifySchemaAsync("AppLogs", CancellationToken.None));
    }

    [TestMethod]
    [DataRow("Int32", "countIf(LogLevel = 4)")]
    [DataRow("String", "countIf(toInt32(LogLevel) = 4)")]
    public async Task CountErrorsAsync_ReturnsCountsAndUsesExpectedLevelExpr(string logLevelType, string expectedSqlFragment)
    {
        string? capturedCountSql = null;
        await using var ch = await FakeClickHouseServer.StartAsync(req =>
        {
            if (req.Sql.Contains("system.columns", StringComparison.OrdinalIgnoreCase))
            {
                return new ClickHouseTableResult
                {
                    Columns = [("name", "String"), ("type", "String")],
                    Rows = [["EventTime", "DateTime64(6, 'UTC')"], ["LogLevel", logLevelType]]
                };
            }

            capturedCountSql = req.Sql;
            return new ClickHouseTableResult
            {
                Columns = [("error", "UInt64"), ("critical", "UInt64"), ("total", "UInt64")],
                Rows = [[4UL, 2UL, 6UL]]
            };
        });

        var reader = new ClickHouseLogReader(CreateSettings(ch.ConnectionString));
        var end = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var counts = await reader.CountErrorsAsync("AppLogs", end.AddMinutes(-15), end, CancellationToken.None);

        Assert.AreEqual(4, counts.Error);
        Assert.AreEqual(2, counts.Critical);
        Assert.AreEqual(6, counts.Total);
        Assert.IsNotNull(capturedCountSql);
        Assert.IsTrue(capturedCountSql.Contains(expectedSqlFragment, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task CountErrorsAsync_ThrowsWhenNoRowReturned()
    {
        await using var ch = await FakeClickHouseServer.StartAsync(req =>
        {
            if (req.Sql.Contains("system.columns", StringComparison.OrdinalIgnoreCase))
            {
                return new ClickHouseTableResult
                {
                    Columns = [("name", "String"), ("type", "String")],
                    Rows = [["EventTime", "DateTime"], ["LogLevel", "Int32"]]
                };
            }

            return new ClickHouseTableResult
            {
                Columns = [("error", "UInt64"), ("critical", "UInt64"), ("total", "UInt64")],
                Rows = []
            };
        });

        var reader = new ClickHouseLogReader(CreateSettings(ch.ConnectionString));
        var end = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            reader.CountErrorsAsync("AppLogs", end.AddMinutes(-15), end, CancellationToken.None));
    }

    [TestMethod]
    public async Task CountErrorsAsync_ThrowsWhenCountsAreInconsistent()
    {
        await using var ch = await FakeClickHouseServer.StartAsync(req =>
        {
            if (req.Sql.Contains("system.columns", StringComparison.OrdinalIgnoreCase))
            {
                return new ClickHouseTableResult
                {
                    Columns = [("name", "String"), ("type", "String")],
                    Rows = [["EventTime", "DateTime"], ["LogLevel", "Int32"]]
                };
            }

            return new ClickHouseTableResult
            {
                Columns = [("error", "UInt64"), ("critical", "UInt64"), ("total", "UInt64")],
                Rows = [[2UL, 1UL, 5UL]]
            };
        });

        var reader = new ClickHouseLogReader(CreateSettings(ch.ConnectionString));
        var end = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            reader.CountErrorsAsync("AppLogs", end.AddMinutes(-15), end, CancellationToken.None));
    }

    [TestMethod]
    public async Task FetchSamplesAsync_ReturnsSamplesWithAllOptionalColumnsAndNullHandling()
    {
        var sampleTime1 = new DateTimeOffset(2026, 12, 1, 11, 55, 0, TimeSpan.Zero);
        var sampleTime2 = new DateTimeOffset(2026, 12, 1, 11, 50, 0, TimeSpan.Zero);
        string? capturedSampleSql = null;

        await using var ch = await FakeClickHouseServer.StartAsync(req =>
        {
            if (req.Sql.Contains("system.columns", StringComparison.OrdinalIgnoreCase))
            {
                return new ClickHouseTableResult
                {
                    Columns = [("name", "String")],
                    Rows = [["EventTime"], ["LogLevel"], ["Category"], ["Message"], ["Exception"]]
                };
            }

            capturedSampleSql = req.Sql;
            return new ClickHouseTableResult
            {
                Columns =
                [
                    ("EventTime", "DateTime64(6, 'UTC')"),
                    ("LogLevel", "Int32"),
                    ("Category", "Nullable(String)"),
                    ("Message", "Nullable(String)"),
                    ("Exception", "Nullable(String)")
                ],
                Rows =
                [
                    [sampleTime1, 4, "MyApp.Controller", "Unhandled error", "System.Exception: boom"],
                    [sampleTime2, 5, null, "Critical failure", null]
                ]
            };
        });

        var reader = new ClickHouseLogReader(CreateSettings(ch.ConnectionString));
        var end = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var samples = await reader.FetchSamplesAsync("AppLogs", end.AddMinutes(-15), end, CancellationToken.None);

        Assert.AreEqual(2, samples.Count);
        Assert.AreEqual(4, samples[0].LogLevel);
        Assert.AreEqual("MyApp.Controller", samples[0].Category);
        Assert.AreEqual("Unhandled error", samples[0].Message);
        Assert.AreEqual("System.Exception: boom", samples[0].Exception);

        Assert.AreEqual(5, samples[1].LogLevel);
        Assert.IsNull(samples[1].Category);
        Assert.AreEqual("Critical failure", samples[1].Message);
        Assert.IsNull(samples[1].Exception);

        Assert.IsNotNull(capturedSampleSql);
        Assert.IsTrue(capturedSampleSql.Contains("`Category`", StringComparison.Ordinal));
        Assert.IsTrue(capturedSampleSql.Contains("`Message`", StringComparison.Ordinal));
        Assert.IsTrue(capturedSampleSql.Contains("`Exception`", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task FetchSamplesAsync_OmitsAbsentOptionalColumns()
    {
        string? capturedSampleSql = null;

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

            capturedSampleSql = req.Sql;
            return new ClickHouseTableResult
            {
                Columns =
                [
                    ("EventTime", "DateTime"),
                    ("LogLevel", "Int32"),
                    ("Message", "String")
                ],
                Rows =
                [
                    [new DateTimeOffset(2026, 12, 1, 11, 59, 0, TimeSpan.Zero), 4, "Only message"]
                ]
            };
        });

        var reader = new ClickHouseLogReader(CreateSettings(ch.ConnectionString));
        var end = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var samples = await reader.FetchSamplesAsync("AppLogs", end.AddMinutes(-15), end, CancellationToken.None);

        Assert.AreEqual(1, samples.Count);
        Assert.IsNull(samples[0].Category);
        Assert.AreEqual("Only message", samples[0].Message);
        Assert.IsNull(samples[0].Exception);
        Assert.IsNotNull(capturedSampleSql);
        Assert.IsFalse(capturedSampleSql.Contains("`Category`", StringComparison.Ordinal));
        Assert.IsFalse(capturedSampleSql.Contains("`Exception`", StringComparison.Ordinal));
    }
}
