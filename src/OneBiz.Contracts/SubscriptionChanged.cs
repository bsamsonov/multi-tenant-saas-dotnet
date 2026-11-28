using System.Text.Json.Serialization;

namespace OneBiz.Contracts;

public interface IIntegrationEvent
{
    Guid EventId { get; }
    Guid TenantId { get; }
    string Type { get; }
    DateTimeOffset OccurredAt { get; }
}

public static class EventTypes
{
    public const string SubscriptionChanged = "subscription.changed";
    public const string TenantCreated = "tenant.created";
    public const string Exchange = "onebiz.events";
    public const string SubscriptionRoutingPattern = "subscription.*";
    public const string TenantRoutingPattern = "tenant.*";
    public const string GatewayEntitlementsQueue = "gateway.entitlements";
    public const string ProvisioningTenantsQueue = "provisioning.tenants";
}

public sealed record SubscriptionChanged(
    [property: JsonPropertyName("event_id")] Guid EventId,
    [property: JsonPropertyName("tenant_id")] Guid TenantId,
    [property: JsonPropertyName("occurred_at")] DateTimeOffset OccurredAt,
    [property: JsonPropertyName("payload")] SubscriptionChangedPayload Payload) : IIntegrationEvent
{
    [JsonPropertyName("type")]
    public string Type => EventTypes.SubscriptionChanged;
}

public sealed record SubscriptionChangedPayload(
    [property: JsonPropertyName("tenant_slug")] string TenantSlug,
    [property: JsonPropertyName("plan_code")] string PlanCode,
    [property: JsonPropertyName("previous_plan_code")] string? PreviousPlanCode,
    [property: JsonPropertyName("subscription_id")] Guid SubscriptionId);
