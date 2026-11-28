using OneBiz.Contracts;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.RabbitMQ;

namespace OneBiz.Gateway.Entitlements;

internal static class EntitlementMessaging
{
    public static void AddEntitlementMessaging(this WebApplicationBuilder builder)
    {
        builder.Host.UseWolverine(options =>
        {
            options.ApplicationAssembly = typeof(SubscriptionChangedHandler).Assembly;
            options.UseRuntimeCompilation();
            options.UseSystemTextJsonForSerialization(_ => { });
            // The default RabbitMQ mapper reads AMQP type. Register its alias for plain JSON
            // publishers, including those that send no Wolverine headers.
            options.RegisterMessageType(typeof(SubscriptionChanged), EventTypes.SubscriptionChanged);
            var rabbit = options.UseRabbitMqUsingNamedConnection("rabbitmq");
            if (builder.Environment.IsDevelopment())
            {
                rabbit.AutoProvision();
            }

            rabbit.DeclareExchange(EventTypes.Exchange, exchange =>
            {
                exchange.ExchangeType = ExchangeType.Topic;
                exchange.IsDurable = true;
                exchange.BindTopic(EventTypes.SubscriptionRoutingPattern)
                    .ToQueue(EventTypes.GatewayEntitlementsQueue, queue => queue.IsDurable = true);
            });

            // Gateways compete on one queue. A single handler updates the shared Redis generation.
            // Inline processing acknowledges only after the handler finishes.
            options.ListenToRabbitQueue(EventTypes.GatewayEntitlementsQueue).ProcessInline();
            options.OnException<Exception>()
                .RetryWithCooldown(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1))
                .Then.MoveToErrorQueue();
        });
    }
}
