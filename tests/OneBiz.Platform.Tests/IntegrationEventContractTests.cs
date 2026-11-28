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

    [Theory]
    [InlineData("ann@example.test", "cus_01J00000000000000000000001")]
    [InlineData(null, null)]
    public void CommerceOrderPlacedDeserializesWireJsonAndRoundTripsSnakeCase(string? email, string? customerId)
    {
        var emailJson = email is null ? "null" : $"\"{email}\"";
        var customerJson = customerId is null ? "null" : $"\"{customerId}\"";
        var wireJson = $$"""
            {"event_id":"846c2427-e768-5fc3-bd35-f85dc6307357","tenant_slug":"bakery-a","type":"commerce.order.placed",
             "occurred_at":"2026-11-28T15:00:00.000Z",
             "payload":{"order_id":"order_01J00000000000000000000001","display_id":3,"email":{{emailJson}},
                        "currency_code":"eur","total":"12.5","customer_id":{{customerJson}} } }
            """;

        var deserialized = JsonSerializer.Deserialize<CommerceOrderPlaced>(wireJson);

        Assert.NotNull(deserialized);
        Assert.Equal(Guid.Parse("846c2427-e768-5fc3-bd35-f85dc6307357"), deserialized.EventId);
        Assert.Equal("bakery-a", deserialized.TenantSlug);
        Assert.Equal(EventTypes.CommerceOrderPlaced, deserialized.Type);
        Assert.Equal(new DateTimeOffset(2026, 11, 28, 15, 0, 0, TimeSpan.Zero), deserialized.OccurredAt);
        Assert.Equal("order_01J00000000000000000000001", deserialized.Payload.OrderId);
        Assert.Equal(3, deserialized.Payload.DisplayId);
        Assert.Equal(email, deserialized.Payload.Email);
        Assert.Equal("eur", deserialized.Payload.CurrencyCode);
        Assert.Equal(12.5m, deserialized.Payload.Total);
        Assert.Equal(customerId, deserialized.Payload.CustomerId);

        var serialized = JsonSerializer.Serialize(deserialized);
        using var document = JsonDocument.Parse(serialized);
        var envelope = document.RootElement;
        Assert.Equal(["event_id", "occurred_at", "payload", "tenant_slug", "type"],
            envelope.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(EventTypes.CommerceOrderPlaced, envelope.GetProperty("type").GetString());

        var payload = envelope.GetProperty("payload");
        Assert.Equal(["currency_code", "customer_id", "display_id", "email", "order_id", "total"],
            payload.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(JsonValueKind.String, payload.GetProperty("total").ValueKind);
        Assert.Equal("12.5", payload.GetProperty("total").GetString());
        Assert.Equal(deserialized, JsonSerializer.Deserialize<CommerceOrderPlaced>(serialized));
    }

    [Theory]
    [InlineData("ann@example.test", true)]
    [InlineData(null, false)]
    public void CommerceCustomerCreatedDeserializesWireJsonAndRoundTripsSnakeCase(string? email, bool hasAccount)
    {
        var emailJson = email is null ? "null" : $"\"{email}\"";
        var hasAccountJson = hasAccount ? "true" : "false";
        var wireJson = $$"""
            {"event_id":"9a7c2427-e768-5fc3-bd35-f85dc6307358","tenant_slug":"bakery-a","type":"commerce.customer.created",
             "occurred_at":"2026-11-28T15:01:00.000Z",
             "payload":{"customer_id":"cus_01J00000000000000000000001","email":{{emailJson}},"has_account":{{hasAccountJson}} } }
            """;

        var deserialized = JsonSerializer.Deserialize<CommerceCustomerCreated>(wireJson);

        Assert.NotNull(deserialized);
        Assert.Equal(EventTypes.CommerceCustomerCreated, deserialized.Type);
        Assert.Equal("cus_01J00000000000000000000001", deserialized.Payload.CustomerId);
        Assert.Equal(email, deserialized.Payload.Email);
        Assert.Equal(hasAccount, deserialized.Payload.HasAccount);

        var serialized = JsonSerializer.Serialize(deserialized);
        using var document = JsonDocument.Parse(serialized);
        var envelope = document.RootElement;
        Assert.Equal(["event_id", "occurred_at", "payload", "tenant_slug", "type"],
            envelope.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(EventTypes.CommerceCustomerCreated, envelope.GetProperty("type").GetString());

        var payload = envelope.GetProperty("payload");
        Assert.Equal(["customer_id", "email", "has_account"],
            payload.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(deserialized, JsonSerializer.Deserialize<CommerceCustomerCreated>(serialized));
    }

    [Fact]
    public void CommercePaymentCapturedDeserializesWireJsonAndRoundTripsSnakeCase()
    {
        const string wireJson = """
            {"event_id":"ab8c2427-e768-5fc3-bd35-f85dc6307359","tenant_slug":"bakery-a","type":"commerce.payment.captured",
             "occurred_at":"2026-11-28T15:02:00.000Z",
             "payload":{"payment_id":"pay_01J00000000000000000000001","order_id":"order_01J00000000000000000000001",
                        "amount":"12.50","currency_code":"eur","captured_at":"2026-11-28T15:02:00.000Z"}}
            """;

        var deserialized = JsonSerializer.Deserialize<CommercePaymentCaptured>(wireJson);

        Assert.NotNull(deserialized);
        Assert.Equal(EventTypes.CommercePaymentCaptured, deserialized.Type);
        Assert.Equal("pay_01J00000000000000000000001", deserialized.Payload.PaymentId);
        Assert.Equal("order_01J00000000000000000000001", deserialized.Payload.OrderId);
        Assert.Equal(12.50m, deserialized.Payload.Amount);
        Assert.Equal("eur", deserialized.Payload.CurrencyCode);
        Assert.Equal(new DateTimeOffset(2026, 11, 28, 15, 2, 0, TimeSpan.Zero), deserialized.Payload.CapturedAt);

        var serialized = JsonSerializer.Serialize(deserialized);
        using var document = JsonDocument.Parse(serialized);
        var envelope = document.RootElement;
        Assert.Equal(["event_id", "occurred_at", "payload", "tenant_slug", "type"],
            envelope.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(EventTypes.CommercePaymentCaptured, envelope.GetProperty("type").GetString());

        var payload = envelope.GetProperty("payload");
        Assert.Equal(["amount", "captured_at", "currency_code", "order_id", "payment_id"],
            payload.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(JsonValueKind.String, payload.GetProperty("amount").ValueKind);
        Assert.Equal("12.50", payload.GetProperty("amount").GetString());
        Assert.Equal(deserialized, JsonSerializer.Deserialize<CommercePaymentCaptured>(serialized));
    }
}
