using Amazon;
using Amazon.RDS.Util;
using Npgsql;

namespace Audit;

// Stores events in the audit_events table of the schema "audit" (the schema is created and owned
// by the database user "audit"; this class only creates the table inside it).
// All SQL values go in as parameters. Only the table name, a constant, is written into the text.
public sealed class PostgresEventStore : IEventStore, IAsyncDisposable
{
    private readonly NpgsqlDataSource _db;
    private volatile bool _initialized;

    public PostgresEventStore(NpgsqlDataSource db) => _db = db;

    public static PostgresEventStore Create(DatabaseSettings s)
    {
        var connection = new NpgsqlConnectionStringBuilder
        {
            Host = s.Host,
            Port = s.Port,
            Database = s.Database,
            Username = s.User,
            ApplicationName = "audit",
            GssEncryptionMode = GssEncryptionMode.Disable, // not used; stops a harmless "libgssapi not found" message in the minimal image
            // A small pool: the database is a db.t4g.micro shared by two services with several pods each.
            MaxPoolSize = 5,
            MinPoolSize = 0,
            Timeout = 5,         // seconds to open a connection
            CommandTimeout = 10, // seconds for one statement
        };

        if (s.CaFile is not null)
        {
            // Full verification: the certificate must chain to this CA file AND match the host name.
            connection.SslMode = SslMode.VerifyFull;
            connection.RootCertificate = s.CaFile;
        }
        else
        {
            connection.SslMode = SslMode.Disable; // only reachable with a password (see DatabaseSettings)
        }

        if (s.Password is not null) connection.Password = s.Password; // local run or CI only

        var builder = new NpgsqlDataSourceBuilder(connection.ConnectionString);

        if (s.Password is null)
        {
            // Npgsql calls this every time it opens a NEW physical connection, so each one gets a fresh
            // token (valid 15 minutes). Making the token is a local signature: no call to AWS, and the SDK
            // finds its credentials itself (EKS Pod Identity in the cluster). The token is never logged.
            var region = RegionEndpoint.GetBySystemName(s.Region!);
            builder.UsePasswordProvider(
                passwordProvider: _ => throw new NotSupportedException("only OpenAsync is used"),
                passwordProviderAsync: (_, _) =>
                    new ValueTask<string>(RDSAuthTokenGenerator.GenerateAuthToken(region, s.Host, s.Port, s.User)));
        }

        return new PostgresEventStore(builder.Build());
    }

    public async Task InitializeAsync(CancellationToken ct)
    {
        await using var conn = await _db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Several pods may start together. The advisory lock makes them take turns, so two
        // CREATE TABLE statements never run at the same time. It is released when the transaction ends.
        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext('audit.audit_events'))", conn, tx))
            await lockCmd.ExecuteNonQueryAsync(ct);

        // event_id is unique: that is what stops a retried event from being stored twice.
        // id only keeps the order in which events were stored.
        await using (var create = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS audit.audit_events (
                id             bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                event_id       uuid        NOT NULL UNIQUE,
                who            text        NOT NULL,
                action         text        NOT NULL,
                application_id uuid        NOT NULL,
                at             timestamptz NOT NULL,
                reason         text
            );
            CREATE INDEX IF NOT EXISTS audit_events_application_id_idx
                ON audit.audit_events (application_id, id);
            """, conn, tx))
            await create.ExecuteNonQueryAsync(ct);

        await tx.CommitAsync(ct);
        _initialized = true;
    }

    // Ready = the table was created and the database answers right now. Never throws.
    public async Task<bool> IsReadyAsync(CancellationToken ct)
    {
        if (!_initialized) return false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await using var cmd = _db.CreateCommand("SELECT 1");
            await cmd.ExecuteScalarAsync(timeout.Token);
            return true;
        }
        catch (Exception) // NpgsqlException, timeout, cancelled: all mean "not ready"
        {
            return false;
        }
    }

    public async Task<bool> AddAsync(AuditEvent e, CancellationToken ct)
    {
        // ON CONFLICT DO NOTHING: a repeated event_id changes nothing and reports 0 rows.
        await using var cmd = _db.CreateCommand("""
            INSERT INTO audit.audit_events (event_id, who, action, application_id, at, reason)
            VALUES ($1, $2, $3, $4, $5, $6)
            ON CONFLICT (event_id) DO NOTHING
            """);
        cmd.Parameters.AddWithValue(e.EventId);
        cmd.Parameters.AddWithValue(e.Who);
        cmd.Parameters.AddWithValue(e.Action);
        cmd.Parameters.AddWithValue(e.ApplicationId);
        cmd.Parameters.AddWithValue(e.At.ToUniversalTime()); // timestamptz takes UTC only
        cmd.Parameters.AddWithValue(e.Reason ?? (object)DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    public async Task<IReadOnlyList<AuditEvent>> ForApplicationAsync(Guid applicationId, CancellationToken ct)
    {
        await using var cmd = _db.CreateCommand("""
            SELECT event_id, who, action, application_id, at, reason
            FROM audit.audit_events
            WHERE application_id = $1
            ORDER BY id
            """);
        cmd.Parameters.AddWithValue(applicationId);

        var events = new List<AuditEvent>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            events.Add(new AuditEvent(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetGuid(3),
                reader.GetFieldValue<DateTimeOffset>(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        }
        return events;
    }

    public ValueTask DisposeAsync() => _db.DisposeAsync();
}
