using System.Collections.Concurrent;
using System.Globalization;
using Aiursoft.AlertCenter.SDK.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DotNetWatchDog.Tests.TestHelpers;

internal sealed class FakeAlertCenterServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    public string BaseUrl { get; private set; } = string.Empty;
    public ConcurrentDictionary<Guid, IncidentDetails> Incidents { get; } = new();
    public ConcurrentBag<string> QueriedSources { get; } = [];
    public ConcurrentBag<CreateIncidentRequest> CreatedRequests { get; } = [];
    public ConcurrentBag<(Guid Id, MitigateIncidentRequest Request)> MitigatedRequests { get; } = [];
    public ConcurrentBag<(Guid Id, ChangeIncidentSeverityRequest Request)> SeverityRequests { get; } = [];

    public Func<HttpRequest, IResult>? OnQuery { get; set; }
    public Func<CreateIncidentRequest, IResult>? OnCreate { get; set; }
    public Func<Guid, IResult>? OnGet { get; set; }
    public Func<Guid, MitigateIncidentRequest, IResult>? OnMitigate { get; set; }
    public Func<Guid, ChangeIncidentSeverityRequest, IResult>? OnSeverity { get; set; }

    private FakeAlertCenterServer(WebApplication app)
    {
        _app = app;
    }

    public static async Task<FakeAlertCenterServer> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var server = new FakeAlertCenterServer(app);

        app.MapGet("/api/v1/incidents", (HttpRequest req) =>
        {
            var source = req.Query["metadataValue"].ToString();
            server.QueriedSources.Add(source);
            if (server.OnQuery != null)
            {
                return server.OnQuery(req);
            }

            var page = int.TryParse(req.Query["page"], CultureInfo.InvariantCulture, out var p) ? p : 1;
            var items = server.Incidents.Values
                .Where(x => string.IsNullOrEmpty(source) || x.Metadata.Value<string>("source") == source)
                .ToList();

            return Results.Text(JsonConvert.SerializeObject(new
            {
                Code = 2,
                Message = "Incidents retrieved.",
                Page = page,
                PageSize = 100,
                TotalCount = items.Count,
                Items = page == 1 ? items : []
            }), "application/json");
        });

        app.MapPost("/api/v1/incidents", async (HttpRequest req) =>
        {
            using var reader = new StreamReader(req.Body);
            var body = await reader.ReadToEndAsync();
            var createReq = JsonConvert.DeserializeObject<CreateIncidentRequest>(body)!;
            server.CreatedRequests.Add(createReq);

            if (server.OnCreate != null)
            {
                return server.OnCreate(createReq);
            }

            var incidentId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var details = new IncidentDetails
            {
                IncidentId = incidentId,
                ReportId = createReq.ReportId,
                Title = createReq.Title,
                Content = createReq.Content,
                Level = createReq.Level,
                Context = createReq.Context,
                Metadata = createReq.Metadata ?? new JObject(),
                OccurredAtUtc = createReq.OccurredAtUtc == default ? now : createReq.OccurredAtUtc,
                ReceivedAtUtc = now,
                Status = "new",
                Version = Guid.NewGuid()
            };
            server.Incidents[incidentId] = details;

            return Results.Text(JsonConvert.SerializeObject(new
            {
                Code = 2,
                Message = "Received",
                IncidentId = incidentId,
                createReq.ReportId,
                ReceivedAtUtc = now,
                Duplicate = false
            }), "application/json");
        });

        app.MapGet("/api/v1/incidents/{id:guid}", (Guid id) =>
        {
            if (server.OnGet != null)
            {
                return server.OnGet(id);
            }

            if (!server.Incidents.TryGetValue(id, out var incident))
            {
                return Results.StatusCode(StatusCodes.Status404NotFound);
            }

            return Results.Text(JsonConvert.SerializeObject(new
            {
                Code = 2,
                Message = "Found",
                Incident = incident
            }), "application/json");
        });

        app.MapPost("/api/v1/incidents/{id:guid}/mitigate", async (Guid id, HttpRequest req) =>
        {
            using var reader = new StreamReader(req.Body);
            var body = await reader.ReadToEndAsync();
            var mitigateReq = JsonConvert.DeserializeObject<MitigateIncidentRequest>(body)!;
            server.MitigatedRequests.Add((id, mitigateReq));

            if (server.OnMitigate != null)
            {
                return server.OnMitigate(id, mitigateReq);
            }

            var newVersion = Guid.NewGuid();
            if (server.Incidents.TryGetValue(id, out var existing))
            {
                existing.Status = "mitigated";
                existing.Version = newVersion;
            }

            return Results.Text(JsonConvert.SerializeObject(new
            {
                Code = 2,
                Message = "Mitigated",
                IncidentId = id,
                Status = "mitigated",
                Version = newVersion
            }), "application/json");
        });

        app.MapPost("/api/v1/incidents/{id:guid}/severity", async (Guid id, HttpRequest req) =>
        {
            using var reader = new StreamReader(req.Body);
            var body = await reader.ReadToEndAsync();
            var sevReq = JsonConvert.DeserializeObject<ChangeIncidentSeverityRequest>(body)!;
            server.SeverityRequests.Add((id, sevReq));

            if (server.OnSeverity != null)
            {
                return server.OnSeverity(id, sevReq);
            }

            var newVersion = Guid.NewGuid();
            if (server.Incidents.TryGetValue(id, out var existing))
            {
                existing.Level = sevReq.Level;
                existing.Version = newVersion;
            }

            return Results.Text(JsonConvert.SerializeObject(new
            {
                Code = 2,
                Message = "Severity changed",
                IncidentId = id,
                sevReq.Level,
                Version = newVersion
            }), "application/json");
        });

        await app.StartAsync();
        server.BaseUrl = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return server;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
