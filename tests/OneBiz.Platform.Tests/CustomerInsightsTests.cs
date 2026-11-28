using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OneBiz.Contracts;
using OneBiz.Platform.Commerce;
using OneBiz.Platform.Crm;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;

namespace OneBiz.Platform.Tests;

public sealed class CustomerInsightsTests(PlatformApiFactory factory) : IClassFixture<PlatformApiFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SegmentBoundariesFollowDefaultThresholdsAndIgnoreUncapturedTotals()
    {
        var slug = await CreateTenantAsync();
        var baseTime = new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);

        await SeedCustomerAsync(slug, "cus_0", "zero@example.test", false, baseTime);
        await SeedCustomerAsync(slug, "cus_1", "one@example.test", false, baseTime.AddMinutes(1));
        await SeedCustomerAsync(slug, "cus_2", "two@example.test", true, baseTime.AddMinutes(2));
        await SeedCustomerAsync(slug, "cus_4", "four@example.test", true, baseTime.AddMinutes(3));
        await SeedCustomerAsync(slug, "cus_5", "five@example.test", true, baseTime.AddMinutes(4));
        await SeedCustomerAsync(slug, "cus_ltv_499_99", "below@example.test", true, baseTime.AddMinutes(5));
        await SeedCustomerAsync(slug, "cus_ltv_500_00", "exact@example.test", true, baseTime.AddMinutes(6));

        // 1 uncaptured order with a large total must not count toward LTV and stays "new".
        await SeedOrderAsync(slug, "ord_1_1", 1, "cus_1", "eur", 1000.00m, baseTime.AddHours(1));

        // 2 and 4 orders stay "repeat"; 5 orders crosses VipMinOrders.
        await SeedOrdersAsync(slug, "cus_2", 2, baseTime.AddHours(2), 10.00m);
        await SeedOrdersAsync(slug, "cus_4", 4, baseTime.AddHours(3), 10.00m);
        await SeedOrdersAsync(slug, "cus_5", 5, baseTime.AddHours(4), 10.00m);

        // 2 orders with captured LTV 499.99 -> repeat; 500.00 -> vip.
        await SeedOrderAsync(slug, "ord_below_1", 10, "cus_ltv_499_99", "eur", 250.00m, baseTime.AddHours(5));
        await SeedCaptureAsync(slug, "pay_below_1", "ord_below_1", "eur", 250.00m, baseTime.AddHours(5).AddMinutes(1));
        await SeedOrderAsync(slug, "ord_below_2", 11, "cus_ltv_499_99", "eur", 249.99m, baseTime.AddHours(5).AddMinutes(2));
        await SeedCaptureAsync(slug, "pay_below_2", "ord_below_2", "eur", 249.99m, baseTime.AddHours(5).AddMinutes(3));

        await SeedOrderAsync(slug, "ord_exact_1", 12, "cus_ltv_500_00", "eur", 250.00m, baseTime.AddHours(6));
        await SeedCaptureAsync(slug, "pay_exact_1", "ord_exact_1", "eur", 250.00m, baseTime.AddHours(6).AddMinutes(1));
        await SeedOrderAsync(slug, "ord_exact_2", 13, "cus_ltv_500_00", "eur", 250.00m, baseTime.AddHours(6).AddMinutes(2));
        await SeedCaptureAsync(slug, "pay_exact_2", "ord_exact_2", "eur", 250.00m, baseTime.AddHours(6).AddMinutes(3));

        // Orders without customer_id are ignored by CRM.
        await SeedOrderAsync(slug, "ord_null_cus", 99, null, "eur", 999.00m, baseTime.AddHours(7));
        await SeedCaptureAsync(slug, "pay_null_cus", "ord_null_cus", "eur", 999.00m, baseTime.AddHours(7).AddMinutes(1));

        using var client = factory.CreateClientFor([slug], roles: ["tenant-admin"]);
        var list = await client.GetFromJsonAsync<CustomerListDto>(new Uri("/api/crm/customers", UriKind.Relative), Ct);

        Assert.NotNull(list);
        Assert.Equal(new SegmentCountsDto(New: 2, Repeat: 3, Vip: 2), list.Segments);
        Assert.Equal(7, list.Total);
        Assert.Equal(50, list.Limit);
        Assert.Equal(0, list.Offset);

        var byId = list.Customers.ToDictionary(c => c.CustomerId, StringComparer.Ordinal);
        Assert.Equal("new", byId["cus_0"].Segment);
        Assert.Equal(0, byId["cus_0"].OrderCount);
        Assert.Null(byId["cus_0"].LastOrderAt);
        Assert.Empty(byId["cus_0"].LifetimeValue);

        Assert.Equal("new", byId["cus_1"].Segment);
        Assert.Equal(1, byId["cus_1"].OrderCount);
        Assert.Empty(byId["cus_1"].LifetimeValue);

        Assert.Equal("repeat", byId["cus_2"].Segment);
        Assert.Equal(2, byId["cus_2"].OrderCount);

        Assert.Equal("repeat", byId["cus_4"].Segment);
        Assert.Equal(4, byId["cus_4"].OrderCount);

        Assert.Equal("vip", byId["cus_5"].Segment);
        Assert.Equal(5, byId["cus_5"].OrderCount);

        Assert.Equal("repeat", byId["cus_ltv_499_99"].Segment);
        Assert.Equal([new CurrencyAmountDto("eur", 499.99m)], byId["cus_ltv_499_99"].LifetimeValue);

        Assert.Equal("vip", byId["cus_ltv_500_00"].Segment);
        Assert.Equal([new CurrencyAmountDto("eur", 500.00m)], byId["cus_ltv_500_00"].LifetimeValue);
    }

    [Fact]
    public async Task LifetimeValueSumsPartialCapturesAndNeverAddsDifferentCurrenciesTogether()
    {
        var slug = await CreateTenantAsync();
        var baseTime = new DateTimeOffset(2026, 11, 21, 10, 0, 0, TimeSpan.Zero);

        await SeedCustomerAsync(slug, "cus_partial", "partial@example.test", true, baseTime);
        await SeedOrderAsync(slug, "ord_partial", 1, "cus_partial", "eur", 250.00m, baseTime.AddMinutes(5));
        await SeedCaptureAsync(slug, "pay_partial_1", "ord_partial", "eur", 120.50m, baseTime.AddMinutes(6));
        await SeedCaptureAsync(slug, "pay_partial_2", "ord_partial", "eur", 79.50m, baseTime.AddMinutes(7));

        // 300 EUR + 300 USD = 600 across currencies, but neither single currency reaches 500 -> stays repeat.
        await SeedCustomerAsync(slug, "cus_split", "split@example.test", true, baseTime.AddMinutes(10));
        await SeedOrderAsync(slug, "ord_split_usd", 2, "cus_split", "usd", 300.00m, baseTime.AddMinutes(11));
        await SeedCaptureAsync(slug, "pay_split_usd", "ord_split_usd", "usd", 300.00m, baseTime.AddMinutes(12));
        await SeedOrderAsync(slug, "ord_split_eur", 3, "cus_split", "eur", 300.00m, baseTime.AddMinutes(13));
        await SeedCaptureAsync(slug, "pay_split_eur", "ord_split_eur", "eur", 300.00m, baseTime.AddMinutes(14));

        // Crossing 500 in BOTH currencies must still return one row, never duplicated by a join.
        await SeedCustomerAsync(slug, "cus_dual_vip", "dual@example.test", true, baseTime.AddMinutes(20));
        await SeedOrderAsync(slug, "ord_dual_usd", 4, "cus_dual_vip", "usd", 500.00m, baseTime.AddMinutes(21));
        await SeedCaptureAsync(slug, "pay_dual_usd", "ord_dual_usd", "usd", 500.00m, baseTime.AddMinutes(22));
        await SeedOrderAsync(slug, "ord_dual_eur", 5, "cus_dual_vip", "eur", 550.00m, baseTime.AddMinutes(23));
        await SeedCaptureAsync(slug, "pay_dual_eur", "ord_dual_eur", "eur", 550.00m, baseTime.AddMinutes(24));

        // Crossing 500 in one currency while another stays below still classifies as vip ("any single currency").
        await SeedCustomerAsync(slug, "cus_one_currency_vip", "onecurrency@example.test", true, baseTime.AddMinutes(30));
        await SeedOrderAsync(slug, "ord_one_vip_eur", 6, "cus_one_currency_vip", "eur", 500.00m, baseTime.AddMinutes(31));
        await SeedCaptureAsync(slug, "pay_one_vip_eur", "ord_one_vip_eur", "eur", 500.00m, baseTime.AddMinutes(32));
        await SeedOrderAsync(slug, "ord_one_vip_usd", 7, "cus_one_currency_vip", "usd", 1.00m, baseTime.AddMinutes(33));
        await SeedCaptureAsync(slug, "pay_one_vip_usd", "ord_one_vip_usd", "usd", 1.00m, baseTime.AddMinutes(34));

        using var client = factory.CreateClientFor([slug], roles: ["tenant-admin"]);
        var list = await client.GetFromJsonAsync<CustomerListDto>(new Uri("/api/crm/customers", UriKind.Relative), Ct);

        Assert.NotNull(list);
        Assert.Equal(new SegmentCountsDto(New: 1, Repeat: 1, Vip: 2), list.Segments);
        Assert.Equal(4, list.Total);
        Assert.Equal(4, list.Customers.Count);

        var byId = list.Customers.ToDictionary(c => c.CustomerId, StringComparer.Ordinal);
        Assert.Equal("new", byId["cus_partial"].Segment);
        Assert.Equal([new CurrencyAmountDto("eur", 200.00m)], byId["cus_partial"].LifetimeValue);

        Assert.Equal("repeat", byId["cus_split"].Segment);
        Assert.Equal(
            [new CurrencyAmountDto("eur", 300.00m), new CurrencyAmountDto("usd", 300.00m)],
            byId["cus_split"].LifetimeValue);

        Assert.Equal("vip", byId["cus_dual_vip"].Segment);
        Assert.Equal(
            [new CurrencyAmountDto("eur", 550.00m), new CurrencyAmountDto("usd", 500.00m)],
            byId["cus_dual_vip"].LifetimeValue);

        Assert.Equal("vip", byId["cus_one_currency_vip"].Segment);
        Assert.Equal(
            [new CurrencyAmountDto("eur", 500.00m), new CurrencyAmountDto("usd", 1.00m)],
            byId["cus_one_currency_vip"].LifetimeValue);
    }

    [Fact]
    public async Task ListFiltersBySegmentKeepsGlobalCountsPagesStablyAndOrdersNullLastOrderAtLast()
    {
        var slug = await CreateTenantAsync();
        var baseTime = new DateTimeOffset(2026, 11, 22, 10, 0, 0, TimeSpan.Zero);

        await SeedCustomerAsync(slug, "cus_vip_recent", "vr@example.test", true, baseTime);
        await SeedCustomerAsync(slug, "cus_vip_old", "vo@example.test", true, baseTime.AddMinutes(1));
        await SeedCustomerAsync(slug, "cus_rep_b", "rb@example.test", true, baseTime);
        await SeedCustomerAsync(slug, "cus_rep_a", "ra@example.test", true, baseTime);
        await SeedCustomerAsync(slug, "cus_no_orders_newer", "nn@example.test", false, baseTime.AddMinutes(20));
        await SeedCustomerAsync(slug, "cus_no_orders_older", "no@example.test", false, baseTime.AddMinutes(5));

        await SeedOrderAsync(slug, "ord_vr", 1, "cus_vip_recent", "eur", 600.00m, baseTime.AddMinutes(50));
        await SeedCaptureAsync(slug, "pay_vr", "ord_vr", "eur", 600.00m, baseTime.AddMinutes(51));

        await SeedOrderAsync(slug, "ord_vo", 2, "cus_vip_old", "eur", 600.00m, baseTime.AddMinutes(10));
        await SeedCaptureAsync(slug, "pay_vo", "ord_vo", "eur", 600.00m, baseTime.AddMinutes(11));

        // Identical lastOrderAt and createdAt verify deterministic customerId tie-break across pages.
        await SeedOrderAsync(slug, "ord_ra_1", 3, "cus_rep_a", "eur", 10.00m, baseTime.AddMinutes(25));
        await SeedOrderAsync(slug, "ord_ra_2", 4, "cus_rep_a", "eur", 10.00m, baseTime.AddMinutes(30));
        await SeedOrderAsync(slug, "ord_rb_1", 5, "cus_rep_b", "eur", 10.00m, baseTime.AddMinutes(25));
        await SeedOrderAsync(slug, "ord_rb_2", 6, "cus_rep_b", "eur", 10.00m, baseTime.AddMinutes(30));

        using var client = factory.CreateClientFor([slug], roles: ["tenant-admin"]);

        var all = await client.GetFromJsonAsync<CustomerListDto>(new Uri("/api/crm/customers", UriKind.Relative), Ct);
        Assert.NotNull(all);
        Assert.Equal(
            ["cus_vip_recent", "cus_rep_a", "cus_rep_b", "cus_vip_old", "cus_no_orders_newer", "cus_no_orders_older"],
            all.Customers.Select(c => c.CustomerId));

        var page1 = await client.GetFromJsonAsync<CustomerListDto>(
            new Uri("/api/crm/customers?limit=2&offset=0", UriKind.Relative), Ct);
        var page2 = await client.GetFromJsonAsync<CustomerListDto>(
            new Uri("/api/crm/customers?limit=2&offset=2", UriKind.Relative), Ct);
        var page3 = await client.GetFromJsonAsync<CustomerListDto>(
            new Uri("/api/crm/customers?limit=2&offset=4", UriKind.Relative), Ct);

        Assert.NotNull(page1);
        Assert.NotNull(page2);
        Assert.NotNull(page3);
        Assert.Equal(6, page1.Total);
        Assert.Equal(2, page1.Limit);
        Assert.Equal(0, page1.Offset);
        Assert.Equal(2, page2.Offset);
        Assert.Equal(4, page3.Offset);
        Assert.Equal(["cus_vip_recent", "cus_rep_a"], page1.Customers.Select(c => c.CustomerId));
        Assert.Equal(["cus_rep_b", "cus_vip_old"], page2.Customers.Select(c => c.CustomerId));
        Assert.Equal(["cus_no_orders_newer", "cus_no_orders_older"], page3.Customers.Select(c => c.CustomerId));

        var vipOnly = await client.GetFromJsonAsync<CustomerListDto>(
            new Uri("/api/crm/customers?segment=VIP", UriKind.Relative), Ct);
        Assert.NotNull(vipOnly);
        Assert.Equal(new SegmentCountsDto(New: 2, Repeat: 2, Vip: 2), vipOnly.Segments);
        Assert.Equal(2, vipOnly.Total);
        Assert.Equal(["cus_vip_recent", "cus_vip_old"], vipOnly.Customers.Select(c => c.CustomerId));

        var vipPage1 = await client.GetFromJsonAsync<CustomerListDto>(
            new Uri("/api/crm/customers?segment=vip&limit=1&offset=0", UriKind.Relative), Ct);
        var vipPage2 = await client.GetFromJsonAsync<CustomerListDto>(
            new Uri("/api/crm/customers?segment=vip&limit=1&offset=1", UriKind.Relative), Ct);

        Assert.NotNull(vipPage1);
        Assert.NotNull(vipPage2);
        Assert.Equal(new SegmentCountsDto(New: 2, Repeat: 2, Vip: 2), vipPage1.Segments);
        Assert.Equal(2, vipPage1.Total);
        Assert.Equal(1, vipPage1.Limit);
        Assert.Equal(0, vipPage1.Offset);
        Assert.Equal(["cus_vip_recent"], vipPage1.Customers.Select(c => c.CustomerId));

        Assert.Equal(new SegmentCountsDto(New: 2, Repeat: 2, Vip: 2), vipPage2.Segments);
        Assert.Equal(2, vipPage2.Total);
        Assert.Equal(1, vipPage2.Limit);
        Assert.Equal(1, vipPage2.Offset);
        Assert.Equal(["cus_vip_old"], vipPage2.Customers.Select(c => c.CustomerId));
    }

    [Theory]
    [InlineData("/api/crm/customers?segment=gold")]
    [InlineData("/api/crm/customers?segment=")]
    [InlineData("/api/crm/customers?limit=0")]
    [InlineData("/api/crm/customers?limit=101")]
    [InlineData("/api/crm/customers?offset=-1")]
    public async Task ListRejectsInvalidQueryParametersWithValidationProblem(string path)
    {
        using var client = factory.CreateClientFor(["bakery-a"], roles: ["tenant-admin"]);

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task ListReportsAllInvalidQueryParametersInOneValidationProblem()
    {
        using var client = factory.CreateClientFor(["bakery-a"], roles: ["tenant-admin"]);

        using var response = await client.GetAsync(
            new Uri("/api/crm/customers?segment=gold&limit=abc&offset=x", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var errors = problem.GetProperty("errors");
        Assert.True(errors.TryGetProperty("segment", out _));
        Assert.True(errors.TryGetProperty("limit", out _));
        Assert.True(errors.TryGetProperty("offset", out _));
    }

    [Fact]
    public async Task ProfileReturnsOrderTimelineNewestFirstAndNotFoundWhenCustomerMissing()
    {
        var slug = await CreateTenantAsync();
        var baseTime = new DateTimeOffset(2026, 11, 23, 10, 0, 0, TimeSpan.Zero);

        await SeedCustomerAsync(slug, "cus_profile", "profile@example.test", true, baseTime);
        await SeedOrderAsync(slug, "ord_1", 101, "cus_profile", "eur", 40.00m, baseTime.AddMinutes(10));
        await SeedCaptureAsync(slug, "pay_1a", "ord_1", "eur", 15.00m, baseTime.AddMinutes(11));
        await SeedCaptureAsync(slug, "pay_1b", "ord_1", "eur", 25.00m, baseTime.AddMinutes(12));

        // Two orders at the same placedAt verify deterministic orderId tie-break.
        var tieTime = baseTime.AddMinutes(30);
        await SeedOrderAsync(slug, "ord_2a", 102, "cus_profile", "eur", 20.00m, tieTime);
        await SeedOrderAsync(slug, "ord_2b", 103, "cus_profile", "eur", 30.00m, tieTime);

        // An order whose customer event has not arrived yet must still return 404 on profile lookup.
        await SeedOrderAsync(slug, "ord_orphan", 104, "cus_order_only", "eur", 50.00m, baseTime.AddMinutes(40));

        using var client = factory.CreateClientFor([slug], roles: ["tenant-admin"]);

        var profile = await client.GetFromJsonAsync<CustomerProfileDto>(
            new Uri("/api/crm/customers/cus_profile", UriKind.Relative), Ct);

        Assert.NotNull(profile);
        Assert.Equal("cus_profile", profile.CustomerId);
        Assert.Equal("profile@example.test", profile.Email);
        Assert.True(profile.HasAccount);
        Assert.Equal(baseTime, profile.CreatedAt);
        Assert.Equal(3, profile.OrderCount);
        Assert.Equal(baseTime.AddMinutes(10), profile.FirstOrderAt);
        Assert.Equal(tieTime, profile.LastOrderAt);
        Assert.Equal([new CurrencyAmountDto("eur", 40.00m)], profile.LifetimeValue);
        Assert.Equal("repeat", profile.Segment);

        Assert.Equal(["ord_2b", "ord_2a", "ord_1"], profile.Orders.Select(o => o.OrderId));
        Assert.Equal(103, profile.Orders[0].DisplayId);
        Assert.Equal("awaiting", profile.Orders[0].PaymentStatus);
        Assert.Null(profile.Orders[0].CapturedAmount);
        Assert.Null(profile.Orders[0].CapturedAt);

        Assert.Equal(101, profile.Orders[2].DisplayId);
        Assert.Equal("captured", profile.Orders[2].PaymentStatus);
        Assert.Equal(40.00m, profile.Orders[2].CapturedAmount);
        Assert.Equal(baseTime.AddMinutes(12), profile.Orders[2].CapturedAt);

        using var missingResponse = await client.GetAsync(
            new Uri("/api/crm/customers/cus_unknown", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.NotFound, missingResponse.StatusCode);
        Assert.Equal("application/problem+json", missingResponse.Content.Headers.ContentType?.MediaType);

        using var orderOnlyResponse = await client.GetAsync(
            new Uri("/api/crm/customers/cus_order_only", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.NotFound, orderOnlyResponse.StatusCode);
        Assert.Equal("application/problem+json", orderOnlyResponse.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task TenantIsolationHidesOtherTenantsCustomersAndOrdersSharingCustomerId()
    {
        var slugA = await CreateTenantAsync();
        var slugB = await CreateTenantAsync();
        var baseTime = new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero);

        // Same customer_id string exists in both tenants; tenant B's orders must never count for tenant A.
        await SeedCustomerAsync(slugA, "cus_shared", "a@example.test", false, baseTime);
        await SeedOrderAsync(slugA, "ord_a_1", 1, "cus_shared", "eur", 15.00m, baseTime.AddMinutes(5));

        await SeedCustomerAsync(slugB, "cus_shared", "b@example.test", true, baseTime);
        await SeedOrdersAsync(slugB, "cus_shared", 5, baseTime.AddMinutes(10), 150.00m);
        await SeedCaptureAsync(slugB, "pay_b_big", "ord_cus_shared_0", "eur", 600.00m, baseTime.AddMinutes(15));
        await SeedCustomerAsync(slugB, "cus_only_b", "onlyb@example.test", true, baseTime.AddMinutes(20));

        using var clientA = factory.CreateClientFor([slugA, slugB], roles: ["tenant-admin"]);
        clientA.DefaultRequestHeaders.Add("X-Tenant-Id", slugA);

        var listA = await clientA.GetFromJsonAsync<CustomerListDto>(new Uri("/api/crm/customers", UriKind.Relative), Ct);
        Assert.NotNull(listA);
        Assert.Equal(new SegmentCountsDto(New: 1, Repeat: 0, Vip: 0), listA.Segments);
        var onlyA = Assert.Single(listA.Customers);
        Assert.Equal("cus_shared", onlyA.CustomerId);
        Assert.Equal("a@example.test", onlyA.Email);
        Assert.Equal(1, onlyA.OrderCount);
        Assert.Empty(onlyA.LifetimeValue);
        Assert.Equal("new", onlyA.Segment);

        var profileA = await clientA.GetFromJsonAsync<CustomerProfileDto>(
            new Uri("/api/crm/customers/cus_shared", UriKind.Relative), Ct);
        Assert.NotNull(profileA);
        Assert.Equal(1, profileA.OrderCount);
        Assert.Equal("new", profileA.Segment);
        Assert.Empty(profileA.LifetimeValue);
        Assert.Equal(["ord_a_1"], profileA.Orders.Select(o => o.OrderId));

        using var foreignResponse = await clientA.GetAsync(
            new Uri("/api/crm/customers/cus_only_b", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.NotFound, foreignResponse.StatusCode);
        Assert.Equal("application/problem+json", foreignResponse.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("/api/crm/customers")]
    [InlineData("/api/crm/customers/cus_any")]
    public async Task NonAdminReceivesForbiddenOnCrmEndpoints(string path)
    {
        using var client = factory.CreateClientFor(["bakery-a"]);

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task OverriddenSegmentThresholdsChangeCustomerSegment()
    {
        var slug = await CreateTenantAsync();
        var baseTime = new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);

        await SeedCustomerAsync(slug, "cus_three", "three@example.test", true, baseTime);
        await SeedOrdersAsync(slug, "cus_three", 3, baseTime.AddMinutes(5), 10.00m);

        // Under default thresholds (VipMinOrders = 5), 3 orders is "repeat".
        using var defaultClient = factory.CreateClientFor([slug], roles: ["tenant-admin"]);
        var defaultProfile = await defaultClient.GetFromJsonAsync<CustomerProfileDto>(
            new Uri("/api/crm/customers/cus_three", UriKind.Relative), Ct);
        Assert.NotNull(defaultProfile);
        Assert.Equal("repeat", defaultProfile.Segment);

        // Overriding VipMinOrders to 3 reclassifies the same customer as "vip" at query time.
        using var customFactory = factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Crm:Segments:VipMinOrders", "3"));
        using var customClient = customFactory.CreateClient();
        customClient.DefaultRequestHeaders.Authorization = defaultClient.DefaultRequestHeaders.Authorization;

        var customList = await customClient.GetFromJsonAsync<CustomerListDto>(
            new Uri("/api/crm/customers", UriKind.Relative), Ct);
        Assert.NotNull(customList);
        Assert.Equal(new SegmentCountsDto(New: 0, Repeat: 0, Vip: 1), customList.Segments);
        var customer = Assert.Single(customList.Customers);
        Assert.Equal("vip", customer.Segment);
    }

    [Fact]
    public void CrmOptionsValidatorAcceptsDefaultAndValidThresholds()
    {
        var validator = new CrmOptionsValidator();

        Assert.True(validator.Validate(null, new CrmOptions()).Succeeded);
        Assert.True(validator.Validate(null, new CrmOptions
        {
            RepeatMinOrders = 1,
            VipMinOrders = 2,
            VipMinLifetimeValue = 0.01m,
        }).Succeeded);
    }

    [Theory]
    [InlineData(0, 5, 500)]
    [InlineData(-1, 5, 500)]
    [InlineData(2, 2, 500)]
    [InlineData(4, 3, 500)]
    [InlineData(2, 5, 0)]
    [InlineData(2, 5, -10)]
    public void CrmOptionsValidatorRejectsInvalidThresholds(
        int repeatMinOrders, int vipMinOrders, decimal vipMinLifetimeValue)
    {
        var validator = new CrmOptionsValidator();
        var result = validator.Validate(null, new CrmOptions
        {
            RepeatMinOrders = repeatMinOrders,
            VipMinOrders = vipMinOrders,
            VipMinLifetimeValue = vipMinLifetimeValue,
        });

        Assert.True(result.Failed);
    }

    private async Task<string> CreateTenantAsync()
    {
        var slug = $"crm-{Guid.NewGuid():N}"[..16];
        var createdAt = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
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
        await owner.SaveChangesAsync(Ct);
        return slug;
    }

    private async Task SeedCustomerAsync(
        string tenantSlug, string customerId, string? email, bool hasAccount, DateTimeOffset createdAt)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await CommerceEventHandlers.Handle(
            new CommerceCustomerCreated(
                Guid.CreateVersion7(),
                tenantSlug,
                createdAt,
                new CommerceCustomerCreatedPayload(customerId, email, hasAccount)),
            scope.ServiceProvider.GetRequiredService<ICommerceProjection>(),
            Ct);
    }

    private async Task SeedOrdersAsync(
        string tenantSlug, string customerId, int count, DateTimeOffset startAt, decimal total)
    {
        for (var i = 0; i < count; i++)
        {
            await SeedOrderAsync(
                tenantSlug,
                $"ord_{customerId}_{i}",
                i + 1,
                customerId,
                "eur",
                total,
                startAt.AddMinutes(i));
        }
    }

    private async Task SeedOrderAsync(
        string tenantSlug,
        string orderId,
        int displayId,
        string? customerId,
        string currencyCode,
        decimal total,
        DateTimeOffset placedAt)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await CommerceEventHandlers.Handle(
            new CommerceOrderPlaced(
                Guid.CreateVersion7(),
                tenantSlug,
                placedAt,
                new CommerceOrderPlacedPayload(orderId, displayId, null, currencyCode, total, customerId)),
            scope.ServiceProvider.GetRequiredService<ICommerceProjection>(),
            Ct);
    }

    private async Task SeedCaptureAsync(
        string tenantSlug,
        string paymentId,
        string orderId,
        string currencyCode,
        decimal amount,
        DateTimeOffset capturedAt)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await CommerceEventHandlers.Handle(
            new CommercePaymentCaptured(
                Guid.CreateVersion7(),
                tenantSlug,
                capturedAt,
                new CommercePaymentCapturedPayload(paymentId, orderId, amount, currencyCode, capturedAt)),
            scope.ServiceProvider.GetRequiredService<ICommerceProjection>(),
            Ct);
    }

    private sealed record CustomerListDto(
        SegmentCountsDto Segments,
        int Total,
        int Limit,
        int Offset,
        IReadOnlyList<CustomerListItemDto> Customers);

    private sealed record SegmentCountsDto(int New, int Repeat, int Vip);

    private sealed record CustomerListItemDto(
        string CustomerId,
        string? Email,
        bool HasAccount,
        DateTimeOffset CreatedAt,
        int OrderCount,
        DateTimeOffset? LastOrderAt,
        IReadOnlyList<CurrencyAmountDto> LifetimeValue,
        string Segment);

    private sealed record CustomerProfileDto(
        string CustomerId,
        string? Email,
        bool HasAccount,
        DateTimeOffset CreatedAt,
        int OrderCount,
        DateTimeOffset? LastOrderAt,
        DateTimeOffset? FirstOrderAt,
        IReadOnlyList<CurrencyAmountDto> LifetimeValue,
        string Segment,
        IReadOnlyList<CustomerOrderItemDto> Orders);

    private sealed record CurrencyAmountDto(string CurrencyCode, decimal Amount);

    private sealed record CustomerOrderItemDto(
        string OrderId,
        int DisplayId,
        DateTimeOffset PlacedAt,
        string CurrencyCode,
        decimal Total,
        string PaymentStatus,
        decimal? CapturedAmount,
        DateTimeOffset? CapturedAt);
}
