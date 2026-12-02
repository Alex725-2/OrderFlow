using MassTransit;
using Microsoft.EntityFrameworkCore;
using OrderFlow.Contracts;
using OrderFlow.Infrastructure;

namespace OrderFlow.Worker;

public sealed class InventoryConsumer(OrderDbContext db, ILogger<InventoryConsumer> logger) : IConsumer<OrderCreated>
{
    public async Task Consume(ConsumeContext<OrderCreated> context)
    {
        var order = await db.Orders.SingleOrDefaultAsync(x => x.Id == context.Message.OrderId, context.CancellationToken);
        if (order is null || order.Status != OrderStatus.Pending) return;
        await Task.Delay(1200, context.CancellationToken);
        if (!order.ReserveInventory()) return;
        await context.Publish(new InventoryReserved(order.Id));
        await context.Publish(new OrderCacheInvalidationRequested(order.Id), context.CancellationToken);
        await db.SaveChangesAsync(context.CancellationToken);
        logger.LogInformation("Reserved inventory for {OrderId}", order.Id);
    }
}
public sealed class PaymentConsumer(OrderDbContext db, ILogger<PaymentConsumer> logger) : IConsumer<InventoryReserved>
{
    public async Task Consume(ConsumeContext<InventoryReserved> context)
    {
        var order = await db.Orders.SingleOrDefaultAsync(x => x.Id == context.Message.OrderId, context.CancellationToken);
        if (order is null || order.Status != OrderStatus.InventoryReserved) return;
        await Task.Delay(1200, context.CancellationToken);
        var retry = context.GetRetryAttempt();
        logger.LogInformation("Payment attempt {Attempt} for {OrderId}, scenario {Scenario}", retry + 1, order.Id, order.Scenario);
        PaymentSimulator.Charge(order.Scenario, retry);
        // Неудачные попытки откатываются. Число повторов сохраняется вместе с успешной оплатой.
        if (retry > 0) order.Record("PaymentRetried", PublicText.PaymentRetried(retry));
        if (!order.Complete(retry + 1)) return;
        await context.Publish(new OrderCompleted(order.Id));
        await context.Publish(new OrderCacheInvalidationRequested(order.Id), context.CancellationToken);
        await db.SaveChangesAsync(context.CancellationToken);
    }
}
public sealed class PaymentFaultConsumer(OrderDbContext db, ILogger<PaymentFaultConsumer> logger) : IConsumer<Fault<InventoryReserved>>
{
    public async Task Consume(ConsumeContext<Fault<InventoryReserved>> context)
    {
        var order = await db.Orders.SingleOrDefaultAsync(x => x.Id == context.Message.Message.OrderId, context.CancellationToken);
        if (order is null) return;
        var terminal = context.Message.Exceptions.Any(x => x.ExceptionType == typeof(PaymentDeclinedException).FullName);
        var reason = terminal ? PublicText.PaymentDeclined : PublicText.PaymentFailed;
        if (!order.Fail(reason, terminal ? 1 : PaymentSimulator.RetryCount + 1)) return;
        await context.Publish(new OrderCacheInvalidationRequested(order.Id), context.CancellationToken);
        await db.SaveChangesAsync(context.CancellationToken);
        logger.LogWarning("Order {OrderId} failed: {Reason}", order.Id, reason);
    }
}
public sealed class InventoryFaultConsumer(OrderDbContext db) : IConsumer<Fault<OrderCreated>>
{
    public async Task Consume(ConsumeContext<Fault<OrderCreated>> context)
    {
        var order = await db.Orders.SingleOrDefaultAsync(x => x.Id == context.Message.Message.OrderId, context.CancellationToken);
        if (order is null || !order.Fail(PublicText.InventoryFailed, 0)) return;
        await context.Publish(new OrderCacheInvalidationRequested(order.Id), context.CancellationToken);
        await db.SaveChangesAsync(context.CancellationToken);
    }
}
