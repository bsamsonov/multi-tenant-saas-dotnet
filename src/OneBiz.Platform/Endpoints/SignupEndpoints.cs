using System.Collections.Frozen;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OneBiz.Contracts;
using OneBiz.Platform.Data;
using OneBiz.Platform.Provisioning;
using Wolverine.EntityFrameworkCore;
using Wolverine.Runtime;

namespace OneBiz.Platform.Endpoints;

/// <summary>
/// Self-service signup: a logged-in user creates a business. The result is a Keycloak organization with the user
/// as a member, a tenant row with a <c>free</c> subscription, and <c>tenant.created</c> in the outbox.
/// </summary>
/// <remarks>
/// There is no distributed transaction across Keycloak and PostgreSQL, so the order decides what a failure leaves
/// behind. The organization comes first and the database last: an organization without a tenant row is harmless
/// (requests for it get "Tenant is not provisioned") and is deleted as compensation, while a tenant row without an
/// organization would be a tenant nobody can log in to. The database step is a single local transaction: tenant,
/// subscription and event commit together or not at all.
/// </remarks>
internal static partial class SignupEndpoints
{
    private const string LogCategory = "OneBiz.Platform.Signup";

    /// <summary>Names that would collide with routes, hostnames or the product itself if a tenant took them.</summary>
    private static readonly FrozenSet<string> ReservedSlugs =
        FrozenSet.Create(
            StringComparer.Ordinal,
            "admin", "alive", "api", "app", "apps", "bff", "health", "host", "onebiz", "platform", "sites", "www");

    public static IEndpointRouteBuilder MapSignupEndpoints(this IEndpointRouteBuilder routes)
    {
        // Location points at /api/tenants/{slug}. A GET for it is not part of this step; the shell reads the
        // current tenant from GET /api/tenant after re-login.
        routes.MapPost("/tenants", SignUpAsync).WithName("SignUp");
        return routes;
    }

    private static async Task<Results<Created<SignupResponse>, ValidationProblem, ProblemHttpResult>> SignUpAsync(
        SignupRequest request, ClaimsPrincipal user, PlatformDbContext db, IOrganizationDirectory organizations,
        TimeProvider time, IWolverineRuntime messaging, ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        // Membership and the event need the caller's identity provider id. A token without it cannot own a
        // tenant; this is about the caller, not the body, hence 403 rather than a validation error.
        var userId = user.FindFirstValue("sub");
        if (string.IsNullOrWhiteSpace(userId))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden,
                title: "Signup requires a user identity", detail: "The access token has no 'sub' claim.");
        }

        var errors = Validate(request, out var slug, out var name);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        // Cheap pre-check (the catalog has no RLS). The unique index still decides races, see below.
        if (await db.Tenants.AnyAsync(t => t.Slug == slug, cancellationToken))
        {
            return SlugTaken();
        }

        var logger = loggerFactory.CreateLogger(LogCategory);

        string organizationId;
        try
        {
            organizationId = await organizations.CreateAsync(slug, name, cancellationToken);
        }
        catch (OrganizationExistsException)
        {
            return SlugTaken();
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogCreateOrganizationFailed(logger, exception, slug);
            return IdentityProviderFailed();
        }

        try
        {
            await organizations.AddMemberAsync(organizationId, userId, cancellationToken);
        }
        catch (Exception exception)
        {
            await CompensateAsync(organizations, organizationId, slug, logger);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            LogAddMemberFailed(logger, exception, slug);
            return IdentityProviderFailed();
        }

        var tenantId = Guid.CreateVersion7();
        var now = time.GetUtcNow();
        var notificationEmail = VerifiedEmail(user);
        DbContextOutbox<PlatformDbContext>? outbox = null;
        try
        {
            await db.Database.CreateExecutionStrategy().ExecuteInTransactionAsync(async ct =>
            {
                // A retry must not reuse envelopes from a rolled-back attempt.
                db.ChangeTracker.Clear();
                outbox = new DbContextOutbox<PlatformDbContext>(messaging, db, []);

                // onebiz_app has no INSERT on tenants (ADR-003). The SECURITY DEFINER function is the only way in,
                // and it sets app.tenant_id for its own subscription insert. The connection interceptor has set
                // an empty tenant here (no TenantContext on this route), and the function restores that on exit.
                await db.Database.ExecuteSqlAsync(
                    $"SELECT provision_tenant({tenantId}, {slug}, {name}, {PlanCatalog.Free}, {now}, {notificationEmail})", ct);
                await outbox.PublishAsync(new TenantCreated(Guid.CreateVersion7(), tenantId, now,
                    new TenantCreatedPayload(slug, name, PlanCatalog.Free, userId)));
                await db.SaveChangesAsync(ct);
            }, // If the commit acknowledgment is lost, the tenant row proves the outbox committed with it.
            ct => db.Tenants.AnyAsync(t => t.Id == tenantId, ct),
            cancellationToken);
        }
        catch (Exception exception)
        {
            var slugRace = IsUniqueViolation(exception);
            // Delete the organization only when the tenant row is certainly absent: a failure can also come after
            // the commit, and a tenant without its organization is worse than an orphaned organization.
            if (slugRace || await TenantIsAbsentAsync(db, tenantId, slug, logger))
            {
                await CompensateAsync(organizations, organizationId, slug, logger);
            }

            if (slugRace)
            {
                return SlugTaken();
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            LogProvisionTenantFailed(logger, exception, slug);
            return TypedResults.Problem(statusCode: StatusCodes.Status500InternalServerError,
                title: "Tenant could not be created");
        }

        // The tenant is committed from here on. The envelope is already stored, so a flush failure only delays
        // delivery until the durability agent picks it up; it must not turn a created tenant into an error.
        try
        {
            await outbox!.FlushOutgoingMessagesAsync();
        }
        catch (Exception exception)
        {
            LogFlushFailed(logger, exception, slug);
        }

        return TypedResults.Created($"/api/tenants/{slug}", new SignupResponse(tenantId, slug, name, PlanCatalog.Free));
    }

    /// <summary>
    /// Reads the caller's email claim only when the identity provider marked it verified,
    /// avoiding operational mail to unverified addresses.
    /// </summary>
    private static string? VerifiedEmail(ClaimsPrincipal user)
    {
        if (!string.Equals(user.FindFirstValue("email_verified"), "true", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var email = user.FindFirstValue("email")?.Trim();
        return string.IsNullOrEmpty(email) || email.Length > 320 || email.Any(char.IsControl) ? null : email;
    }

    private static Dictionary<string, string[]> Validate(SignupRequest request, out string slug, out string name)
    {
        var errors = new Dictionary<string, string[]>();
        slug = request.Slug ?? string.Empty;
        name = request.Name?.Trim() ?? string.Empty;

        if (!SlugPattern().IsMatch(slug) || slug.Contains("--", StringComparison.Ordinal))
        {
            errors["slug"] = ["Use 3 to 40 lowercase letters, digits and single hyphens; start and end with a letter or digit."];
        }
        else if (ReservedSlugs.Contains(slug))
        {
            errors["slug"] = ["This slug is reserved."];
        }

        if (name.Length is < 1 or > 100 || name.Any(char.IsControl))
        {
            errors["name"] = ["Name must be 1 to 100 characters without control characters."];
        }

        return errors;
    }

    /// <summary>The same rule as in <c>provision_tenant</c>. <c>\z</c>, not <c>$</c>: .NET's <c>$</c> also matches
    /// before a trailing newline.</summary>
    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]{1,38}[a-z0-9])\z", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();

    private static bool IsUniqueViolation(Exception exception) =>
        exception is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }
            or DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } };

    private static async Task<bool> TenantIsAbsentAsync(PlatformDbContext db, Guid tenantId, string slug, ILogger logger)
    {
        try
        {
            return !await db.Tenants.AnyAsync(t => t.Id == tenantId, CancellationToken.None);
        }
        catch (Exception exception)
        {
            LogTenantStateUnknown(logger, exception, slug);
            return false;
        }
    }

    /// <summary>Best effort and not cancellable: the caller may be gone, the orphan should still go.</summary>
    private static async Task CompensateAsync(IOrganizationDirectory organizations, string organizationId, string slug, ILogger logger)
    {
        try
        {
            await organizations.DeleteAsync(organizationId, CancellationToken.None);
        }
        catch (Exception exception)
        {
            LogCompensationFailed(logger, exception, organizationId, slug);
        }
    }

    private static ProblemHttpResult SlugTaken() => TypedResults.Problem(
        statusCode: StatusCodes.Status409Conflict, title: "Tenant slug is taken");

    private static ProblemHttpResult IdentityProviderFailed() => TypedResults.Problem(
        statusCode: StatusCodes.Status502BadGateway, title: "Identity provider could not create the organization");

    [LoggerMessage(Level = LogLevel.Error, Message = "Creating the organization for tenant {Slug} failed")]
    private static partial void LogCreateOrganizationFailed(ILogger logger, Exception exception, string slug);

    [LoggerMessage(Level = LogLevel.Error, Message = "Adding the user to the organization of tenant {Slug} failed")]
    private static partial void LogAddMemberFailed(ILogger logger, Exception exception, string slug);

    [LoggerMessage(Level = LogLevel.Error, Message = "Provisioning tenant {Slug} in the database failed")]
    private static partial void LogProvisionTenantFailed(ILogger logger, Exception exception, string slug);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Could not tell whether tenant {Slug} was committed; its organization is kept")]
    private static partial void LogTenantStateUnknown(ILogger logger, Exception exception, string slug);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Compensation failed: organization {OrganizationId} of tenant {Slug} is orphaned and must be deleted manually")]
    private static partial void LogCompensationFailed(ILogger logger, Exception exception, string organizationId, string slug);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant {Slug} was created, but flushing tenant.created failed; the outbox will retry")]
    private static partial void LogFlushFailed(ILogger logger, Exception exception, string slug);
}

internal sealed record SignupRequest(string? Slug, string? Name);

internal sealed record SignupResponse(Guid Id, string Slug, string Name, string Plan);
