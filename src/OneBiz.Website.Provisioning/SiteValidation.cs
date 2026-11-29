using System.Text.RegularExpressions;
using OneBiz.Contracts;

namespace OneBiz.Website.Provisioning;

internal static partial class SiteValidation
{
    private const int MaxNameLength = 100;
    private const int MaxPublishableKeyLength = 200;

    public static Dictionary<string, string[]> ValidatePut(
        string slug,
        SiteDesiredStateRequest request,
        out string normalizedName,
        out bool enabled,
        out ValidatedCommerce? commerce)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        normalizedName = request.Name?.Trim() ?? string.Empty;
        commerce = null;

        if (request.Enabled is { } requestedEnabled)
        {
            enabled = requestedEnabled;
        }
        else
        {
            enabled = false;
            errors["enabled"] = ["Enabled is required."];
        }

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
        && !ReservedTenantSlugs.Contains(slug);

    /// <summary>
    /// Orchard Core's tenant name validators (<c>TenantValidator</c> and <c>TenantSetupOptions</c>) enforce
    /// <c>^\w+$</c>, which rejects hyphens. Slugs never contain underscores, so replacing <c>-</c> with <c>_</c>
    /// is one-to-one.
    /// </summary>
    public static string ShellNameForSlug(string slug) => slug.Replace('-', '_');

    /// <summary>\z (not $): .NET's $ also matches before a trailing newline.</summary>
    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]{1,38}[a-z0-9])\z", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();
}

internal sealed record ValidatedCommerce(string StoreUrl, string PublishableKey);
