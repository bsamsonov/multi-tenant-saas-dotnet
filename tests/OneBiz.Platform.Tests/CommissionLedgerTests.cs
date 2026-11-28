using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OneBiz.Contracts;
using OneBiz.Platform.Billing;
using OneBiz.Platform.Commerce;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Tests;

public sealed class CommissionLedgerTests(PlatformApiFactory factory) : IClassFixture<PlatformApiFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FreeTenantCaptureRecordsEntryWithAwayFromZeroRounding()
    {
        var (tenantId, slug) = await CreateTenantAsync(PlanCatalog.Free, new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        var orderId = $"ord_{Guid.NewGuid():N}";
        var placedAt = new DateTimeOffset(2026, 11, 10, 10, 0, 0, TimeSpan.Zero);

        await HandleAsync(new CommerceOrderPlaced(
            Guid.CreateVersion7(), slug, placedAt,
            new CommerceOrderPlacedPayload(orderId, 1, "buyer@example.test", "eur", 24.845m, null)));

        var firstEventId = Guid.CreateVersion7();
        var firstCaptureAt = new DateTimeOffset(2026, 11, 10, 10, 5, 0, TimeSpan.Zero);
        await HandleAsync(new CommercePaymentCaptured(
            firstEventId, slug, firstCaptureAt,
            new CommercePaymentCapturedPayload("pay_round_down", orderId, 12.345m, "eur", firstCaptureAt)));

        var secondEventId = Guid.CreateVersion7();
        var secondCaptureAt = new DateTimeOffset(2026, 11, 10, 10, 6, 0, TimeSpan.Zero);
        await HandleAsync(new CommercePaymentCaptured(
            secondEventId, slug, secondCaptureAt,
            new CommercePaymentCapturedPayload("pay_midpoint", orderId, 12.50m, "eur", secondCaptureAt)));

        await using var owner = factory.CreateOwnerContext();
        var entries = await owner.CommissionEntries.IgnoreQueryFilters()
            .Where(e => e.TenantId == tenantId)
            .OrderBy(e => e.CapturedAt)
            .ToListAsync(Ct);

        Assert.Equal(2, entries.Count);

        Assert.Equal(firstEventId, entries[0].SourceEventId);
        Assert.Equal("pay_round_down", entries[0].PaymentId);
        Assert.Equal(orderId, entries[0].OrderId);
        Assert.Equal("eur", entries[0].CurrencyCode);
        Assert.Equal(12.345m, entries[0].CapturedAmount);
        Assert.Equal(PlanCatalog.Free, entries[0].PlanCode);
        Assert.Equal(1.00m, entries[0].RatePercent);
        Assert.Equal(0.12m, entries[0].CommissionAmount);
        Assert.Equal(new DateOnly(2026, 11, 1), entries[0].Period);
        Assert.Equal(firstCaptureAt, entries[0].CapturedAt);
        Assert.Equal(PlatformApiFactory.Now, entries[0].RecordedAt);

        Assert.Equal(secondEventId, entries[1].SourceEventId);
        Assert.Equal("pay_midpoint", entries[1].PaymentId);
        Assert.Equal(12.50m, entries[1].CapturedAmount);
        Assert.Equal(PlanCatalog.Free, entries[1].PlanCode);
        Assert.Equal(1.00m, entries[1].RatePercent);
        Assert.Equal(0.13m, entries[1].CommissionAmount);
    }

    [Fact]
    public async Task DuplicateCaptureRecordsOnceWhilePartialCapturesOfSamePaymentRecordSeparately()
    {
        var (tenantId, slug) = await CreateTenantAsync(PlanCatalog.Free, new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        var orderId = $"ord_{Guid.NewGuid():N}";
        var paymentId = $"pay_{Guid.NewGuid():N}";
        var capturedAt = new DateTimeOffset(2026, 11, 12, 9, 0, 0, TimeSpan.Zero);

        await HandleAsync(new CommerceOrderPlaced(
            Guid.CreateVersion7(), slug, capturedAt.AddMinutes(-5),
            new CommerceOrderPlacedPayload(orderId, 1, null, "eur", 30.00m, null)));

        var firstCapture = new CommercePaymentCaptured(
            Guid.CreateVersion7(), slug, capturedAt,
            new CommercePaymentCapturedPayload(paymentId, orderId, 10.00m, "eur", capturedAt));
        var duplicateCapture = firstCapture with { Payload = firstCapture.Payload with { Amount = 999.00m } };

        await HandleAsync(firstCapture);
        await HandleAsync(duplicateCapture);

        var secondPartialCapture = new CommercePaymentCaptured(
            Guid.CreateVersion7(), slug, capturedAt.AddMinutes(2),
            new CommercePaymentCapturedPayload(paymentId, orderId, 20.00m, "eur", capturedAt.AddMinutes(2)));
        await HandleAsync(secondPartialCapture);

        await using var owner = factory.CreateOwnerContext();
        var entries = await owner.CommissionEntries.IgnoreQueryFilters()
            .Where(e => e.TenantId == tenantId)
            .OrderBy(e => e.CapturedAt)
            .ToListAsync(Ct);

        Assert.Equal(2, entries.Count);
        Assert.Equal(firstCapture.EventId, entries[0].SourceEventId);
        Assert.Equal(paymentId, entries[0].PaymentId);
        Assert.Equal(10.00m, entries[0].CapturedAmount);
        Assert.Equal(0.10m, entries[0].CommissionAmount);

        Assert.Equal(secondPartialCapture.EventId, entries[1].SourceEventId);
        Assert.Equal(paymentId, entries[1].PaymentId);
        Assert.Equal(20.00m, entries[1].CapturedAmount);
        Assert.Equal(0.20m, entries[1].CommissionAmount);
    }

    [Fact]
    public async Task CaptureBeforeOrderIsProjectedRecordsCommissionEntryOnce()
    {
        var (tenantId, slug) = await CreateTenantAsync(PlanCatalog.Free, new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        var orderId = $"ord_{Guid.NewGuid():N}";
        var paymentId = $"pay_{Guid.NewGuid():N}";
        var capturedAt = new DateTimeOffset(2026, 11, 14, 14, 0, 0, TimeSpan.Zero);
        var eventId = Guid.CreateVersion7();

        await HandleAsync(new CommercePaymentCaptured(
            eventId, slug, capturedAt,
            new CommercePaymentCapturedPayload(paymentId, orderId, 25.00m, "eur", capturedAt)));

        await using (var owner = factory.CreateOwnerContext())
        {
            var entry = await owner.CommissionEntries.IgnoreQueryFilters()
                .SingleAsync(e => e.TenantId == tenantId && e.SourceEventId == eventId, Ct);
            Assert.Equal(paymentId, entry.PaymentId);
            Assert.Equal(orderId, entry.OrderId);
            Assert.Equal(0.25m, entry.CommissionAmount);
        }

        // Projecting the order later drains the pending capture without creating a second ledger row.
        await HandleAsync(new CommerceOrderPlaced(
            Guid.CreateVersion7(), slug, capturedAt.AddMinutes(-5),
            new CommerceOrderPlacedPayload(orderId, 1, null, "eur", 25.00m, null)));

        await using var verifyOwner = factory.CreateOwnerContext();
        Assert.Equal(1, await verifyOwner.CommissionEntries.IgnoreQueryFilters()
            .CountAsync(e => e.TenantId == tenantId, Ct));
    }

    [Fact]
    public async Task PlanChangePreservesHistoricalRateEvenWhenOlderCaptureArrivesAfterChange()
    {
        var (tenantId, slug) = await CreateTenantAsync(PlanCatalog.Free, new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        var orderId = $"ord_{Guid.NewGuid():N}";

        await HandleAsync(new CommerceOrderPlaced(
            Guid.CreateVersion7(), slug, new DateTimeOffset(2026, 11, 5, 0, 0, 0, TimeSpan.Zero),
            new CommerceOrderPlacedPayload(orderId, 1, null, "eur", 300.00m, null)));

        var beforeChangeAt = new DateTimeOffset(2026, 11, 10, 10, 0, 0, TimeSpan.Zero);
        var beforeEventId = Guid.CreateVersion7();
        await HandleAsync(new CommercePaymentCaptured(
            beforeEventId, slug, beforeChangeAt,
            new CommercePaymentCapturedPayload("pay_before", orderId, 100.00m, "eur", beforeChangeAt)));

        // Change plan Free -> Growth at PlatformApiFactory.Now (2026-11-28T12:00:00Z).
        using var adminClient = factory.CreateClientFor([slug], roles: ["tenant-admin"]);
        using var changeResponse = await adminClient.PostAsJsonAsync(
            new Uri("/api/subscription", UriKind.Relative),
            new { planCode = PlanCatalog.Growth }, Ct);
        Assert.Equal(HttpStatusCode.OK, changeResponse.StatusCode);

        var afterChangeAt = PlatformApiFactory.Now.AddHours(1);
        var afterEventId = Guid.CreateVersion7();
        await HandleAsync(new CommercePaymentCaptured(
            afterEventId, slug, afterChangeAt,
            new CommercePaymentCapturedPayload("pay_after", orderId, 100.00m, "eur", afterChangeAt)));

        // Late-arriving capture whose captured_at predates the upgrade must still use the historical Free rate.
        var lateHistoricalAt = new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.Zero);
        var lateHistoricalEventId = Guid.CreateVersion7();
        await HandleAsync(new CommercePaymentCaptured(
            lateHistoricalEventId, slug, lateHistoricalAt,
            new CommercePaymentCapturedPayload("pay_late_historical", orderId, 100.00m, "eur", lateHistoricalAt)));

        await using var owner = factory.CreateOwnerContext();
        var entries = await owner.CommissionEntries.IgnoreQueryFilters()
            .Where(e => e.TenantId == tenantId)
            .ToDictionaryAsync(e => e.SourceEventId, Ct);

        Assert.Equal(3, entries.Count);

        Assert.Equal(PlanCatalog.Free, entries[beforeEventId].PlanCode);
        Assert.Equal(1.00m, entries[beforeEventId].RatePercent);
        Assert.Equal(1.00m, entries[beforeEventId].CommissionAmount);

        Assert.Equal(PlanCatalog.Growth, entries[afterEventId].PlanCode);
        Assert.Equal(0.50m, entries[afterEventId].RatePercent);
        Assert.Equal(0.50m, entries[afterEventId].CommissionAmount);

        Assert.Equal(PlanCatalog.Free, entries[lateHistoricalEventId].PlanCode);
        Assert.Equal(1.00m, entries[lateHistoricalEventId].RatePercent);
        Assert.Equal(1.00m, entries[lateHistoricalEventId].CommissionAmount);
    }

    [Fact]
    public async Task CapturePredatingFirstSubscriptionFallsBackToEarliestSubscription()
    {
        var (tenantId, slug) = await CreateTenantAsync(PlanCatalog.Free, new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero));

        // Change plan Free -> Growth before the predating capture arrives; fallback must still use the earliest plan.
        using var adminClient = factory.CreateClientFor([slug], roles: ["tenant-admin"]);
        using var changeResponse = await adminClient.PostAsJsonAsync(
            new Uri("/api/subscription", UriKind.Relative),
            new { planCode = PlanCatalog.Growth }, Ct);
        Assert.Equal(HttpStatusCode.OK, changeResponse.StatusCode);

        var earlierAt = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        await HandleAsync(new CommercePaymentCaptured(
            Guid.CreateVersion7(), slug, earlierAt,
            new CommercePaymentCapturedPayload("pay_predating", $"ord_{Guid.NewGuid():N}", 100.00m, "eur", earlierAt)));

        await using var owner = factory.CreateOwnerContext();
        var entry = await owner.CommissionEntries.IgnoreQueryFilters()
            .SingleAsync(e => e.TenantId == tenantId, Ct);
        Assert.Equal(PlanCatalog.Free, entry.PlanCode);
        Assert.Equal(1.00m, entry.RatePercent);
        Assert.Equal(1.00m, entry.CommissionAmount);
    }

    [Fact]
    public async Task CaptureWaitsForUncommittedPlanChangeLockAndReadsCommittedRate()
    {
        var (tenantId, slug) = await CreateTenantAsync(PlanCatalog.Free, new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        var eventId = Guid.CreateVersion7();
        var capturedAt = PlatformApiFactory.Now.AddMinutes(5);

        await using var holder = factory.CreateOwnerContext();
        await using var transaction = await holder.Database.BeginTransactionAsync(Ct);
        await PlanChangeLock.AcquireForPlanChangeAsync(holder, tenantId, Ct);

        // Simulate an uncommitted plan change (Free -> Growth at Now) holding the plan-change lock.
        var ended = await holder.Subscriptions.IgnoreQueryFilters()
            .Where(s => s.TenantId == tenantId && s.Status == SubscriptionStatus.Active)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.Status, SubscriptionStatus.Ended)
                .SetProperty(s => s.EndedAt, PlatformApiFactory.Now), Ct);
        Assert.Equal(1, ended);

        holder.Subscriptions.Add(new Subscription
        {
            TenantId = tenantId,
            PlanCode = PlanCatalog.Growth,
            StartedAt = PlatformApiFactory.Now,
        });
        await holder.SaveChangesAsync(Ct);

        var holderPid = await holder.Database.SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").SingleAsync(Ct);
        var captureTask = HandleAsync(new CommercePaymentCaptured(
            eventId, slug, capturedAt,
            new CommercePaymentCapturedPayload("pay_lock_wait", $"ord_{Guid.NewGuid():N}", 100.00m, "eur", capturedAt)));

        // Wait until PostgreSQL reports a blocked waiter on our exact advisory lock, without relying on fixed sleeps.
        await using var inspector = factory.CreateOwnerContext();
        var waiterObserved = false;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!waiterObserved && !captureTask.IsCompleted && DateTimeOffset.UtcNow < deadline)
        {
            waiterObserved = await inspector.Database.SqlQuery<bool>($"""
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_locks waiter
                    JOIN pg_locks holder
                      ON holder.locktype = 'advisory'
                     AND holder.pid = {holderPid}
                     AND holder.granted
                     AND waiter.locktype = 'advisory'
                     AND waiter.classid = holder.classid
                     AND waiter.objid = holder.objid
                     AND waiter.objsubid = holder.objsubid
                     AND NOT waiter.granted
                ) AS "Value"
                """).SingleAsync(Ct);

            if (!waiterObserved)
            {
                await Task.Delay(20, Ct);
            }
        }

        Assert.True(waiterObserved, "Expected the commission ledger to wait on the per-tenant plan-change lock.");
        Assert.False(captureTask.IsCompleted);

        await transaction.CommitAsync(Ct);
        await captureTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        await using var owner = factory.CreateOwnerContext();
        var entry = await owner.CommissionEntries.IgnoreQueryFilters()
            .SingleAsync(e => e.TenantId == tenantId && e.SourceEventId == eventId, Ct);
        Assert.Equal(PlanCatalog.Growth, entry.PlanCode);
        Assert.Equal(0.50m, entry.RatePercent);
        Assert.Equal(0.50m, entry.CommissionAmount);
    }

    [Fact]
    public async Task CaptureForTenantWithoutSubscriptionThrowsAndWritesNothing()
    {
        var (tenantId, slug) = await CreateTenantAsync(planCode: null, startedAt: null);
        var eventId = Guid.CreateVersion7();
        var paymentId = $"pay_nosub_{Guid.NewGuid():N}";

        var error = await Assert.ThrowsAsync<MissingSubscriptionException>(() => HandleAsync(
            new CommercePaymentCaptured(
                eventId, slug, PlatformApiFactory.Now,
                new CommercePaymentCapturedPayload(paymentId, $"ord_{Guid.NewGuid():N}", 10.00m, "eur", PlatformApiFactory.Now))));

        Assert.Equal(tenantId, error.TenantId);
        Assert.Equal(slug, error.TenantSlug);

        await using var owner = factory.CreateOwnerContext();
        Assert.False(await owner.InboxEvents.IgnoreQueryFilters().AnyAsync(e => e.EventId == eventId, Ct));
        Assert.False(await owner.CommercePendingCaptures.IgnoreQueryFilters().AnyAsync(c => c.PaymentId == paymentId, Ct));
        Assert.False(await owner.CommissionEntries.IgnoreQueryFilters().AnyAsync(e => e.TenantId == tenantId, Ct));
    }

    [Fact]
    public async Task StatementGroupsByCurrencyRespectsPeriodBoundariesAndDefaultsToCurrentUtcMonth()
    {
        var (_, slug) = await CreateTenantAsync(PlanCatalog.Free, new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero));

        // Last second of October vs first second of November vs first second of December.
        var octLastSecond = new DateTimeOffset(2026, 10, 31, 23, 59, 59, TimeSpan.Zero);
        var novFirstSecond = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var novMid1 = new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero);
        var novMid2 = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        var decFirstSecond = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        await HandleAsync(new CommercePaymentCaptured(
            Guid.CreateVersion7(), slug, octLastSecond,
            new CommercePaymentCapturedPayload("pay_oct", "ord_oct", 12.50m, "eur", octLastSecond)));
        await HandleAsync(new CommercePaymentCaptured(
            Guid.CreateVersion7(), slug, novFirstSecond,
            new CommercePaymentCapturedPayload("pay_nov_usd", "ord_nov_1", 20.00m, "usd", novFirstSecond)));
        // Two 12.50 EUR captures round individually to 0.13 each; statement total must be 0.26, not round(25 * 1%) = 0.25.
        await HandleAsync(new CommercePaymentCaptured(
            Guid.CreateVersion7(), slug, novMid1,
            new CommercePaymentCapturedPayload("pay_nov_eur_1", "ord_nov_2", 12.50m, "eur", novMid1)));
        await HandleAsync(new CommercePaymentCaptured(
            Guid.CreateVersion7(), slug, novMid2,
            new CommercePaymentCapturedPayload("pay_nov_eur_2", "ord_nov_3", 12.50m, "eur", novMid2)));
        await HandleAsync(new CommercePaymentCaptured(
            Guid.CreateVersion7(), slug, decFirstSecond,
            new CommercePaymentCapturedPayload("pay_dec", "ord_dec", 50.00m, "eur", decFirstSecond)));

        using var client = factory.CreateClientFor([slug], roles: ["tenant-admin"]);

        // Default period uses TimeProvider (2026-11).
        var novStatement = await client.GetFromJsonAsync<StatementDto>(
            new Uri("/api/billing/statement", UriKind.Relative), Ct);
        Assert.NotNull(novStatement);
        Assert.Equal("2026-11", novStatement.Period);
        Assert.Equal(new SubscriptionSummaryDto(PlanCatalog.Free, 0m), novStatement.Subscription);
        Assert.Equal(
            [
                new CurrencySummaryDto("eur", 25.00m, 0.26m, 2),
                new CurrencySummaryDto("usd", 20.00m, 0.20m, 1),
            ],
            novStatement.Commissions);
        Assert.Equal(["pay_nov_eur_2", "pay_nov_eur_1", "pay_nov_usd"], novStatement.Entries.Select(e => e.PaymentId));
        Assert.Equal("ord_nov_3", novStatement.Entries[0].OrderId);
        Assert.Equal("eur", novStatement.Entries[0].CurrencyCode);
        Assert.Equal(12.50m, novStatement.Entries[0].CapturedAmount);
        Assert.Equal(PlanCatalog.Free, novStatement.Entries[0].PlanCode);
        Assert.Equal(1.00m, novStatement.Entries[0].RatePercent);
        Assert.Equal(0.13m, novStatement.Entries[0].CommissionAmount);
        Assert.Equal(novMid2, novStatement.Entries[0].CapturedAt);

        var octStatement = await client.GetFromJsonAsync<StatementDto>(
            new Uri("/api/billing/statement?period=2026-10", UriKind.Relative), Ct);
        Assert.NotNull(octStatement);
        Assert.Equal("2026-10", octStatement.Period);
        Assert.Equal([new CurrencySummaryDto("eur", 12.50m, 0.13m, 1)], octStatement.Commissions);
        Assert.Equal(["pay_oct"], octStatement.Entries.Select(e => e.PaymentId));

        var decStatement = await client.GetFromJsonAsync<StatementDto>(
            new Uri("/api/billing/statement?period=2026-12", UriKind.Relative), Ct);
        Assert.NotNull(decStatement);
        Assert.Equal("2026-12", decStatement.Period);
        Assert.Equal([new CurrencySummaryDto("eur", 50.00m, 0.50m, 1)], decStatement.Commissions);
        Assert.Equal(["pay_dec"], decStatement.Entries.Select(e => e.PaymentId));
    }

    [Theory]
    [InlineData("2026-13")]
    [InlineData("2026-00")]
    [InlineData("abc")]
    [InlineData("2026-1")]
    [InlineData("2026-1\0")]
    [InlineData("2026-1 ")]
    [InlineData("\uFF12\uFF10\uFF12\uFF16-\uFF11\uFF11")]
    [InlineData("2026-\uFF11\uFF11")]
    [InlineData("2026-11-01")]
    [InlineData("")]
    public async Task StatementRejectsInvalidPeriodWithValidationProblem(string period)
    {
        using var client = factory.CreateClientFor(["bakery-a"], roles: ["tenant-admin"]);

        using var response = await client.GetAsync(
            new Uri($"/api/billing/statement?period={Uri.EscapeDataString(period)}", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<ValidationProblemDto>(Ct);
        Assert.NotNull(problem);
        Assert.Contains("period", problem.Errors.Keys);
    }

    [Fact]
    public async Task StatementReturnsForbiddenForNonAdmin()
    {
        using var client = factory.CreateClientFor(["bakery-a"]);

        using var response = await client.GetAsync(new Uri("/api/billing/statement", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task StatementIsolatesEntriesBetweenTenants()
    {
        var (_, slugA) = await CreateTenantAsync(PlanCatalog.Free, new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));
        var (_, slugB) = await CreateTenantAsync(PlanCatalog.Growth, new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero));

        var capturedAt = new DateTimeOffset(2026, 11, 18, 10, 0, 0, TimeSpan.Zero);
        await HandleAsync(new CommercePaymentCaptured(
            Guid.CreateVersion7(), slugA, capturedAt,
            new CommercePaymentCapturedPayload("pay_tenant_a", "ord_tenant_a", 40.00m, "eur", capturedAt)));

        using var clientB = factory.CreateClientFor([slugA, slugB], roles: ["tenant-admin"]);
        clientB.DefaultRequestHeaders.Add("X-Tenant-Id", slugB);

        var statementB = await clientB.GetFromJsonAsync<StatementDto>(
            new Uri("/api/billing/statement?period=2026-11", UriKind.Relative), Ct);

        Assert.NotNull(statementB);
        Assert.Equal(new SubscriptionSummaryDto(PlanCatalog.Growth, 29m), statementB.Subscription);
        Assert.Empty(statementB.Commissions);
        Assert.Empty(statementB.Entries);
    }

    private async Task<(Guid TenantId, string Slug)> CreateTenantAsync(string? planCode, DateTimeOffset? startedAt)
    {
        var slug = $"ledger-{Guid.NewGuid():N}"[..18];
        var createdAt = startedAt ?? new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var tenant = new Tenant
        {
            Slug = slug,
            Name = $"Tenant {slug}",
            ReleaseChannel = ReleaseChannel.Stable,
            CreatedAt = createdAt,
        };
        if (planCode is not null)
        {
            tenant.Subscriptions.Add(new Subscription
            {
                PlanCode = planCode,
                StartedAt = createdAt,
            });
        }

        await using var owner = factory.CreateOwnerContext();
        owner.Tenants.Add(tenant);
        await owner.SaveChangesAsync(Ct);
        return (tenant.Id, slug);
    }

    private async Task HandleAsync(CommerceOrderPlaced message)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await CommerceEventHandlers.Handle(message, scope.ServiceProvider.GetRequiredService<ICommerceProjection>(), Ct);
    }

    private async Task HandleAsync(CommercePaymentCaptured message)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await CommerceEventHandlers.Handle(message, scope.ServiceProvider.GetRequiredService<ICommerceProjection>(), Ct);
    }

    private sealed record StatementDto(
        string Period,
        SubscriptionSummaryDto? Subscription,
        IReadOnlyList<CurrencySummaryDto> Commissions,
        IReadOnlyList<EntryDto> Entries);

    private sealed record SubscriptionSummaryDto(string PlanCode, decimal MonthlyPrice);

    private sealed record CurrencySummaryDto(
        string CurrencyCode,
        decimal CapturedTotal,
        decimal CommissionTotal,
        int Entries);

    private sealed record EntryDto(
        string PaymentId,
        string OrderId,
        string CurrencyCode,
        decimal CapturedAmount,
        string PlanCode,
        decimal RatePercent,
        decimal CommissionAmount,
        DateTimeOffset CapturedAt);

    private sealed record ValidationProblemDto(Dictionary<string, string[]> Errors);
}
