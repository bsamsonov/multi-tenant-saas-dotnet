using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using OneBiz.Website.Provisioning;
using OrchardCore.Entities;
using OrchardCore.Environment.Shell;
using OrchardCore.Settings;

namespace OneBiz.Website.Storefront;

/// <summary>
/// The products of the current site's own store. Reads the connection from the site's
/// <see cref="OneBizCommerceSettings"/> on every call and caches successful results.
/// </summary>
public sealed class StorefrontCatalog(
    ISiteService siteService,
    ShellSettings shellSettings,
    IMemoryCache cache,
    MedusaStoreClient client,
    IOptions<StorefrontOptions> options)
{
    public async Task<StoreResult<IReadOnlyList<StoreProduct>>> GetProductsAsync(int limit, CancellationToken cancellationToken)
    {
        limit = Math.Clamp(limit, 1, MedusaStoreClient.MaxLimit);
        var connection = await GetConnectionAsync();
        if (connection is null)
        {
            return StoreResult.NotConfigured<IReadOnlyList<StoreProduct>>();
        }

        return await GetCachedAsync(
            connection,
            $"products:{limit}",
            () => client.ListProductsAsync(connection, limit, cancellationToken));
    }

    public async Task<StoreResult<StoreProduct?>> GetProductAsync(string handle, CancellationToken cancellationToken)
    {
        var connection = await GetConnectionAsync();
        if (connection is null)
        {
            return StoreResult.NotConfigured<StoreProduct?>();
        }

        return await GetCachedAsync(
            connection,
            "product:" + handle,
            () => client.GetProductAsync(connection, handle, cancellationToken));
    }

    private async Task<StoreConnection?> GetConnectionAsync()
    {
        var site = await siteService.GetSiteSettingsAsync();
        return site.TryGet<OneBizCommerceSettings>(out var settings)
            && !string.IsNullOrWhiteSpace(settings?.StoreUrl)
            && !string.IsNullOrWhiteSpace(settings.PublishableKey)
            ? new StoreConnection(settings.StoreUrl.Trim(), settings.PublishableKey.Trim())
            : null;
    }

    private async Task<StoreResult<T>> GetCachedAsync<T>(
        StoreConnection connection,
        string operation,
        Func<Task<StoreResult<T>>> fetch)
    {
        var key = CacheKey(connection, operation);
        if (cache.TryGetValue(key, out CachedResult<T>? cached) && cached is not null)
        {
            return StoreResult.Success<T>(cached.Value);
        }

        var result = await fetch();
        if (result.IsSuccess)
        {
            cache.Set(key, new CachedResult<T>(result.Value!), options.Value.EffectiveCacheDuration);
        }

        return result;
    }

    // IMemoryCache is shared by every Orchard tenant: the key carries the shell, the store URL and a hash of the
    // publishable key (never the key itself), so another tenant or changed settings never see these entries.
    internal string CacheKey(StoreConnection connection, string operation)
    {
        var keyHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(connection.PublishableKey)));
        return $"OneBiz.Storefront|{shellSettings.Name}|{connection.BaseUrl}|{keyHash}|{operation}";
    }

    private sealed record CachedResult<T>(T Value);
}
