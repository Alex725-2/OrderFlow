using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OrderFlow.Contracts;

namespace OrderFlow.Infrastructure;

public static class ServiceSetup
{
    public static IServiceCollection AddOrderDatabase(this IServiceCollection services, IConfiguration config)
    {
        var connection = config.GetConnectionString("Database") ?? throw new InvalidOperationException("Set ConnectionStrings__Database.");
        services.AddDbContext<OrderDbContext>(o => o.UseNpgsql(connection));
        return services;
    }
    public static void ConfigureOutbox(this IBusRegistrationConfigurator bus, bool producer)
    {
        bus.AddEntityFrameworkOutbox<OrderDbContext>(o => {
            o.UsePostgres();
            o.QueryDelay = TimeSpan.FromSeconds(1);
            o.DuplicateDetectionWindow = TimeSpan.FromHours(1);
            if (producer) o.UseBusOutbox();
        });
    }
    public static void ConfigureRabbit(this IRabbitMqBusFactoryConfigurator bus, IConfiguration config)
    {
        // Declare durable bindings from the producer as well: the first publication must
        // survive even if the worker has never started on a fresh broker.
        bus.Publish<OrderCreated>(p => p.BindQueue("orderflow-inventory", "orderflow-inventory", _ => { }));
        bus.Publish<InventoryReserved>(p => p.BindQueue("orderflow-payment", "orderflow-payment", _ => { }));
        bus.Publish<Fault<OrderCreated>>(p => p.BindQueue("orderflow-inventory-fault", "orderflow-inventory-fault", _ => { }));
        bus.Publish<Fault<InventoryReserved>>(p => p.BindQueue("orderflow-payment-fault", "orderflow-payment-fault", _ => { }));
        bus.Host(config["RabbitMq:Host"] ?? "localhost", config["RabbitMq:VirtualHost"] ?? "/", h => {
            h.Username(config["RabbitMq:Username"] ?? throw new InvalidOperationException("Set RabbitMq__Username."));
            h.Password(config["RabbitMq:Password"] ?? throw new InvalidOperationException("Set RabbitMq__Password."));
        });
    }
}
