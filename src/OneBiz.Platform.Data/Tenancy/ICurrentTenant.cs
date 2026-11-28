namespace OneBiz.Platform.Data.Tenancy;

/// <summary>The tenant the current unit of work runs for. Null outside a tenant (migrations, catalog reads).</summary>
public interface ICurrentTenant
{
    Guid? TenantId { get; }
}
