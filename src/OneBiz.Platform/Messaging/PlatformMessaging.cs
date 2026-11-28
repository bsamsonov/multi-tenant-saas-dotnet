using JasperFx;
using OneBiz.Contracts;
using OneBiz.Platform.Data.Messaging;
using Wolverine;
using Wolverine.EntityFrameworkCore;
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
            options.AutoBuildMessageStorageOnStartup = AutoCreate.None;
            options.PersistMessagesWithPostgresqlUsingNamedConnection("platformdb", WolverineStorage.Schema);
            options.UseEntityFrameworkCoreTransactions();
            options.UseSystemTextJsonForSerialization(_ => { });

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
            });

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
