using Microsoft.Extensions.Caching.Hybrid;
using OneBiz.Contracts;

namespace OneBiz.Gateway.Entitlements;

/// <summary>Invalidates by event ID so retries share a generation and a late event only triggers a fresh read.</summary>
public static class SubscriptionChangedHandler
{
    // Wolverine logs failures and retries before dead-lettering the delivery.
    public static ValueTask Handle(SubscriptionChanged message, HybridCache cache, IEntitlementGenerations generations,
        CancellationToken cancellationToken) =>
        PlatformEntitlementClient.InvalidateAsync(message.Payload.TenantSlug, cache, generations, cancellationToken,
            message.EventId);
}
