using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using OneBiz.Contracts;
using OneBiz.Gateway.Auth;

namespace OneBiz.Gateway.Bff;

/// <summary>
/// The BFF surface for the frontend: login, logout, who am I, switch tenant.
/// </summary>
internal static class BffEndpoints
{
    public static IEndpointRouteBuilder MapBffEndpoints(this IEndpointRouteBuilder routes)
    {
        var bff = routes.MapGroup(BffPaths.Bff);

        bff.MapGet("/login", Login);
        bff.MapGet("/logout", Logout).RequireAuthorization();
        bff.MapGet("/user", GetUser);
        bff.MapPost("/tenant", SwitchTenant).RequireAuthorization();

        // Called by Keycloak, not by the browser: no cookie, no CSRF header, no antiforgery token.
        // Trust comes from the signed logout token instead.
        bff.MapPost("/backchannel-logout", BackchannelLogout).DisableAntiforgery();

        return routes;
    }

    // Browser navigation, not fetch: redirects to Keycloak and back to returnUrl.
    private static ChallengeHttpResult Login(string? returnUrl) =>
        TypedResults.Challenge(
            new AuthenticationProperties { RedirectUri = LocalOrRoot(returnUrl) },
            [OpenIdConnectDefaults.AuthenticationScheme]);

    // A plain link, so it carries no CSRF header. Instead the caller must know the session id (sid),
    // which only our own frontend gets from /bff/user. A foreign site cannot log the user out.
    private static Results<SignOutHttpResult, BadRequest<string>> Logout(ClaimsPrincipal user, string? sid)
    {
        if (sid is null || sid != user.FindFirstValue(OidcClaims.SessionId))
        {
            return TypedResults.BadRequest("Invalid sid.");
        }

        // Clears the local session and sends the browser to Keycloak's end_session endpoint (RP-initiated logout).
        return TypedResults.SignOut(
            new AuthenticationProperties { RedirectUri = "/" },
            [CookieAuthenticationDefaults.AuthenticationScheme, OpenIdConnectDefaults.AuthenticationScheme]);
    }

    private static async Task<Results<Ok<BffUser>, UnauthorizedHttpResult>> GetUser(ClaimsPrincipal user, HttpContext context)
    {
        if (user.Identity?.IsAuthenticated != true)
        {
            return TypedResults.Unauthorized();
        }

        // Already done by the authentication middleware for this request; here we need its properties (tenant).
        var auth = await context.AuthenticateAsync();
        var sid = user.FindFirstValue(OidcClaims.SessionId);
        var tenant = auth.Properties is null ? null : TenantSelection.Get(auth.Properties);
        return TypedResults.Ok(new BffUser(
            UserId: user.FindFirstValue(OidcClaims.Subject) ?? string.Empty,
            UserName: user.Identity?.Name,
            Email: user.FindFirstValue(OidcClaims.Email),
            Tenant: tenant,
            Tenants: TenantClaims.Tenants(user),
            LogoutUrl: $"{BffPaths.Logout}?sid={Uri.EscapeDataString(sid ?? string.Empty)}",
            // A hint for the shell (which links to show): the tenant-admin role in the currently selected tenant, read from
            // the server-side access token (false without a selected tenant). The gateway, the store admin proxy and the
            // site sign-in decide access on their own, whatever the shell shows.
            IsTenantAdmin: tenant is not null
                && TenantClaims.HasRole(auth.Properties?.GetTokenValue("access_token"), tenant, TenantRoles.TenantAdmin)));
    }

    // OpenID Connect Back-Channel Logout 1.0: Keycloak POSTs a signed logout_token when the user's
    // SSO session ends (logout elsewhere, admin action, session expiry). We delete the matching session.
    private static async Task<Results<Ok, BadRequest>> BackchannelLogout(
        [FromForm(Name = "logout_token")] string? logoutToken,
        BackchannelLogoutValidator validator,
        DistributedCacheTicketStore sessions,
        ILogger<BffLog> logger,
        CancellationToken cancellationToken)
    {
        var sid = logoutToken is null ? null : await validator.ValidateAsync(logoutToken, cancellationToken);
        if (sid is null)
        {
            return TypedResults.BadRequest();
        }

        var removed = await sessions.RemoveBySessionIdAsync(sid, cancellationToken);
        BffLog.BackchannelLogout(logger, sid, removed);

        // 200 even if the session was already gone: the result Keycloak needs is "this sid is logged out".
        return TypedResults.Ok();
    }

    private static async Task<Results<NoContent, UnauthorizedHttpResult, ProblemHttpResult>> SwitchTenant(
        HttpContext context, SwitchTenantRequest request, SessionTenantStore sessionTenants)
    {
        var auth = await context.AuthenticateAsync();
        if (!auth.Succeeded || auth.Principal is null || auth.Properties is null)
        {
            return TypedResults.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.Tenant))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "A tenant is required");
        }

        if (!TenantClaims.Tenants(auth.Principal).Contains(request.Tenant, StringComparer.Ordinal))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Not a member of this tenant");
        }

        // A session without an id was created before the selection moved out of the ticket: log in again.
        if (TenantSelection.GetSessionId(auth.Properties) is not { } sessionId)
        {
            return TypedResults.Unauthorized();
        }

        if (string.Equals(TenantSelection.Get(auth.Properties), request.Tenant, StringComparison.Ordinal))
        {
            return TypedResults.NoContent();
        }

        // Only the selection is written; the ticket (tokens) is not rewritten, so a concurrent refresh or renewal
        // cannot be undone by the switch and cannot undo it. No new login: Keycloak is not involved.
        await sessionTenants.SetAsync(sessionId, request.Tenant, context.RequestAborted);
        TenantSelection.Set(auth.Properties, request.Tenant);
        return TypedResults.NoContent();
    }

    private static string LocalOrRoot(string? returnUrl) =>
        returnUrl is not null && returnUrl.StartsWith('/') && !returnUrl.StartsWith("//", StringComparison.Ordinal)
            && !returnUrl.StartsWith("/\\", StringComparison.Ordinal)
            ? returnUrl
            : "/";
}

internal sealed record SwitchTenantRequest(string? Tenant);

internal sealed record BffUser(
    string UserId,
    string? UserName,
    string? Email,
    string? Tenant,
    IReadOnlyList<string> Tenants,
    string LogoutUrl,
    bool IsTenantAdmin);
