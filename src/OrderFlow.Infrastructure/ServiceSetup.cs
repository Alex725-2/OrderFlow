using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OrderFlow.Contracts;

namespace OrderFlow.Infrastructure;

public static class ServiceSetup
{
    public const string CacheInvalidationQueue = "orderflow-cache-invalidation";
    private const string CacheInvalidationDelayQueue = "orderflow-cache-invalidation-delay";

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
        // Издатель объявляет очереди и их обменники при публикации.
        bus.Publish<OrderCreated>(p => p.BindQueue("orderflow-inventory", "orderflow-inventory", _ => { }));
        bus.Publish<InventoryReserved>(p => p.BindQueue("orderflow-payment", "orderflow-payment", _ => { }));
        bus.Publish<Fault<OrderCreated>>(p => p.BindQueue("orderflow-inventory-fault", "orderflow-inventory-fault", _ => { }));
        bus.Publish<Fault<InventoryReserved>>(p => p.BindQueue("orderflow-payment-fault", "orderflow-payment-fault", _ => { }));
        // BindQueue привязывает очередь к указанному exchange. Имя exchange
        // публикации должно совпадать, в том числе у отложенного сообщения.
        bus.Message<OrderCacheInvalidationRequested>(m => m.SetEntityName(CacheInvalidationQueue));
        bus.Message<DeferredOrderCacheInvalidation>(m => m.SetEntityName(CacheInvalidationDelayQueue));
        bus.Publish<OrderCacheInvalidationRequested>(p => p.BindQueue(CacheInvalidationQueue, CacheInvalidationQueue, q =>
            q.SetQueueArgument("x-overflow", "reject-publish")));
        bus.Publish<DeferredOrderCacheInvalidation>(p => p.BindQueue(CacheInvalidationDelayQueue, CacheInvalidationDelayQueue, q => {
            q.SetQuorumQueue(1);
            q.SetQueueArgument("x-message-ttl", TimeSpan.FromSeconds(30));
            q.SetQueueArgument("x-dead-letter-exchange", CacheInvalidationQueue);
            q.SetQueueArgument("x-overflow", "reject-publish");
            q.SetQueueArgument("x-dead-letter-strategy", "at-least-once");
        }));
        bus.Host(config["RabbitMq:Host"] ?? "localhost", config["RabbitMq:VirtualHost"] ?? "/", h => {
            h.Username(config["RabbitMq:Username"] ?? throw new InvalidOperationException("Set RabbitMq__Username."));
            h.Password(config["RabbitMq:Password"] ?? throw new InvalidOperationException("Set RabbitMq__Password."));
        });
    }
}
