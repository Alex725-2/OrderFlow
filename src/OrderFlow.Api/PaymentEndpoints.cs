using MassTransit;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OrderFlow.Contracts;
using OrderFlow.Infrastructure;

namespace OrderFlow.Api;

internal static class PaymentEndpoints
{
    public static void MapPaymentEndpoints(this RouteGroupBuilder api, bool enableLocalCancellation)
    {
        var payments = api.MapGroup("/payments/demo-orders");
        payments.MapPost("", CreateAsync).RequireRateLimiting("create-go");
        api.MapGet("/payments/capabilities", (PaymentRouting routing) => Results.Ok(new { routing.GoEnabled }));
        if (enableLocalCancellation)
            payments.MapPost("/{orderId:guid}/cancel", CancelAsync).RequireRateLimiting("create");
        payments.MapGet("/{orderId:guid}/payment", StatusAsync);
    }

    private static async Task<IResult> CreateAsync(CreateOrderRequest request, HttpContext http, OrderDbContext db,
        PaymentRouting routing, IPublishEndpoint publish, CancellationToken ct)
    {
        var errors = request.Validate();
        if (!Guid.TryParse(http.Request.Headers["Idempotency-Key"], out var requestId) || requestId == Guid.Empty)
            errors["idempotencyKey"] = [PublicText.IdempotencyRequired];
        if (errors.Count > 0) return Results.ValidationProblem(errors, title: PublicText.ValidationTitle);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Сериализуем только приём новых Go-заказов, включая проверку лимитов.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(62177033)", ct);
        var previous = await db.Orders.AsNoTracking().SingleOrDefaultAsync(x => x.RequestId == requestId, ct);
        if (previous is not null)
            return await ReplayAsync(db, previous, request, ct);
        if (await db.PaymentAdmissions.AnyAsync(x => x.RequestId == requestId, ct))
            return Results.StatusCode(StatusCodes.Status410Gone);
        if (!routing.GoEnabled) return Results.StatusCode(503);

        var active = await db.PaymentSagas.CountAsync(x => x.State == PaymentSagaState.PendingInventory ||
            x.State == PaymentSagaState.AwaitingPayment || x.State == PaymentSagaState.Compensating, ct);
        if (active >= routing.MaxActiveOrders || await db.PaymentSagas.CountAsync(ct) >= 2000)
            return Results.StatusCode(429);
        var admissions = await db.Database.SqlQueryRaw<long>(
            "SELECT CASE WHEN is_called THEN last_value ELSE 0 END AS \"Value\" FROM \"PaymentAdmissionBudget\"")
            .SingleAsync(ct);
        if (admissions >= 20_000) return Results.StatusCode(503);
        await db.Database.ExecuteSqlRawAsync("""SELECT nextval('"PaymentAdmissionBudget"')""", ct);

        var product = Catalog.Products.Single(x => x.Id == request.ProductId);
        var order = new Order { RequestId = requestId, CustomerName = request.CustomerName.Trim(), ProductId = product.Id,
            ProductName = product.Name, Quantity = request.Quantity, UnitPrice = product.Price, Scenario = request.Scenario };
        order.Record("OrderCreated", PublicText.OrderCreated);
        var now = await PaymentSaga.NowAsync(db, ct);
        var saga = new PaymentSaga { OrderId = order.Id, DeadlineAtUtc = now.AddSeconds(routing.DeadlineSeconds) };
        db.Orders.Add(order);
        db.PaymentSagas.Add(saga);
        db.PaymentAdmissions.Add(new PaymentAdmission { RequestId = requestId });
        await publish.Publish(new OrderCreated(order.Id), ct);
        await publish.Publish(new OrderCacheInvalidationRequested(order.Id), ct);
        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            previous = await db.Orders.AsNoTracking().SingleOrDefaultAsync(x => x.RequestId == requestId, ct);
            return previous is null ? Conflict() : await ReplayAsync(db, previous, request, ct);
        }
        return Results.Created($"/api/orders/{order.Id}", View(saga));
    }

    private static async Task<IResult> ReplayAsync(OrderDbContext db, Order order, CreateOrderRequest request, CancellationToken ct)
    {
        if (order.CustomerName != request.CustomerName.Trim() || order.ProductId != request.ProductId ||
            order.Quantity != request.Quantity || order.Scenario != request.Scenario)
            return Conflict();
        var saga = await db.PaymentSagas.AsNoTracking().SingleOrDefaultAsync(x => x.OrderId == order.Id, ct);
        return saga is null ? Conflict() : Results.Ok(View(saga));
    }

    private static async Task<IResult> CancelAsync(Guid orderId, OrderDbContext db, IPublishEndpoint publish, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var saga = await PaymentSaga.LockAsync(db, orderId, ct);
        if (saga is null) return Results.NotFound();
        if (saga.State is PaymentSagaState.Completed or PaymentSagaState.Failed) return Conflict();
        if (saga.State is PaymentSagaState.Compensating or PaymentSagaState.Compensated)
            return Results.Ok(View(saga));
        var order = await db.Orders.SingleAsync(x => x.Id == orderId, ct);
        await saga.CancelAsync(order, publish, "order_cancelled", await PaymentSaga.NowAsync(db, ct), ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Accepted($"/api/payments/demo-orders/{orderId}/payment", View(saga));
    }

    private static async Task<IResult> StatusAsync(Guid orderId, OrderDbContext db, PaymentStatusGateway gateway, CancellationToken ct)
    {
        var saga = await db.PaymentSagas.AsNoTracking().SingleOrDefaultAsync(x => x.OrderId == orderId, ct);
        if (saga is null) return Results.NotFound();
        return await gateway.ReadAsync(saga, ct);
    }

    internal static object View(PaymentSaga saga) => new {
        saga.OrderId, saga.PaymentId, paymentRoute = "Go", saga.State, saga.PaymentVersion,
        saga.DeadlineAtUtc, saga.CancellationReason
    };

    private static IResult Conflict() => Results.Conflict(new { detail = PublicText.IdempotencyConflict });
}
