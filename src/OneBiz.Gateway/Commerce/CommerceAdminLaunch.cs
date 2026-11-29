using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Net.Http.Headers;
using OneBiz.Contracts;
using OneBiz.Gateway.Auth;
using OneBiz.Gateway.Bff;

namespace OneBiz.Gateway.Commerce;

/// <summary>
/// The launch check of the Medusa admin document (step 6.6). The shell opens the store admin with
/// <c>?onebiz-tenant=&lt;slug&gt;</c>, the tenant the user saw when they clicked. The selected tenant lives in the session
/// that every tab shares, so between the click and the document request another tab may have switched; without the check
/// the gateway would serve (and bind the script to) the other tenant's store. With it, a document requested for A is
/// never served bound to B: the answer is a 409 page and nothing is forwarded.
/// The parameter is a consistency check like <c>X-OneBiz-Tenant</c>, not a credential: the session, the plan and the
/// <c>tenant-admin</c> role still decide access. It is removed from the upstream query.
/// </summary>
internal static class CommerceAdminLaunch
{
    public const string Parameter = "onebiz-tenant";

    /// <summary>Set on the request once the launch check passed; the proxy compares it with the tenant it binds the page to.</summary>
    internal const string CheckedTenantItem = "onebiz.commerce-admin.launch-tenant";

    private const string PageCsp = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
    private const string FrameAncestorsNone = "frame-ancestors 'none'";

    /// <summary>The launch parameter of a query string, and the query without it (every other pair, in order, as sent).</summary>
    public readonly record struct Parsed(int Count, string? Value, QueryString Rest)
    {
        public bool Present => Count > 0;

        /// <summary>Exactly one occurrence, and a valid tenant slug (the platform's rule).</summary>
        public bool IsValid => Count == 1 && SiteHosts.IsValidSlug(Value);
    }

    public static Parsed Parse(QueryString query)
    {
        var raw = query.Value;
        if (string.IsNullOrEmpty(raw) || raw == "?")
        {
            return new Parsed(0, null, query);
        }

        var count = 0;
        string? value = null;
        List<string> kept = [];
        foreach (var pair in raw.TrimStart('?').Split('&'))
        {
            var separator = pair.IndexOf('=', StringComparison.Ordinal);
            var rawName = separator < 0 ? pair : pair[..separator];
            if (string.Equals(Decode(rawName), Parameter, StringComparison.OrdinalIgnoreCase))
            {
                count++;
                value = separator < 0 ? string.Empty : Decode(pair[(separator + 1)..]);
                continue;
            }

            kept.Add(pair);
        }

        return count == 0
            ? new Parsed(0, null, query)
            : new Parsed(count, value, kept.Count == 0 ? QueryString.Empty : new QueryString("?" + string.Join('&', kept)));
    }

    private static string Decode(string text)
    {
        try
        {
            return Uri.UnescapeDataString(text.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return text;
        }
    }

    /// <summary>The 409 page: the tab's admin was opened for <paramref name="expected"/>, the session works in <paramref name="current"/> (or none).</summary>
    public static Task WriteMismatchAsync(HttpContext http, string expected, string? current)
    {
        var encoder = HtmlEncoder.Default;
        var message = string.IsNullOrEmpty(current)
            ? $"This store admin was opened for {encoder.Encode(expected)}, but no tenant is selected."
            : $"This store admin was opened for {encoder.Encode(expected)}, but your session now works in {encoder.Encode(current)}.";
        var openCurrent = string.IsNullOrEmpty(current)
            ? string.Empty
            : $"<p><a href=\"{encoder.Encode($"{BffPaths.CommerceApp}/?{Parameter}={Uri.EscapeDataString(current)}")}\">Open the store admin of {encoder.Encode(current)}</a></p>";
        return WritePageAsync(
            http, StatusCodes.Status409Conflict, "Store admin opened for another tenant", $"<p>{message}</p>{openCurrent}");
    }

    /// <summary>The 400 page for a repeated, empty or malformed launch parameter.</summary>
    public static Task WriteInvalidAsync(HttpContext http) =>
        WritePageAsync(http, StatusCodes.Status400BadRequest, "Invalid store admin link", "<p>Invalid store admin link.</p>");

    private static Task WritePageAsync(HttpContext http, int status, string title, string content)
    {
        var html = $"<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>{title}</title></head>"
            + $"<body><h1>{title}</h1>{content}<p><a href=\"/commerce\">Back to OneBiz</a></p></body></html>";
        var bytes = new UTF8Encoding(false).GetBytes(html);
        var response = http.Response;
        response.StatusCode = status;
        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength = bytes.Length;
        var headers = response.Headers;
        headers.CacheControl = "no-store";
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = PageCsp;
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "same-origin";
        return HttpMethods.IsHead(http.Request.Method) ? Task.CompletedTask : response.Body.WriteAsync(bytes, http.RequestAborted).AsTask();
    }

    /// <summary>
    /// An admin HTML document must not be framed: <c>X-Frame-Options</c> becomes <c>DENY</c> (the store sends
    /// <c>SAMEORIGIN</c>) and <c>frame-ancestors 'none'</c> is added as one more policy next to the store's own, which
    /// stays: a browser enforces every <c>Content-Security-Policy</c> header it receives.
    /// </summary>
    public static void ProtectFromFraming(IHeaderDictionary headers)
    {
        headers.XFrameOptions = "DENY";
        headers.Append(HeaderNames.ContentSecurityPolicy, FrameAncestorsNone);
    }
}

/// <summary>
/// Answers the launch check before the plan and role policies: a user whose current tenant lacks the plan or the role
/// still learns that the tab targets another tenant. Applies to GET and HEAD of <c>/apps/commerce/app/**</c> that carry
/// <c>onebiz-tenant</c>; everything else passes unchanged. An anonymous request is not answered here (the authorization
/// step challenges it and the return URL keeps the parameter).
/// </summary>
internal sealed class CommerceAdminLaunchMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http)
    {
        var request = http.Request;
        if ((!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
            || !request.Path.StartsWithSegments(BffPaths.CommerceApp))
        {
            await next(http);
            return;
        }

        var launch = CommerceAdminLaunch.Parse(request.QueryString);
        if (!launch.Present)
        {
            await next(http);
            return;
        }

        if (!launch.IsValid)
        {
            await CommerceAdminLaunch.WriteInvalidAsync(http);
            return;
        }

        if (http.User.Identity?.IsAuthenticated != true)
        {
            await next(http);
            return;
        }

        // The same authenticated snapshot (cached for the request) that the proxy reads to pick the store and the injected tenant.
        var auth = await http.AuthenticateAsync();
        var current = auth.Succeeded && auth.Properties is not null ? TenantSelection.Get(auth.Properties) : null;
        if (!string.Equals(current, launch.Value, StringComparison.Ordinal))
        {
            await CommerceAdminLaunch.WriteMismatchAsync(http, launch.Value!, current);
            return;
        }

        http.Items[CommerceAdminLaunch.CheckedTenantItem] = launch.Value;
        await next(http);
    }
}

internal static class CommerceAdminLaunchExtensions
{
    public static IApplicationBuilder UseCommerceAdminLaunchCheck(this IApplicationBuilder app) =>
        app.UseMiddleware<CommerceAdminLaunchMiddleware>();
}
