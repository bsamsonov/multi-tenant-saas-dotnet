using System.Collections.Frozen;

namespace OneBiz.Contracts;

/// <summary>
/// Slugs reserved by the platform and gateway that cannot be claimed by tenants at signup
/// or routed as tenant prefixes on the public sites origin.
/// </summary>
public static class ReservedTenantSlugs
{
    public static FrozenSet<string> All { get; } = FrozenSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "admin",
        "alive",
        "api",
        "app",
        "apps",
        "bff",
        "default",
        "health",
        "host",
        "onebiz",
        "platform",
        "signin-oidc",
        "signout-callback-oidc",
        "signout-oidc",
        "sites",
        "www");

    public static bool Contains(string slug) => All.Contains(slug);

    public static bool Contains(ReadOnlySpan<char> slug) =>
        All.GetAlternateLookup<ReadOnlySpan<char>>().Contains(slug);
}
