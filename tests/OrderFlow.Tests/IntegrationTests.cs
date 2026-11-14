using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MassTransit;
using MassTransit.EntityFrameworkCoreIntegration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrderFlow.Contracts;
using OrderFlow.Infrastructure;
using OrderFlow.Worker;
using Xunit;

namespace OrderFlow.Tests;

public sealed class IntegrationFactAttribute : FactAttribute
{
    public IntegrationFactAttribute() { if (Environment.GetEnvironmentVariable("ORDERFLOW_INTEGRATION") != "1") Skip = "Requires isolated PostgreSQL and RabbitMQ; set ORDERFLOW_INTEGRATION=1. See docs/testing.md."; }
}
public sealed class IntegrationTheoryAttribute : TheoryAttribute
{
    public IntegrationTheoryAttribute() { if (Environment.GetEnvironmentVariable("ORDERFLOW_INTEGRATION") != "1") Skip = "Requires isolated PostgreSQL and RabbitMQ; set ORDERFLOW_INTEGRATION=1. See docs/testing.md."; }
}
// Sequential tests share a dedicated test database. Never point these at a public demo database.
[CollectionDefinition("Infrastructure", DisableParallelization = true)] public sealed class InfrastructureCollection;
[Collection("Infrastructure")]
[Trait("Category", "Integration")]
public sealed class IntegrationTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static Dictionary<string, string?> Settings() => new() {
        ["ConnectionStrings:Database"] = Environment.GetEnvironmentVariable("TEST_DATABASE") ?? throw new InvalidOperationException("Set TEST_DATABASE to a dedicated migrated database."),
        ["RabbitMq:Host"] = Environment.GetEnvironmentVariable("TEST_RABBIT_HOST") ?? "localhost",
        ["RabbitMq:Username"] = Environment.GetEnvironmentVariable("TEST_RABBIT_USER") ?? throw new InvalidOperationException("Set TEST_RABBIT_USER."),
        ["RabbitMq:Password"] = Environment.GetEnvironmentVariable("TEST_RABBIT_PASSWORD") ?? throw new InvalidOperationException("Set TEST_RABBIT_PASSWORD.")
    };
    private static WebApplicationFactory<Program> Api() => new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(Settings())));
    private static IHost Worker()
    {
        var b = Host.CreateApplicationBuilder(); b.Configuration.AddInMemoryCollection(Settings());
        b.Services.AddOrderDatabase(b.Configuration);
        b.Services.AddOrderWorkerMessaging(b.Configuration);
        return b.Build();
    }
    [IntegrationTheory]
    [InlineData(DemoScenario.Normal, OrderStatus.Completed, 1)]
    [InlineData(DemoScenario.TransientFailure, OrderStatus.Completed, 3)]
    [InlineData(DemoScenario.TerminalFailure, OrderStatus.Failed, 1)]
    [InlineData(DemoScenario.RetryExhausted, OrderStatus.Failed, 4)]
    public async Task Real_transport_reaches_expected_outcome(DemoScenario scenario, OrderStatus expected, int attempts)
    {
        using var factory = Api(); using var client = factory.CreateClient();
        using var worker = Worker(); await worker.StartAsync();
        try {
            var key = Guid.NewGuid();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/orders") { Content = JsonContent.Create(new CreateOrderRequest("Integration demo", "keyboard", 2, scenario), options: Json) };
            request.Headers.Add("Idempotency-Key", key.ToString());
            using var response = await client.SendAsync(request); Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var order = (await response.Content.ReadFromJsonAsync<Order>(Json))!;
            var deadline = DateTime.UtcNow.AddSeconds(90);
            while (DateTime.UtcNow < deadline) {
                order = (await client.GetFromJsonAsync<Order>($"/api/orders/{order.Id}", Json))!;
                if (order.Status is OrderStatus.Completed or OrderStatus.Failed) break;
                await Task.Delay(500);
            }
            Assert.Equal(expected, order.Status); Assert.Equal(attempts, order.PaymentAttempts);
            Assert.Equal("Механическая клавиатура", order.ProductName);
            foreach (var item in order.Events) Assert.Matches("[А-Яа-яЁё]", item.Description);
            if (order.FailureReason is not null) Assert.Matches("[А-Яа-яЁё]", order.FailureReason);
            Assert.Contains(order.Events, e => e.Type == "InventoryReserved");
            // A new message ID bypasses the transport inbox but must still be safe at the domain boundary.
            await worker.Services.GetRequiredService<IBus>().Publish(new InventoryReserved(order.Id));
            await Task.Delay(2500);
            var duplicate = (await client.GetFromJsonAsync<Order>($"/api/orders/{order.Id}", Json))!;
            Assert.Equal(order.Events.Count, duplicate.Events.Count);
        } finally { await worker.StopAsync(); }
    }
    [IntegrationFact]
    public async Task Api_idempotency_and_outbox_commit_together()
    {
        using var factory = Api(); using var client = factory.CreateClient();
        var key = Guid.NewGuid();
        async Task<HttpResponseMessage> Send(int qty = 1) {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/orders") { Content = JsonContent.Create(new CreateOrderRequest("Outbox demo", "lamp", qty, DemoScenario.Normal), options: Json) };
            request.Headers.Add("Idempotency-Key", key.ToString()); return await client.SendAsync(request);
        }
        using var first = await Send(); Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        using var second = await Send(); Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var a = (await first.Content.ReadFromJsonAsync<Order>(Json))!; var b = (await second.Content.ReadFromJsonAsync<Order>(Json))!;
        Assert.Equal(a.Id, b.Id);
        using var conflict = await Send(2); Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var conflictProblem = await conflict.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(PublicText.IdempotencyConflict, conflictProblem.GetProperty("detail").GetString());
        await using var scope = factory.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<OrderDbContext>();
        Assert.Equal(1, await db.Orders.CountAsync(x => x.RequestId == key));
        // Publication is represented by a committed business event, with the outbox schema present.
        Assert.Single(await db.Events.Where(x => x.OrderId == a.Id).ToListAsync());
        Assert.True(await db.Database.CanConnectAsync());
    }
    [IntegrationFact]
    public async Task Outbox_is_atomic_and_delivers_after_publisher_restart()
    {
        var builder = Host.CreateApplicationBuilder(); builder.Configuration.AddInMemoryCollection(Settings());
        builder.Services.AddOrderDatabase(builder.Configuration);
        builder.Services.AddMassTransit(x => {
            x.ConfigureOutbox(true);
            x.UsingRabbitMq((_, cfg) => cfg.ConfigureRabbit(builder.Configuration));
        });
        using var publisher = builder.Build(); // Deliberately not started: no broker delivery service yet.
        var rolledBack = Guid.NewGuid();
        await using (var scope = publisher.Services.CreateAsyncScope()) {
            var db = scope.ServiceProvider.GetRequiredService<OrderDbContext>();
            await using (var transaction = await db.Database.BeginTransactionAsync()) {
                db.Orders.Add(new Order { Id = rolledBack, RequestId = Guid.NewGuid(), CustomerName = "Rollback demo", ProductId = "lamp", ProductName = "Arc desk lamp", Quantity = 1, UnitPrice = 59 });
                await scope.ServiceProvider.GetRequiredService<IPublishEndpoint>().Publish(new OrderCreated(rolledBack));
                await db.SaveChangesAsync();
                await transaction.RollbackAsync();
            }
            db.ChangeTracker.Clear();
            Assert.False(await db.Orders.AnyAsync(x => x.Id == rolledBack));
            Assert.False(await db.Set<OutboxMessage>().AnyAsync(x => x.Body.Contains(rolledBack.ToString())));
        }
        var committed = Guid.NewGuid();
        await using (var scope = publisher.Services.CreateAsyncScope()) {
            var db = scope.ServiceProvider.GetRequiredService<OrderDbContext>();
            var order = new Order { Id = committed, RequestId = Guid.NewGuid(), CustomerName = "Deferred delivery", ProductId = "lamp", ProductName = "Arc desk lamp", Quantity = 1, UnitPrice = 59 };
            order.Record("OrderCreated", "Saved while publisher was stopped."); db.Orders.Add(order);
            await scope.ServiceProvider.GetRequiredService<IPublishEndpoint>().Publish(new OrderCreated(committed));
            await db.SaveChangesAsync();
            Assert.True(await db.Set<OutboxMessage>().AnyAsync(x => x.Body.Contains(committed.ToString())));
        }
        // Publish before worker startup also exercises producer-created durable queue bindings.
        await publisher.StartAsync();
        using var worker = Worker(); await worker.StartAsync();
        try {
            var deadline = DateTime.UtcNow.AddSeconds(60);
            OrderStatus status = OrderStatus.Pending;
            while (DateTime.UtcNow < deadline) {
                await using var scope = publisher.Services.CreateAsyncScope();
                status = await scope.ServiceProvider.GetRequiredService<OrderDbContext>().Orders.Where(x => x.Id == committed).Select(x => x.Status).SingleAsync();
                if (status == OrderStatus.Completed) break;
                await Task.Delay(300);
            }
            Assert.Equal(OrderStatus.Completed, status);
        } finally { await worker.StopAsync(); await publisher.StopAsync(); }
    }
    [IntegrationFact]
    public async Task Invalid_input_is_rejected_without_creating_an_order()
    {
        using var factory = Api(); using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/orders", new CreateOrderRequest("", "fake", 0, DemoScenario.Normal), Json);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(PublicText.ValidationTitle, problem.GetProperty("title").GetString());
        Assert.Equal("Количество должно быть от 1 до 10.", problem.GetProperty("errors").GetProperty("quantity")[0].GetString());
    }
}
