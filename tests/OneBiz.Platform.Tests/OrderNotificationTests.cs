using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using Npgsql;
using OneBiz.Contracts;
using OneBiz.Platform.Commerce;
using OneBiz.Platform.Data;
using OneBiz.Platform.Data.Entities;
using OneBiz.Platform.Notifications;
using Wolverine.Tracking;

namespace OneBiz.Platform.Tests;

public sealed class OrderNotificationTests : IClassFixture<PlatformApiFactory>, IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly PlatformApiFactory _factory;

    public OrderNotificationTests(PlatformApiFactory factory)
    {
        _factory = factory;
        _factory.Mailer.Reset();
    }

    public void Dispose()
    {
        _factory.TransactionInterceptor = null;
        _factory.Mailer.Reset();
    }

    [Fact]
    public async Task NewOrderPlacedSendsOwnerEmailWithExpectedFieldsAndMessageId()
    {
        var orderId = $"order_{Guid.NewGuid():N}";
        var placedAt = new DateTimeOffset(2026, 11, 28, 15, 30, 0, TimeSpan.Zero);
        var message = new CommerceOrderPlaced(
            Guid.CreateVersion7(),
            "bakery-a",
            placedAt,
            new CommerceOrderPlacedPayload(orderId, 42, "ann@example.test", "eur", 12.5m, "cus_01"));

        var tracked = await _factory.Services.TrackActivity()
            .ExecuteAndWaitAsync(async Task (context) => await context.InvokeAsync(message, Ct));

        Assert.Single(tracked.Executed.MessagesOf<OrderPlacedNotification>());
        var mail = Assert.Single(_factory.Mailer.Sent);
        Assert.Equal("alice@onebiz.test", mail.To);
        Assert.Equal("New order #42 in Bakery A", mail.Subject);
        Assert.Equal($"<order-{orderId}.bakery-a@onebiz.test>", mail.MessageId);
        Assert.Contains("#42", mail.TextBody, StringComparison.Ordinal);
        Assert.Contains("12.50 EUR", mail.TextBody, StringComparison.Ordinal);
        Assert.Contains("ann@example.test", mail.TextBody, StringComparison.Ordinal);
        Assert.Contains("2026-11-28T15:30:00Z", mail.TextBody, StringComparison.Ordinal);
        Assert.Contains($"https://localhost:7008/apps/commerce/app/orders/{orderId}", mail.TextBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GuestOrderUsesGuestLabelInBody()
    {
        var orderId = $"order_{Guid.NewGuid():N}";
        var message = new CommerceOrderPlaced(
            Guid.CreateVersion7(),
            "bakery-a",
            new DateTimeOffset(2026, 11, 28, 16, 0, 0, TimeSpan.Zero),
            new CommerceOrderPlacedPayload(orderId, 7, null, "eur", 9m, null));

        await _factory.Services.TrackActivity()
            .ExecuteAndWaitAsync(async Task (context) => await context.InvokeAsync(message, Ct));

        var mail = Assert.Single(_factory.Mailer.Sent);
        Assert.Contains("guest", mail.TextBody, StringComparison.Ordinal);
        Assert.Contains("9.00 EUR", mail.TextBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DuplicateEventAndExistingOrderUpdateDoNotSendAdditionalMails()
    {
        var eventId = Guid.CreateVersion7();
        var orderId = $"order_{Guid.NewGuid():N}";
        var placedAt = new DateTimeOffset(2026, 11, 28, 16, 15, 0, TimeSpan.Zero);
        var original = new CommerceOrderPlaced(
            eventId,
            "bakery-a",
            placedAt,
            new CommerceOrderPlacedPayload(orderId, 50, "buyer@example.test", "eur", 20m, "cus_50"));
        var replayUpdate = new CommerceOrderPlaced(
            Guid.CreateVersion7(),
            "bakery-a",
            placedAt.AddMinutes(1),
            new CommerceOrderPlacedPayload(orderId, 50, "updated@example.test", "eur", 25m, "cus_50"));

        await _factory.Services.TrackActivity()
            .ExecuteAndWaitAsync(async Task (context) => await context.InvokeAsync(original, Ct));
        await _factory.Services.TrackActivity()
            .ExecuteAndWaitAsync(async Task (context) => await context.InvokeAsync(original, Ct));
        await _factory.Services.TrackActivity()
            .ExecuteAndWaitAsync(async Task (context) => await context.InvokeAsync(replayUpdate, Ct));

        var mail = Assert.Single(_factory.Mailer.Sent);
        Assert.Equal($"<order-{orderId}.bakery-a@onebiz.test>", mail.MessageId);
    }

    [Fact]
    public async Task LostCommitAcknowledgmentStillSendsExactlyOneMail()
    {
        var orderId = $"order_lostack_{Guid.NewGuid():N}";
        var message = new CommerceOrderPlaced(
            Guid.CreateVersion7(),
            "bakery-a",
            PlatformApiFactory.Now,
            new CommerceOrderPlacedPayload(orderId, 98, "lostack@example.test", "eur", 11m, null));

        // Force host startup before attaching the interceptor so startup queries are unaffected.
        using var _ = _factory.CreateClient();
        var interceptor = new LostCommitAcknowledgmentInterceptor();
        _factory.TransactionInterceptor = interceptor;
        try
        {
            await _factory.Services.TrackActivity()
                .ExecuteAndWaitAsync(async Task (context) =>
                {
                    await using var scope = _factory.Services.CreateAsyncScope();
                    var projection = scope.ServiceProvider.GetRequiredService<ICommerceProjection>();
                    await projection.HandleAsync(message, Ct);
                });
        }
        finally
        {
            _factory.TransactionInterceptor = null;
        }

        Assert.Equal(1, interceptor.Injected);
        var mail = Assert.Single(_factory.Mailer.Sent);
        Assert.Equal($"<order-{orderId}.bakery-a@onebiz.test>", mail.MessageId);

        await using var owner = _factory.CreateOwnerContext();
        Assert.True(await owner.CommerceOrders.IgnoreQueryFilters().AnyAsync(o => o.OrderId == orderId, Ct));
    }

    [Fact]
    public async Task RolledBackProjectionTransactionDiscardsNotificationEnvelope()
    {
        var eventId = Guid.CreateVersion7();
        var orderId = $"order_rollback_{Guid.NewGuid():N}";
        var message = new CommerceOrderPlaced(
            eventId,
            "bakery-a",
            PlatformApiFactory.Now,
            new CommerceOrderPlacedPayload(orderId, 99, "rollback@example.test", "eur", 30m, null));

        // Force host startup before attaching the interceptor so startup queries are unaffected.
        using var _ = _factory.CreateClient();
        var interceptor = new RollbackOnCommitInterceptor(orderId);
        _factory.TransactionInterceptor = interceptor;
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await using var scope = _factory.Services.CreateAsyncScope();
                var projection = scope.ServiceProvider.GetRequiredService<ICommerceProjection>();
                await projection.HandleAsync(message, Ct);
            });
        }
        finally
        {
            _factory.TransactionInterceptor = null;
        }

        Assert.Equal(1, interceptor.EnvelopesForOrderBeforeRollback);
        Assert.Empty(_factory.Mailer.Sent);

        await using var owner = _factory.CreateOwnerContext();
        Assert.False(await owner.CommerceOrders.IgnoreQueryFilters().AnyAsync(o => o.OrderId == orderId, Ct));
        Assert.False(await owner.InboxEvents.IgnoreQueryFilters().AnyAsync(e => e.EventId == eventId, Ct));
        Assert.Equal(0, await CountStoredEnvelopesForOrderAsync(owner, orderId));
    }

    [Fact]
    public async Task TenantWithoutNotificationEmailSkipsMailWithoutException()
    {
        var slug = "silent-" + Guid.NewGuid().ToString("N")[..8];
        var orderId = $"order_{Guid.NewGuid():N}";
        await using (var owner = _factory.CreateOwnerContext())
        {
            var tenant = new Tenant
            {
                Slug = slug,
                Name = "Silent Bakery",
                CreatedAt = PlatformApiFactory.Now,
            };
            tenant.Subscriptions.Add(new Subscription { PlanCode = PlanCatalog.Free, StartedAt = PlatformApiFactory.Now });
            owner.Tenants.Add(tenant);
            await owner.SaveChangesAsync(Ct);
        }

        var message = new CommerceOrderPlaced(
            Guid.CreateVersion7(),
            slug,
            PlatformApiFactory.Now,
            new CommerceOrderPlacedPayload(orderId, 1, "customer@example.test", "eur", 5m, null));

        var tracked = await _factory.Services.TrackActivity()
            .ExecuteAndWaitAsync(async Task (context) => await context.InvokeAsync(message, Ct));

        Assert.Single(tracked.Executed.MessagesOf<OrderPlacedNotification>());
        Assert.Empty(_factory.Mailer.Sent);

        await using var verify = _factory.CreateOwnerContext();
        Assert.True(await verify.CommerceOrders.IgnoreQueryFilters().AnyAsync(o => o.OrderId == orderId, Ct));
    }

    [Fact]
    public async Task HandlerCannotReadTenantBOrderUnderTenantA()
    {
        var orderBId = $"order_b_{Guid.NewGuid():N}";
        var messageB = new CommerceOrderPlaced(
            Guid.CreateVersion7(),
            "bakery-b",
            PlatformApiFactory.Now,
            new CommerceOrderPlacedPayload(orderBId, 12, "b@example.test", "eur", 19.99m, null));

        await _factory.Services.TrackActivity()
            .ExecuteAndWaitAsync(async Task (context) => await context.InvokeAsync(messageB, Ct));
        Assert.Single(_factory.Mailer.Sent);
        _factory.Mailer.Reset();

        Guid tenantAId;
        await using (var owner = _factory.CreateOwnerContext())
        {
            tenantAId = await owner.Tenants
                .AsNoTracking()
                .Where(t => t.Slug == "bakery-a")
                .Select(t => t.Id)
                .SingleAsync(Ct);
        }

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<IOrderPlacedNotificationService>();
            await OrderPlacedNotificationHandler.HandleAsync(
                new OrderPlacedNotification(tenantAId, "bakery-a", orderBId), service, Ct);
        }

        Assert.Empty(_factory.Mailer.Sent);
    }

    [Fact]
    public async Task SeederBackfillsMissingNotificationSettingsWithoutOverwritingExistingAddress()
    {
        await using (var owner = _factory.CreateOwnerContext())
        {
            var bakeryAId = await owner.Tenants.Where(t => t.Slug == "bakery-a").Select(t => t.Id).SingleAsync(Ct);
            var bakeryBId = await owner.Tenants.Where(t => t.Slug == "bakery-b").Select(t => t.Id).SingleAsync(Ct);
            await owner.TenantNotificationSettings.IgnoreQueryFilters()
                .Where(s => s.TenantId == bakeryAId).ExecuteDeleteAsync(Ct);
            await owner.TenantNotificationSettings.IgnoreQueryFilters()
                .Where(s => s.TenantId == bakeryBId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Email, "custom@bakery-b.test"), Ct);
        }

        try
        {
            await using var owner = _factory.CreateOwnerContext();
            await DevDataSeeder.SeedAsync(owner, TimeProvider.System, Ct);

            var settings = await owner.TenantNotificationSettings.IgnoreQueryFilters().AsNoTracking()
                .Join(owner.Tenants, s => s.TenantId, t => t.Id, (s, t) => new { t.Slug, s.Email })
                .ToDictionaryAsync(x => x.Slug, x => x.Email, Ct);
            Assert.Equal("alice@onebiz.test", settings["bakery-a"]);
            Assert.Equal("custom@bakery-b.test", settings["bakery-b"]);
        }
        finally
        {
            await using var restore = _factory.CreateOwnerContext();
            await restore.TenantNotificationSettings.IgnoreQueryFilters()
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Email, "alice@onebiz.test"), Ct);
        }
    }

    [Fact]
    public void MailKitOwnerMailerBuildsRfc5322MessageAndParsesMailPitEndpoint()
    {
        var mail = new OwnerMail(
            "alice@onebiz.test",
            "New order #42 in Bakery A",
            "Body text",
            "<order-ord_42.bakery-a@onebiz.test>");

        using var mime = MailKitOwnerMailer.BuildMimeMessage(mail, "OneBiz <no-reply@onebiz.test>");

        var from = Assert.Single(mime.From.Mailboxes);
        Assert.Equal("OneBiz", from.Name);
        Assert.Equal("no-reply@onebiz.test", from.Address);
        Assert.Equal("alice@onebiz.test", mime.To.Mailboxes.Single().Address);
        Assert.Equal("New order #42 in Bakery A", mime.Subject);
        Assert.Equal("Body text", mime.TextBody);
        Assert.Equal("<order-ord_42.bakery-a@onebiz.test>", mime.Headers[HeaderId.MessageId]);
        Assert.Equal(("localhost", 1025), MailKitOwnerMailer.ResolveSmtpEndpoint("Endpoint=smtp://localhost:1025"));
    }

    private static async Task<int> CountStoredEnvelopesForOrderAsync(PlatformDbContext db, string orderId)
    {
        var incoming = await db.Database.SqlQuery<int>($"""
            SELECT count(*)::integer AS "Value"
            FROM wolverine.wolverine_incoming_envelopes
            WHERE position(convert_to({orderId}, 'UTF8') in body) > 0
            """).SingleAsync(Ct);
        var outgoing = await db.Database.SqlQuery<int>($"""
            SELECT count(*)::integer AS "Value"
            FROM wolverine.wolverine_outgoing_envelopes
            WHERE position(convert_to({orderId}, 'UTF8') in body) > 0
            """).SingleAsync(Ct);
        return incoming + outgoing;
    }

    private sealed class RollbackOnCommitInterceptor(string orderId) : DbTransactionInterceptor
    {
        public long EnvelopesForOrderBeforeRollback { get; private set; } = -1;

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            await using var check = transaction.Connection!.CreateCommand();
            check.Transaction = transaction;
            check.CommandText = """
                SELECT (
                    (SELECT count(*) FROM wolverine.wolverine_incoming_envelopes
                     WHERE position(convert_to(@order_id, 'UTF8') in body) > 0) +
                    (SELECT count(*) FROM wolverine.wolverine_outgoing_envelopes
                     WHERE position(convert_to(@order_id, 'UTF8') in body) > 0)
                )
                """;
            var parameter = check.CreateParameter();
            parameter.ParameterName = "order_id";
            parameter.Value = orderId;
            check.Parameters.Add(parameter);
            EnvelopesForOrderBeforeRollback = Convert.ToInt64(
                await check.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            throw new InvalidOperationException("Simulated commit failure");
        }
    }

    /// <summary>
    /// Lets the first commit succeed, then fails as if the acknowledgment never reached the client,
    /// which the retrying execution strategy treats as a transient error.
    /// </summary>
    private sealed class LostCommitAcknowledgmentInterceptor : DbTransactionInterceptor
    {
        private int _remaining = 1;

        public int Injected { get; private set; }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Decrement(ref _remaining) == 0)
            {
                Injected++;
                throw new NpgsqlException("simulated lost commit ack", new TimeoutException());
            }

            return Task.CompletedTask;
        }
    }
}
