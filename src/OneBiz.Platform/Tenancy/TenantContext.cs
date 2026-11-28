namespace OneBiz.Platform.Tenancy;

/// <summary>
/// The tenant of the current request. Scoped: one instance per HTTP request,
/// filled by <see cref="TenantResolutionFilter"/> before any tenant endpoint runs.
/// </summary>
internal sealed class TenantContext
{
    private string? _tenantId;

    public bool IsResolved => _tenantId is not null;

    public string TenantId =>
        _tenantId ?? throw new InvalidOperationException("Tenant is not resolved for this request.");

    public void Set(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        if (_tenantId is not null && _tenantId != tenantId)
        {
            throw new InvalidOperationException("Tenant is already resolved for this request.");
        }

        _tenantId = tenantId;
    }
}
