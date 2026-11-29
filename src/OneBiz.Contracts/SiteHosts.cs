using System.Text.RegularExpressions;

namespace OneBiz.Contracts;

/// <summary>
/// Naming of tenant websites: every site is served on its own browser origin <c>{slug}.{domain}</c>
/// (development domain <c>dev.localhost</c>), so tenant scripts are never same-origin with another site's admin.
/// Shared by the gateway (host routing), the website host (Orchard tenant host) and the platform (Keycloak redirect URIs).
/// </summary>
public static partial class SiteHosts
{
    public const string DefaultDomain = "dev.localhost";

    /// <summary>Shell setting that holds the slug of a site tenant (shells created before host-based sites have only a prefix).</summary>
    public const string SlugSettingKey = "OneBizSlug";

    /// <summary>Longest DNS name; the slug label and its dot are subtracted when validating a domain.</summary>
    private const int MaxHostLength = 253;

    private const int MaxSlugLength = 40;

    /// <summary>3 to 40 lowercase letters, digits and single hyphens, starting and ending with a letter or digit, not reserved.</summary>
    public static bool IsValidSlug(string? slug) =>
        !string.IsNullOrEmpty(slug)
        && SlugPattern().IsMatch(slug)
        && !slug.Contains("--", StringComparison.Ordinal)
        && !ReservedTenantSlugs.Contains(slug);

    /// <summary>Dot-separated DNS labels (letters, digits, inner hyphens, at most 63 characters each), lowercase.</summary>
    public static bool IsValidDomain(string? domain) =>
        !string.IsNullOrEmpty(domain)
        && domain.Length <= MaxHostLength - MaxSlugLength - 1
        && DomainPattern().IsMatch(domain);

    /// <summary>Trims and lowercases a configured domain; blank means <see cref="DefaultDomain"/>. Invalid values throw.</summary>
    public static string NormalizeDomain(string? configured, string settingName)
    {
        var domain = string.IsNullOrWhiteSpace(configured) ? DefaultDomain : configured.Trim().ToLowerInvariant();
        return IsValidDomain(domain)
            ? domain
            : throw new InvalidOperationException(
                $"{settingName} must be a DNS domain of lowercase letters, digits and inner hyphens separated by dots (got '{configured}').");
    }

    /// <summary>The slug persisted in the shell settings, or for a shell not yet migrated its former URL prefix.</summary>
    public static string ResolveSlug(string? persistedSlug, string? requestUrlPrefix) =>
        !string.IsNullOrWhiteSpace(persistedSlug) ? persistedSlug : requestUrlPrefix ?? string.Empty;

    public static string HostFor(string slug, string domain) => $"{slug}.{domain}";

    /// <summary>
    /// Extracts the slug from a host name (no port) of the form <c>{slug}.{domain}</c>. Case-insensitive; the slug is returned
    /// lowercase. Fails for the bare domain, nested labels, invalid or reserved slugs.
    /// </summary>
    public static bool TryGetSlug(string? host, string domain, out string slug)
    {
        slug = string.Empty;
        if (string.IsNullOrEmpty(host) || host.Length <= domain.Length + 1)
        {
            return false;
        }

        var dot = host.Length - domain.Length - 1;
        if (host[dot] != '.' || !host.AsSpan(dot + 1).Equals(domain, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var candidate = host[..dot].ToLowerInvariant();
        if (!IsValidSlug(candidate))
        {
            return false;
        }

        slug = candidate;
        return true;
    }

    /// <summary>Whether <paramref name="host"/> is the domain itself or any name below it.</summary>
    public static bool IsInDomain(string? host, string domain) =>
        !string.IsNullOrEmpty(host)
        && (host.Equals(domain, StringComparison.OrdinalIgnoreCase)
            || (host.Length > domain.Length + 1
                && host[host.Length - domain.Length - 1] == '.'
                && host.AsSpan(host.Length - domain.Length).Equals(domain, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Replaces <c>{slug}</c> in an origin template such as <c>https://{slug}.dev.localhost:7010</c>. The slug must be valid,
    /// so a template can never produce a foreign host.
    /// </summary>
    public static string ExpandOriginTemplate(string template, string slug)
    {
        if (!IsValidSlug(slug))
        {
            throw new ArgumentException("Not a valid site slug.", nameof(slug));
        }

        return template.Replace("{slug}", slug, StringComparison.Ordinal);
    }

    /// <summary>\z (not $): .NET's $ also matches before a trailing newline.</summary>
    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]{1,38}[a-z0-9])\z", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();

    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex DomainPattern();
}
