using System.Text.Json.Serialization;

namespace OneBiz.Contracts;

/// <summary>
/// A business signed up: the identity organization, the tenant row and its first subscription exist.
/// Consumers (the commerce provisioning worker) create per-tenant resources from it.
/// </summary>
public sealed record TenantCreated(
    [property: JsonPropertyName("event_id")] Guid EventId,
    [property: JsonPropertyName("tenant_id")] Guid TenantId,
    [property: JsonPropertyName("occurred_at")] DateTimeOffset OccurredAt,
    [property: JsonPropertyName("payload")] TenantCreatedPayload Payload) : IIntegrationEvent
{
    [JsonPropertyName("type")]
    public string Type => EventTypes.TenantCreated;
}

/// <param name="CreatedBy">The identity provider's user id (<c>sub</c>) of the user who signed up.</param>
public sealed record TenantCreatedPayload(
    [property: JsonPropertyName("tenant_slug")] string TenantSlug,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("plan_code")] string PlanCode,
    [property: JsonPropertyName("created_by")] string CreatedBy);
