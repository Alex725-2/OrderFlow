using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using MassTransit;
using MassTransit.EntityFrameworkCoreIntegration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OrderFlow.Contracts.Payments.V1;
using OrderFlow.Infrastructure;
using OrderFlow.Infrastructure.Caching;
using OrderFlow.Worker;
using RabbitMQ.Client;
using Xunit;

namespace OrderFlow.Tests;

public sealed class SagaFactAttribute : FactAttribute
{
    public SagaFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("ORDERFLOW_SAGA_INTEGRATION") != "1")
            Skip = "Requires the isolated test-payments-saga.py stand";
    }
}

[Collection("Infrastructure")]
[Trait("Category", "PaymentSagaIntegration")]
public sealed class PaymentSagaIntegrationTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { Converters = { new JsonStringEnumConverter() } };

    [SagaFact]
    public async Task Real_scenarios_reach_expected_state_and_reject_duplicate_results()
    {
        await using var stand = await Stand.StartAsync();
        await stand.StartGoAsync();
        await stand.StartWorkerAsync();
        foreach (var (scenario, expected, attempts, releases) in new[] {
            (DemoScenario.Normal, PaymentSagaState.Completed, 1, 0),
            (DemoScenario.TransientFailure, PaymentSagaState.Completed, 2, 0),
            (DemoScenario.TerminalFailure, PaymentSagaState.Failed, 1, 1),
            (DemoScenario.RetryExhausted, PaymentSagaState.Failed, 3, 1)
        })
        {
            var saga = await stand.CreateAsync(scenario);
            await stand.WaitStateAsync(saga.OrderId, expected);
            await stand.AssertOrderAsync(saga.OrderId, attempts, releases);
            using var details = await stand.Client.GetFromJsonAsync<JsonDocument>($"/api/orders/{saga.OrderId}");
            Assert.Equal("Go", details!.RootElement.GetProperty("paymentRoute").GetString());
            Assert.Contains(details.RootElement.GetProperty("events").EnumerateArray(),
                e => e.GetProperty("type").GetString() == "GoPaymentRequested");
            using var status = await stand.Client.GetAsync($"/api/payments/demo-orders/{saga.OrderId}/payment");
            Assert.Equal(HttpStatusCode.OK, status.StatusCode);
            using var json = JsonDocument.Parse(await status.Content.ReadAsStringAsync());
            Assert.Equal("available", json.RootElement.GetProperty("availability").GetString());
            var payment = json.RootElement.GetProperty("payment");
            Assert.Equal(attempts, payment.GetProperty("attempts").GetInt32());
            var expectedState = expected == PaymentSagaState.Completed ? "Succeeded" :
                scenario == DemoScenario.TerminalFailure ? "Declined" : "RetryExhausted";
            Assert.Equal(expectedState, payment.GetProperty("state").GetString());
        }

        await stand.VerifyRepeatedCommandAsync();
        await stand.StopGoAsync();
        var repeat = await stand.CreateAsync(DemoScenario.TransientFailure);
        await stand.WaitStateAsync(repeat.OrderId, PaymentSagaState.AwaitingPayment);
        var bus = stand.Factory.Services.GetRequiredService<IBus>();
        var publishedIds = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
        await Task.WhenAll(publishedIds.Take(5).Select(id => bus.Publish(
            new PaymentSucceededV1(repeat.PaymentId, repeat.OrderId, 2, 2, 8900L, "USD", DateTimeOffset.UtcNow),
            metadata => { metadata.MessageId = id; metadata.CorrelationId = repeat.OrderId; })));
        await bus.Publish(new PaymentAttemptFailedV1(repeat.PaymentId, repeat.OrderId, 1, 1, 8900L, "USD",
            DateTimeOffset.UtcNow, "simulated_unavailable"), metadata => {
                metadata.MessageId = publishedIds[5]; metadata.CorrelationId = repeat.OrderId;
            });
        await stand.WaitResultInboxAsync(publishedIds);
        await stand.WaitStateAsync(repeat.OrderId, PaymentSagaState.Completed);
        await stand.AssertOrderAsync(repeat.OrderId, 2, 0);
        await using var db = stand.OpenDb();
        Assert.Equal(1, await db.Events.CountAsync(x => x.OrderId == repeat.OrderId && x.Type == "OrderCompleted"));
        Assert.False(await db.Events.AnyAsync(x => x.OrderId == repeat.OrderId && x.Type == "GoPaymentAttemptFailed"));
        await stand.StartGoAsync();
    }

    [SagaFact]
    public async Task Public_diagnostics_reports_live_dependencies_and_hides_internal_fields()
    {
        await using var stand = await Stand.StartAsync();
        await stand.StartGoAsync();
        using var snapshot = await stand.Client.GetFromJsonAsync<JsonDocument>("/api/diagnostics");
        var root = snapshot!.RootElement;
        Assert.True(root.GetProperty("api").GetProperty("live").GetBoolean());
        Assert.True(root.GetProperty("postgres").GetBoolean());
        Assert.True(root.GetProperty("go").GetProperty("ready").GetBoolean());
        Assert.True(root.GetProperty("goCounters").TryGetProperty("processingSteps", out _));
        Assert.Equal(JsonValueKind.Null, root.GetProperty("worker").GetProperty("live").ValueKind);
        Assert.DoesNotContain("127.0.0.1", root.GetRawText());
        Assert.DoesNotContain("password", root.GetRawText(), StringComparison.OrdinalIgnoreCase);

        using var production = stand.CreateProductionFactory();
        using var client = production.CreateClient();
        using var cancel = await client.PostAsync($"/api/payments/demo-orders/{Guid.NewGuid()}/cancel", null);
        Assert.Equal(HttpStatusCode.NotFound, cancel.StatusCode);
        using var redisMode = await client.PutAsJsonAsync("/api/redis/mode", new { mode = "disabled" });
        Assert.Equal(HttpStatusCode.MethodNotAllowed, redisMode.StatusCode);

        var order = new Order { CustomerName = "Synthetic inventory fault", ProductId = "keyboard", ProductName = "Keyboard",
            Quantity = 1, UnitPrice = 89m, RequestId = Guid.NewGuid() };
        order.Fail("Inventory fault", 0);
        await using var db = stand.OpenDb();
        db.Orders.Add(order);
        db.PaymentSagas.Add(new PaymentSaga { OrderId = order.Id, State = PaymentSagaState.Failed, DeadlineAtUtc = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        using var result = await client.GetFromJsonAsync<JsonDocument>($"/api/payments/demo-orders/{order.Id}/payment");
        Assert.Equal("not_started", result!.RootElement.GetProperty("availability").GetString());
        Assert.False(result.RootElement.TryGetProperty("payment", out _));
    }

    [SagaFact]
    public async Task Cancellation_before_inventory_and_late_success_survive_both_restarts()
    {
        await using var stand = await Stand.StartAsync();
        await stand.StartGoAsync();
        var before = await stand.CreateAsync(DemoScenario.Normal);
        await stand.CancelAsync(before.OrderId);
        await stand.StartWorkerAsync();
        await stand.WaitStateAsync(before.OrderId, PaymentSagaState.Compensated);
        await stand.AssertOrderAsync(before.OrderId, 0, 0);
        Assert.Equal("Voided", await stand.WaitGoCompensationAsync(before.OrderId));

        await stand.StopGoAsync();
        var late = await stand.CreateAsync(DemoScenario.Normal);
        await stand.WaitStateAsync(late.OrderId, PaymentSagaState.AwaitingPayment);
        using (var offline = await stand.Client.GetAsync($"/api/payments/demo-orders/{late.OrderId}/payment"))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, offline.StatusCode);
        await stand.WaitCommandAsync();
        await stand.StopWorkerAsync();
        await stand.StartGoAsync();
        await EventuallyAsync(async () => await stand.GoVersionAsync(late.OrderId) == 1);
        await stand.CancelAsync(late.OrderId);
        await stand.WaitStateAsync(late.OrderId, PaymentSagaState.Compensating);
        Assert.Equal("Reversed", await stand.WaitGoCompensationAsync(late.OrderId));
        await stand.StartWorkerAsync();
        await stand.WaitStateAsync(late.OrderId, PaymentSagaState.Compensated);
        await stand.CancelAsync(late.OrderId);
        await stand.AssertOrderAsync(late.OrderId, 1, 1);
        await using var db = stand.OpenDb();
        var order = await db.Orders.Include(x => x.Events).SingleAsync(x => x.Id == late.OrderId);
        Assert.Equal(OrderStatus.Failed, order.Status);
        Assert.DoesNotContain(order.Events, x => x.Type == "OrderCompleted");
        Assert.Single(order.Events, x => x.Type == "PaymentCompensationResolved");
    }

    [SagaFact]
    public async Task Broker_outage_and_persistent_deadline_recover_without_legacy_fallback()
    {
        await using var stand = await Stand.StartAsync(deadlineSeconds: 10);
        await stand.StartGoAsync();
        await stand.StartWorkerAsync();
        await stand.StopGoAsync();
        var waiting = await stand.CreateAsync(DemoScenario.Normal);
        await stand.WaitStateAsync(waiting.OrderId, PaymentSagaState.AwaitingPayment);
        await stand.WaitCommandAsync();
        await stand.StopWorkerAsync();
        await stand.ControlRabbitAsync("stop_app");
        SagaView saga;
        try { saga = await stand.CreateAsync(DemoScenario.Normal); }
        finally { await stand.ControlRabbitAsync("start_app"); }
        var pending = await stand.WaitStateAsync(saga.OrderId, PaymentSagaState.PendingInventory);
        var remaining = pending.DeadlineAtUtc - DateTimeOffset.UtcNow;
        if (remaining > TimeSpan.Zero) await Task.Delay(remaining + TimeSpan.FromMilliseconds(100));
        await stand.StartWorkerAsync();
        var cancelling = await stand.WaitStateAsync(saga.OrderId, PaymentSagaState.Compensating);
        Assert.Equal("deadline_exceeded", cancelling.CancellationReason);
        var restored = await stand.WaitStateAsync(waiting.OrderId, PaymentSagaState.Compensating);
        Assert.Equal("deadline_exceeded", restored.CancellationReason);
        await stand.StartGoAsync();
        await stand.WaitStateAsync(saga.OrderId, PaymentSagaState.Compensated);
        await stand.WaitStateAsync(waiting.OrderId, PaymentSagaState.Compensated);
        await using var db = stand.OpenDb();
        var order = await db.Orders.Include(x => x.Events).SingleAsync(x => x.Id == saga.OrderId);
        Assert.Equal(OrderStatus.Failed, order.Status);
        Assert.DoesNotContain(order.Events, x => x.Type == "OrderCompleted");
    }

    [SagaFact]
    public async Task Retention_removes_old_and_overflow_legacy_and_keeps_all_active_go_states()
    {
        await using var stand = await Stand.StartAsync();
        await using var db = stand.OpenDb();
        var now = DateTimeOffset.UtcNow;
        var old = CreateFixtureOrder(now.AddHours(-28));
        var legacyOverflow = CreateFixtureOrder(now.AddHours(-22));
        var active = new[] { PaymentSagaState.PendingInventory, PaymentSagaState.AwaitingPayment, PaymentSagaState.Compensating }
            .Select(state => (Order: CreateFixtureOrder(now.AddHours(-48)), State: state)).ToArray();
        var terminalOld = CreateFixtureOrder(now.AddHours(-40));
        var terminalFresh = CreateFixtureOrder(now.AddHours(-50));
        terminalFresh.UpdatedAt = now.AddHours(-2);
        db.Orders.AddRange(old, legacyOverflow, terminalOld, terminalFresh);
        db.Orders.AddRange(Enumerable.Range(0, 2000).Select(i => CreateFixtureOrder(now.AddHours(-1).AddSeconds(-i))));
        db.Orders.AddRange(active.Select(x => x.Order));
        db.PaymentSagas.AddRange(active.Select(x => FixtureSaga(x.Order, x.State)));
        db.PaymentSagas.AddRange(FixtureSaga(terminalOld, PaymentSagaState.Completed),
            FixtureSaga(terminalFresh, PaymentSagaState.Compensated));
        db.PaymentAdmissions.Add(new PaymentAdmission { RequestId = terminalOld.RequestId });
        await db.SaveChangesAsync();
        var retention = ActivatorUtilities.CreateInstance<RetentionService>(stand.Factory.Services);
        Assert.True(await retention.RemoveOrdersAsync(default) >= 3);
        await using var fresh = stand.OpenDb();
        foreach (var (order, _) in active)
            Assert.True(await fresh.Orders.AnyAsync(x => x.Id == order.Id));
        Assert.False(await fresh.Orders.AnyAsync(x => x.Id == old.Id || x.Id == legacyOverflow.Id || x.Id == terminalOld.Id));
        Assert.True(await fresh.Orders.AnyAsync(x => x.Id == terminalFresh.Id));
        Assert.Equal(2000, await fresh.Orders.CountAsync(x => !fresh.PaymentSagas.Any(s => s.OrderId == x.Id)));
        using var replay = new HttpRequestMessage(HttpMethod.Post, "/api/payments/demo-orders") {
            Content = JsonContent.Create(new CreateOrderRequest("Saga demo", "keyboard", 1, DemoScenario.Normal), options: Json)
        };
        replay.Headers.Add("Idempotency-Key", terminalOld.RequestId.ToString());
        using var expired = await stand.Client.SendAsync(replay);
        Assert.Equal(HttpStatusCode.Gone, expired.StatusCode);
    }

    private static Order CreateFixtureOrder(DateTimeOffset at) => new() {
        RequestId = Guid.NewGuid(), CustomerName = "Retention fixture", ProductId = "keyboard",
        ProductName = "Keyboard", Quantity = 1, UnitPrice = 89m, CreatedAt = at, UpdatedAt = at
    };

    private static PaymentSaga FixtureSaga(Order order, PaymentSagaState state) => new() {
        OrderId = order.Id, State = state, DeadlineAtUtc = DateTimeOffset.UtcNow.AddMinutes(2)
    };

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        while (!await condition())
        {
            if (timeout.IsCancellationRequested)
                throw new TimeoutException("Timed out waiting for an isolated Saga to reach the expected state");
            try { await Task.Delay(150, timeout.Token); }
            catch (OperationCanceledException) { throw new TimeoutException("Timed out waiting for Saga"); }
        }
    }

    private sealed record SagaView(Guid OrderId, Guid PaymentId);

    private sealed class Factory(Dictionary<string, string?> settings, string environment = "Development") : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            builder.ConfigureHostConfiguration(c => c.AddInMemoryCollection(settings));
            return base.CreateHost(builder);
        }
    }

    private sealed class Stand : IAsyncDisposable
    {
        private readonly Dictionary<string, string?> settings;
        private readonly string httpAddr = $"127.0.0.1:{FreePort()}";
        private readonly string grpcAddr = $"127.0.0.1:{FreePort()}";
        private readonly HttpClient goHttp = new() { Timeout = TimeSpan.FromSeconds(1) };
        private IHost? worker;
        private Process? go;

        public WebApplicationFactory<Program> Factory { get; }
        public HttpClient Client { get; }

        private Stand(int deadlineSeconds)
        {
            var db = new NpgsqlConnectionStringBuilder(Env("TEST_DATABASE"));
            if (db.Database != "orderflow_saga_test" || db.Host != "127.0.0.1")
                throw new InvalidOperationException("The Saga tests require the loopback orderflow_saga_test database");
            settings = new() {
                ["ConnectionStrings:Database"] = db.ConnectionString,
                ["RabbitMq:Host"] = "127.0.0.1", ["RabbitMq:Port"] = Env("TEST_RABBIT_PORT"),
                ["RabbitMq:VirtualHost"] = Env("TEST_RABBIT_VHOST"), ["RabbitMq:Username"] = Env("TEST_RABBIT_USER"),
                ["RabbitMq:Password"] = Env("TEST_RABBIT_PASSWORD"), ["Payments:GoEnabled"] = "true",
                ["Payments:EnableLocalCancellation"] = "true",
                ["Payments:HealthUrl"] = $"http://{httpAddr}",
                ["Payments:GrpcUrl"] = $"http://{grpcAddr}", ["Payments:DeadlineSeconds"] = deadlineSeconds.ToString()
            };
            Factory = new Factory(settings);
            Client = Factory.CreateClient();
        }

        public static async Task<Stand> StartAsync(int deadlineSeconds = 120)
        {
            var stand = new Stand(deadlineSeconds);
            try
            {
                await using var db = stand.OpenDb();
                await db.Database.MigrateAsync();
                return stand;
            }
            catch { await stand.DisposeAsync(); throw; }
        }

        public WebApplicationFactory<Program> CreateProductionFactory() => new Factory(
            new Dictionary<string, string?>(settings) { ["Redis:EnableDemoModeChanges"] = "true" }, "Production");

        public OrderDbContext OpenDb() => new(new DbContextOptionsBuilder<OrderDbContext>()
            .UseNpgsql(settings["ConnectionStrings:Database"]).Options);

        public async Task StartWorkerAsync()
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Logging.ClearProviders();
            builder.Services.AddOrderDatabase(builder.Configuration);
            builder.Services.AddOrderRedis(builder.Configuration);
            builder.Services.AddHostedService<PaymentDeadlineService>();
            builder.Services.AddOrderWorkerMessaging(builder.Configuration);
            worker = builder.Build();
            await worker.StartAsync();
        }

        public async Task StopWorkerAsync()
        {
            if (worker is null) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            await worker.StopAsync(timeout.Token);
            worker.Dispose();
            worker = null;
        }

        public async Task StartGoAsync()
        {
            var start = new ProcessStartInfo(Env("ORDERFLOW_TEST_SERVICE_EXE")) { UseShellExecute = false, CreateNoWindow = true };
            start.Environment["PAYMENTS_DATABASE_URL"] = Env("ORDERFLOW_TEST_DB");
            start.Environment["PAYMENTS_AMQP_URL"] = Env("ORDERFLOW_TEST_AMQP");
            start.Environment["PAYMENTS_HTTP_ADDR"] = httpAddr;
            start.Environment["PAYMENTS_GRPC_ADDR"] = grpcAddr;
            go = Process.Start(start) ?? throw new InvalidOperationException("Could not start test Go service");
            await EventuallyAsync(async () => {
                if (go.HasExited) throw new InvalidOperationException($"Go exited: {go.ExitCode}");
                try { using var response = await goHttp.GetAsync($"http://{httpAddr}/health/ready"); return response.IsSuccessStatusCode; }
                catch (HttpRequestException) { return false; }
                catch (TaskCanceledException) { return false; }
            });
        }

        public async Task StopGoAsync()
        {
            if (go is null) return;
            if (!go.HasExited) go.Kill(entireProcessTree: true);
            await go.WaitForExitAsync();
            go.Dispose();
            go = null;
        }

        public async Task<SagaView> CreateAsync(DemoScenario scenario)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/payments/demo-orders") {
                Content = JsonContent.Create(new CreateOrderRequest("Saga demo", "keyboard", 1, scenario), options: Json)
            };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            using var response = await Client.SendAsync(request);
            var payload = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.Created, payload);
            return JsonSerializer.Deserialize<SagaView>(payload, Json)!;
        }

        public async Task CancelAsync(Guid orderId)
        {
            using var response = await Client.PostAsync($"/api/payments/demo-orders/{orderId}/cancel", null);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        }

        public async Task<PaymentSaga> WaitStateAsync(Guid id, PaymentSagaState expected)
        {
            PaymentSaga? saga = null;
            await EventuallyAsync(async () => {
                await using var db = OpenDb();
                saga = await db.PaymentSagas.AsNoTracking().SingleAsync(x => x.OrderId == id);
                return saga.State == expected;
            });
            return saga!;
        }

        public async Task AssertOrderAsync(Guid id, int attempts, int released)
        {
            await using var db = OpenDb();
            var order = await db.Orders.Include(x => x.Events).SingleAsync(x => x.Id == id);
            Assert.Equal(attempts, order.PaymentAttempts);
            Assert.Equal(released, order.Events.Count(x => x.Type == "InventoryReleased"));
        }

        public async Task WaitCommandAsync()
        {
            var factory = new ConnectionFactory { Uri = new Uri(Env("ORDERFLOW_TEST_AMQP")) };
            await using var connection = await factory.CreateConnectionAsync();
            await using var channel = await connection.CreateChannelAsync();
            await EventuallyAsync(async () =>
                (await channel.QueueDeclarePassiveAsync("orderflow-go-payment-commands-v1")).MessageCount > 0);
        }

        public async Task VerifyRepeatedCommandAsync()
        {
            var factory = new ConnectionFactory { Uri = new Uri(Env("ORDERFLOW_TEST_AMQP")) };
            await using var connection = await factory.CreateConnectionAsync();
            await using var channel = await connection.CreateChannelAsync();
            var copy = await channel.QueueDeclareAsync(queue: "", durable: false, exclusive: true, autoDelete: true);
            await channel.QueueBindAsync(copy.QueueName, PaymentTopology.Request, "");
            var saga = await CreateAsync(DemoScenario.Normal);
            BasicGetResult? delivered = null;
            await EventuallyAsync(async () => {
                delivered = await channel.BasicGetAsync(copy.QueueName, autoAck: true);
                return delivered is not null;
            });
            await WaitStateAsync(saga.OrderId, PaymentSagaState.Completed);
            var receipts = await AcceptedCommandsAsync();
            var original = delivered!;
            var properties = new BasicProperties(original.BasicProperties);
            await channel.BasicPublishAsync(PaymentTopology.Request, "", true, properties, original.Body);
            var replay = JsonNode.Parse(original.Body.Span)!.AsObject();
            var replayId = Guid.NewGuid().ToString();
            replay["messageId"] = replayId;
            properties.MessageId = replayId;
            await channel.BasicPublishAsync(PaymentTopology.Request, "", true, properties, JsonSerializer.SerializeToUtf8Bytes(replay));
            await EventuallyAsync(async () => await AcceptedCommandsAsync() >= receipts + 2);
            await AssertOrderAsync(saga.OrderId, 1, 0);
            Assert.Equal(1, await GoVersionAsync(saga.OrderId));
        }

        private async Task<long> AcceptedCommandsAsync()
        {
            var metrics = await goHttp.GetStringAsync($"http://{httpAddr}/metrics");
            var item = metrics.Split('\n').Single(x => x.StartsWith("orderflow_payment_commands_acked_total ", StringComparison.Ordinal));
            return long.Parse(item.Split(' ')[1]);
        }

        public async Task<int> GoVersionAsync(Guid id)
        {
            using var response = await Client.GetAsync($"/api/payments/demo-orders/{id}/payment");
            if (response.StatusCode != HttpStatusCode.OK) return -1;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return doc.RootElement.TryGetProperty("payment", out var value) ? value.GetProperty("version").GetInt32() : -1;
        }

        public async Task<string?> WaitGoCompensationAsync(Guid id)
        {
            string? outcome = null;
            await EventuallyAsync(async () => {
                using var response = await Client.GetAsync($"/api/payments/demo-orders/{id}/payment");
                if (response.StatusCode != HttpStatusCode.OK) return false;
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                if (!doc.RootElement.TryGetProperty("payment", out var value)) return false;
                outcome = value.GetProperty("compensation").GetString();
                return !string.IsNullOrEmpty(outcome);
            });
            return outcome;
        }

        public async Task WaitResultInboxAsync(Guid[] ids)
        {
            await EventuallyAsync(async () => {
                await using var db = OpenDb();
                return await db.Set<InboxState>().CountAsync(x => ids.Contains(x.MessageId) && x.Consumed != null) == ids.Length;
            });
        }

        public async Task ControlRabbitAsync(string action)
        {
            var controlCommand = Env("ORDERFLOW_TEST_RABBIT_CTL");
            var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : controlCommand)
                { UseShellExecute = false, CreateNoWindow = true };
            if (OperatingSystem.IsWindows())
            {
                start.ArgumentList.Add("/d");
                start.ArgumentList.Add("/c");
                start.ArgumentList.Add(controlCommand);
            }
            start.ArgumentList.Add(action);
            using var control = Process.Start(start) ?? throw new InvalidOperationException("Could not start RabbitMQ control");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await control.WaitForExitAsync(timeout.Token);
            Assert.Equal(0, control.ExitCode);
        }

        public async ValueTask DisposeAsync()
        {
            try { await StopWorkerAsync(); }
            finally { await StopGoAsync(); Client.Dispose(); goHttp.Dispose(); await Factory.DisposeAsync(); }
        }

        private static string Env(string key) => Environment.GetEnvironmentVariable(key)
            ?? throw new InvalidOperationException($"Missing test setting {key}");

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
            finally { listener.Stop(); }
        }
    }
}
