using System.Text;
using MassTransit;
using OrderFlow.Contracts.Payments.V1;

return await PaymentWire.RunAsync();

internal static class PaymentWire
{
    private const string RequestExchange = "orderflow-spike-request-v1";
    private const string ResultExchange = "orderflow-spike-result-v1";
    private const string GoQueue = "orderflow-spike-go";
    private const string DotnetQueue = "orderflow-spike-dotnet";
    private const string VirtualHost = "orderflow_spike";
    private const string SpikeHeader = "x-orderflow-spike";
    private const string SpikeHeaderValue = "payment-wire-v1";
    private const string ResultUrn = "urn:message:OrderFlow.Contracts.Payments.V1:PaymentSucceededV1";
    private const string ContentType = "application/vnd.masstransit+json";
    private static readonly DateTimeOffset OccurredAt = new DateTimeOffset(2026, 12, 29, 10, 20, 30, TimeSpan.Zero)
        .AddTicks(1_234_567);

    public static async Task<int> RunAsync()
    {
        var stage = "configuration";
        try
        {
            var settings = ReadSettings();
            using var timeout = new CancellationTokenSource(settings.Timeout);
            var result = new TaskCompletionSource<ObservedResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bus = CreateBus(settings, result);
            try
            {
                stage = "start";
                await bus.StartAsync(timeout.Token);

                stage = "publish";
                Console.WriteLine(
                    $"command messageId={settings.MessageId:D} correlationId={settings.CorrelationId:D} " +
                    $"paymentId={settings.Command.PaymentId:D} orderId={settings.Command.OrderId:D} " +
                    $"amountMinor={settings.Command.AmountMinor} currency={settings.Command.Currency} " +
                    $"occurredAtUtc={settings.Command.OccurredAtUtc:O} scenario={settings.Command.Scenario}");
                await bus.Publish(settings.Command, context =>
                {
                    context.MessageId = settings.MessageId;
                    context.CorrelationId = settings.CorrelationId;
                    context.Headers.Set(SpikeHeader, SpikeHeaderValue);
                }, timeout.Token);
                Console.WriteLine($"command publish-confirmed messageId={settings.MessageId:D}");

                stage = "receive";
                var response = await result.Task.WaitAsync(timeout.Token);
                stage = "verify";
                Verify(settings, response);
                Console.WriteLine(
                    $"event verified messageId={response.MessageId:D} correlationId={response.CorrelationId:D} " +
                    $"paymentId={response.Message.PaymentId:D} orderId={response.Message.OrderId:D} " +
                    $"amountMinor={response.Message.AmountMinor} currency={response.Message.Currency} " +
                    $"occurredAtUtc={response.Message.OccurredAtUtc:O} version={response.Message.Version} " +
                    $"contentType={response.ContentType} messageType={ResultUrn} {SpikeHeader}={response.Header}");
                return 0;
            }
            finally
            {
                using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await bus.StopAsync(stopTimeout.Token);
            }
        }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine($"Invalid spike input: {error.Message}");
        }
        catch (InvalidDataException error)
        {
            Console.Error.WriteLine($"Wire assertion failed: {error.Message}");
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine($"Spike timed out during {stage}.");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Spike failed during {stage}: {error.GetType().Name}.");
        }
        return 1;
    }

    private static IBusControl CreateBus(SpikeSettings settings, TaskCompletionSource<ObservedResult> result)
    {
        return Bus.Factory.CreateUsingRabbitMq(configure =>
        {
            configure.Host(settings.Broker.Host, (ushort)settings.Broker.Port, VirtualHost, host =>
            {
                host.Username(settings.User);
                host.Password(settings.Password);
                host.PublisherConfirmation = true;
            });
            configure.Message<RequestPaymentV1>(message => message.SetEntityName(RequestExchange));
            configure.Message<PaymentSucceededV1>(message => message.SetEntityName(ResultExchange));
            configure.Publish<RequestPaymentV1>(publish =>
                publish.BindQueue(GoQueue, GoQueue, _ => { }));

            configure.ReceiveEndpoint(DotnetQueue, endpoint =>
            {
                endpoint.Durable = true;
                endpoint.AutoDelete = false;
                endpoint.ConfigureConsumeTopology = false;
                endpoint.Bind(ResultExchange);
                endpoint.Handler<PaymentSucceededV1>(context =>
                {
                    if (context.Message.PaymentId == settings.Command.PaymentId ||
                        context.CorrelationId == settings.CorrelationId)
                    {
                        context.ReceiveContext.TransportHeaders.TryGetHeader(SpikeHeader, out var header);
                        result.TrySetResult(new ObservedResult(
                            context.Message,
                            context.MessageId,
                            context.CorrelationId,
                            context.ReceiveContext.ContentType.MediaType,
                            context.SupportedMessageTypes.ToArray(),
                            ReadHeader(header)));
                    }
                    return Task.CompletedTask;
                });
            });
        });
    }

    private static string? ReadHeader(object? value)
    {
        return value switch
        {
            string text => text,
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            ReadOnlyMemory<byte> bytes => Encoding.UTF8.GetString(bytes.Span),
            _ => null
        };
    }

    private static void Verify(SpikeSettings settings, ObservedResult response)
    {
        var message = response.Message;
        if (response.MessageId is null || response.MessageId == Guid.Empty || response.MessageId == settings.MessageId)
            throw new InvalidDataException("Expected a non-empty event message ID distinct from the command ID.");
        if (response.CorrelationId != settings.CorrelationId)
            throw new InvalidDataException("Event correlation ID differs from the command correlation ID.");
        if (!string.Equals(response.ContentType, ContentType, StringComparison.OrdinalIgnoreCase) ||
            !response.MessageTypes.Contains(ResultUrn, StringComparer.Ordinal) ||
            response.Header != SpikeHeaderValue)
            throw new InvalidDataException("Event transport metadata differs from the spike contract.");
        if (message.PaymentId != settings.Command.PaymentId || message.OrderId != settings.Command.OrderId ||
            message.AmountMinor != settings.Command.AmountMinor || message.Currency != settings.Command.Currency)
            throw new InvalidDataException("Event payload differs from the command identifiers or monetary values.");
        if (message.OccurredAtUtc == default || message.OccurredAtUtc.Offset != TimeSpan.Zero || message.Version != 1)
            throw new InvalidDataException("Expected a non-empty UTC event timestamp and payment version 1.");
    }

    private static SpikeSettings ReadSettings()
    {
        if (!Uri.TryCreate(Environment.GetEnvironmentVariable("OF_SPIKE_AMQP_URL"), UriKind.Absolute, out var broker) ||
            broker.Scheme != "amqp" || !broker.IsLoopback || broker.Port is < 1 or > 65535 ||
            Uri.UnescapeDataString(broker.AbsolutePath) != "/" + VirtualHost ||
            broker.Query.Length != 0 || broker.Fragment.Length != 0)
            throw new ArgumentException($"OF_SPIKE_AMQP_URL must specify a loopback AMQP endpoint in vhost {VirtualHost}.");
        var credentials = broker.UserInfo.Split(':', 2);
        if (credentials.Length != 2 || credentials[0].Length == 0 || credentials[1].Length == 0)
            throw new ArgumentException("OF_SPIKE_AMQP_URL must contain dedicated test credentials.");

        var scenario = Environment.GetEnvironmentVariable("OF_SPIKE_SCENARIO") ?? "normal";
        if (scenario is not ("normal" or "redelivery"))
            throw new ArgumentException("OF_SPIKE_SCENARIO must be normal or redelivery.");
        var timeoutValue = Environment.GetEnvironmentVariable("OF_SPIKE_TIMEOUT_SECONDS") ?? "40";
        if (!int.TryParse(timeoutValue, out var timeoutSeconds) || timeoutSeconds is < 5 or > 300)
            throw new ArgumentException("OF_SPIKE_TIMEOUT_SECONDS must be an integer between 5 and 300.");

        return new SpikeSettings(
            broker,
            Uri.UnescapeDataString(credentials[0]),
            Uri.UnescapeDataString(credentials[1]),
            ReadGuid("OF_SPIKE_MESSAGE_ID"),
            ReadGuid("OF_SPIKE_CORRELATION_ID"),
            new RequestPaymentV1(
                ReadGuid("OF_SPIKE_PAYMENT_ID"),
                ReadGuid("OF_SPIKE_ORDER_ID"),
                9_007_199_254_740_993L,
                "USD",
                OccurredAt,
                scenario),
            TimeSpan.FromSeconds(timeoutSeconds));
    }

    private static Guid ReadGuid(string variable)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        if (value is null)
            return Guid.NewGuid();
        if (!Guid.TryParse(value, out var id) || id == Guid.Empty)
            throw new ArgumentException($"{variable} must be a non-empty UUID.");
        return id;
    }

    private sealed record SpikeSettings(
        Uri Broker,
        string User,
        string Password,
        Guid MessageId,
        Guid CorrelationId,
        RequestPaymentV1 Command,
        TimeSpan Timeout);

    private sealed record ObservedResult(
        PaymentSucceededV1 Message,
        Guid? MessageId,
        Guid? CorrelationId,
        string? ContentType,
        string[] MessageTypes,
        string? Header);
}
