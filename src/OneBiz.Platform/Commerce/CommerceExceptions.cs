namespace OneBiz.Platform.Commerce;

/// <summary>Thrown when a commerce event arrives for a tenant slug that does not exist in the control plane.</summary>
internal sealed class UnknownTenantException(string tenantSlug)
    : Exception($"Unknown tenant '{tenantSlug}'.")
{
    public string TenantSlug { get; } = tenantSlug;
}
