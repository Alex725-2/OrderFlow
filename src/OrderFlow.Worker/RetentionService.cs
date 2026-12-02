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
        var deleted = await db.Orders.Where(x => x.CreatedAt < cutoff).ExecuteDeleteAsync(cancellationToken);
        // Оставляем до 2 000 свежих заказов. История удаляется каскадно.
        var overflow = db.Orders.OrderByDescending(x => x.CreatedAt).Skip(2000).Select(x => x.Id);
        deleted += await db.Orders.Where(x => overflow.Contains(x.Id)).ExecuteDeleteAsync(cancellationToken);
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
