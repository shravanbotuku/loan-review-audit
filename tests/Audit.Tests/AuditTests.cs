using Audit;
using Xunit;

namespace Audit.Tests;

public class AuditTests
{
    private static readonly Guid App1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid App2 = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static AuditEvent Event(Guid? app = null, string action = "approved", string who = "reviewer-1") =>
        new(Guid.NewGuid(), who, action, app ?? App1, DateTimeOffset.Parse("2026-01-01T10:00:00Z"), "income verified");

    [Fact]
    public void ValidEvent_HasNoError() =>
        Assert.Null(Validation.Validate(Event()));

    [Theory]
    [InlineData("deleted")]
    [InlineData("")]
    public void UnknownAction_IsRejected(string action) =>
        Assert.NotNull(Validation.Validate(Event(action: action)));

    [Fact]
    public void BlankWho_IsRejected() =>
        Assert.NotNull(Validation.Validate(Event(who: "  ")));

    [Fact]
    public void MissingBody_IsRejected() =>
        Assert.NotNull(Validation.Validate(null));

    [Fact]
    public async Task SameEventIdTwice_IsStoredOnce()
    {
        var store = new InMemoryEventStore();
        var e = Event();
        Assert.True(await store.AddAsync(e, default));
        Assert.False(await store.AddAsync(e, default));
        Assert.Single(await store.ForApplicationAsync(App1, default));
    }

    [Fact]
    public async Task ForApplication_ReturnsOnlyThatApplication_InStoredOrder()
    {
        var store = new InMemoryEventStore();
        var first = Event(App1, "submitted");
        var second = Event(App1, "approved");
        await store.AddAsync(first, default);
        await store.AddAsync(Event(App2, "rejected"), default);
        await store.AddAsync(second, default);

        Assert.Equal(new[] { first, second }, await store.ForApplicationAsync(App1, default));
    }

    [Fact]
    public void Metrics_CountEventsByAction()
    {
        var metrics = new Metrics();
        metrics.CountEvent("approved");
        metrics.CountEvent("approved");
        Assert.Contains("audit_events_total{action=\"approved\"} 2", metrics.Render());
    }
}
