namespace OneBiz.Gateway.Entitlements;

internal interface IEntitlementSource
{
    ValueTask<TenantEntitlements> GetAsync(string tenant, string accessToken, CancellationToken cancellationToken);

    ValueTask<EntitlementPlan[]> GetPlansAsync(string accessToken, CancellationToken cancellationToken);
}

internal sealed record TenantEntitlements(
    string Tenant, string? PlanCode, IReadOnlySet<string> Modules, CommerceStore? Commerce = null);

internal sealed record CommerceStore(Uri Url, string PublishableKey);

internal sealed record EntitlementPlan(string Code, int SortOrder, string[] Modules);

/// <summary>Pure decisions shared by authorization and the upgrade prompt.</summary>
internal static class EntitlementRules
{
    public static bool HasModule(TenantEntitlements entitlements, string module) => entitlements.Modules.Contains(module);

    public static string? UpgradeTo(IEnumerable<EntitlementPlan> plans, string module) => plans
        .Where(p => p.Modules.Contains(module, StringComparer.Ordinal))
        .OrderBy(p => p.SortOrder)
        .Select(p => p.Code)
        .FirstOrDefault();
}
