using System.Diagnostics;
using Audit;

var builder = WebApplication.CreateBuilder(args);

// One JSON object per log line on stdout. IncludeScopes adds the request id to every line.
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(o => o.IncludeScopes = true);

// Our own request line replaces the framework's several lines per request.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

builder.Services.AddSingleton<Metrics>();
builder.Services.AddSingleton<IEventStore, InMemoryEventStore>();

var app = builder.Build();
var metrics = app.Services.GetRequiredService<Metrics>();
var store = app.Services.GetRequiredService<IEventStore>();
var log = app.Logger;

// Paths we serve. Anything else is counted as "other", so a scanner cannot create endless labels.
var knownPaths = new HashSet<string> { "/healthz", "/readyz", "/metrics", "/v1/events" };

// Request id, request log line and request counter, for every request.
app.Use(async (ctx, next) =>
{
    var requestId = ctx.Request.Headers["X-Request-Id"].FirstOrDefault();
    if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 64)
        requestId = Guid.NewGuid().ToString();
    ctx.Response.Headers["X-Request-Id"] = requestId;

    var path = ctx.Request.Path.Value ?? "";
    var label = knownPaths.Contains(path) ? path : "other";
    var timer = Stopwatch.StartNew();

    using (log.BeginScope(new Dictionary<string, object> { ["requestId"] = requestId }))
    {
        await next();
        // Only the path is logged: never the body or the query, so no names or reasons reach the logs.
        log.LogInformation("{method} {path} {status} {durationMs}ms",
            ctx.Request.Method, label, ctx.Response.StatusCode, timer.ElapsedMilliseconds);
    }
    metrics.CountRequest(ctx.Request.Method, label, ctx.Response.StatusCode);
});

// Liveness: the process answers. Readiness: same, because this service calls nothing else.
app.MapGet("/healthz", () => Results.Text("ok"));
app.MapGet("/readyz", () => Results.Text("ok"));
app.MapGet("/metrics", () => Results.Text(metrics.Render(), "text/plain; version=0.0.4"));

// Record one event. 201 when stored, 200 when this eventId was already stored (a retry).
app.MapPost("/v1/events", (AuditEvent? e) =>
{
    var error = Validation.Validate(e);
    if (error is not null)
        return Results.BadRequest(new { error });

    if (!store.Add(e!))
        return Results.Ok(e);

    metrics.CountEvent(e!.Action);
    return Results.Created($"/v1/events?applicationId={e.ApplicationId}", e);
});

// The trail of one application, so it can be checked.
app.MapGet("/v1/events", (string? applicationId) =>
{
    if (!Guid.TryParse(applicationId, out var id) || id == Guid.Empty)
        return Results.BadRequest(new { error = "applicationId query parameter must be a uuid" });

    return Results.Ok(store.ForApplication(id));
});

app.Run();
