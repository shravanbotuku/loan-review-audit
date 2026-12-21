namespace Audit;

// The store only knows how to add and read. There is no update and no delete: the trail is append-only.
// Phase 2 replaces the in-memory class with one that writes to the audit_events table.
public interface IEventStore
{
    // False when an event with this EventId is already stored (nothing is added then).
    bool Add(AuditEvent e);

    // The events of one application, in the order they were stored.
    IReadOnlyList<AuditEvent> ForApplication(Guid applicationId);
}

public sealed class InMemoryEventStore : IEventStore
{
    private readonly object _lock = new(); // requests run in parallel, so access is one at a time
    private readonly List<AuditEvent> _events = new();
    private readonly HashSet<Guid> _ids = new();

    public bool Add(AuditEvent e)
    {
        lock (_lock)
        {
            if (!_ids.Add(e.EventId)) return false;
            _events.Add(e);
            return true;
        }
    }

    public IReadOnlyList<AuditEvent> ForApplication(Guid applicationId)
    {
        lock (_lock)
            return _events.Where(e => e.ApplicationId == applicationId).ToList();
    }
}
