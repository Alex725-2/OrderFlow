using MassTransit;
using Microsoft.EntityFrameworkCore;
using OrderFlow.Infrastructure;

namespace OrderFlow.Worker;

public sealed class PaymentDeadlineService(IServiceScopeFactory scopes, ILogger<PaymentDeadlineService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                for (var i = 0; i < 32 && await CancelExpiredAsync(stoppingToken); i++) { }
            }
            catch (Exception err) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("Payment deadline check interrupted: {ErrorType}", err.GetType().Name);
            }
        }
    }

    private async Task<bool> CancelExpiredAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var saga = await db.PaymentSagas.FromSqlRaw("""
            SELECT * FROM "PaymentSagas" WHERE "State" IN ('PendingInventory','AwaitingPayment')
                AND "DeadlineAtUtc" <= statement_timestamp()
            ORDER BY "DeadlineAtUtc", "OrderId" LIMIT 1 FOR UPDATE SKIP LOCKED
            """).SingleOrDefaultAsync(ct);
        if (saga is null) return false;
        var order = await db.Orders.SingleAsync(x => x.Id == saga.OrderId, ct);
        var publish = scope.ServiceProvider.GetRequiredService<IPublishEndpoint>();
        await saga.CancelAsync(order, publish, "deadline_exceeded", await PaymentSaga.NowAsync(db, ct), ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
