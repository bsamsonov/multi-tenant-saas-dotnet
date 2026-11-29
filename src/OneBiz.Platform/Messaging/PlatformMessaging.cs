using System.Net.Sockets;
using JasperFx;
using JasperFx.CodeGeneration.Model;
using MailKit.Net.Smtp;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OneBiz.Contracts;
using OneBiz.Platform.Billing;
using OneBiz.Platform.Commerce;
using OneBiz.Platform.Data.Messaging;
using OneBiz.Platform.Notifications;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.ErrorHandling;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;

namespace OneBiz.Platform.Messaging;

internal static class PlatformMessaging
{
    public static void AddPlatformMessaging(this WebApplicationBuilder builder)
    {
        builder.Host.UseWolverine(options =>
        {
            options.ApplicationAssembly = typeof(PlatformMessaging).Assembly;
            options.UseRuntimeCompilation();
            // CommerceProjection and TenantContext are internal and PlatformDbContext uses a scoped interceptor factory,
            // so generated handlers resolve ICommerceProjection through the message's DI scope rather than direct construction.
            options.ServiceLocationPolicy = ServiceLocationPolicy.AlwaysAllowed;
            options.AutoBuildMessageStorageOnStartup = AutoCreate.None;
            options.PersistMessagesWithPostgresqlUsingNamedConnection("platformdb", WolverineStorage.Schema);
            options.UseEntityFrameworkCoreTransactions();
            options.UseSystemTextJsonForSerialization(_ => { });

            // Register AMQP type aliases for plain-JSON Medusa publishers and Platform consumers.
            options.RegisterMessageType(typeof(CommerceOrderPlaced), EventTypes.CommerceOrderPlaced);
            options.RegisterMessageType(typeof(CommerceCustomerCreated), EventTypes.CommerceCustomerCreated);
            options.RegisterMessageType(typeof(CommercePaymentCaptured), EventTypes.CommercePaymentCaptured);
            options.RegisterMessageType(typeof(SubscriptionChanged), EventTypes.SubscriptionChanged);
            options.RegisterMessageType(typeof(TenantCreated), EventTypes.TenantCreated);

            // The AppHost supplies this connection. Wolverine validates named connections at startup.
            var rabbit = options.UseRabbitMqUsingNamedConnection("rabbitmq")
                .ConfigureChannelCreation(channel =>
                {
                    channel.PublisherConfirmationsEnabled = true;
                    channel.PublisherConfirmationTrackingEnabled = true;
                })
                // With a least-privilege broker user, move these declarations to broker definitions or IaC
                // and remove AutoProvision().
                .AutoProvision();

            // Declare the bindings on the publisher too so events can queue before their consumers start.
            // A topic exchange drops a message that no queue is bound for, so tenant.created waits in
            // provisioning.tenants until the provisioning worker consumes it.
            rabbit.DeclareExchange(EventTypes.Exchange, exchange =>
            {
                exchange.ExchangeType = ExchangeType.Topic;
                exchange.IsDurable = true;
                exchange.BindTopic(EventTypes.SubscriptionRoutingPattern)
                    .ToQueue(EventTypes.GatewayEntitlementsQueue, queue => queue.IsDurable = true);
                exchange.BindTopic(EventTypes.TenantRoutingPattern)
                    .ToQueue(EventTypes.ProvisioningTenantsQueue, queue => queue.IsDurable = true);
                exchange.BindTopic(EventTypes.CommerceRoutingPattern)
                    .ToQueue(EventTypes.PlatformCommerceQueue, queue => queue.IsDurable = true);
                exchange.BindTopic(EventTypes.TenantRoutingPattern)
                    .ToQueue(EventTypes.PlatformWebsitesQueue, queue => queue.IsDurable = true);
                exchange.BindTopic(EventTypes.SubscriptionRoutingPattern)
                    .ToQueue(EventTypes.PlatformWebsitesQueue, queue => queue.IsDurable = true);
            });

            // Inline processing acknowledges only after the projection transaction commits.
            // Idempotency lives in inbox_events (not Wolverine's durable inbox) because Medusa is not a Wolverine publisher.
            options.ListenToRabbitQueue(EventTypes.PlatformCommerceQueue).ProcessInline();

            // Inline processing acknowledges only after the idempotent PUT to the website host succeeded.
            options.ListenToRabbitQueue(EventTypes.PlatformWebsitesQueue).ProcessInline();

            options.OnException<UnknownTenantException>()
                .Or<MissingSubscriptionException>()
                .MoveToErrorQueue();
            options.OnException<NpgsqlException>()
                .Or<DbUpdateException>()
                .Or<TimeoutException>()
                .RetryWithCooldown(
                    TimeSpan.FromMilliseconds(100),
                    TimeSpan.FromMilliseconds(500),
                    TimeSpan.FromSeconds(2))
                .Then.MoveToErrorQueue();
            options.OnException<SmtpCommandException>()
                .Or<SmtpProtocolException>()
                .Or<IOException>()
                .Or<SocketException>()
                .RetryWithCooldown(
                    TimeSpan.FromSeconds(1),
                    TimeSpan.FromSeconds(5),
                    TimeSpan.FromSeconds(30))
                .Then.MoveToErrorQueue();

            options.PublishMessage<OrderPlacedNotification>()
                .ToLocalQueue("order-notifications")
                .UseDurableInbox();

            options.PublishMessage<SubscriptionChanged>()
                .ToRabbitRoutingKey(EventTypes.Exchange, EventTypes.SubscriptionChanged)
                // The default RabbitMQ mapper copies MessageType to AMQP type. JSON member names
                // come from the contracts, so Wolverine and HTTP keep their own serializer settings.
                .CustomizeOutgoingMessagesOfType<SubscriptionChanged>((envelope, message) => envelope.MessageType = message.Type)
                .UseDurableOutbox();

            options.PublishMessage<TenantCreated>()
                .ToRabbitRoutingKey(EventTypes.Exchange, EventTypes.TenantCreated)
                .CustomizeOutgoingMessagesOfType<TenantCreated>((envelope, message) => envelope.MessageType = message.Type)
                .UseDurableOutbox();
        });
    }
}
