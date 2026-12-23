using Audit;
using Npgsql;
using Xunit;

namespace Audit.Tests;

// These run against a real PostgreSQL. They are skipped (not failed) when DATABASE_HOST and
// DATABASE_PASSWORD are not set, so "dotnet test" works on a machine without a database.
// Local run and CI: see "Run locally" in the README. The database user must be allowed to create
// the schema "audit"; the tests create it, as the platform does before the service starts.
public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DATABASE_HOST")) ||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DATABASE_PASSWORD")))
            Skip = "DATABASE_HOST and DATABASE_PASSWORD are not set";
    }
}

// Runs only when the server uses TLS and DATABASE_CA_FILE points at its CA.
public sealed class PostgresTlsFactAttribute : FactAttribute
{
    public PostgresTlsFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DATABASE_HOST")) ||
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DATABASE_CA_FILE")))
            Skip = "DATABASE_HOST and DATABASE_CA_FILE are not set";
    }
}

public class PostgresEventStoreTests
{
    private static DatabaseSettings Settings() => DatabaseSettings.FromEnvironment()!;

    private static AuditEvent Event(Guid app, string action = "approved", string who = "reviewer-1", string? reason = "income verified") =>
        new(Guid.NewGuid(), who, action, app, DateTimeOffset.Parse("2026-01-01T10:00:00Z"), reason);

    // A store with its table ready. Every test uses its own application id, so tests do not disturb each other.
    private static async Task<PostgresEventStore> ReadyStore(DatabaseSettings? settings = null)
    {
        settings ??= Settings();
        await using (var admin = AdminConnection(settings))
        {
            await admin.OpenAsync();
            await using var cmd = new NpgsqlCommand("CREATE SCHEMA IF NOT EXISTS audit", admin);
            await cmd.ExecuteNonQueryAsync();
        }
        var store = PostgresEventStore.Create(settings);
        await store.InitializeAsync(default);
        return store;
    }

    // Same sign-in as the store, but a plain connection, for the schema setup and clean-up in these tests.
    private static NpgsqlConnection AdminConnection(DatabaseSettings s) => new(new NpgsqlConnectionStringBuilder
    {
        Host = s.Host, Port = s.Port, Database = s.Database, Username = s.User, Password = s.Password,
        SslMode = s.CaFile is null ? SslMode.Disable : SslMode.VerifyFull, RootCertificate = s.CaFile,
    }.ConnectionString);

    [PostgresFact]
    public async Task SameEventIdTwice_IsStoredOnce()
    {
        await using var store = await ReadyStore();
        var app = Guid.NewGuid();
        var e = Event(app);
        Assert.True(await store.AddAsync(e, default));
        Assert.False(await store.AddAsync(e, default));
        Assert.Single(await store.ForApplicationAsync(app, default));
    }

    [PostgresFact]
    public async Task SameEventIdAtTheSameTime_IsStoredOnce()
    {
        await using var store = await ReadyStore();
        var app = Guid.NewGuid();
        var e = Event(app);
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => store.AddAsync(e, default)));
        Assert.Equal(1, results.Count(added => added));
        Assert.Single(await store.ForApplicationAsync(app, default));
    }

    [PostgresFact]
    public async Task ForApplication_ReturnsOnlyThatApplication_InStoredOrder()
    {
        await using var store = await ReadyStore();
        var app1 = Guid.NewGuid();
        var first = Event(app1, "submitted");
        var second = Event(app1, "approved");
        await store.AddAsync(first, default);
        await store.AddAsync(Event(Guid.NewGuid(), "rejected"), default);
        await store.AddAsync(second, default);

        Assert.Equal(new[] { first, second }, await store.ForApplicationAsync(app1, default));
    }

    [PostgresFact]
    public async Task AllFields_ComeBackAsStored_AndNullReasonStaysNull()
    {
        await using var store = await ReadyStore();
        var app = Guid.NewGuid();
        // +02:00 on the way in: it is the same moment, stored as UTC.
        var withReason = new AuditEvent(Guid.NewGuid(), "reviewer-7", "scored", app,
            DateTimeOffset.Parse("2026-03-04T12:30:45+02:00"), "score 712");
        var noReason = Event(app, "submitted", reason: null);
        await store.AddAsync(withReason, default);
        await store.AddAsync(noReason, default);

        var stored = await store.ForApplicationAsync(app, default);
        Assert.Equal(withReason.At.UtcDateTime, stored[0].At.UtcDateTime);
        Assert.Equal(withReason with { At = stored[0].At }, stored[0]);
        Assert.Null(stored[1].Reason);
    }

    [PostgresFact]
    public async Task QuotesInValues_AreStoredAsText_NotRunAsSql()
    {
        await using var store = await ReadyStore();
        var app = Guid.NewGuid();
        var nasty = "x'); DROP TABLE audit.audit_events; --";
        await store.AddAsync(Event(app, who: nasty, reason: nasty), default);

        var stored = await store.ForApplicationAsync(app, default);
        Assert.Equal(nasty, Assert.Single(stored).Who);
        Assert.True(await store.IsReadyAsync(default)); // the table is still there
    }

    [PostgresFact]
    public async Task SeveralPodsStartingTogether_AllSucceed()
    {
        // Eight separate stores (own connections), as eight pods would be, all create the table at once.
        // The table is dropped first so that they really race to create it.
        await using (var first = await ReadyStore())
        await using (var drop = AdminConnection(Settings()))
        {
            await drop.OpenAsync();
            await using var cmd = new NpgsqlCommand("DROP TABLE IF EXISTS audit.audit_events", drop);
            await cmd.ExecuteNonQueryAsync();
        }
        var stores = Enumerable.Range(0, 8).Select(_ => PostgresEventStore.Create(Settings())).ToList();
        try
        {
            await Task.WhenAll(stores.Select(s => s.InitializeAsync(default)));
            foreach (var s in stores) Assert.True(await s.IsReadyAsync(default));
        }
        finally
        {
            foreach (var s in stores) await s.DisposeAsync();
        }
    }

    [PostgresFact]
    public async Task NotReadyBeforeInitialize_ReadyAfter()
    {
        await using var store = PostgresEventStore.Create(Settings());
        Assert.False(await store.IsReadyAsync(default));
        await using (await ReadyStore()) { }
        await store.InitializeAsync(default);
        Assert.True(await store.IsReadyAsync(default));
    }

    [PostgresFact]
    public async Task DatabaseThatCannotBeReached_IsNotReady_AndDoesNotThrow()
    {
        // Port 1: nothing listens there. Initialize fails, readiness stays false.
        await using var store = PostgresEventStore.Create(Settings() with { Port = 1 });
        await Assert.ThrowsAnyAsync<NpgsqlException>(() => store.InitializeAsync(default));
        Assert.False(await store.IsReadyAsync(default));
    }

    [PostgresTlsFact]
    public async Task Tls_WithTheRightCa_Works_ButNotWithAnotherHostName()
    {
        await using var good = await ReadyStore();
        Assert.True(await good.IsReadyAsync(default));

        // Same server, reached by an address that is not in its certificate: full verification must refuse.
        await using var wrongName = PostgresEventStore.Create(Settings() with { Host = "127.0.0.1" });
        var ex = await Assert.ThrowsAnyAsync<NpgsqlException>(() => wrongName.InitializeAsync(default));
        Assert.IsType<System.Security.Authentication.AuthenticationException>(ex.InnerException); // the certificate was refused
    }
}
