namespace OneBiz.Platform.Commerce;

/// <summary>Thrown when a commerce event arrives for a tenant slug that does not exist in the control plane.</summary>
internal sealed class UnknownTenantException(string tenantSlug)
    : Exception($"Unknown tenant '{tenantSlug}'.")
{
    public string TenantSlug { get; } = tenantSlug;
}

/// <summary>
/// Thrown when a payment-captured event arrives before its order has been projected.
/// Rolling back the transaction removes the inbox row so Wolverine's retry policy can redeliver once the order lands.
/// </summary>
internal sealed class OrderNotProjectedException(string orderId, string tenantSlug)
    : Exception($"Order '{orderId}' is not yet projected for tenant '{tenantSlug}'.")
{
    public string OrderId { get; } = orderId;

    public string TenantSlug { get; } = tenantSlug;
}
