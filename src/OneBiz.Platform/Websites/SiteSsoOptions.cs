using OneBiz.Contracts;

namespace OneBiz.Platform.Websites;

/// <summary>
/// Where site admins sign in: the origin template of a site (<c>Website:SitesOrigin</c>, e.g.
/// <c>https://{slug}.dev.localhost:7010</c>) and the Keycloak client the sites share (<c>Website:SitesClientId</c>).
/// </summary>
internal sealed class SiteSsoOptions
{
    public const string Section = "Website";
    public const string SigninPath = "/signin-oidc";
    public const string SignoutCallbackPath = "/signout-callback-oidc";
    private const string SampleSlug = "sample-site";

    public string SitesOrigin { get; set; } = string.Empty;

    public string SitesClientId { get; set; } = "onebiz-sites";

    public bool IsValid =>
        !string.IsNullOrWhiteSpace(SitesClientId)
        && !string.IsNullOrWhiteSpace(SitesOrigin)
        && SitesOrigin.Contains("{slug}", StringComparison.Ordinal)
        && TryParseOrigin(SitesOrigin, SampleSlug, out _);

    /// <summary>The origin of one site with a normalized authority (lowercase host, default port omitted), no trailing slash.</summary>
    public string SiteOrigin(string slug)
    {
        if (!TryParseOrigin(SitesOrigin, slug, out var origin))
        {
            throw new InvalidOperationException($"{Section}:SitesOrigin is not a valid site origin template.");
        }

        return origin;
    }

    /// <summary>The redirect URI the website's OpenID Connect handler sends: callback path at the root of the site's host.</summary>
    public string RedirectUri(string slug) => SiteOrigin(slug) + SigninPath;

    /// <summary>
    /// The exact post-logout redirect URI (the handler's signed-out callback). A wildcard over the whole site origin would let
    /// a sign-out be redirected to any page of the site, where tenant-authored scripts may run.
    /// </summary>
    public string PostLogoutRedirectUri(string slug) => SiteOrigin(slug) + SignoutCallbackPath;

    private static bool TryParseOrigin(string template, string slug, out string origin)
    {
        origin = string.Empty;
        if (!SiteHosts.IsValidSlug(slug))
        {
            return false;
        }

        if (!Uri.TryCreate(SiteHosts.ExpandOriginTemplate(template.Trim(), slug), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.AbsolutePath is not "" and not "/"
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || !uri.Host.StartsWith(slug + ".", StringComparison.Ordinal))
        {
            return false;
        }

        origin = uri.GetLeftPart(UriPartial.Authority);
        return true;
    }
}
