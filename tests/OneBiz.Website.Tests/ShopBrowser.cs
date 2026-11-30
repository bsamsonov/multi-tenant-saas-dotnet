using System.Net;
using System.Text.RegularExpressions;

namespace OneBiz.Website.Tests;

internal sealed record ShopResponse(HttpStatusCode Status, string Body, HttpResponseMessage Message, IReadOnlyList<string> SetCookies)
{
    public string? Location => Message.Headers.Location?.OriginalString;

    public string? Header(string name) =>
        Message.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    /// <summary>The raw Set-Cookie line of a cookie name, or null.</summary>
    public string? SetCookie(string name) =>
        SetCookies.FirstOrDefault(c => c.StartsWith(name + "=", StringComparison.Ordinal));
}

/// <summary>A tiny cookie-keeping browser for one site: it follows no redirects and sends back the cookies the site set.</summary>
internal sealed partial class ShopBrowser(HttpClient client) : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public Dictionary<string, string> Cookies { get; } = new(StringComparer.Ordinal);

    public async Task<ShopResponse> GetAsync(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        return await SendAsync(request);
    }

    public async Task<ShopResponse> PostAsync(string path, IEnumerable<KeyValuePair<string, string>> fields)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(fields) };
        return await SendAsync(request);
    }

    /// <summary>Loads a page, reads its antiforgery token and posts the form with it.</summary>
    public async Task<ShopResponse> PostWithTokenAsync(string tokenPage, string path, params (string Name, string Value)[] fields)
    {
        var token = await GetTokenAsync(tokenPage);
        return await PostAsync(path, fields.Select(f => KeyValuePair.Create(f.Name, f.Value)).Append(KeyValuePair.Create("__RequestVerificationToken", token)));
    }

    public async Task<string> GetTokenAsync(string page)
    {
        var response = await GetAsync(page);
        return ExtractToken(response.Body) ?? throw new InvalidOperationException($"No antiforgery token on {page} (status {(int)response.Status}).");
    }

    public static string? ExtractToken(string html)
    {
        var match = TokenPattern().Match(html);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value) : null;
    }

    private async Task<ShopResponse> SendAsync(HttpRequestMessage request)
    {
        if (Cookies.Count > 0)
        {
            request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", Cookies.Select(c => c.Key + "=" + c.Value)));
        }

        var response = await client.SendAsync(request, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        var setCookies = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToList() : [];
        foreach (var line in setCookies)
        {
            var first = line.Split(';')[0];
            var separator = first.IndexOf('=', StringComparison.Ordinal);
            var name = first[..separator];
            var value = first[(separator + 1)..];
            var deleted = value.Length == 0 || line.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase);
            if (deleted)
            {
                Cookies.Remove(name);
            }
            else
            {
                Cookies[name] = value;
            }
        }

        return new ShopResponse(response.StatusCode, body, response, setCookies);
    }

    public void Dispose() => client.Dispose();

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex TokenPattern();
}
