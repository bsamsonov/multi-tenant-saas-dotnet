using System.Diagnostics;
using OpenTelemetry;

namespace OneBiz.ServiceDefaults;

/// <summary>
/// Copies the tenant attributes to a span that ends without its own, taking them from the nearest in-process
/// ancestor that has them. Library spans (database, SMTP, HTTP client) are created below the span that knows the
/// tenant, so this tags them without every call site knowing about tenants. A span that ends before any ancestor knows
/// its tenant is tagged later, when <see cref="TenantTelemetry.Tag"/> runs on the ancestor (still before export in
/// practice: exporters batch spans for a while).
/// </summary>
public sealed class TenantTagProcessor : BaseProcessor<Activity>
{
    public override void OnEnd(Activity data)
    {
        TenantTelemetry.Ended(data);
        if (TenantTelemetry.HasTenant(data))
        {
            return;
        }

        for (var ancestor = TenantTelemetry.ParentOf(data); ancestor is not null; ancestor = TenantTelemetry.ParentOf(ancestor))
        {
            if (TenantTelemetry.HasTenant(ancestor))
            {
                TenantTelemetry.CopyTenant(ancestor, data);
                return;
            }
        }

        TenantTelemetry.RememberUntagged(data);
    }
}
