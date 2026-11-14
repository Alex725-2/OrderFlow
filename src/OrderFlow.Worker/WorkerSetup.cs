using MassTransit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OrderFlow.Infrastructure;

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
            x.ConfigureOutbox(producer: false);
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
                cfg.ConfigureEndpoints(context);
            });
        });
        return services;
    }
}
