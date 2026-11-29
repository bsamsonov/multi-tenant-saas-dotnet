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

    /// <summary>
    /// The failures worth retrying, matching the retry rule in <see cref="Configure"/>: 5xx, network, timeout and open-circuit
    /// errors, plus transient PostgreSQL failures (<see cref="NpgsqlException.IsTransient"/>: dropped connection, timeout, exhausted pool)
    /// that surface while a tenant or sites-client advisory lock is taken. A 4xx rejection will not heal by waiting.
    /// </summary>
    internal static bool IsTransient(Exception exception) => exception switch
    {
        WebsiteProvisioningException failure => failure.StatusCode is null || (int)failure.StatusCode >= 500,
        HttpRequestException or TimeoutException or TimeoutRejectedException or BrokenCircuitException => true,
        NpgsqlException { IsTransient: true } => true,
        TaskCanceledException canceled => canceled.InnerException is TimeoutException,
        _ => false,
    };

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
