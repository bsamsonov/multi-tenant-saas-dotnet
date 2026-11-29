using Npgsql;
using OneBiz.Contracts;
using Polly.CircuitBreaker;
using Polly.Timeout;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace OneBiz.Platform.Websites;

/// <summary>
/// Wolverine handlers that trigger desired-state website reconciliation when a tenant is created or its
/// subscription changes. Events are triggers only; the reconciler re-reads current state from PostgreSQL.
/// </summary>
[WolverineHandler]
public static class SiteProvisioningHandlers
{
    public static Task Handle(TenantCreated message, ISiteReconciler reconciler, CancellationToken cancellationToken) =>
        reconciler.ReconcileAsync(message.TenantId, cancellationToken);

    public static Task Handle(SubscriptionChanged message, ISiteReconciler reconciler, CancellationToken cancellationToken) =>
        reconciler.ReconcileAsync(message.TenantId, cancellationToken);

    /// <summary>Upper bound for the depth of the inner-exception chain that <see cref="IsTransient"/> inspects.</summary>
    private const int MaxExceptionDepth = 8;

    /// <summary>
    /// The failures worth retrying, matching the retry rule in <see cref="Configure"/>: 5xx, network, timeout and open-circuit
    /// errors, plus transient PostgreSQL failures (<see cref="NpgsqlException.IsTransient"/>: dropped connection, timeout, exhausted pool)
    /// that surface while a tenant or sites-client advisory lock is taken or the tenant state is read. A 4xx rejection will not heal by waiting.
    /// The inner-exception chain (and every branch of an <see cref="AggregateException"/>) is inspected down to a bounded depth,
    /// because the Aspire-enriched EF context wraps a transient Npgsql failure in a <c>RetryLimitExceededException</c>,
    /// and EF can wrap it in a <c>DbUpdateException</c> or <c>InvalidOperationException</c>.
    /// </summary>
    internal static bool IsTransient(Exception exception) => IsTransient(exception, 0);

    private static bool IsTransient(Exception exception, int depth)
    {
        switch (exception)
        {
            case WebsiteProvisioningException failure:
                // A status code is authoritative: a 4xx stays permanent whatever it wraps.
                return failure.StatusCode is null || (int)failure.StatusCode >= 500;
            case HttpRequestException or TimeoutException or TimeoutRejectedException or BrokenCircuitException:
                return true;
            case NpgsqlException { IsTransient: true }:
                return true;
            case TaskCanceledException { InnerException: TimeoutException }:
                return true;
        }

        if (depth >= MaxExceptionDepth)
        {
            return false;
        }

        if (exception is AggregateException aggregate)
        {
            return aggregate.InnerExceptions.Any(inner => IsTransient(inner, depth + 1));
        }

        return exception.InnerException is { } next && IsTransient(next, depth + 1);
    }

    /// <summary>
    /// Handler-scoped retry policy (not global): transient 5xx / network / timeout / open-circuit failures retry
    /// with cooldown before moving to the error queue; 4xx rejections move straight to the error queue.
    /// </summary>
    public static void Configure(HandlerChain chain)
    {
        chain.OnException<WebsiteProvisioningException>(ex => ex.StatusCode is { } code && (int)code is >= 400 and < 500)
            .MoveToErrorQueue();

        chain.OnException<WebsiteProvisioningException>(ex => ex.StatusCode is null || (int)ex.StatusCode >= 500)
            .Or<HttpRequestException>()
            .Or<TimeoutException>()
            .Or<TimeoutRejectedException>()
            .Or<BrokenCircuitException>()
            .Or<TaskCanceledException>(ex => ex.InnerException is TimeoutException)
            .RetryWithCooldown(
                TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(10),
                TimeSpan.FromSeconds(30))
            .Then.MoveToErrorQueue();
    }
}
