using MassTransit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OrderFlow.Infrastructure;
using OrderFlow.Contracts.Payments.V1;

namespace OrderFlow.Worker;

public static class WorkerSetup
{
    public static IServiceCollection AddOrderWorkerMessaging(this IServiceCollection services, IConfiguration config)
    {
        services.AddMassTransit(x => {
            x.AddConsumer<InventoryConsumer>().Endpoint(e => e.Name = "orderflow-inventory");
            x.AddConsumer<PaymentConsumer>().Endpoint(e => e.Name = "orderflow-payment");
            x.AddConsumer<PaymentFaultConsumer>().Endpoint(e => e.Name = "orderflow-payment-fault");
            x.AddConsumer<InventoryFaultConsumer>().Endpoint(e => e.Name = "orderflow-inventory-fault");
            x.AddConsumer<OrderCacheInvalidationConsumer>().ExcludeFromConfigureEndpoints();
            x.AddConsumer<PaymentResultConsumer>().ExcludeFromConfigureEndpoints();
            x.ConfigureOutbox(producer: true);
            x.AddConfigureEndpointsCallback((context, _, cfg) => {
                cfg.UseMessageRetry(r => {
                    r.Ignore<PaymentDeclinedException>();
                    r.Intervals(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(6));
                });
                cfg.UseEntityFrameworkOutbox<OrderDbContext>(context);
            });
            x.UsingRabbitMq((context, cfg) => {
                cfg.ConfigureRabbit(config);
                cfg.PrefetchCount = 4;
                cfg.ConcurrentMessageLimit = 2;
                cfg.ReceiveEndpoint(PaymentTopology.ResultsQueue, endpoint => {
                    endpoint.ConfigureConsumeTopology = false;
                    endpoint.Bind(PaymentTopology.AttemptFailed);
                    endpoint.Bind(PaymentTopology.Succeeded);
                    endpoint.Bind(PaymentTopology.Failed);
                    endpoint.Bind(PaymentTopology.CompensationResolved);
                    endpoint.UseMessageRetry(r => r.Intervals(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(6)));
                    endpoint.UseEntityFrameworkOutbox<OrderDbContext>(context);
                    endpoint.ConfigureConsumer<PaymentResultConsumer>(context);
                });
                cfg.ReceiveEndpoint(ServiceSetup.CacheInvalidationQueue, endpoint => {
                    endpoint.Durable = true;
                    endpoint.AutoDelete = false;
                    endpoint.SetQueueArgument("x-overflow", "reject-publish");
                    // Основное событие публикуется в exchange этого endpoint,
                    // а отложенное попадает в него только через DLX.
                    endpoint.ConfigureConsumeTopology = false;
                    endpoint.UseMessageRetry(retry => {
                        retry.Handle<Exception>(OrderCacheInvalidationConsumer.IsTransient);
                        retry.Interval(OrderCacheInvalidationConsumer.RetryCount, TimeSpan.FromSeconds(2));
                    });
                    endpoint.ConfigureConsumer<OrderCacheInvalidationConsumer>(context);
                });
                cfg.ConfigureEndpoints(context);
            });
        });
        return services;
    }
}
