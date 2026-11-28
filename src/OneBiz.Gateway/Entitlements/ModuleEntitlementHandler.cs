using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using OneBiz.Gateway.Auth;
using Polly.CircuitBreaker;
using Polly.Timeout;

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
        if (!auth.Succeeded || string.IsNullOrWhiteSpace(tenant) || string.IsNullOrWhiteSpace(accessToken))
        {
            Deny(new ModuleDenial(requirement.Module, null, null));
            return;
        }

        try
        {
            var entitlements = await source.GetAsync(tenant, accessToken, http.RequestAborted);
            if (entitlements.Tenant == tenant && EntitlementRules.HasModule(entitlements, requirement.Module))
            {
                context.Succeed(requirement);
                return;
            }

            var plans = await source.GetPlansAsync(accessToken, http.RequestAborted);
            Deny(new ModuleDenial(requirement.Module, entitlements.PlanCode,
                EntitlementRules.UpgradeTo(plans, requirement.Module)));
        }
        catch (HttpRequestException exception)
        {
            DenyUnavailable(exception.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? StatusCodes.Status403Forbidden : StatusCodes.Status503ServiceUnavailable);
        }
        catch (JsonException)
        {
            DenyUnavailable(StatusCodes.Status503ServiceUnavailable);
        }
        catch (TimeoutRejectedException)
        {
            DenyUnavailable(StatusCodes.Status503ServiceUnavailable);
        }
        catch (BrokenCircuitException)
        {
            DenyUnavailable(StatusCodes.Status503ServiceUnavailable);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            DenyUnavailable(StatusCodes.Status503ServiceUnavailable);
        }

        void Deny(ModuleDenial denial)
        {
            http.Items[typeof(ModuleDenial)] = denial;
            context.Fail(new AuthorizationFailureReason(this, "Module entitlement denied."));
        }

        void DenyUnavailable(int status) => Deny(new ModuleDenial(requirement.Module, null, null, status, true));
    }
}

/// <summary>Keeps the denial details within this request; no failed lookup is written to the shared cache.</summary>
internal sealed record ModuleDenial(
    string Module, string? CurrentPlan, string? UpgradeTo,
    int StatusCode = StatusCodes.Status403Forbidden, bool Unavailable = false);
