using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Options;

namespace OneBiz.Gateway.Entitlements;

/// <summary>
/// Caches only successful Platform responses. Factories throw on HTTP or JSON failures, so an outage cannot grant access.
/// Cache wire types use concrete arrays; the authorization model's IReadOnlySet need not be deserialized by Redis L2.
/// </summary>
internal sealed class PlatformEntitlementClient(
    HttpClient http, HybridCache cache, IEntitlementGenerations generations, IOptions<EntitlementOptions> options)
    : IEntitlementSource
{
    public static async ValueTask InvalidateAsync(
        string tenant, HybridCache cache, IEntitlementGenerations generations, CancellationToken cancellationToken,
        Guid? generation = null)
    {
        var previous = await generations.AdvanceAsync(tenant, generation, cancellationToken);
        await cache.RemoveAsync(CacheKey(tenant, previous), cancellationToken);
    }

    public async ValueTask<TenantEntitlements> GetAsync(string tenant, string accessToken, CancellationToken cancellationToken)
    {
        // Read the shared generation directly. An in-flight factory can only populate its old key,
        // and later requests on any gateway use the new key and its own factory.
        var generation = await generations.GetAsync(tenant, cancellationToken);
        var snapshot = await cache.GetOrCreateAsync(CacheKey(tenant, generation), async ct =>
        {
            using var request = CreateRequest("/api/tenant", accessToken);
            request.Headers.Add("X-Tenant-Id", tenant);
            using var response = await http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            var value = await response.Content.ReadFromJsonAsync<TenantSnapshot>(ct);
            if (value is null || value.Slug != tenant
                || (value.Plan is not null && (string.IsNullOrWhiteSpace(value.Plan.Code) || value.Plan.Modules is null))
                || (value.Commerce is not null && !TryParseCommerceStore(value.Commerce, out _)))
            {
                throw new JsonException("Invalid tenant entitlements response.");
            }

            return value;
        }, new HybridCacheEntryOptions
        {
            Expiration = options.Value.Expiration,
            LocalCacheExpiration = options.Value.LocalExpiration,
        }, tags: [$"tenant:{tenant}"], cancellationToken: cancellationToken);

        CommerceStore? commerce = null;
        if (snapshot.Commerce is not null && !TryParseCommerceStore(snapshot.Commerce, out commerce))
        {
            throw new JsonException("Invalid tenant entitlements response.");
        }

        return new TenantEntitlements(snapshot.Slug, snapshot.Plan?.Code,
            new HashSet<string>(snapshot.Plan?.Modules ?? [], StringComparer.Ordinal), commerce);
    }

    public ValueTask<EntitlementPlan[]> GetPlansAsync(string accessToken, CancellationToken cancellationToken) =>
        cache.GetOrCreateAsync("plans", async ct =>
        {
            using var request = CreateRequest("/api/plans", accessToken);
            using var response = await http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            var plans = await response.Content.ReadFromJsonAsync<EntitlementPlan[]>(ct);
            if (plans is null || plans.Any(p => p is null || string.IsNullOrWhiteSpace(p.Code) || p.Modules is null))
            {
                throw new JsonException("Invalid plan catalog response.");
            }

            return plans;
        }, new HybridCacheEntryOptions
        {
            Expiration = options.Value.PlanExpiration,
            LocalCacheExpiration = options.Value.PlanExpiration,
        }, cancellationToken: cancellationToken);

    private static HttpRequestMessage CreateRequest(string path, string accessToken) => new(HttpMethod.Get, path)
    {
        Headers = { Authorization = new AuthenticationHeaderValue("Bearer", accessToken) },
    };

    private static string CacheKey(string tenant, string? generation) => $"entitlements:{generation ?? "0"}:{tenant}";

    private static bool TryParseCommerceStore(CommerceStoreSnapshot snapshot, out CommerceStore? store)
    {
        if (Uri.TryCreate(snapshot.Url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrWhiteSpace(snapshot.PublishableKey))
        {
            store = new CommerceStore(uri, snapshot.PublishableKey);
            return true;
        }

        store = null;
        return false;
    }

    internal sealed record TenantSnapshot(string Slug, PlanSnapshot? Plan, CommerceStoreSnapshot? Commerce = null);

    internal sealed record PlanSnapshot(string Code, string[] Modules);

    internal sealed record CommerceStoreSnapshot(string? Url, string? PublishableKey);
}
