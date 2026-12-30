using System.Diagnostics.CodeAnalysis;
using MassTransit.EntityFrameworkCoreIntegration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OrderFlow.Infrastructure;
using OrderFlow.Infrastructure.Caching;

namespace OrderFlow.Api;

internal sealed class DiagnosticsSnapshot(IServiceScopeFactory scopes, IHttpClientFactory clients, IConfiguration config)
{
    private readonly object gate = new();
    private Task<object>? cached;
    private DateTimeOffset expires;

    public Task<object> ReadAsync(CancellationToken ct)
    {
        lock (gate)
        {
            if (cached is null || DateTimeOffset.UtcNow >= expires)
            {
                expires = DateTimeOffset.UtcNow.AddSeconds(15);
                cached = CollectAsync();
            }
            return cached.WaitAsync(ct);
        }
    }

    private async Task<object> CollectAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<OrderDbContext>();
        var ct = limit.Token;
        var postgres = TryAsync(async () => (bool?)await db.Database.CanConnectAsync(ct));
        var rabbit = TryAsync(async () => (bool?)((await services.GetRequiredService<HealthCheckService>()
            .CheckHealthAsync(cancellationToken: ct)).Status == HealthStatus.Healthy));
        var redis = TryAsync(async () => (await services.GetRequiredService<RedisDiagnostics>().ReadAsync(ct)).Available);
        var worker = ProbeAsync(config["Diagnostics:WorkerUrl"], ct);
        var go = ProbeAsync(config["Payments:HealthUrl"], ct);
        var goCounters = GoCountersAsync(ct);
        var pgReady = await postgres;
        var counters = pgReady == true ? await TryAsync(() => OrderCountersAsync(db, ct)) : null;
        return new {
            checkedAt = DateTimeOffset.UtcNow, api = new ServiceHealth(true, pgReady),
            worker = await worker, go = await go, postgres = pgReady, rabbitMq = await rabbit,
            redis = await redis, orders = counters, goCounters = await goCounters
        };
    }

    private static async Task<OrderCounters?> OrderCountersAsync(OrderDbContext db, CancellationToken ct)
    {
        var states = await db.PaymentSagas.GroupBy(x => x.State)
            .Select(g => new { State = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.State, x => x.Count, ct);
        var temporaryFailures = await db.Events.CountAsync(x => x.Type == "GoPaymentAttemptFailed", ct);
        var inbox = await db.Set<InboxState>().LongCountAsync(ct);
        var outbox = await db.Set<OutboxMessage>().LongCountAsync(ct);
        return new(states.GetValueOrDefault(PaymentSagaState.Completed), states.GetValueOrDefault(PaymentSagaState.Failed),
            states.GetValueOrDefault(PaymentSagaState.Compensated), temporaryFailures, inbox, outbox);
    }

    private async Task<ServiceHealth> ProbeAsync(string? address, CancellationToken ct)
    {
        if (!TryUrl(address, out var url)) return new(null, null);
        var client = clients.CreateClient("diagnostics");
        async Task<bool> CheckAsync(string path)
        {
            using var result = await client.GetAsync(new Uri(url, path), HttpCompletionOption.ResponseHeadersRead, ct);
            return result.IsSuccessStatusCode;
        }
        var live = TryAsync(async () => (bool?)await CheckAsync("/health/live"));
        var ready = TryAsync(async () => (bool?)await CheckAsync("/health/ready"));
        return new(await live ?? false, await ready ?? false);
    }

    private Task<Dictionary<string, ulong>?> GoCountersAsync(CancellationToken ct)
    {
        if (!TryUrl(config["Payments:HealthUrl"], out var url))
            return Task.FromResult<Dictionary<string, ulong>?>(null);
        return TryAsync<Dictionary<string, ulong>>(async () => {
            var client = clients.CreateClient("diagnostics");
            var body = await client.GetStringAsync(new Uri(url, "/metrics"), ct);
            var metrics = new Dictionary<string, ulong>();
            foreach (var line in body.Split('\n'))
            {
                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 2 || !ulong.TryParse(fields[1], out var value)) continue;
                var name = fields[0] switch
                {
                    "orderflow_payment_commands_acked_total" => "acceptedCommands",
                    "orderflow_payment_commands_rejected_total" => "rejectedCommands",
                    "orderflow_payment_outbox_dispatched_total" => "dispatchedOutbox",
                    "orderflow_payment_broker_interruptions_total" => "brokerInterruptions",
                    "orderflow_payment_steps_total" => "processingSteps",
                    _ => null
                };
                if (name is not null) metrics[name] = value;
            }
            return metrics;
        });
    }

    private static bool TryUrl(string? address, [NotNullWhen(true)] out Uri? url) =>
        Uri.TryCreate(address, UriKind.Absolute, out url) && url.Scheme is "http" or "https";

    private static async Task<T?> TryAsync<T>(Func<Task<T>> query)
    {
        try { return await query(); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TimeoutException
            or Npgsql.NpgsqlException or InvalidOperationException) { return default; }
    }

    private sealed record ServiceHealth(bool? Live, bool? Ready);
    private sealed record OrderCounters(int Completed, int Failed, int Compensated, int TemporaryFailures,
        long Inbox, long Outbox);
}
