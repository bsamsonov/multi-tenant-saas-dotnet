namespace OneBiz.Gateway.Commerce;

/// <summary>
/// Per-store shared secrets for the gateway's server-to-server single sign-on call to Medusa
/// (<c>Commerce:Sso:Stores:&lt;tenant&gt;:Secret</c>). One secret per store, so a leaked secret opens only that store.
/// </summary>
internal sealed class CommerceSsoOptions
{
    public Dictionary<string, CommerceSsoStore> Stores { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The secret of the tenant's store, or <see langword="null"/> when none is configured.</summary>
    public string? SecretFor(string tenant) =>
        Stores.TryGetValue(tenant, out var store) && !string.IsNullOrWhiteSpace(store.Secret) ? store.Secret : null;

    public static bool IsValid(CommerceSsoOptions options) =>
        options.Stores.All(pair => !string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value?.Secret));
}

internal sealed class CommerceSsoStore
{
    public string? Secret { get; set; }
}
