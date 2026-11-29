using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using OneBiz.Contracts;
using OneBiz.Platform.Auth;
using OneBiz.Platform.Billing;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;
using OneBiz.Platform.Tenancy;
using OneBiz.Platform.Websites;
using Wolverine.EntityFrameworkCore;
using Wolverine.Runtime;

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
        IWolverineRuntime messaging, IOptions<SiteSsoOptions> sites, CancellationToken cancellationToken)
    {
        if (!await db.Plans.AnyAsync(p => p.Code == request.PlanCode, cancellationToken))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["planCode"] = ["Unknown plan code."],
            });
        }

        DbContextOutbox<PlatformDbContext>? outbox = null;
        Guid? subscriptionId = null;
        Results<Ok<TenantResponse>, ValidationProblem, ProblemHttpResult> result;
        try
        {
            result = await db.Database.CreateExecutionStrategy().ExecuteInTransactionAsync(async ct =>
            {
                // A retry must not reuse Added entities from a rolled-back attempt.
                db.ChangeTracker.Clear();
                outbox = null;
                subscriptionId = null;

                // Acquire first so any concurrent commission lookup either finishes before now (old plan)
                // or waits until this transaction commits and reads the new subscription history.
                await PlanChangeLock.AcquireForPlanChangeAsync(db, tenant.Id, ct);

                var active = await db.Subscriptions.AsNoTracking()
                    .SingleOrDefaultAsync(s => s.Status == SubscriptionStatus.Active, ct);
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
                            .SetProperty(s => s.EndedAt, now), ct);
                    if (ended != 1)
                    {
                        return ConcurrentChange();
                    }
                }

                // ExecuteUpdate has already ended the old row in the database, so the insert below does not
                // trip the partial unique index on our own change.
                var subscription = new Subscription { TenantId = tenant.Id, PlanCode = request.PlanCode, StartedAt = now };
                db.Subscriptions.Add(subscription);

                // Each attempt gets a fresh envelope buffer enrolled in the request's tenant-scoped DbContext.
                outbox = new DbContextOutbox<PlatformDbContext>(messaging, db, []);
                await outbox.PublishAsync(new SubscriptionChanged(Guid.CreateVersion7(), tenant.Id, now,
                    new SubscriptionChangedPayload(tenant.Slug, subscription.PlanCode, active?.PlanCode, subscription.Id)));
                await db.SaveChangesAsync(ct);
                var response = await TenantEndpoints.ProjectAsync(tenant, db, sites.Value, ct);
                subscriptionId = subscription.Id;
                return TypedResults.Ok(response);
            }, // If the commit acknowledgment is lost, the new subscription also proves the outbox committed.
            ct => subscriptionId is { } id ? db.Subscriptions.AnyAsync(s => s.Id == id, ct) : Task.FromResult(false),
            cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return ConcurrentChange();
        }

        // The durable sender queues delivery in the background. Keeping this outside the strategy
        // prevents a flush failure from replaying a committed change.
        if (outbox is not null)
        {
            await outbox.FlushOutgoingMessagesAsync();
        }

        return result;
    }

    private static ProblemHttpResult ConcurrentChange() => TypedResults.Problem(
        statusCode: StatusCodes.Status409Conflict, title: "Plan was changed concurrently, retry");
}

internal sealed record ChangePlanRequest(string PlanCode);
