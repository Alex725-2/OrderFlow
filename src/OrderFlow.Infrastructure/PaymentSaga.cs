using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OrderFlow.Contracts;
using OrderFlow.Contracts.Payments.V1;

namespace OrderFlow.Infrastructure;

public enum PaymentSagaState { PendingInventory, AwaitingPayment, Compensating, Completed, Failed, Compensated }

// Хранит только ключ приёма даже после очистки заказа.
public sealed class PaymentAdmission
{
    public Guid RequestId { get; init; }
}

public sealed class PaymentSaga
{
    public Guid OrderId { get; init; }
    public Guid PaymentId { get; init; } = Guid.NewGuid();
    public Guid RequestMessageId { get; init; } = Guid.NewGuid();
    public Guid CancelMessageId { get; init; } = Guid.NewGuid();
    public PaymentSagaState State { get; set; }
    public int PaymentVersion { get; set; }
    public DateTimeOffset DeadlineAtUtc { get; init; }
    public bool InventoryReserved { get; set; }
    public string? CancellationReason { get; set; }

    public bool IsActive => State is PaymentSagaState.PendingInventory or PaymentSagaState.AwaitingPayment or PaymentSagaState.Compensating;

    public static Task<PaymentSaga?> LockAsync(OrderDbContext db, Guid orderId, CancellationToken ct) =>
        db.PaymentSagas.FromSqlInterpolated($"""SELECT * FROM "PaymentSagas" WHERE "OrderId"={orderId} FOR UPDATE""")
            .SingleOrDefaultAsync(ct);

    public static Task<DateTimeOffset> NowAsync(OrderDbContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);

    public async Task RequestAsync(Order order, IPublishEndpoint publish, DateTimeOffset now, CancellationToken ct)
    {
        order.Record("GoPaymentRequested", "??????? ?????? ????????? ? Outbox .NET ??? ???????? Go Payment Service.");
        await publish.Publish(new RequestPaymentV1(PaymentId, OrderId, AmountMinor(order), "USD", ScenarioName(order.Scenario),
            now, DeadlineAtUtc), x => {
            x.MessageId = RequestMessageId;
            x.CorrelationId = OrderId;
        }, ct);
    }

    public async Task CancelAsync(Order order, IPublishEndpoint publish, string reason, DateTimeOffset now, CancellationToken ct)
    {
        if (State is not (PaymentSagaState.PendingInventory or PaymentSagaState.AwaitingPayment)) return;
        State = PaymentSagaState.Compensating;
        CancellationReason = reason;
        order.Record("PaymentCancellationRequested", "Отмена оплаты запрошена. Заказ ожидает подтверждения платёжного сервиса.");
        await publish.Publish(new CancelPaymentV1(PaymentId, OrderId, reason, now), x => {
            x.MessageId = CancelMessageId;
            x.CorrelationId = OrderId;
        }, ct);
        await publish.Publish(new OrderCacheInvalidationRequested(OrderId), ct);
    }

    public void FailOrder(Order order, string reason, int attempts)
    {
        // Резерв существует только если Saga сохранила переход резервирования.
        if (InventoryReserved)
        {
            order.Fail(reason, attempts);
            InventoryReserved = false;
        }
        else
        {
            order.Status = OrderStatus.Failed;
            order.FailureReason = reason;
            order.PaymentAttempts = attempts;
            order.Record("OrderFailed", reason);
        }
    }

    public static long AmountMinor(Order order) => checked((long)(order.Total * 100m));

    private static string ScenarioName(DemoScenario scenario) => scenario switch {
        DemoScenario.Normal => "normal",
        DemoScenario.TransientFailure => "transient_failure",
        DemoScenario.TerminalFailure => "terminal_failure",
        DemoScenario.RetryExhausted => "retry_exhausted",
        _ => throw new ArgumentOutOfRangeException(nameof(scenario))
    };
}

public sealed record PaymentRouting(bool GoEnabled, int DeadlineSeconds, int MaxActiveOrders, string? GrpcUrl)
{
    public static PaymentRouting Read(IConfiguration config) => new(
        config.GetValue("Payments:GoEnabled", false),
        Math.Clamp(config.GetValue("Payments:DeadlineSeconds", 30), 1, 3600),
        Math.Clamp(config.GetValue("Payments:MaxActiveOrders", 100), 1, 2000),
        config["Payments:GrpcUrl"]);
}
