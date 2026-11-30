using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OneBiz.Contracts;
using OneBiz.Platform.Commerce;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Tests;

public sealed class ReportSummaryTests(PlatformApiFactory factory) : IClassFixture<PlatformApiFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset Utc(int month, int day, int hour = 10) =>
        new(2026, month, day, hour, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task TotalsAreSummedPerCurrencyAndNeverAcrossCurrencies()
    {
        var slug = await CreateTenantAsync();
        await SeedOrderAsync(slug, "ord_e1", 1, "cus_1", "eur", 100.00m, Utc(11, 3));
        await SeedOrderAsync(slug, "ord_e2", 2, "cus_2", "eur", 50.50m, Utc(11, 4));
        await SeedOrderAsync(slug, "ord_u1", 3, "cus_1", "usd", 200.00m, Utc(11, 5));
        await SeedOrderAsync(slug, "ord_u2", 4, "cus_2", "usd", 80.00m, Utc(11, 6));
        await SeedCaptureAsync(slug, "pay_e1", "ord_e1", "eur", 100.00m, Utc(11, 3, 11));
        await SeedCaptureAsync(slug, "pay_u1", "ord_u1", "usd", 200.00m, Utc(11, 5, 11));

        var report = await GetReportAsync(slug, "2026-11");

        Assert.Equal("2026-11", report.Period);
        Assert.Equal(["EUR", "USD"], report.Currencies.Select(c => c.Currency));
        var eur = report.Currencies[0];
        Assert.Equal(2, eur.OrdersPlaced);
        Assert.Equal(150.50m, eur.OrderValue);
        Assert.Equal(100.00m, eur.Revenue);
        Assert.Equal(2.00m, eur.Commission);
        Assert.Equal(98.00m, eur.NetRevenue);
        var usd = report.Currencies[1];
        Assert.Equal(2, usd.OrdersPlaced);
        Assert.Equal(280.00m, usd.OrderValue);
        Assert.Equal(200.00m, usd.Revenue);
        Assert.Equal(4.00m, usd.Commission);
        Assert.Equal(196.00m, usd.NetRevenue);
    }

    [Fact]
    public async Task OrderPlacedInOctoberAndCapturedInNovemberCountsAsOctoberOrderAndNovemberRevenue()
    {
        var slug = await CreateTenantAsync();
        await SeedOrderAsync(slug, "ord_oct", 1, "cus_1", "eur", 70.00m, Utc(10, 31, 23));
        await SeedCaptureAsync(slug, "pay_oct", "ord_oct", "eur", 70.00m, Utc(11, 1, 0));

        var october = await GetReportAsync(slug, "2026-10");
        var november = await GetReportAsync(slug, "2026-11");

        var oct = Assert.Single(october.Currencies);
        Assert.Equal(new CurrencyDto("EUR", 1, 70.00m, 0m, 0m, 0m), oct);
        var nov = Assert.Single(november.Currencies);
        Assert.Equal("EUR", nov.Currency);
        Assert.Equal(0, nov.OrdersPlaced);
        Assert.Equal(0m, nov.OrderValue);
        Assert.Equal(70.00m, nov.Revenue);
        Assert.Equal(1.40m, nov.Commission);
        Assert.Equal(68.60m, nov.NetRevenue);
    }

    [Fact]
    public async Task PartialCapturesAreSummed()
    {
        var slug = await CreateTenantAsync();
        await SeedOrderAsync(slug, "ord_p", 1, "cus_1", "eur", 250.00m, Utc(11, 2));
        await SeedCaptureAsync(slug, "pay_p1", "ord_p", "eur", 120.25m, Utc(11, 2, 11));
        await SeedCaptureAsync(slug, "pay_p2", "ord_p", "eur", 79.75m, Utc(11, 9, 11));

        var report = await GetReportAsync(slug, "2026-11");

        var eur = Assert.Single(report.Currencies);
        Assert.Equal(1, eur.OrdersPlaced);
        Assert.Equal(250.00m, eur.OrderValue);
        Assert.Equal(200.00m, eur.Revenue);
        Assert.Equal(4.01m, eur.Commission);
        var top = Assert.Single(report.TopCustomers);
        Assert.Equal(200.00m, top.Revenue);
        Assert.Equal(1, top.Orders);
    }

    [Fact]
    public async Task DailySeriesHasOnlyActiveUtcDaysOrderedByDayThenCurrency()
    {
        var slug = await CreateTenantAsync();
        await SeedOrderAsync(slug, "ord_d1", 1, "cus_1", "usd", 10.00m, Utc(11, 5, 0));
        await SeedOrderAsync(slug, "ord_d2", 2, "cus_1", "eur", 20.00m, Utc(11, 5, 23));
        await SeedOrderAsync(slug, "ord_d3", 3, "cus_1", "eur", 30.00m, Utc(11, 5, 12));
        await SeedOrderAsync(slug, "ord_d4", 4, "cus_1", "eur", 40.00m, Utc(11, 1, 1));
        await SeedCaptureAsync(slug, "pay_d2", "ord_d2", "eur", 20.00m, Utc(11, 5, 23));
        await SeedCaptureAsync(slug, "pay_d4", "ord_d4", "eur", 40.00m, Utc(11, 7, 8));

        var report = await GetReportAsync(slug, "2026-11");

        Assert.Equal(
            [
                new DailyDto("2026-11-01", "EUR", 1, 0m),
                new DailyDto("2026-11-05", "EUR", 2, 20.00m),
                new DailyDto("2026-11-05", "USD", 1, 0m),
                new DailyDto("2026-11-07", "EUR", 0, 40.00m),
            ],
            report.Daily);
    }

    [Fact]
    public async Task TopCustomersAreRankedPerCurrencyWithTieBreakLimitAndExcludedCaptures()
    {
        var slug = await CreateTenantAsync();
        await SeedCustomerAsync(slug, "cus_a", "a@example.test", Utc(11, 1));
        await SeedCustomerAsync(slug, "cus_b", "b@example.test", Utc(11, 1));

        // EUR: seven customers, b/a tie on 300, then 90..50; only five are listed.
        await SeedPaidOrderAsync(slug, "ord_b", 1, "cus_b", "eur", 300.00m, null);
        await SeedPaidOrderAsync(slug, "ord_a", 2, "cus_a", "eur", 300.00m, null);
        await SeedPaidOrderAsync(slug, "ord_c", 3, "cus_c", "eur", 90.00m, "c@example.test");
        await SeedPaidOrderAsync(slug, "ord_d", 4, "cus_d", "eur", 80.00m, "d@example.test");
        await SeedPaidOrderAsync(slug, "ord_e", 5, "cus_e", "eur", 70.00m, "e@example.test");
        await SeedPaidOrderAsync(slug, "ord_f", 6, "cus_f", "eur", 60.00m, "f@example.test");
        await SeedPaidOrderAsync(slug, "ord_g", 7, "cus_g", "eur", 50.00m, "g@example.test");
        // A second order of cus_c, and a different currency for cus_a.
        await SeedPaidOrderAsync(slug, "ord_c2", 8, "cus_c", "eur", 5.00m, "c-latest@example.test", Utc(11, 20));
        await SeedPaidOrderAsync(slug, "ord_au", 9, "cus_a", "usd", 40.00m, null);

        // Excluded from top customers only: no customer id, and an order that was never projected.
        await SeedPaidOrderAsync(slug, "ord_guest", 10, null, "eur", 1000.00m, "guest@example.test");
        await SeedCaptureAsync(slug, "pay_unprojected", "ord_unknown", "eur", 999.00m, Utc(11, 12));

        var report = await GetReportAsync(slug, "2026-11");

        var eurTop = report.TopCustomers.Where(t => t.Currency == "EUR").ToList();
        Assert.Equal(["cus_a", "cus_b", "cus_c", "cus_d", "cus_e"], eurTop.Select(t => t.CustomerId));
        Assert.Equal([300.00m, 300.00m, 95.00m, 80.00m, 70.00m], eurTop.Select(t => t.Revenue));
        Assert.Equal([1, 1, 2, 1, 1], eurTop.Select(t => t.Orders));
        // Profile email wins; without a profile the latest order email is used.
        Assert.Equal("a@example.test", eurTop[0].Email);
        Assert.Equal("c-latest@example.test", eurTop[2].Email);
        var usdTop = Assert.Single(report.TopCustomers, t => t.Currency == "USD");
        Assert.Equal("cus_a", usdTop.CustomerId);
        Assert.Equal(40.00m, usdTop.Revenue);

        // The excluded captures still count in the currency totals.
        var eur = Assert.Single(report.Currencies, c => c.Currency == "EUR");
        Assert.Equal(300 + 300 + 90 + 80 + 70 + 60 + 50 + 5 + 1000 + 999, eur.Revenue);
    }

    [Fact]
    public async Task TenantBDataNeverAppearsInTenantAReportEvenWithSharedIds()
    {
        var slugA = await CreateTenantAsync();
        var slugB = await CreateTenantAsync();
        await SeedCustomerAsync(slugA, "cus_shared", "a@example.test", Utc(11, 1));
        await SeedOrderAsync(slugA, "ord_shared", 1, "cus_shared", "eur", 10.00m, Utc(11, 2));
        await SeedCaptureAsync(slugA, "pay_a", "ord_shared", "eur", 10.00m, Utc(11, 2, 11));

        await SeedCustomerAsync(slugB, "cus_shared", "b@example.test", Utc(11, 1));
        await SeedOrderAsync(slugB, "ord_shared", 1, "cus_shared", "eur", 5000.00m, Utc(11, 2));
        await SeedCaptureAsync(slugB, "pay_b", "ord_shared", "eur", 5000.00m, Utc(11, 2, 11));
        await SeedOrderAsync(slugB, "ord_b_only", 2, "cus_b_only", "gbp", 77.00m, Utc(11, 3));

        var report = await GetReportAsync(slugA, "2026-11", memberOf: [slugA, slugB]);

        var eur = Assert.Single(report.Currencies);
        Assert.Equal(new CurrencyDto("EUR", 1, 10.00m, 10.00m, 0.20m, 9.80m), eur);
        var day = Assert.Single(report.Daily);
        Assert.Equal(new DailyDto("2026-11-02", "EUR", 1, 10.00m), day);
        var top = Assert.Single(report.TopCustomers);
        Assert.Equal(new TopDto("cus_shared", "a@example.test", "EUR", 10.00m, 1), top);
    }

    [Theory]
    [InlineData("2026-13")]
    [InlineData("2026-00")]
    [InlineData("2026-1")]
    [InlineData("2026-1\0")]
    [InlineData("2026-1 ")]
    [InlineData("\uFF12\uFF10\uFF12\uFF16-\uFF11\uFF11")]
    [InlineData("2026-\uFF11\uFF11")]
    [InlineData("26-11")]
    [InlineData("abcd-ef")]
    public async Task InvalidPeriodReturnsValidationProblemOnPeriod(string period)
    {
        var slug = await CreateTenantAsync();
        using var client = factory.CreateClientFor([slug], roles: ["tenant-admin"]);

        using var response = await client.GetAsync(
            new Uri($"/api/reports/summary?period={Uri.EscapeDataString(period)}", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ValidationProblemDto>(Ct);
        Assert.NotNull(problem);
        Assert.Contains("period", problem.Errors.Keys);
    }

    [Fact]
    public async Task MaxMonth999912ReturnsOkWithEmptyArrays()
    {
        var slug = await CreateTenantAsync();
        using var client = factory.CreateClientFor([slug], roles: ["tenant-admin"]);

        using var response = await client.GetAsync(new Uri("/api/reports/summary?period=9999-12", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var report = await response.Content.ReadFromJsonAsync<ReportDto>(Ct);
        Assert.NotNull(report);
        Assert.Equal("9999-12", report.Period);
        Assert.Empty(report.Currencies);
        Assert.Empty(report.Daily);
        Assert.Empty(report.TopCustomers);
    }

    [Fact]
    public async Task ReportRunsInsideReadOnlyRepeatableReadTransaction()
    {
        var slug = await CreateTenantAsync();
        var interceptor = new ReadOnlyTransactionProbeInterceptor();
        factory.CommandInterceptor = interceptor;
        try
        {
            var report = await GetReportAsync(slug, "2026-11");
            Assert.Equal("2026-11", report.Period);
        }
        finally
        {
            factory.CommandInterceptor = null;
        }

        Assert.Equal(5, interceptor.ObservedReadOnlySettings.Count);
        Assert.All(interceptor.ObservedReadOnlySettings, setting => Assert.Equal("on", setting));
        Assert.Equal(5, interceptor.ObservedIsolationLevels.Count);
        Assert.All(interceptor.ObservedIsolationLevels, level => Assert.Equal("repeatable read", level));
        Assert.Equal(5, interceptor.ObservedTransactionIds.Count);
        var transactionId = Assert.Single(interceptor.ObservedTransactionIds.Distinct());
        Assert.NotNull(transactionId);
    }

    [Fact]
    public async Task TopCustomerWithoutProfileUsesLatestOrderEmailEvenWhenNull()
    {
        var slug = await CreateTenantAsync();
        await SeedPaidOrderAsync(slug, "ord_older", 1, "cus_no_profile", "eur", 50.00m, "old@example.test", Utc(11, 5));
        await SeedPaidOrderAsync(slug, "ord_newer", 2, "cus_no_profile", "eur", 60.00m, null, Utc(11, 20));

        var report = await GetReportAsync(slug, "2026-11");

        var top = Assert.Single(report.TopCustomers);
        Assert.Equal("cus_no_profile", top.CustomerId);
        Assert.Null(top.Email);
        Assert.Equal(110.00m, top.Revenue);
        Assert.Equal(2, top.Orders);
    }

    [Fact]
    public async Task TopCustomerWithNullProfileEmailDoesNotFallBackToOrderEmail()
    {
        var slug = await CreateTenantAsync();
        await SeedCustomerAsync(slug, "cus_null_email", null, Utc(11, 1));
        await SeedPaidOrderAsync(slug, "ord_with_email", 1, "cus_null_email", "eur", 75.00m, "order@example.test", Utc(11, 15));

        var report = await GetReportAsync(slug, "2026-11");

        var top = Assert.Single(report.TopCustomers);
        Assert.Equal("cus_null_email", top.CustomerId);
        Assert.Null(top.Email);
        Assert.Equal(75.00m, top.Revenue);
        Assert.Equal(1, top.Orders);
    }

    [Fact]
    public async Task NonAdminReceivesForbidden()
    {
        var slug = await CreateTenantAsync();
        using var client = factory.CreateClientFor([slug]);

        using var response = await client.GetAsync(new Uri("/api/reports/summary", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task EmptyMonthReturnsEmptyArraysAndDefaultsToTheCurrentUtcMonth()
    {
        var slug = await CreateTenantAsync();
        using var client = factory.CreateClientFor([slug], roles: ["tenant-admin"]);

        var report = await client.GetFromJsonAsync<ReportDto>(new Uri("/api/reports/summary", UriKind.Relative), Ct);

        Assert.NotNull(report);
        Assert.Equal("2026-11", report.Period);
        Assert.Empty(report.Currencies);
        Assert.Empty(report.Daily);
        Assert.Empty(report.TopCustomers);
    }

    private Task<ReportDto> GetReportAsync(string slug, string period, string[]? memberOf = null) =>
        ReportSummaryTestHelpers.GetReportAsync(factory, slug, period, Ct, memberOf);

    private Task<string> CreateTenantAsync() =>
        ReportSummaryTestHelpers.CreateTenantAsync(factory, Ct);

    private Task SeedPaidOrderAsync(
        string slug, string orderId, int displayId, string? customerId, string currency, decimal amount,
        string? email, DateTimeOffset? placedAt = null) =>
        ReportSummaryTestHelpers.SeedPaidOrderAsync(factory, slug, orderId, displayId, customerId, currency, amount, email, Ct, placedAt);

    private Task SeedCustomerAsync(string tenantSlug, string customerId, string? email, DateTimeOffset createdAt) =>
        ReportSummaryTestHelpers.SeedCustomerAsync(factory, tenantSlug, customerId, email, createdAt, Ct);

    private Task SeedOrderAsync(
        string tenantSlug, string orderId, int displayId, string? customerId, string currencyCode, decimal total,
        DateTimeOffset placedAt, string? email = null) =>
        ReportSummaryTestHelpers.SeedOrderAsync(factory, tenantSlug, orderId, displayId, customerId, currencyCode, total, placedAt, Ct, email);

    private Task SeedCaptureAsync(
        string tenantSlug, string paymentId, string orderId, string currencyCode, decimal amount, DateTimeOffset capturedAt) =>
        ReportSummaryTestHelpers.SeedCaptureAsync(factory, tenantSlug, paymentId, orderId, currencyCode, amount, capturedAt, Ct);

    private sealed record ValidationProblemDto(Dictionary<string, string[]> Errors);

    private sealed class ReadOnlyTransactionProbeInterceptor : DbCommandInterceptor
    {
        public ConcurrentQueue<string?> ObservedReadOnlySettings { get; } = new();

        public ConcurrentQueue<string?> ObservedIsolationLevels { get; } = new();

        public ConcurrentQueue<Guid?> ObservedTransactionIds { get; } = new();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.Transaction is not null && command.Connection is not null)
            {
                ObservedTransactionIds.Enqueue(eventData.Context?.Database.CurrentTransaction?.TransactionId);

                await using var readOnlyProbe = command.Connection.CreateCommand();
                readOnlyProbe.Transaction = command.Transaction;
                readOnlyProbe.CommandText = "SELECT current_setting('transaction_read_only')";
                ObservedReadOnlySettings.Enqueue((await readOnlyProbe.ExecuteScalarAsync(cancellationToken))?.ToString());

                await using var isolationProbe = command.Connection.CreateCommand();
                isolationProbe.Transaction = command.Transaction;
                isolationProbe.CommandText = "SELECT current_setting('transaction_isolation')";
                ObservedIsolationLevels.Enqueue((await isolationProbe.ExecuteScalarAsync(cancellationToken))?.ToString());
            }

            return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}

public sealed class ReportSummaryCollationTests(TurkishCollationPlatformApiFactory factory)
    : IClassFixture<TurkishCollationPlatformApiFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MixedCaseCurrenciesNormalizeUnderCCollationAcrossAllSections()
    {
        await using (var owner = factory.CreateOwnerContext())
        {
            var defaultUpper = await owner.Database.SqlQueryRaw<string>(
                """SELECT UPPER('inr') AS "Value" """).SingleAsync(Ct);
            Assert.Equal("\u0130NR", defaultUpper);
        }

        var slug = await ReportSummaryTestHelpers.CreateTenantAsync(factory, Ct);
        await ReportSummaryTestHelpers.SeedPaidOrderAsync(
            factory, slug, "ord_inr_lower", 1, "cus_i", "inr", 100.00m, "i@example.test", Ct,
            ReportSummaryTestHelpers.Utc(11, 4, 9));
        await ReportSummaryTestHelpers.SeedPaidOrderAsync(
            factory, slug, "ord_inr_upper", 2, "cus_i", "INR", 50.00m, "i@example.test", Ct,
            ReportSummaryTestHelpers.Utc(11, 4, 15));

        var report = await ReportSummaryTestHelpers.GetReportAsync(factory, slug, "2026-11", Ct);

        var inr = Assert.Single(report.Currencies);
        Assert.Equal("INR", inr.Currency);
        Assert.Equal(2, inr.OrdersPlaced);
        Assert.Equal(150.00m, inr.OrderValue);
        Assert.Equal(150.00m, inr.Revenue);
        var day = Assert.Single(report.Daily);
        Assert.Equal(new DailyDto("2026-11-04", "INR", 2, 150.00m), day);
        var top = Assert.Single(report.TopCustomers);
        Assert.Equal(new TopDto("cus_i", "i@example.test", "INR", 150.00m, 2), top);
    }
}

internal static class ReportSummaryTestHelpers
{
    public static DateTimeOffset Utc(int month, int day, int hour = 10) =>
        new(2026, month, day, hour, 0, 0, TimeSpan.Zero);

    public static async Task<ReportDto> GetReportAsync(
        PlatformApiFactory factory, string slug, string period, CancellationToken ct, string[]? memberOf = null)
    {
        using var client = factory.CreateClientFor(memberOf ?? [slug], roles: ["tenant-admin"]);
        client.DefaultRequestHeaders.Add("X-Tenant-Id", slug);
        var report = await client.GetFromJsonAsync<ReportDto>(
            new Uri($"/api/reports/summary?period={period}", UriKind.Relative), ct);
        Assert.NotNull(report);
        return report;
    }

    public static async Task<string> CreateTenantAsync(PlatformApiFactory factory, CancellationToken ct)
    {
        var slug = $"rep-{Guid.NewGuid():N}"[..16];
        var createdAt = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        var tenant = new Tenant
        {
            Slug = slug,
            Name = $"Tenant {slug}",
            ReleaseChannel = ReleaseChannel.Stable,
            CreatedAt = createdAt,
        };
        tenant.Subscriptions.Add(new Subscription
        {
            PlanCode = PlanCatalog.Free,
            StartedAt = createdAt,
        });

        await using var owner = factory.CreateOwnerContext();
        owner.Tenants.Add(tenant);
        await owner.SaveChangesAsync(ct);
        return slug;
    }

    public static async Task SeedPaidOrderAsync(
        PlatformApiFactory factory, string slug, string orderId, int displayId, string? customerId, string currency,
        decimal amount, string? email, CancellationToken ct, DateTimeOffset? placedAt = null)
    {
        var placed = placedAt ?? Utc(11, 10);
        await SeedOrderAsync(factory, slug, orderId, displayId, customerId, currency, amount, placed, ct, email);
        await SeedCaptureAsync(factory, slug, $"pay_{orderId}", orderId, currency, amount, placed.AddHours(1), ct);
    }

    public static async Task SeedCustomerAsync(
        PlatformApiFactory factory, string tenantSlug, string customerId, string? email, DateTimeOffset createdAt,
        CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await CommerceEventHandlers.Handle(
            new CommerceCustomerCreated(
                Guid.CreateVersion7(),
                tenantSlug,
                createdAt,
                new CommerceCustomerCreatedPayload(customerId, email, true)),
            scope.ServiceProvider.GetRequiredService<ICommerceProjection>(),
            ct);
    }

    public static async Task SeedOrderAsync(
        PlatformApiFactory factory, string tenantSlug, string orderId, int displayId, string? customerId,
        string currencyCode, decimal total, DateTimeOffset placedAt, CancellationToken ct, string? email = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await CommerceEventHandlers.Handle(
            new CommerceOrderPlaced(
                Guid.CreateVersion7(),
                tenantSlug,
                placedAt,
                new CommerceOrderPlacedPayload(orderId, displayId, email, currencyCode, total, customerId)),
            scope.ServiceProvider.GetRequiredService<ICommerceProjection>(),
            ct);
    }

    public static async Task SeedCaptureAsync(
        PlatformApiFactory factory, string tenantSlug, string paymentId, string orderId, string currencyCode,
        decimal amount, DateTimeOffset capturedAt, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await CommerceEventHandlers.Handle(
            new CommercePaymentCaptured(
                Guid.CreateVersion7(),
                tenantSlug,
                capturedAt,
                new CommercePaymentCapturedPayload(paymentId, orderId, amount, currencyCode, capturedAt)),
            scope.ServiceProvider.GetRequiredService<ICommerceProjection>(),
            ct);
    }
}

internal sealed record ReportDto(
    string Period,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<CurrencyDto> Currencies,
    IReadOnlyList<DailyDto> Daily,
    IReadOnlyList<TopDto> TopCustomers);

internal sealed record CurrencyDto(
    string Currency, int OrdersPlaced, decimal OrderValue, decimal Revenue, decimal Commission, decimal NetRevenue);

internal sealed record DailyDto(string Date, string Currency, int OrdersPlaced, decimal Revenue);

internal sealed record TopDto(string CustomerId, string? Email, string Currency, decimal Revenue, int Orders);
