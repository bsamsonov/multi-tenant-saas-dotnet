using System.Diagnostics;
using OneBiz.Platform.Data.Tenancy;
using OneBiz.ServiceDefaults;

namespace OneBiz.Platform.Tenancy;

/// <summary>
/// The tenant of the current request. Scoped: one instance per HTTP request,
/// filled by <see cref="TenantResolutionFilter"/> before any tenant endpoint runs.
/// Also the <see cref="ICurrentTenant"/> for the database layer (RLS session variable, EF query filters).
/// </summary>
internal sealed class TenantContext : ICurrentTenant
{
    private (string Slug, Guid Id)? _tenant;

    public bool IsResolved => _tenant is not null;

    /// <summary>Keycloak organization alias, e.g. "bakery-a".</summary>
    public string Slug => Resolved.Slug;

    /// <summary>Primary key of the tenant row; what RLS policies compare against.</summary>
    public Guid Id => Resolved.Id;

    Guid? ICurrentTenant.TenantId => _tenant?.Id;

    private (string Slug, Guid Id) Resolved =>
        _tenant ?? throw new InvalidOperationException("Tenant is not resolved for this request.");

    public void Set(string slug, Guid id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        if (_tenant is { } current && current != (slug, id))
        {
            throw new InvalidOperationException("Tenant is already resolved for this request.");
        }

        _tenant = (slug, id);
        // The span of the request or message being handled carries the tenant; child spans inherit it on export.
        TenantTelemetry.Tag(Activity.Current, id, slug);
    }
}
