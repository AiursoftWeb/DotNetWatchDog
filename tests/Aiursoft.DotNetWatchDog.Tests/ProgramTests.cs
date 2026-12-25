using Aiursoft.DotNetWatchDog.Tests.TestHelpers;
using Microsoft.AspNetCore.Http;

namespace Aiursoft.DotNetWatchDog.Tests;

[TestClass]
public class ProgramTests
{
    private string _tempDir = null!;

    [TestInitialize]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "watchdog_program_test_" + Guid.NewGuid());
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

    private static IDisposable WithEnv(Dictionary<string, string?> vars)
    {
        var previous = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, value) in vars)
        {
            previous[key] = Environment.GetEnvironmentVariable(key);
            Environment.SetEnvironmentVariable(key, value);
        }
        return new EnvScope(previous);
    }

    private sealed class EnvScope(Dictionary<string, string?> previous) : IDisposable
    {
        public void Dispose()
        {
            foreach (var (key, value) in previous)
            {
                Environment.SetEnvironmentVariable(key, value);
            }
        }
    }

    [TestMethod]
    public async Task Main_Healthcheck_Returns1WhenHealthyFileMissing()
    {
        using var _ = WithEnv(new Dictionary<string, string?> { ["STATE_DIR"] = _tempDir });
        var exitCode = await Program.Main(["--healthcheck"]);
        Assert.AreEqual(1, exitCode);
    }

    [TestMethod]
    public async Task Main_Healthcheck_Returns0WhenHealthyFileIsFresh()
    {
        var healthyFile = Path.Combine(_tempDir, "healthy");
        await File.WriteAllTextAsync(healthyFile, DateTimeOffset.UtcNow.ToString("O"));

        using var _ = WithEnv(new Dictionary<string, string?> { ["STATE_DIR"] = _tempDir });
        var exitCode = await Program.Main(["--healthcheck"]);
        Assert.AreEqual(0, exitCode);
    }

    [TestMethod]
    public async Task Main_Healthcheck_Returns1WhenHealthyFileIsStaleOrInFuture()
    {
        var healthyFile = Path.Combine(_tempDir, "healthy");
        await File.WriteAllTextAsync(healthyFile, "old");
        File.SetLastWriteTimeUtc(healthyFile, DateTime.UtcNow.AddMinutes(-20));

        using var _ = WithEnv(new Dictionary<string, string?> { ["STATE_DIR"] = _tempDir });
        Assert.AreEqual(1, await Program.Main(["--healthcheck"]));

        File.SetLastWriteTimeUtc(healthyFile, DateTime.UtcNow.AddMinutes(5));
        Assert.AreEqual(1, await Program.Main(["--healthcheck"]));
    }

    [TestMethod]
    public async Task Main_Once_Returns0AndWritesHealthyFileOnCleanScan()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        await using var ch = await FakeClickHouseServer.StartAsync(req =>
        {
            if (req.Sql.Contains("system.databases", StringComparison.OrdinalIgnoreCase))
            {
                return new ClickHouseTableResult { Columns = [("n", "UInt64")], Rows = [[1UL]] };
            }
            if (req.Sql.Contains("system.tables", StringComparison.OrdinalIgnoreCase))
            {
                return new ClickHouseTableResult { Columns = [("name", "String")], Rows = [["AppLogs"]] };
            }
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
                Rows = [[0UL, 0UL, 0UL]]
            };
        });

        using var _ = WithEnv(new Dictionary<string, string?>
        {
            ["STATE_DIR"] = _tempDir,
            ["NODE_NAME"] = "prog-node",
            ["CLICKHOUSE_DATABASE"] = "AspNetCoreLogs",
            ["CLICKHOUSE_CONNECTION_STRING"] = ch.ConnectionString,
            ["ALERTCENTER_URL"] = ac.BaseUrl,
            ["ALERTCENTER_API_KEY"] = "prog-key"
        });

        var exitCode = await Program.Main(["--once"]);

        Assert.AreEqual(0, exitCode);
        Assert.IsTrue(File.Exists(Path.Combine(_tempDir, "healthy")));
    }

    [TestMethod]
    public async Task Main_Once_Returns1AndDoesNotWriteHealthyFileWhenTableFails()
    {
        await using var ac = await FakeAlertCenterServer.StartAsync();
        await using var ch = await FakeClickHouseServer.StartAsync(req =>
        {
            if (req.Sql.Contains("system.databases", StringComparison.OrdinalIgnoreCase))
            {
                return new ClickHouseTableResult { Columns = [("n", "UInt64")], Rows = [[1UL]] };
            }
            if (req.Sql.Contains("system.tables", StringComparison.OrdinalIgnoreCase))
            {
                return new ClickHouseTableResult { Columns = [("name", "String")], Rows = [["BrokenLogs"]] };
            }
            return new ClickHouseTableResult
            {
                Columns = [],
                Rows = [],
                StatusCode = StatusCodes.Status500InternalServerError,
                ErrorBody = "Query failed"
            };
        });

        using var _ = WithEnv(new Dictionary<string, string?>
        {
            ["STATE_DIR"] = _tempDir,
            ["NODE_NAME"] = "prog-node",
            ["CLICKHOUSE_DATABASE"] = "AspNetCoreLogs",
            ["CLICKHOUSE_CONNECTION_STRING"] = ch.ConnectionString,
            ["ALERTCENTER_URL"] = ac.BaseUrl,
            ["ALERTCENTER_API_KEY"] = "prog-key"
        });

        var exitCode = await Program.Main(["--once"]);

        Assert.AreEqual(1, exitCode);
        Assert.IsFalse(File.Exists(Path.Combine(_tempDir, "healthy")));
    }
}
