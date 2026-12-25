using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aiursoft.DotNetWatchDog.Tests.TestHelpers;

internal sealed record FakeClickHouseRequest(string Sql, IReadOnlyDictionary<string, string> QueryParams);

internal sealed class ClickHouseTableResult
{
    public required (string Name, string Type)[] Columns { get; init; }
    public required object?[][] Rows { get; init; }
    public int StatusCode { get; init; } = StatusCodes.Status200OK;
    public string? ErrorBody { get; init; }

    public byte[] ToRowBinaryWithNamesAndTypes()
    {
        using var ms = new MemoryStream();
        WriteVarUInt(ms, (ulong)Columns.Length);
        foreach (var (name, _) in Columns)
        {
            WriteString(ms, name);
        }
        foreach (var (_, type) in Columns)
        {
            WriteString(ms, type);
        }

        foreach (var row in Rows)
        {
            for (var i = 0; i < Columns.Length; i++)
            {
                WriteValue(ms, Columns[i].Type, row[i]);
            }
        }

        return ms.ToArray();
    }

    private static void WriteValue(Stream ms, string type, object? value)
    {
        if (type.StartsWith("Nullable(", StringComparison.Ordinal) && type.EndsWith(')'))
        {
            if (value == null)
            {
                ms.WriteByte(1);
                return;
            }
            ms.WriteByte(0);
            WriteValue(ms, type["Nullable(".Length..^1], value);
            return;
        }

        switch (type)
        {
            case "String":
                WriteString(ms, Convert.ToString(value) ?? string.Empty);
                break;
            case "Int32":
            {
                Span<byte> buf = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(buf, Convert.ToInt32(value));
                ms.Write(buf);
                break;
            }
            case "UInt64":
            {
                Span<byte> buf = stackalloc byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(buf, Convert.ToUInt64(value));
                ms.Write(buf);
                break;
            }
            case "DateTime":
            {
                var dto = value switch
                {
                    DateTimeOffset d => d.ToUniversalTime(),
                    DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
                    _ => throw new NotSupportedException($"Unsupported DateTime value: {value}")
                };
                Span<byte> buf = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)dto.ToUnixTimeSeconds());
                ms.Write(buf);
                break;
            }
            default:
                if (type.StartsWith("DateTime64(6", StringComparison.Ordinal))
                {
                    var dto = value switch
                    {
                        DateTimeOffset d => d.ToUniversalTime(),
                        DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
                        _ => throw new NotSupportedException($"Unsupported DateTime64 value: {value}")
                    };
                    var epochTicks = dto.UtcTicks - DateTime.UnixEpoch.Ticks;
                    var microseconds = epochTicks / 10;
                    Span<byte> buf = stackalloc byte[8];
                    BinaryPrimitives.WriteInt64LittleEndian(buf, microseconds);
                    ms.Write(buf);
                    break;
                }
                throw new NotSupportedException($"Unsupported ClickHouse column type: {type}");
        }
    }

    private static void WriteVarUInt(Stream ms, ulong value)
    {
        while (value >= 0x80)
        {
            ms.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        ms.WriteByte((byte)value);
    }

    private static void WriteString(Stream ms, string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        WriteVarUInt(ms, (ulong)bytes.Length);
        ms.Write(bytes);
    }
}

internal sealed class FakeClickHouseServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    public Uri BaseUri { get; }
    public string ConnectionString => $"Host={BaseUri.Host};Port={BaseUri.Port};Database=AspNetCoreLogs;Username=default;Password=";
    public List<FakeClickHouseRequest> Requests { get; }

    private FakeClickHouseServer(WebApplication app, Uri baseUri, List<FakeClickHouseRequest> requests)
    {
        _app = app;
        BaseUri = baseUri;
        Requests = requests;
    }

    public static async Task<FakeClickHouseServer> StartAsync(Func<FakeClickHouseRequest, ClickHouseTableResult> handler)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var requests = new List<FakeClickHouseRequest>();

        app.Map("/{**catchAll}", async ctx =>
        {
            Stream bodyStream = ctx.Request.Body;
            if (ctx.Request.Headers.ContentEncoding.ToString().Contains("gzip", StringComparison.OrdinalIgnoreCase))
            {
                bodyStream = new GZipStream(bodyStream, CompressionMode.Decompress);
            }
            using var reader = new StreamReader(bodyStream, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            var sql = string.IsNullOrWhiteSpace(body)
                ? ctx.Request.Query["query"].ToString()
                : body;

            var queryParams = ctx.Request.Query.ToDictionary(
                kv => kv.Key,
                kv => kv.Value.ToString(),
                StringComparer.Ordinal);

            var req = new FakeClickHouseRequest(sql, queryParams);
            lock (requests)
            {
                requests.Add(req);
            }

            if (sql.Contains("version()", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                ctx.Response.Headers["X-ClickHouse-Timezone"] = "UTC";
                ctx.Response.ContentType = "text/tab-separated-values; charset=UTF-8";
                var text = sql.Contains("timezone()", StringComparison.OrdinalIgnoreCase)
                    ? "24.8.1.1\tUTC\n"
                    : "24.8.1.1\n";
                await ctx.Response.WriteAsync(text);
                return;
            }

            var result = handler(req);

            if (result.StatusCode != StatusCodes.Status200OK)
            {
                ctx.Response.StatusCode = result.StatusCode;
                await ctx.Response.WriteAsync(result.ErrorBody ?? "ClickHouse error");
                return;
            }

            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.Headers["X-ClickHouse-Format"] = "RowBinaryWithNamesAndTypes";
            ctx.Response.Headers["X-ClickHouse-Timezone"] = "UTC";
            ctx.Response.ContentType = "application/octet-stream";
            var payload = result.ToRowBinaryWithNamesAndTypes();
            await ctx.Response.Body.WriteAsync(payload);
        });

        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var server = new FakeClickHouseServer(app, new Uri(address), requests);
        return server;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
