using System.Text.Json.Serialization;

namespace OneBiz.Website.Provisioning;

internal sealed record SiteDesiredStateRequest(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("enabled")] bool? Enabled,
    [property: JsonPropertyName("commerce")] SiteCommerceDto? Commerce);

internal sealed record SiteCommerceDto(
    [property: JsonPropertyName("store_url")] string? StoreUrl,
    [property: JsonPropertyName("publishable_key")] string? PublishableKey);

internal sealed record SiteProvisioningResponse(
    [property: JsonPropertyName("slug")] string Slug,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("created")] bool Created);

internal sealed record SiteStatusResponse(
    [property: JsonPropertyName("slug")] string Slug,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("commerce")] SiteCommerceDto? Commerce);
