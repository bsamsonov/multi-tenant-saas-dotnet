using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using OneBiz.Gateway.Auth;
using Polly.CircuitBreaker;
using Polly.Timeout;
using StackExchange.Redis;

namespace OneBiz.Gateway.Entitlements;

internal sealed record ModuleEntitlementRequirement(string Module) : IAuthorizationRequirement;

/// <summary>Uses the server-side session tenant, so browser headers cannot widen module access.</summary>
internal sealed class ModuleEntitlementHandler(IEntitlementSource source)
    : AuthorizationHandler<ModuleEntitlementRequirement>
{
    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context, ModuleEntitlementRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated != true || context.Resource is not HttpContext http)
        {
            return;
        }

        var auth = await http.AuthenticateAsync();
        var tenant = auth.Properties is null ? null : TenantSelection.Get(auth.Properties);
        var accessToken = auth.Properties?.GetTokenValue("access_token");
        if (!auth.Succeeded || string.IsNullOrWhiteSpace(tenant) || string.IsNullOrWhiteSpace(accessToken)
            || !TenantClaims.HasMembership(accessToken, tenant))
        {
            Deny(new ModuleDenial(requirement.Module, null, null, MissingMembership: true));
            return;
        }

        TenantEntitlements entitlements;
        try
        {
            entitlements = await RequestTenantEntitlements.GetAsync(http, source, tenant, accessToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or TimeoutRejectedException
            or BrokenCircuitException or RedisException
            || (exception is OperationCanceledException && !http.RequestAborted.IsCancellationRequested))
        {
            var status = exception is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }
                ? StatusCodes.Status403Forbidden : StatusCodes.Status503ServiceUnavailable;
            Deny(new ModuleDenial(requirement.Module, null, null, status, Unavailable: true));
            return;
        }

        if (entitlements.Tenant == tenant && EntitlementRules.HasModule(entitlements, requirement.Module))
        {
            context.Succeed(requirement);
            return;
        }

        string? upgradeTo = null;
        try
        {
            var plans = await source.GetPlansAsync(accessToken, http.RequestAborted);
            upgradeTo = EntitlementRules.UpgradeTo(plans, requirement.Module);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !http.RequestAborted.IsCancellationRequested)
        {
            // The catalog only supplies upgrade advice. The plan already determines the denial.
        }

        Deny(new ModuleDenial(requirement.Module, entitlements.PlanCode, upgradeTo));

        void Deny(ModuleDenial denial)
        {
            http.Items[typeof(ModuleDenial)] = denial;
            context.Fail(new AuthorizationFailureReason(this, "Module entitlement denied."));
        }
    }
}

/// <summary>Keeps the denial details within this request; no failed lookup is written to the shared cache.</summary>
internal sealed record ModuleDenial(
    string Module, string? CurrentPlan, string? UpgradeTo,
    int StatusCode = StatusCodes.Status403Forbidden, bool Unavailable = false, bool MissingMembership = false);
