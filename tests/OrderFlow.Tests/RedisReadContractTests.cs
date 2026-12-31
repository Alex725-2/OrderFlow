using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OrderFlow.Infrastructure;
using OrderFlow.Infrastructure.Caching;
using Xunit;

namespace OrderFlow.Tests;

public sealed class RedisReadContractTests
{
    [Fact]
    public async Task Cached_get_routes_preserve_the_http_contract()
    {
        var id = Guid.NewGuid();
        var order = new Order
        {
            Id = id, RequestId = Guid.NewGuid(), CustomerName = "Покупатель",
            Status = OrderStatus.Completed, Scenario = DemoScenario.TransientFailure, UnitPrice = 19.25m, Quantity = 2,
            Events = [
                new() { Id = 1, OrderId = id, Type = "OrderCreated", Description = "Заказ создан" },
                new() { Id = 2, OrderId = id, Type = "OrderCompleted", Description = "Заказ завершён" }
            ]
        };
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var entries = new Dictionary<string, string>
        {
            ["orderflow:v1:data:dashboard"] = JsonSerializer.Serialize(new { total = 4, processing = 2, completed = 1, failed = 1, revenue = 38.50m }, json),
            ["orderflow:v1:data:orders:status:Completed:page:1:size:10"] = JsonSerializer.Serialize(
                new { items = new[] { order }, total = 1, page = 1, pageSize = 10 }, json),
            [$"orderflow:v1:data:order:{id:D}"] = JsonSerializer.Serialize(order, json)
        };

        using var factory = new TestApiFactory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddSingleton<IRedisCacheStore>(new SeededStore(entries));
            });
        });
        using var client = factory.CreateClient();

        async Task<JsonDocument> GetAsync(string path)
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        }

        using var dashboard = await GetAsync("/api/dashboard");
        Assert.Equal(new[] { "total", "processing", "completed", "failed", "revenue" },
            dashboard.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.Equal(38.50m, dashboard.RootElement.GetProperty("revenue").GetDecimal());

        using var list = await GetAsync("/api/orders?page=0&pageSize=10&status=Completed");
        Assert.Equal(new[] { "items", "total", "page", "pageSize" },
            list.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.Equal(1, list.RootElement.GetProperty("page").GetInt32());
        Assert.Equal(id, list.RootElement.GetProperty("items")[0].GetProperty("id").GetGuid());

        using var detail = await GetAsync($"/api/orders/{id:D}");
        Assert.Equal("Completed", detail.RootElement.GetProperty("status").GetString());
        Assert.Equal("TransientFailure", detail.RootElement.GetProperty("scenario").GetString());
        Assert.Equal(order.RequestId, detail.RootElement.GetProperty("requestId").GetGuid());
        Assert.Equal(38.50m, detail.RootElement.GetProperty("total").GetDecimal());
        Assert.Equal("Заказ создан", detail.RootElement.GetProperty("events")[0].GetProperty("description").GetString());
        Assert.Equal(new[] { 1L, 2L }, detail.RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("id").GetInt64()));
        var metrics = factory.Services.GetRequiredService<OrderCacheMetrics>();
        Assert.All(Enum.GetValues<OrderCacheQuery>(), query =>
        {
            Assert.Equal(1, metrics.Snapshot(query).Hits);
            Assert.Equal(0, metrics.Snapshot(query).Loads);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Demo_mode_http_contract_is_global_and_validates_input(bool configured)
    {
        using var factory = new TestApiFactory(configured, enableDemo: true).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddSingleton(provider => new RedisConnection(
                    provider.GetRequiredService<IOptions<RedisCacheOptions>>(),
                    _ => Task.FromException<StackExchange.Redis.IConnectionMultiplexer>(new TimeoutException())));
            }));
        using var first = factory.CreateClient();
        using var second = factory.CreateClient();
        const string route = "/api/redis/mode";
        Assert.Equal(configured ? "enabled" : "disabled",
            (await second.GetFromJsonAsync<JsonElement>(route)).GetProperty("mode").GetString());
        foreach (var mode in new[] { "disabled", "simulatedFailure", "enabled" })
        {
            using var response = await first.PutAsJsonAsync(route, new { mode });
            if (!configured && mode == "enabled")
            {
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                continue;
            }
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(mode, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mode").GetString());
            Assert.Equal(mode, (await second.GetFromJsonAsync<JsonElement>("/api/redis/stats")).GetProperty("mode").GetString());
        }
        foreach (var value in new object?[] { null, "", "Enabled", "unknown", "0", 0 })
        {
            using var response = await first.PutAsJsonAsync(route, new { mode = value });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.Equal(configured ? "enabled" : "simulatedFailure",
            (await second.GetFromJsonAsync<JsonElement>(route)).GetProperty("mode").GetString());
    }

    [Theory]
    [InlineData(false, JsonValueKind.Null, "disabled")]
    [InlineData(true, JsonValueKind.False, "closed")]
    public async Task Stats_exposes_real_process_counters_and_marks_unavailable_telemetry(
        bool enabled, JsonValueKind availability, string breaker)
    {
        var connectionAttempts = 0;
        using var factory = new TestApiFactory(enabled).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddSingleton(provider => new RedisConnection(
                    provider.GetRequiredService<IOptions<RedisCacheOptions>>(), _ =>
                    {
                        Interlocked.Increment(ref connectionAttempts);
                        return Task.FromException<StackExchange.Redis.IConnectionMultiplexer>(new TimeoutException());
                    }));
            }));
        using var client = factory.CreateClient();
        var cache = factory.Services.GetRequiredService<RedisOrderCache>();
        await cache.GetOrCreateAsync(OrderCacheQuery.Dashboard, null, TimeSpan.FromSeconds(10),
            _ => Task.FromResult(42), default);

        using var response = await client.GetAsync("/api/redis/stats");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore == true);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        Assert.Equal(enabled, root.GetProperty("enabled").GetBoolean());
        Assert.Equal(availability, root.GetProperty("available").ValueKind);
        Assert.Equal(breaker, root.GetProperty("circuitBreaker").GetString());
        Assert.Equal("api-process", root.GetProperty("metricsScope").GetString());
        Assert.Equal("worker-process-unavailable", root.GetProperty("cacheInvalidationsScope").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("cacheInvalidations").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("server").ValueKind);
        Assert.Equal(20, root.GetProperty("ttl").GetProperty("ttlJitterPercent").GetInt32());
        Assert.Equal(3000, root.GetProperty("lock").GetProperty("ttlMs").GetInt32());
        var metrics = root.GetProperty("metrics");
        var total = metrics.GetProperty("total");
        Assert.Equal(1, total.GetProperty("postgreSqlLoads").GetInt64());
        Assert.Equal(1, total.GetProperty("bypasses").GetInt64());
        Assert.Equal(0, metrics.GetProperty("ordersList").GetProperty("postgreSqlLoads").GetInt64());
        Assert.Equal(JsonValueKind.Null, total.GetProperty("hitRatio").ValueKind);
        Assert.Equal(JsonValueKind.Null, total.GetProperty("averageRedisReadMs").ValueKind);
        Assert.Equal(0, total.GetProperty("lockAcquired").GetInt64());
        Assert.True(root.GetProperty("generatedAt").GetDateTimeOffset() >= root.GetProperty("startedAt").GetDateTimeOffset());
        Assert.DoesNotContain("redis.invalid", root.GetRawText());
        Assert.Equal(enabled ? 1 : 0, connectionAttempts);
    }

    [Fact]
    public void Info_parser_reads_only_allowlisted_fields_for_the_configured_database()
    {
        const string info = "# Server\r\nredis_version:7.4.8\r\nrun_id:private\r\nuptime_in_seconds:806\r\n" +
            "# Memory\r\nused_memory:1048576\r\nmaxmemory:134217728\r\n" +
            "# Stats\r\nevicted_keys:3\r\nexpired_keys:22\r\n# Keyspace\r\ndb0:keys=7,expires=4\r\ndb1:keys=12,expires=5\r\n";
        Assert.Equal(new RedisServerStats("7.4.8", 806, 1048576, 134217728, 12, 3, 22), RedisDiagnostics.Parse(info, 1));
        Assert.Equal(0, RedisDiagnostics.Parse(info, 2).KeyCount);
        Assert.Null(RedisDiagnostics.Parse("# Server\nredis_version:7.4.8", 0).KeyCount);
    }

    private sealed class TestApiFactory(bool redisEnabled = true, bool enableDemo = false) : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.UseEnvironment(enableDemo ? "Development" : "Production");
            builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Database"] = "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused",
                    ["RabbitMq:Username"] = "unused", ["RabbitMq:Password"] = "unused",
                    ["Redis:EnableDemoModeChanges"] = enableDemo ? "true" : "false",
                    ["Redis:Enabled"] = redisEnabled ? "true" : "false", ["Redis:ConnectionString"] = "redis.invalid:6379"
                }));
            return base.CreateHost(builder);
        }
    }

    private sealed class SeededStore(Dictionary<string, string> entries) : IRedisCacheStore
    {
        public Task RotateAsync(IReadOnlyList<RedisGenerationKey> keys, CancellationToken cancellationToken) =>
            throw new InvalidOperationException();
        public Task<RedisCacheVersion> GetVersionAsync(RedisCacheAddress address, CancellationToken cancellationToken) =>
            Task.FromResult(new RedisCacheVersion(address, address.Generations.Select(_ => "token").ToArray()));
        public Task<string?> ReadAsync(RedisCacheVersion version, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(entries[version.Address.DataPrefix]);

        public Task<bool> AcquireLockAsync(RedisCacheVersion version, string owner, TimeSpan ttl, CancellationToken cancellationToken) => throw new InvalidOperationException();
        public Task<bool> ReleaseLockAsync(RedisCacheVersion version, string owner, CancellationToken cancellationToken) => throw new InvalidOperationException();
        public Task<CacheWriteResult> WriteAsync(RedisCacheVersion version, string owner, string json, TimeSpan ttl, CancellationToken cancellationToken) =>
            throw new InvalidOperationException();
    }
}
