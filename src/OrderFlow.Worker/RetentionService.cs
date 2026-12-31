using MassTransit;
using Microsoft.EntityFrameworkCore;
using OrderFlow.Contracts;
using OrderFlow.Infrastructure;

namespace OrderFlow.Worker;

public sealed class RetentionService(IServiceScopeFactory scopes, ILogger<RetentionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
        do
        {
            try
            {
                var deleted = await RemoveOrdersAsync(stoppingToken);
                logger.LogInformation("Retention removed {Count} demo orders", deleted);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception e) { logger.LogError(e, "Demo retention failed; will retry on next interval"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task<int> RemoveOrdersAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var cutoff = DateTimeOffset.UtcNow.AddHours(-24);
        var legacy = db.Orders.Where(order => !db.PaymentSagas.Any(saga => saga.OrderId == order.Id));
        var deleted = await legacy.Where(x => x.CreatedAt < cutoff).ExecuteDeleteAsync(cancellationToken);
        // Сохраняем прежний лимит для legacy. У Go отдельный лимит приёма,
        // поэтому overflow не удаляет ни активные Saga, ни свежие результаты.
        var overflow = legacy.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .Skip(2000).Select(x => x.Id);
        deleted += await legacy.Where(x => overflow.Contains(x.Id)).ExecuteDeleteAsync(cancellationToken);
        deleted += await db.Orders.Where(order => order.UpdatedAt < cutoff &&
            db.PaymentSagas.Any(saga => saga.OrderId == order.Id &&
                (saga.State == PaymentSagaState.Completed || saga.State == PaymentSagaState.Failed ||
                 saga.State == PaymentSagaState.Compensated)))
            .ExecuteDeleteAsync(cancellationToken);
        if (deleted > 0)
        {
            var publisher = scope.ServiceProvider.GetRequiredService<IPublishEndpoint>();
            await publisher.Publish(new OrderCacheInvalidationRequested(null), cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return deleted;
    }
}
