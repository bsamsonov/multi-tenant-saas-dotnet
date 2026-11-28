using System.Text.Json;
using OneBiz.Contracts;

namespace OneBiz.Platform.Tests;

public sealed class IntegrationEventContractTests
{
    [Theory]
    [InlineData("free")]
    [InlineData(null)]
    public void SubscriptionChangedHasTheExactJsonWireShape(string? previousPlan)
    {
        var message = new SubscriptionChanged(Guid.CreateVersion7(), Guid.CreateVersion7(),
            new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero),
            new SubscriptionChangedPayload("bakery-a", "growth", previousPlan, Guid.CreateVersion7()));

        var json = JsonSerializer.Serialize(message);
        using var document = JsonDocument.Parse(json);
        var envelope = document.RootElement;
        Assert.Equal(["event_id", "occurred_at", "payload", "tenant_id", "type"],
            envelope.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(message.EventId, envelope.GetProperty("event_id").GetGuid());
        Assert.Equal(message.TenantId, envelope.GetProperty("tenant_id").GetGuid());
        Assert.Equal("subscription.changed", envelope.GetProperty("type").GetString());
        Assert.Equal("2026-11-28T12:00:00+00:00", envelope.GetProperty("occurred_at").GetString());

        var payload = envelope.GetProperty("payload");
        Assert.Equal(["plan_code", "previous_plan_code", "subscription_id", "tenant_slug"],
            payload.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("bakery-a", payload.GetProperty("tenant_slug").GetString());
        Assert.Equal("growth", payload.GetProperty("plan_code").GetString());
        Assert.Equal(previousPlan, payload.GetProperty("previous_plan_code").GetString());
        Assert.Equal(message.Payload.SubscriptionId, payload.GetProperty("subscription_id").GetGuid());
        Assert.Equal(message, JsonSerializer.Deserialize<SubscriptionChanged>(json));
    }

    [Fact]
    public void TenantCreatedHasTheExactJsonWireShape()
    {
        var message = new TenantCreated(Guid.CreateVersion7(), Guid.CreateVersion7(),
            new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero),
            new TenantCreatedPayload("acme-coffee", "Acme Coffee", "free", "user-1"));

        var json = JsonSerializer.Serialize(message);
        using var document = JsonDocument.Parse(json);
        var envelope = document.RootElement;
        Assert.Equal(["event_id", "occurred_at", "payload", "tenant_id", "type"],
            envelope.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(message.EventId, envelope.GetProperty("event_id").GetGuid());
        Assert.Equal(message.TenantId, envelope.GetProperty("tenant_id").GetGuid());
        Assert.Equal("tenant.created", envelope.GetProperty("type").GetString());
        Assert.Equal("2026-11-28T12:00:00+00:00", envelope.GetProperty("occurred_at").GetString());

        var payload = envelope.GetProperty("payload");
        Assert.Equal(["created_by", "name", "plan_code", "tenant_slug"],
            payload.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("acme-coffee", payload.GetProperty("tenant_slug").GetString());
        Assert.Equal("Acme Coffee", payload.GetProperty("name").GetString());
        Assert.Equal("free", payload.GetProperty("plan_code").GetString());
        Assert.Equal("user-1", payload.GetProperty("created_by").GetString());
        Assert.Equal(message, JsonSerializer.Deserialize<TenantCreated>(json));
    }
}
