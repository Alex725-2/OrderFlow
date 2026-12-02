using MassTransit;
using OrderFlow.Contracts;
using OrderFlow.Infrastructure.Caching;
using StackExchange.Redis;

namespace OrderFlow.Worker;

public sealed class OrderCacheInvalidationConsumer(OrderCacheInvalidator invalidator) :
    IConsumer<OrderCacheInvalidationRequested>, IConsumer<DeferredOrderCacheInvalidation>
{
    internal const int RetryCount = 1;
    internal const int DeferredDeliveryLimit = 3;

    public Task Consume(ConsumeContext<OrderCacheInvalidationRequested> context) =>
        InvalidateAsync(context, context.Message, delivery: 0);

    public Task Consume(ConsumeContext<DeferredOrderCacheInvalidation> context) =>
        InvalidateAsync(context, context.Message.Request, context.Message.Delivery);

    internal static bool IsTransient(Exception error) => error is RedisException or TimeoutException;

    private async Task InvalidateAsync(ConsumeContext context, OrderCacheInvalidationRequested request, int delivery)
    {
        try
        {
            await invalidator.InvalidateAsync(request, context.CancellationToken);
        }
        catch (Exception error) when (IsTransient(error) &&
            context.GetRetryAttempt() >= RetryCount && delivery < DeferredDeliveryLimit)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            // Подтверждаем исходное сообщение только после подтверждения публикации в очередь ожидания.
            await context.Publish(new DeferredOrderCacheInvalidation(request, delivery + 1), context.CancellationToken);
        }
    }
}
