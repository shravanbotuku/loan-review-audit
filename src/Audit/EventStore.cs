namespace Audit;

// The store only knows how to add and read. There is no update and no delete: the trail is append-only.
// Two implementations: InMemoryEventStore (default) and PostgresEventStore (when DATABASE_HOST is set).
public interface IEventStore
{
    // Creates what the store needs (the table, for PostgreSQL). Safe to call again and from several pods at once.
    Task InitializeAsync(CancellationToken ct);

    // Used by /readyz. False while the store cannot be used, for example when the database is down.
    Task<bool> IsReadyAsync(CancellationToken ct);

    // False when an event with this EventId is already stored (nothing is added then).
    Task<bool> AddAsync(AuditEvent e, CancellationToken ct);

    // The events of one application, in the order they were stored.
    Task<IReadOnlyList<AuditEvent>> ForApplicationAsync(Guid applicationId, CancellationToken ct);
}

public sealed class InMemoryEventStore : IEventStore
{
    private readonly object _lock = new(); // requests run in parallel, so access is one at a time
    private readonly List<AuditEvent> _events = new();
    private readonly HashSet<Guid> _ids = new();

    public Task InitializeAsync(CancellationToken ct) => Task.CompletedTask;

    public Task<bool> IsReadyAsync(CancellationToken ct) => Task.FromResult(true);

    public Task<bool> AddAsync(AuditEvent e, CancellationToken ct)
    {
        lock (_lock)
        {
            if (!_ids.Add(e.EventId)) return Task.FromResult(false);
            _events.Add(e);
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<AuditEvent>> ForApplicationAsync(Guid applicationId, CancellationToken ct)
    {
        lock (_lock)
            return Task.FromResult<IReadOnlyList<AuditEvent>>(
                _events.Where(e => e.ApplicationId == applicationId).ToList());
    }
}
