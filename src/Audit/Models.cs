namespace Audit;

// One audit record: who did what to which application, and when.
// EventId is chosen by the caller (loan-review api). Sending the same event twice, for
// example a retry, must not create two records, so the store keeps each EventId once.
public sealed record AuditEvent(
    Guid EventId,
    string Who,
    string Action,
    Guid ApplicationId,
    DateTimeOffset At,
    string? Reason);
