using System.Diagnostics;
using Audit;

var builder = WebApplication.CreateBuilder(args);

// One JSON object per log line on stdout. IncludeScopes adds the request id to every line.
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(o => o.IncludeScopes = true);

// Our own request line replaces the framework's several lines per request.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

builder.Services.AddSingleton<Metrics>();
// DATABASE_HOST set: PostgreSQL. Not set: events stay in memory (lost on restart).
var database = DatabaseSettings.FromEnvironment();
if (database is null)
    builder.Services.AddSingleton<IEventStore, InMemoryEventStore>();
else
    builder.Services.AddSingleton<IEventStore>(PostgresEventStore.Create(database));
builder.Services.AddHostedService<StoreStarter>();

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

// Liveness: the process answers. It never looks at the database: restarting the pod would not fix a database problem.
// Readiness: the store works (with PostgreSQL: the table exists and the database answers). It does not look at other services.
app.MapGet("/healthz", () => Results.Text("ok"));
app.MapGet("/readyz", async (CancellationToken ct) =>
    await store.IsReadyAsync(ct)
        ? Results.Text("ok")
        : Results.Text("database not ready", statusCode: StatusCodes.Status503ServiceUnavailable));
app.MapGet("/metrics", () => Results.Text(metrics.Render(), "text/plain; version=0.0.4"));

// Record one event. 201 when stored, 200 when this eventId was already stored (a retry).
app.MapPost("/v1/events", async (AuditEvent? e, CancellationToken ct) =>
{
    var error = Validation.Validate(e);
    if (error is not null)
        return Results.BadRequest(new { error });

    try
    {
        if (!await store.AddAsync(e!, ct))
            return Results.Ok(e);
    }
    catch (Exception ex) when (IsDatabaseProblem(ex, ct))
    {
        return DatabaseUnavailable(ex);
    }

    metrics.CountEvent(e!.Action);
    return Results.Created($"/v1/events?applicationId={e.ApplicationId}", e);
});

// The trail of one application, so it can be checked.
app.MapGet("/v1/events", async (string? applicationId, CancellationToken ct) =>
{
    if (!Guid.TryParse(applicationId, out var id) || id == Guid.Empty)
        return Results.BadRequest(new { error = "applicationId query parameter must be a uuid" });

    try
    {
        return Results.Ok(await store.ForApplicationAsync(id, ct));
    }
    catch (Exception ex) when (IsDatabaseProblem(ex, ct))
    {
        return DatabaseUnavailable(ex);
    }
});

app.Run();

// A database that cannot be reached (or has no table yet) is 503, so the caller retries; the eventId makes the retry safe.
// A caller that went away (cancelled request) is not a database problem.
static bool IsDatabaseProblem(Exception ex, CancellationToken ct) =>
    !ct.IsCancellationRequested && ex is Npgsql.NpgsqlException or TimeoutException or IOException;

IResult DatabaseUnavailable(Exception ex)
{
    log.LogWarning("database error: {error}", ex.GetType().Name); // type only: nothing from the request
    return Results.Json(new { error = "database unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
}
