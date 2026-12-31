using MassTransit;
using Microsoft.EntityFrameworkCore;
using OrderFlow.Contracts;
using OrderFlow.Contracts.Payments.V1;
using OrderFlow.Infrastructure;

namespace OrderFlow.Worker;

public sealed class PaymentResultConsumer(OrderDbContext db, ILogger<PaymentResultConsumer> log) :
    IConsumer<PaymentAttemptFailedV1>, IConsumer<PaymentSucceededV1>, IConsumer<PaymentFailedV1>,
    IConsumer<PaymentCompensationResolvedV1>
{
    public Task Consume(ConsumeContext<PaymentAttemptFailedV1> context) => ApplyAsync(context);
    public Task Consume(ConsumeContext<PaymentSucceededV1> context) => ApplyAsync(context);
    public Task Consume(ConsumeContext<PaymentFailedV1> context) => ApplyAsync(context);
    public Task Consume(ConsumeContext<PaymentCompensationResolvedV1> context) => ApplyAsync(context);

    private async Task ApplyAsync<T>(ConsumeContext<T> context) where T : class, IPaymentResultV1
    {
        var ct = context.CancellationToken;
        var result = context.Message;
        var saga = await PaymentSaga.LockAsync(db, result.OrderId, ct);
        if (saga is null || !saga.IsActive || saga.State == PaymentSagaState.PendingInventory ||
            result.Version <= saga.PaymentVersion) return;

        var order = await db.Orders.SingleAsync(x => x.Id == saga.OrderId, ct);
        var cancellation = result as PaymentCompensationResolvedV1;
        var isTombstone = cancellation is { Outcome: "Voided", Attempts: 0, AmountMinor: 0, Currency: "" };
        if (result.PaymentId != saga.PaymentId || context.CorrelationId != saga.OrderId || result.Attempts < 0 ||
            !isTombstone && (result.AmountMinor != PaymentSaga.AmountMinor(order) || result.Currency != "USD") ||
            cancellation is not null && (saga.State != PaymentSagaState.Compensating ||
                cancellation.Outcome is not ("Voided" or "Reversed" or "AlreadyTerminal") ||
                cancellation.Reason != saga.CancellationReason))
        {
            log.LogWarning("Payment result does not match saga {OrderId}, {MessageId}", saga.OrderId, context.MessageId);
            return;
        }

        var now = await PaymentSaga.NowAsync(db, ct);
        if (saga.State == PaymentSagaState.AwaitingPayment && now >= saga.DeadlineAtUtc &&
            result is PaymentSucceededV1 or PaymentAttemptFailedV1)
            await saga.CancelAsync(order, context, "deadline_exceeded", now, ct);

        saga.PaymentVersion = result.Version;
        order.PaymentAttempts = Math.Max(order.PaymentAttempts, result.Attempts);
        if (saga.State == PaymentSagaState.Compensating)
        {
            if (cancellation is not null)
            {
                order.Record("PaymentCompensationResolved", "Платёжный сервис подтвердил завершение компенсации.");
                saga.FailOrder(order, "Оплата отменена. Компенсация подтверждена.", result.Attempts);
                saga.State = PaymentSagaState.Compensated;
            }
            else if (result is PaymentSucceededV1)
                order.Record("PaymentSucceededAfterCancellation", "Получен поздний результат оплаты. Заказ ожидает компенсацию.");
        }
        else
        {
            switch (result)
            {
                case PaymentAttemptFailedV1:
                    order.Record("GoPaymentAttemptFailed", "Go сообщил о временной ошибке оплаты. Ожидается повторная попытка.");
                    break;
                case PaymentSucceededV1 when order.Complete(result.Attempts):
                    saga.State = PaymentSagaState.Completed;
                    saga.InventoryReserved = false;
                    await context.Publish(new OrderCompleted(order.Id), ct);
                    break;
                case PaymentFailedV1 failed:
                    saga.FailOrder(order, failed.Reason switch {
                        "payment_declined" => PublicText.PaymentDeclined,
                        "deadline_exceeded" => "Срок оплаты в Go истёк.",
                        _ => "Go завершил имитацию оплаты после ограниченного числа попыток."
                    }, result.Attempts);
                    saga.State = PaymentSagaState.Failed;
                    break;
            }
        }
        await context.Publish(new OrderCacheInvalidationRequested(order.Id), ct);
        await db.SaveChangesAsync(ct);
    }
}
