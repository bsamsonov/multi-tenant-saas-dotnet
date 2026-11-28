using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OneBiz.Gateway.Commerce;

/// <summary>
/// Ties a loaded Medusa admin dashboard to the tenant it was opened for. The selected tenant lives in the session, so
/// without this a dashboard opened for one tenant would silently keep working against another after the user switches
/// tenants in a second tab. The gateway adds a small script to every HTML page of the dashboard that makes
/// <c>fetch</c> send <c>X-OneBiz-Admin-Tenant: &lt;tenant&gt;</c> on same-origin calls to <c>/apps/commerce/admin/</c> and
/// <c>/apps/commerce/auth/</c>; the admin route compares it with the session's current selection and answers 409 when
/// they differ. The header is a consistency check, not a credential: the session and the role checks still decide access.
/// </summary>
internal static partial class CommerceAdminTenantBinding
{
    public const string HeaderName = "X-OneBiz-Admin-Tenant";

    [GeneratedRegex(@"<head(\s[^>]*)?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HeadTag();

    [GeneratedRegex(@"<script", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ScriptTag();

    /// <summary>The tenant must be the one in the header, byte for byte; a missing or repeated header never matches.</summary>
    public static bool Matches(HttpRequest request, string tenant) =>
        request.Headers.TryGetValue(HeaderName, out var values)
        && values.Count == 1
        && string.Equals(values[0], tenant, StringComparison.Ordinal);

    /// <summary>
    /// Inserts the script right after <c>&lt;head&gt;</c>, or before the first <c>&lt;script</c> when the page has no head
    /// tag. A page with neither is returned unchanged: its calls then carry no header and are refused (fails closed).
    /// </summary>
    public static string Inject(string html, string tenant)
    {
        var script = Script(tenant);
        var head = HeadTag().Match(html);
        if (head.Success)
        {
            return html.Insert(head.Index + head.Length, script);
        }

        var first = ScriptTag().Match(html);
        return first.Success ? html.Insert(first.Index, script) : html;
    }

    public static byte[] Encode(string html) => new UTF8Encoding(false).GetBytes(html);

    internal static string Script(string tenant)
    {
        // The default JSON encoder escapes "<", ">" and quotes, so no tenant value could ever close the script element.
        var tenantJson = JsonSerializer.Serialize(tenant);
        var headerJson = JsonSerializer.Serialize(HeaderName);
        return ScriptTemplate.Replace("__TENANT__", tenantJson, StringComparison.Ordinal)
            .Replace("__HEADER__", headerJson, StringComparison.Ordinal);
    }

    private const string ScriptTemplate = """
            <script>(function(){var T=__TENANT__,H=__HEADER__,P=["/apps/commerce/admin/","/apps/commerce/auth/"],f=window.fetch;
            window.fetch=function(input,init){try{var isReq=typeof Request!=="undefined"&&input instanceof Request;
            var u=new URL(isReq?input.url:String(input),location.href);
            if(u.origin===location.origin&&P.some(function(p){return u.pathname.indexOf(p)===0;})){
            var h=new Headers(init&&init.headers?init.headers:(isReq?input.headers:undefined));h.set(H,T);
            init=Object.assign({},init,{headers:h});}}catch(e){}
            return f.call(this,input,init);};})();</script>
            """;
}
