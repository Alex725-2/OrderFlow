namespace OrderFlow.Contracts.Payments.V1;

public sealed record RequestPaymentV1(
    Guid PaymentId,
    Guid OrderId,
    long AmountMinor,
    string Currency,
    DateTimeOffset OccurredAtUtc,
    string Scenario);

public sealed record PaymentSucceededV1(
    Guid PaymentId,
    Guid OrderId,
    long AmountMinor,
    string Currency,
    DateTimeOffset OccurredAtUtc,
    int Version);
