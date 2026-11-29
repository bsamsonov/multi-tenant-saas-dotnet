using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;

namespace OneBiz.Gateway.Auth;

/// <summary>
/// Silent refresh on the server side. On every request the cookie handler loads the session;
/// if the access token expires within a minute, this swaps it for a new one using the refresh token.
/// If Keycloak refuses (session ended, user disabled), the session is dropped and the user logs in again.
/// </summary>
internal sealed partial class TokenRefresher(
    IOptionsMonitor<OpenIdConnectOptions> oidcOptions,
    SessionTenantStore sessionTenants,
    TimeProvider time,
    ILogger<TokenRefresher> logger)
{
    private static readonly TimeSpan RefreshBefore = TimeSpan.FromMinutes(1);

    public async Task RefreshIfNeededAsync(CookieValidatePrincipalContext context)
    {
        var expiresAt = context.Properties.GetTokenValue("expires_at");
        if (!DateTimeOffset.TryParse(expiresAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var expires)
            || expires - time.GetUtcNow() > RefreshBefore)
        {
            return;
        }

        var refreshToken = context.Properties.GetTokenValue("refresh_token");
        var tokens = refreshToken is null ? null : await RequestNewTokensAsync(refreshToken, context.HttpContext.RequestAborted);
        if (tokens is null)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return;
        }

        context.Properties.UpdateTokenValue("access_token", tokens.AccessToken);
        if (TenantSelection.Get(context.Properties) is { } tenant && !TenantClaims.HasMembership(tokens.AccessToken, tenant))
        {
            // The selection lives apart from the ticket, so the renewal below would not persist its removal. Remove it
            // there, but only while it still holds this tenant: a switch made meanwhile in another tab stays.
            if (TenantSelection.GetSessionId(context.Properties) is { } sessionId)
            {
                await sessionTenants.ClearIfAsync(sessionId, tenant, context.HttpContext.RequestAborted);
            }

            TenantSelection.Clear(context.Properties);
        }

        if (tokens.RefreshToken is not null)
        {
            context.Properties.UpdateTokenValue("refresh_token", tokens.RefreshToken);
        }

        if (tokens.IdToken is not null)
        {
            context.Properties.UpdateTokenValue("id_token", tokens.IdToken);
        }

        var newExpiry = time.GetUtcNow().AddSeconds(tokens.ExpiresIn);
        context.Properties.UpdateTokenValue("expires_at", newExpiry.ToString("o", CultureInfo.InvariantCulture));

        // Write the updated ticket back to the session store.
        context.ShouldRenew = true;
        LogRefreshed(logger, newExpiry);
    }

    private async Task<TokenResponse?> RequestNewTokensAsync(string refreshToken, CancellationToken cancellationToken)
    {
        var options = oidcOptions.Get(OpenIdConnectDefaults.AuthenticationScheme);
        var configuration = await options.ConfigurationManager!.GetConfigurationAsync(cancellationToken);

        using var request = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = options.ClientId!,
            ["client_secret"] = options.ClientSecret!,
        });

        // Backchannel is the HttpClient the OIDC handler itself uses to talk to Keycloak.
        using var response = await options.Backchannel.PostAsync(
            new Uri(configuration.TokenEndpoint), request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            LogRefreshFailed(logger, (int)response.StatusCode);
            return null;
        }

        return await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Access token refreshed, new expiry {Expiry}")]
    private static partial void LogRefreshed(ILogger logger, DateTimeOffset expiry);

    [LoggerMessage(Level = LogLevel.Information, Message = "Token refresh failed with status {Status}, session dropped")]
    private static partial void LogRefreshFailed(ILogger logger, int status);

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("id_token")] string? IdToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}
