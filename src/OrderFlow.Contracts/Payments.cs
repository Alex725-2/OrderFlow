namespace OrderFlow.Contracts.Payments.V1;

public static class PaymentTopology
{
    public const string CommandsQueue = "orderflow-go-payment-commands-v1";
    public const string ResultsQueue = "orderflow-payment-results-v1";
    public const string Request = "orderflow-payments-request-v1";
    public const string Cancel = "orderflow-payments-cancel-v1";
    public const string AttemptFailed = "orderflow-payments-attempt-failed-v1";
    public const string Succeeded = "orderflow-payments-succeeded-v1";
    public const string Failed = "orderflow-payments-failed-v1";
    public const string CompensationResolved = "orderflow-payments-compensation-resolved-v1";
    public const string Quarantine = "orderflow-payments-quarantine-v1";
    public const string QuarantineQueue = "orderflow-go-payment-quarantine-v1";
}

public record RequestPaymentV1(Guid PaymentId, Guid OrderId, long AmountMinor, string Currency, string Scenario,
    DateTimeOffset OccurredAtUtc, DateTimeOffset DeadlineAtUtc);

public record CancelPaymentV1(Guid PaymentId, Guid OrderId, string Reason, DateTimeOffset OccurredAtUtc);

public interface IPaymentResultV1
{
    Guid PaymentId { get; }
    Guid OrderId { get; }
    int Version { get; }
    int Attempts { get; }
    long AmountMinor { get; }
    string Currency { get; }
}

public record PaymentAttemptFailedV1(Guid PaymentId, Guid OrderId, int Version, int Attempts, long AmountMinor,
    string Currency, DateTimeOffset OccurredAtUtc, string Reason) : IPaymentResultV1;
public record PaymentSucceededV1(Guid PaymentId, Guid OrderId, int Version, int Attempts, long AmountMinor,
    string Currency, DateTimeOffset OccurredAtUtc) : IPaymentResultV1;
public record PaymentFailedV1(Guid PaymentId, Guid OrderId, int Version, int Attempts, long AmountMinor,
    string Currency, DateTimeOffset OccurredAtUtc, string Reason) : IPaymentResultV1;
public record PaymentCompensationResolvedV1(Guid PaymentId, Guid OrderId, int Version, int Attempts, long AmountMinor,
    string Currency, DateTimeOffset OccurredAtUtc, string Reason, string Outcome) : IPaymentResultV1;
