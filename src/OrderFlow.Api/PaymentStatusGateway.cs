using Grpc.Core;
using Grpc.Net.Client;
using OrderFlow.Infrastructure;
using OrderFlow.Payments.V1;

namespace OrderFlow.Api;

internal sealed class PaymentStatusGateway(PaymentRouting routing) : IDisposable
{
    private readonly GrpcChannel? channel = Uri.TryCreate(routing.GrpcUrl, UriKind.Absolute, out var address) &&
        address.Scheme is "http" or "https" ? GrpcChannel.ForAddress(address) : null;

    public async Task<IResult> ReadAsync(PaymentSaga saga, CancellationToken ct)
    {
        var route = PaymentEndpoints.View(saga);
        if (saga.State == PaymentSagaState.Failed && saga.PaymentVersion == 0 && !saga.InventoryReserved)
            return Results.Ok(new { route, availability = "not_started" });
        if (channel is null) return Results.Json(new { route, availability = "unavailable" }, statusCode: 503);
        try
        {
            var client = new PaymentService.PaymentServiceClient(channel);
            var payment = await client.GetPaymentStatusAsync(new GetPaymentStatusRequest { PaymentId = saga.PaymentId.ToString("D") },
                deadline: DateTime.UtcNow.AddSeconds(2), cancellationToken: ct);
            return Results.Ok(new { route, availability = "available", payment = new {
                payment.PaymentId, payment.OrderId, payment.State, payment.Version, payment.Attempts,
                payment.Reason, updatedAt = payment.UpdatedAt?.ToDateTimeOffset(), payment.Compensation,
                history = payment.History.Select(x => new { x.Version, x.Kind, x.Attempts, x.Reason, x.Outcome,
                    occurredAt = x.OccurredAt?.ToDateTimeOffset() })
            } });
        }
        catch (RpcException err) when (!ct.IsCancellationRequested)
        {
            if (err.StatusCode == StatusCode.NotFound && saga.IsActive)
                return Results.Ok(new { route, availability = "pending" });
            return Results.Json(new { route, availability = "unavailable" }, statusCode: 503);
        }
    }

    public void Dispose() => channel?.Dispose();
}
