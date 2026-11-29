using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace OneBiz.Website.Provisioning;

internal static partial class SiteValidation
{
    private const int MaxNameLength = 100;
    private const int MaxPublishableKeyLength = 200;

    /// <summary>
    /// Reserved slugs that collide with host prefixes, platform routes or built-in tenant names.
    /// Includes <c>host</c>, <c>default</c>, and the control plane's reserved slug list.
    /// </summary>
    private static readonly FrozenSet<string> ReservedSlugs = FrozenSet.Create(
        StringComparer.Ordinal,
        "admin", "alive", "api", "app", "apps", "bff", "default", "health", "host", "onebiz", "platform", "sites", "www");

    public static Dictionary<string, string[]> ValidatePut(
        string slug,
        SiteDesiredStateRequest request,
        out string normalizedName,
        out ValidatedCommerce? commerce)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        normalizedName = request.Name?.Trim() ?? string.Empty;
        commerce = null;

        if (!IsValidSlug(slug))
        {
            errors["slug"] = ["Slug must be 3 to 40 lowercase letters, digits and single hyphens, starting and ending with a letter or digit, and not reserved."];
        }

        if (normalizedName.Length is < 1 or > MaxNameLength || normalizedName.Any(char.IsControl))
        {
            errors["name"] = ["Name must be 1 to 100 characters without control characters."];
        }

        if (request.Commerce is { } rawCommerce)
        {
            var storeUrl = rawCommerce.StoreUrl?.Trim() ?? string.Empty;
            if (!Uri.TryCreate(storeUrl, UriKind.Absolute, out var parsedUri)
                || (parsedUri.Scheme != Uri.UriSchemeHttp && parsedUri.Scheme != Uri.UriSchemeHttps))
            {
                errors["commerce.store_url"] = ["Commerce store_url must be an absolute http or https URI."];
            }

            var publishableKey = rawCommerce.PublishableKey?.Trim() ?? string.Empty;
            if (publishableKey.Length is < 1 or > MaxPublishableKeyLength || publishableKey.Any(char.IsControl))
            {
                errors["commerce.publishable_key"] = ["Commerce publishable_key must be 1 to 200 characters without control characters."];
            }

            if (!errors.ContainsKey("commerce.store_url") && !errors.ContainsKey("commerce.publishable_key"))
            {
                commerce = new ValidatedCommerce(storeUrl, publishableKey);
            }
        }

        return errors;
    }

    public static bool IsValidSlug(string? slug) =>
        !string.IsNullOrEmpty(slug)
        && SlugPattern().IsMatch(slug)
        && !slug.Contains("--", StringComparison.Ordinal)
        && !ReservedSlugs.Contains(slug);

    /// <summary>
    /// Orchard Core's tenant name validators (<c>TenantValidator</c> and <c>TenantSetupOptions</c>) enforce
    /// <c>^\w+$</c>, which rejects hyphens. Slugs never contain underscores, so replacing <c>-</c> with <c>_</c>
    /// is one-to-one.
    /// </summary>
    public static string ShellNameForSlug(string slug) => slug.Replace('-', '_');

    /// <summary>
    /// Short deterministic table prefix (<c>t_</c> + 10 lowercase hex chars of SHA-256(slug)) so Orchard Core
    /// table and index identifiers stay well below PostgreSQL's 63-byte identifier limit.
    /// </summary>
    public static string TablePrefixForSlug(string slug)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(slug));
        return "t_" + Convert.ToHexStringLower(hash.AsSpan(0, 5));
    }

    /// <summary>\z (not $): .NET's $ also matches before a trailing newline.</summary>
    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]{1,38}[a-z0-9])\z", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();
}

internal sealed record ValidatedCommerce(string StoreUrl, string PublishableKey);
