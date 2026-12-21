namespace Audit;

public static class Validation
{
    public static readonly string[] Actions = ["submitted", "scored", "approved", "rejected"];

    // Returns an error text, or null when the event is fine.
    public static string? Validate(AuditEvent? e)
    {
        if (e is null) return "body is required";
        if (e.EventId == Guid.Empty) return "eventId is required";
        if (e.ApplicationId == Guid.Empty) return "applicationId is required";
        if (string.IsNullOrWhiteSpace(e.Who) || e.Who.Length > 64) return "who is required, at most 64 characters";
        if (!Actions.Contains(e.Action)) return $"action must be one of: {string.Join(", ", Actions)}";
        if (e.At == default) return "at is required";
        if (e.Reason is { Length: > 500 }) return "reason is at most 500 characters";
        return null;
    }
}
