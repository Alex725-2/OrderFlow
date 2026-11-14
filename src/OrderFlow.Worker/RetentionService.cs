using Microsoft.EntityFrameworkCore;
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
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<OrderDbContext>();
                var cutoff = DateTimeOffset.UtcNow.AddHours(-24);
                var deleted = await db.Orders.Where(x => x.CreatedAt < cutoff).ExecuteDeleteAsync(stoppingToken);
                // Keep newest 2,000 orders even during heavy demo traffic; cascades remove history.
                var overflow = db.Orders.OrderByDescending(x => x.CreatedAt).Skip(2000).Select(x => x.Id);
                deleted += await db.Orders.Where(x => overflow.Contains(x.Id)).ExecuteDeleteAsync(stoppingToken);
                logger.LogInformation("Retention removed {Count} demo orders", deleted);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception e) { logger.LogError(e, "Demo retention failed; will retry on next interval"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
