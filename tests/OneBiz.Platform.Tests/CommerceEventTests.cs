using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OneBiz.Contracts;
using OneBiz.Platform.Commerce;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;
using OneBiz.Platform.Tenancy;
using RabbitMQ.Client;
using Wolverine;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;

namespace OneBiz.Platform.Tests;

public sealed class CommerceEventTests(PlatformApiFactory factory) : IClassFixture<PlatformApiFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OrderPlacedIsProjectedForTenantAAndHiddenFromTenantB()
    {
        var orderId = $"order_{Guid.NewGuid():N}";
        var placedAt = new DateTimeOffset(2026, 11, 28, 15, 0, 0, TimeSpan.Zero);
        var message = new CommerceOrderPlaced(
            Guid.CreateVersion7(),
            "bakery-a",
            placedAt,
            new CommerceOrderPlacedPayload(orderId, 3, "ann@example.test", "eur", 12.5m, "cus_01"));

        await HandleAsync(message);

        await using (var scopeA = await CreateAppScopeForTenantAsync("bakery-a"))
        {
            var dbA = scopeA.ServiceProvider.GetRequiredService<PlatformDbContext>();
            var order = await dbA.CommerceOrders.SingleOrDefaultAsync(o => o.OrderId == orderId, Ct);
            Assert.NotNull(order);
            Assert.Equal(3, order.DisplayId);
            Assert.Equal("ann@example.test", order.Email);
            Assert.Equal("eur", order.CurrencyCode);
            Assert.Equal(12.5m, order.Total);
            Assert.Equal("cus_01", order.CustomerId);
            Assert.Equal(CommercePaymentStatus.Awaiting, order.PaymentStatus);
            Assert.Null(order.CapturedAmount);
            Assert.Null(order.CapturedAt);
            Assert.Equal(placedAt, order.PlacedAt);
        }

        // Tenant B must never see tenant A's orders, even through IgnoreQueryFilters() (RLS enforces it).
        await using (var scopeB = await CreateAppScopeForTenantAsync("bakery-b"))
        {
            var dbB = scopeB.ServiceProvider.GetRequiredService<PlatformDbContext>();
            Assert.Empty(await dbB.CommerceOrders.IgnoreQueryFilters().ToListAsync(Ct));
        }
    }

    [Fact]
    public async Task DuplicateEventIdIsIgnoredAndDoesNotOverwriteWithDifferentPayload()
    {
        var eventId = Guid.CreateVersion7();
        var orderId = $"order_{Guid.NewGuid():N}";
        var first = new CommerceOrderPlaced(
            eventId,
            "bakery-a",
            new DateTimeOffset(2026, 11, 28, 15, 10, 0, TimeSpan.Zero),
            new CommerceOrderPlacedPayload(orderId, 10, "first@example.test", "eur", 15.0m, "cus_first"));
        var duplicateDifferentPayload = new CommerceOrderPlaced(
            eventId,
            "bakery-a",
            new DateTimeOffset(2026, 11, 28, 15, 20, 0, TimeSpan.Zero),
            new CommerceOrderPlacedPayload(orderId, 99, "tampered@example.test", "usd", 999.99m, "cus_other"));

        await HandleAsync(first);
        await HandleAsync(duplicateDifferentPayload);

        await using var owner = factory.CreateOwnerContext();
        var inboxRows = await owner.InboxEvents.IgnoreQueryFilters()
            .Where(e => e.EventId == eventId)
            .ToListAsync(Ct);
        Assert.Single(inboxRows);

        var orders = await owner.CommerceOrders.IgnoreQueryFilters()
            .Where(o => o.OrderId == orderId)
            .ToListAsync(Ct);
        var order = Assert.Single(orders);
        Assert.Equal(10, order.DisplayId);
        Assert.Equal("first@example.test", order.Email);
        Assert.Equal("eur", order.CurrencyCode);
        Assert.Equal(15.0m, order.Total);
        Assert.Equal("cus_first", order.CustomerId);
    }

    [Fact]
    public async Task PaymentCapturedAfterOrderPlacedMarksOrderCaptured()
    {
        var orderId = $"order_{Guid.NewGuid():N}";
        var placedAt = new DateTimeOffset(2026, 11, 28, 15, 0, 0, TimeSpan.Zero);
        var capturedAt = new DateTimeOffset(2026, 11, 28, 15, 5, 0, TimeSpan.Zero);

        await HandleAsync(new CommerceOrderPlaced(
            Guid.CreateVersion7(),
            "bakery-a",
            placedAt,
            new CommerceOrderPlacedPayload(orderId, 11, "buyer@example.test", "eur", 18.75m, null)));

        await HandleAsync(new CommercePaymentCaptured(
            Guid.CreateVersion7(),
            "bakery-a",
            capturedAt,
            new CommercePaymentCapturedPayload($"pay_{Guid.NewGuid():N}", orderId, 18.75m, "eur", capturedAt)));

        await using var owner = factory.CreateOwnerContext();
        var order = await owner.CommerceOrders.IgnoreQueryFilters()
            .SingleAsync(o => o.OrderId == orderId, Ct);
        Assert.Equal(CommercePaymentStatus.Captured, order.PaymentStatus);
        Assert.Equal(18.75m, order.CapturedAmount);
        Assert.Equal(capturedAt, order.CapturedAt);

        // A later re-emitted order.placed with a new event_id must not downgrade captured status back to awaiting.
        await HandleAsync(new CommerceOrderPlaced(
            Guid.CreateVersion7(),
            "bakery-a",
            placedAt,
            new CommerceOrderPlacedPayload(orderId, 11, "buyer@example.test", "eur", 18.75m, null)));

        var reloaded = await owner.CommerceOrders.IgnoreQueryFilters()
            .AsNoTracking()
            .SingleAsync(o => o.OrderId == orderId, Ct);
        Assert.Equal(CommercePaymentStatus.Captured, reloaded.PaymentStatus);
        Assert.Equal(18.75m, reloaded.CapturedAmount);
    }

    [Fact]
    public async Task PaymentCapturedBeforeOrderWaitsAndIsAppliedWhenOrderIsPlaced()
    {
        var orderId = $"order_{Guid.NewGuid():N}";
        var paymentId = $"pay_{Guid.NewGuid():N}";
        var capturedAt = new DateTimeOffset(2026, 11, 28, 15, 15, 0, TimeSpan.Zero);
        var capture = new CommercePaymentCaptured(Guid.CreateVersion7(), "bakery-a", capturedAt,
            new CommercePaymentCapturedPayload(paymentId, orderId, 12.5m, "eur", capturedAt));

        await HandleAsync(capture);

        await using (var scopeA = await CreateAppScopeForTenantAsync("bakery-a"))
        {
            var dbA = scopeA.ServiceProvider.GetRequiredService<PlatformDbContext>();
            var pending = await dbA.CommercePendingCaptures.SingleAsync(c => c.PaymentId == paymentId, Ct);
            Assert.Equal(orderId, pending.OrderId);
            Assert.Equal(12.5m, pending.Amount);
            Assert.Equal("eur", pending.CurrencyCode);
            Assert.Equal(capturedAt, pending.CapturedAt);
            Assert.Equal(PlatformApiFactory.Now, pending.ReceivedAt);
            Assert.True(await dbA.InboxEvents.AnyAsync(e => e.EventId == capture.EventId, Ct));
            Assert.False(await dbA.CommerceOrders.AnyAsync(o => o.OrderId == orderId, Ct));
        }

        await using (var scopeB = await CreateAppScopeForTenantAsync("bakery-b"))
        {
            var dbB = scopeB.ServiceProvider.GetRequiredService<PlatformDbContext>();
            Assert.False(await dbB.CommercePendingCaptures.IgnoreQueryFilters().AnyAsync(c => c.PaymentId == paymentId, Ct));
        }

        var earlierCaptureAt = capturedAt.AddMinutes(-1);
        await HandleAsync(new CommercePaymentCaptured(Guid.CreateVersion7(), "bakery-a", earlierCaptureAt,
            new CommercePaymentCapturedPayload($"pay_{Guid.NewGuid():N}", orderId, 6.25m, "eur", earlierCaptureAt)));
        await HandleAsync(new CommerceOrderPlaced(Guid.CreateVersion7(), "bakery-a", capturedAt.AddMinutes(-5),
            new CommerceOrderPlacedPayload(orderId, 10, null, "eur", 18.75m, null)));

        await using var owner = factory.CreateOwnerContext();
        var order = await owner.CommerceOrders.IgnoreQueryFilters().SingleAsync(o => o.OrderId == orderId, Ct);
        Assert.Equal(CommercePaymentStatus.Captured, order.PaymentStatus);
        Assert.Equal(18.75m, order.CapturedAmount);
        Assert.Equal(capturedAt, order.CapturedAt);
        Assert.False(await owner.CommercePendingCaptures.IgnoreQueryFilters().AnyAsync(c => c.OrderId == orderId, Ct));
    }

    [Fact]
    public async Task DuplicatePaymentCaptureIsIgnoredBeforeAndAfterOrderIsPlaced()
    {
        var orderId = $"order_{Guid.NewGuid():N}";
        var capturedAt = new DateTimeOffset(2026, 11, 28, 15, 15, 0, TimeSpan.Zero);
        var capture = new CommercePaymentCaptured(Guid.CreateVersion7(), "bakery-a", capturedAt,
            new CommercePaymentCapturedPayload($"pay_{Guid.NewGuid():N}", orderId, 12.5m, "eur", capturedAt));
        var duplicate = capture with { Payload = capture.Payload with { Amount = 999.99m } };

        await HandleAsync(capture);
        await HandleAsync(duplicate);
        await HandleAsync(new CommerceOrderPlaced(Guid.CreateVersion7(), "bakery-a", capturedAt.AddMinutes(-5),
            new CommerceOrderPlacedPayload(orderId, 10, null, "eur", 12.5m, null)));
        await HandleAsync(duplicate);

        await using var owner = factory.CreateOwnerContext();
        Assert.Equal(1, await owner.InboxEvents.IgnoreQueryFilters().CountAsync(e => e.EventId == capture.EventId, Ct));
        var order = await owner.CommerceOrders.IgnoreQueryFilters().SingleAsync(o => o.OrderId == orderId, Ct);
        Assert.Equal(CommercePaymentStatus.Captured, order.PaymentStatus);
        Assert.Equal(12.5m, order.CapturedAmount);
        Assert.Equal(capturedAt, order.CapturedAt);
        Assert.False(await owner.CommercePendingCaptures.IgnoreQueryFilters().AnyAsync(c => c.OrderId == orderId, Ct));
    }

    [Fact]
    public async Task UnknownTenantThrowsAndWritesNothing()
    {
        var eventId = Guid.CreateVersion7();
        var orderId = $"order_unknown_{Guid.NewGuid():N}";

        var error = await Assert.ThrowsAsync<UnknownTenantException>(() => HandleAsync(new CommerceOrderPlaced(
            eventId,
            "bakery-unknown",
            PlatformApiFactory.Now,
            new CommerceOrderPlacedPayload(orderId, 1, "ghost@example.test", "eur", 5.0m, null))));

        Assert.Equal("bakery-unknown", error.TenantSlug);

        await using var owner = factory.CreateOwnerContext();
        Assert.False(await owner.InboxEvents.IgnoreQueryFilters().AnyAsync(e => e.EventId == eventId, Ct));
        Assert.False(await owner.CommerceOrders.IgnoreQueryFilters().AnyAsync(o => o.OrderId == orderId, Ct));
    }

    [Fact]
    public async Task CustomerCreatedIsUpsertedAndReEmitWithNewEventIdKeepsSingleRow()
    {
        var customerId = $"cus_{Guid.NewGuid():N}";
        var createdAt = new DateTimeOffset(2026, 11, 28, 14, 0, 0, TimeSpan.Zero);

        await HandleAsync(new CommerceCustomerCreated(
            Guid.CreateVersion7(),
            "bakery-a",
            createdAt,
            new CommerceCustomerCreatedPayload(customerId, "guest@example.test", false)));

        await HandleAsync(new CommerceCustomerCreated(
            Guid.CreateVersion7(),
            "bakery-a",
            createdAt.AddMinutes(1),
            new CommerceCustomerCreatedPayload(customerId, "member@example.test", true)));

        await using var owner = factory.CreateOwnerContext();
        var customers = await owner.CommerceCustomers.IgnoreQueryFilters()
            .Where(c => c.CustomerId == customerId)
            .ToListAsync(Ct);
        var customer = Assert.Single(customers);
        Assert.Equal("member@example.test", customer.Email);
        Assert.True(customer.HasAccount);
        Assert.Equal(createdAt, customer.CreatedAt);
    }

    [Fact]
    public async Task WolverineResolvesCommerceAliasesAndDispatchesPlainJsonDeliveries()
    {
        // Trigger host startup before inspecting Wolverine's runtime registry and handler graph.
        using var _ = factory.CreateClient();
        var runtime = factory.Services.GetRequiredService<IWolverineRuntime>();
        var endpoint = runtime.Endpoints.EndpointFor(new Uri($"rabbitmq://queue/{EventTypes.PlatformCommerceQueue}"));
        Assert.NotNull(endpoint);

        var handlers = factory.Services.GetRequiredService<HandlerGraph>();
        Assert.NotNull(handlers.ChainFor<CommerceOrderPlaced>());
        Assert.NotNull(handlers.ChainFor<CommerceCustomerCreated>());
        Assert.NotNull(handlers.ChainFor<CommercePaymentCaptured>());

        var orderId = $"order_wolv_{Guid.NewGuid():N}";
        var customerId = $"cus_wolv_{Guid.NewGuid():N}";
        var paymentId = $"pay_wolv_{Guid.NewGuid():N}";

        var orderEnvelope = MapPlainJsonEnvelope(endpoint, runtime, EventTypes.CommerceOrderPlaced, $$"""
            {"event_id":"{{Guid.CreateVersion7()}}","tenant_slug":"bakery-a","type":"commerce.order.placed",
             "occurred_at":"2026-11-28T15:00:00.000Z",
             "payload":{"order_id":"{{orderId}}","display_id":42,"email":"wolv@example.test",
                        "currency_code":"eur","total":"21.5","customer_id":"{{customerId}}"} }
            """);
        await runtime.Pipeline.TryDeserializeEnvelope(orderEnvelope);
        var orderMessage = Assert.IsType<CommerceOrderPlaced>(orderEnvelope.Message);

        var customerEnvelope = MapPlainJsonEnvelope(endpoint, runtime, EventTypes.CommerceCustomerCreated, $$"""
            {"event_id":"{{Guid.CreateVersion7()}}","tenant_slug":"bakery-a","type":"commerce.customer.created",
             "occurred_at":"2026-11-28T15:00:00.000Z",
             "payload":{"customer_id":"{{customerId}}","email":"wolv@example.test","has_account":true} }
            """);
        await runtime.Pipeline.TryDeserializeEnvelope(customerEnvelope);
        var customerMessage = Assert.IsType<CommerceCustomerCreated>(customerEnvelope.Message);

        var paymentEnvelope = MapPlainJsonEnvelope(endpoint, runtime, EventTypes.CommercePaymentCaptured, $$"""
            {"event_id":"{{Guid.CreateVersion7()}}","tenant_slug":"bakery-a","type":"commerce.payment.captured",
             "occurred_at":"2026-11-28T15:05:00.000Z",
             "payload":{"payment_id":"{{paymentId}}","order_id":"{{orderId}}",
                        "amount":"21.5","currency_code":"eur","captured_at":"2026-11-28T15:05:00.000Z"} }
            """);
        await runtime.Pipeline.TryDeserializeEnvelope(paymentEnvelope);
        var paymentMessage = Assert.IsType<CommercePaymentCaptured>(paymentEnvelope.Message);

        var tracked = await factory.Services.TrackActivity().ExecuteAndWaitAsync(async Task (context) =>
        {
            await context.InvokeAsync(customerMessage, Ct);
            await context.InvokeAsync(orderMessage, Ct);
            await context.InvokeAsync(paymentMessage, Ct);
        });

        Assert.Equal(customerMessage, tracked.Executed.SingleMessage<CommerceCustomerCreated>());
        Assert.Equal(orderMessage, tracked.Executed.SingleMessage<CommerceOrderPlaced>());
        Assert.Equal(paymentMessage, tracked.Executed.SingleMessage<CommercePaymentCaptured>());

        await using var owner = factory.CreateOwnerContext();
        var projectedOrder = await owner.CommerceOrders.IgnoreQueryFilters()
            .SingleAsync(o => o.OrderId == orderId, Ct);
        Assert.Equal(CommercePaymentStatus.Captured, projectedOrder.PaymentStatus);
        Assert.Equal(21.5m, projectedOrder.CapturedAmount);
        Assert.True(await owner.CommerceCustomers.IgnoreQueryFilters().AnyAsync(c => c.CustomerId == customerId, Ct));
    }

    private static Envelope MapPlainJsonEnvelope(
        Wolverine.Configuration.Endpoint endpoint, IWolverineRuntime runtime, string amqpType, string json)
    {
        var envelope = new Envelope { Data = Encoding.UTF8.GetBytes(json) };
        new RabbitMqEnvelopeMapper(endpoint, runtime).MapIncomingToEnvelope(envelope,
            new BasicProperties { Type = amqpType, ContentType = "application/json" });
        return envelope;
    }

    private async Task HandleAsync(CommerceOrderPlaced message)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var projection = scope.ServiceProvider.GetRequiredService<ICommerceProjection>();
        await CommerceEventHandlers.Handle(message, projection, Ct);
    }

    private async Task HandleAsync(CommerceCustomerCreated message)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var projection = scope.ServiceProvider.GetRequiredService<ICommerceProjection>();
        await CommerceEventHandlers.Handle(message, projection, Ct);
    }

    private async Task HandleAsync(CommercePaymentCaptured message)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var projection = scope.ServiceProvider.GetRequiredService<ICommerceProjection>();
        await CommerceEventHandlers.Handle(message, projection, Ct);
    }

    private async Task<AsyncServiceScope> CreateAppScopeForTenantAsync(string slug)
    {
        var scope = factory.Services.CreateAsyncScope();
        try
        {
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            var tenantId = await db.Tenants.AsNoTracking()
                .Where(t => t.Slug == slug)
                .Select(t => t.Id)
                .SingleAsync(Ct);
            scope.ServiceProvider.GetRequiredService<TenantContext>().Set(slug, tenantId);
            return scope;
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }
}

public sealed class CommerceEndpointTests(PlatformApiFactory factory) : IClassFixture<PlatformApiFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OrdersAndCustomersReturnOnlyCurrentTenantRowsNewestFirst()
    {
        var baseTime = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        await HandleAsync(new CommerceOrderPlaced(
            Guid.CreateVersion7(), "bakery-a", baseTime,
            new CommerceOrderPlacedPayload("ord_a_1", 1, "a1@example.test", "eur", 6.0m, "cus_a_1")));
        await HandleAsync(new CommerceOrderPlaced(
            Guid.CreateVersion7(), "bakery-a", baseTime.AddMinutes(5),
            new CommerceOrderPlacedPayload("ord_a_2", 2, "a2@example.test", "eur", 12.5m, "cus_a_2")));
        await HandleAsync(new CommercePaymentCaptured(
            Guid.CreateVersion7(), "bakery-a", baseTime.AddMinutes(6),
            new CommercePaymentCapturedPayload("pay_a_2", "ord_a_2", 12.5m, "eur", baseTime.AddMinutes(6))));
        await HandleAsync(new CommerceOrderPlaced(
            Guid.CreateVersion7(), "bakery-b", baseTime.AddMinutes(10),
            new CommerceOrderPlacedPayload("ord_b_1", 1, "b1@example.test", "eur", 9.0m, "cus_b_1")));

        await HandleAsync(new CommerceCustomerCreated(
            Guid.CreateVersion7(), "bakery-a", baseTime,
            new CommerceCustomerCreatedPayload("cus_a_1", "a1@example.test", false)));
        await HandleAsync(new CommerceCustomerCreated(
            Guid.CreateVersion7(), "bakery-a", baseTime.AddMinutes(4),
            new CommerceCustomerCreatedPayload("cus_a_2", "a2@example.test", true)));
        await HandleAsync(new CommerceCustomerCreated(
            Guid.CreateVersion7(), "bakery-b", baseTime.AddMinutes(9),
            new CommerceCustomerCreatedPayload("cus_b_1", "b1@example.test", true)));

        using var clientA = factory.CreateClientFor(["bakery-a", "bakery-b"], adminOf: ["bakery-a", "bakery-b"]);
        clientA.DefaultRequestHeaders.Add("X-Tenant-Id", "bakery-a");

        var ordersA = await clientA.GetFromJsonAsync<OrdersResponseDto>(new Uri("/api/commerce/orders", UriKind.Relative), Ct);
        Assert.NotNull(ordersA);
        Assert.Equal(["ord_a_2", "ord_a_1"], ordersA.Orders.Select(o => o.OrderId));
        Assert.Equal("captured", ordersA.Orders[0].PaymentStatus);
        Assert.Equal(12.5m, ordersA.Orders[0].CapturedAmount);
        Assert.Equal(baseTime.AddMinutes(6), ordersA.Orders[0].CapturedAt);
        Assert.Equal("awaiting", ordersA.Orders[1].PaymentStatus);
        Assert.Null(ordersA.Orders[1].CapturedAmount);

        var customersA = await clientA.GetFromJsonAsync<CustomersResponseDto>(new Uri("/api/commerce/customers", UriKind.Relative), Ct);
        Assert.NotNull(customersA);
        Assert.Equal(["cus_a_2", "cus_a_1"], customersA.Customers.Select(c => c.CustomerId));
        Assert.True(customersA.Customers[0].HasAccount);
        Assert.False(customersA.Customers[1].HasAccount);

        using var clientB = factory.CreateClientFor(["bakery-a", "bakery-b"], adminOf: ["bakery-a", "bakery-b"]);
        clientB.DefaultRequestHeaders.Add("X-Tenant-Id", "bakery-b");

        var ordersB = await clientB.GetFromJsonAsync<OrdersResponseDto>(new Uri("/api/commerce/orders", UriKind.Relative), Ct);
        Assert.NotNull(ordersB);
        var onlyOrderB = Assert.Single(ordersB.Orders);
        Assert.Equal("ord_b_1", onlyOrderB.OrderId);

        var customersB = await clientB.GetFromJsonAsync<CustomersResponseDto>(new Uri("/api/commerce/customers", UriKind.Relative), Ct);
        Assert.NotNull(customersB);
        var onlyCustomerB = Assert.Single(customersB.Customers);
        Assert.Equal("cus_b_1", onlyCustomerB.CustomerId);
    }

    [Theory]
    [InlineData("/api/commerce/orders")]
    [InlineData("/api/commerce/customers")]
    public async Task NonAdminReceivesForbidden(string path)
    {
        using var client = factory.CreateClientFor(["bakery-a"]);

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("/api/commerce/orders")]
    [InlineData("/api/commerce/customers")]
    public async Task MissingTenantWithMultipleMembershipsReceivesBadRequest(string path)
    {
        using var client = factory.CreateClientFor(["bakery-a", "bakery-b"], adminOf: ["bakery-a", "bakery-b"]);

        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    private async Task HandleAsync(CommerceOrderPlaced message)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await CommerceEventHandlers.Handle(message, scope.ServiceProvider.GetRequiredService<ICommerceProjection>(), Ct);
    }

    private async Task HandleAsync(CommerceCustomerCreated message)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await CommerceEventHandlers.Handle(message, scope.ServiceProvider.GetRequiredService<ICommerceProjection>(), Ct);
    }

    private async Task HandleAsync(CommercePaymentCaptured message)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await CommerceEventHandlers.Handle(message, scope.ServiceProvider.GetRequiredService<ICommerceProjection>(), Ct);
    }

    private sealed record OrdersResponseDto(IReadOnlyList<OrderDto> Orders);

    private sealed record OrderDto(
        string OrderId,
        int DisplayId,
        string? Email,
        string CurrencyCode,
        decimal Total,
        string PaymentStatus,
        decimal? CapturedAmount,
        DateTimeOffset PlacedAt,
        DateTimeOffset? CapturedAt);

    private sealed record CustomersResponseDto(IReadOnlyList<CustomerDto> Customers);

    private sealed record CustomerDto(string CustomerId, string? Email, bool HasAccount, DateTimeOffset CreatedAt);
}
