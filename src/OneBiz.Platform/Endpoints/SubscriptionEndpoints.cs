using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OneBiz.Platform.Auth;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;
using OneBiz.Platform.Tenancy;

namespace OneBiz.Platform.Endpoints;

internal static class SubscriptionEndpoints
{
    public static IEndpointRouteBuilder MapSubscriptionEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/subscription", ChangePlanAsync).RequireAuthorization(RealmRoles.TenantAdmin)
            .WithName("ChangePlan");
        return routes;
    }

    private static async Task<Results<Ok<TenantResponse>, ValidationProblem, ProblemHttpResult>> ChangePlanAsync(
        ChangePlanRequest request, TenantContext tenant, PlatformDbContext db, TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (!await db.Plans.AnyAsync(p => p.Code == request.PlanCode, cancellationToken))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["planCode"] = ["Unknown plan code."],
            });
        }

        try
        {
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                // A retry must not reuse Added entities from a rolled-back attempt.
                db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                var active = await db.Subscriptions.AsNoTracking()
                    .SingleOrDefaultAsync(s => s.Status == SubscriptionStatus.Active, cancellationToken);
                if (active?.PlanCode == request.PlanCode)
                {
                    return (Results<Ok<TenantResponse>, ValidationProblem, ProblemHttpResult>)TypedResults.Problem(
                        statusCode: StatusCodes.Status409Conflict, title: "Already on this plan");
                }

                var now = time.GetUtcNow();
                if (active is not null)
                {
                    // PostgreSQL rechecks this predicate after waiting for a concurrent updater.
                    // Only the winner ends the observed row; the index also arbitrates first subscriptions.
                    var ended = await db.Subscriptions
                        .Where(s => s.Id == active.Id && s.Status == SubscriptionStatus.Active)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(s => s.Status, SubscriptionStatus.Ended)
                            .SetProperty(s => s.EndedAt, now), cancellationToken);
                    if (ended != 1)
                    {
                        return ConcurrentChange();
                    }
                }

                // ExecuteUpdate has already ended the old row in the database, so the insert below does not
                // trip the partial unique index on our own change.
                db.Subscriptions.Add(new Subscription { TenantId = tenant.Id, PlanCode = request.PlanCode, StartedAt = now });
                await db.SaveChangesAsync(cancellationToken);
                var response = await TenantEndpoints.ProjectAsync(tenant, db, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return TypedResults.Ok(response);
            });
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return ConcurrentChange();
        }
    }

    private static ProblemHttpResult ConcurrentChange() => TypedResults.Problem(
        statusCode: StatusCodes.Status409Conflict, title: "Plan was changed concurrently, retry");
}

internal sealed record ChangePlanRequest(string PlanCode);
