using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OrderFlow.Infrastructure;
using OrderFlow.Infrastructure.Caching;
using StackExchange.Redis;
using Xunit;

namespace OrderFlow.Tests;

public sealed class RedisGenerationFactAttribute : FactAttribute
{
    public RedisGenerationFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("ORDERFLOW_REDIS_INTEGRATION") != "1")
            Skip = "Для запуска нужен изолированный Redis и ORDERFLOW_REDIS_INTEGRATION=1.";
    }
}

[Trait("Category", "RedisIntegration")]
public sealed class RedisGenerationIntegrationTests
{
    private static readonly TimeSpan DataTtl = TimeSpan.FromSeconds(15);

    [RedisGenerationFact]
    public async Task Redis_lock_is_exclusive_honors_ttl_and_rejects_an_old_owner()
    {
        await using var test = new RedisTest();
        using var concurrent = new RedisConnection(test.Options);
        var otherStore = new RedisCacheStore(concurrent, test.Options);
        var version = await test.VersionAsync(test.Keys.Dashboard);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var owners = Enumerable.Range(0, 12).Select(_ => Guid.NewGuid().ToString("N")).ToArray();
        var results = await Task.WhenAll(owners.Select(async (owner, index) => (
            owner, acquired: await (index % 2 == 0 ? test.Store : otherStore)
                .AcquireLockAsync(version, owner, TimeSpan.FromSeconds(10), ct))));
        var winner = Assert.Single(results, result => result.acquired).owner;
        var stranger = Guid.NewGuid().ToString("N");
        Assert.False(await otherStore.ReleaseLockAsync(version, stranger, ct));
        Assert.True(await test.Store.ReleaseLockAsync(version, winner, ct));

        Assert.True(await test.Store.AcquireLockAsync(version, winner, TimeSpan.FromMilliseconds(250), ct));
        var db = await test.DatabaseAsync();
        var expiry = await db.KeyTimeToLiveAsync(version.LockKey);
        Assert.InRange(expiry!.Value, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(250));
        while (await db.KeyExistsAsync(version.LockKey))
            await Task.Delay(25, ct);
        Assert.True(await otherStore.AcquireLockAsync(version, stranger, TimeSpan.FromSeconds(10), ct));
        Assert.False(await test.Store.ReleaseLockAsync(version, winner, ct));
        Assert.Equal(CacheWriteResult.LockLost, await test.Store.WriteAsync(version, winner, "42", DataTtl, ct));
        Assert.Equal(CacheWriteResult.Written, await otherStore.WriteAsync(version, stranger, "43", DataTtl, ct));
        Assert.Equal("43", await test.Store.ReadAsync(version, ct));
        Assert.True(await otherStore.ReleaseLockAsync(version, stranger, ct));
    }

    [RedisGenerationFact]
    public async Task Redis_diagnostics_returns_selected_server_fields()
    {
        await using var test = new RedisTest();
        using var connection = new RedisConnection(test.Options);
        var result = await new RedisDiagnostics(connection, test.Options).ReadAsync(default);
        Assert.True(result.Available);
        var server = Assert.IsType<RedisServerStats>(result.Server);
        Assert.False(string.IsNullOrWhiteSpace(server.Version));
        Assert.True(server.UptimeSeconds >= 0);
        Assert.True(server.UsedMemoryBytes > 0);
        Assert.True(server.KeyCount >= 0);
    }

    [RedisGenerationFact]
    public async Task Concurrent_initialization_and_marker_loss_do_not_revive_old_data()
    {
        await using var test = new RedisTest();
        using var concurrent = new RedisConnection(test.Options);
        var secondStore = new RedisCacheStore(concurrent, test.Options);
        var address = test.Keys.OrderDetails(Guid.NewGuid());
        var versions = await Task.WhenAll(Enumerable.Range(0, 24).Select(i =>
            (i % 2 == 0 ? test.Store : secondStore).GetVersionAsync(address, default)));
        var old = versions[0];
        Assert.All(versions, version => Assert.Equal(old.DataKey, version.DataKey));
        Assert.All(old.Tokens, token => Assert.True(Guid.TryParseExact(token, "N", out _)));
        test.Track(old);
        Assert.Null(await test.Store.ReadAsync(old, default));
        Assert.True(await test.WriteAsync(old, "42", DataTtl, default));
        Assert.Equal("42", await secondStore.ReadAsync(old, default));

        var db = await test.DatabaseAsync();
        Assert.Null(await db.KeyTimeToLiveAsync(address.Generations[0].Key));
        var markerTtl = await db.KeyTimeToLiveAsync(address.Generations[1].Key);
        Assert.InRange(markerTtl!.Value, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(5));

        // Удаление моделирует потерю маркера при вытеснении allkeys-lru.
        Assert.True(await db.KeyDeleteAsync(address.Generations[1].Key));
        Assert.Null(await test.Store.ReadAsync(old, default));
        Assert.False(await test.WriteAsync(old, "43", DataTtl, default));
        var recreated = await test.VersionAsync(address);
        Assert.Equal(old.Tokens[0], recreated.Tokens[0]);
        Assert.NotEqual(old.Tokens[1], recreated.Tokens[1]);
        Assert.Null(await test.Store.ReadAsync(recreated, default));
        Assert.Equal("42", (string?)await db.StringGetAsync(old.DataKey));
    }

    [RedisGenerationFact]
    public async Task Individual_and_bulk_invalidation_rotate_exactly_the_expected_generations()
    {
        await using var test = new RedisTest();
        var firstId = Guid.NewGuid();
        var first = await test.VersionAsync(test.Keys.OrderDetails(firstId));
        var other = await test.VersionAsync(test.Keys.OrderDetails(Guid.NewGuid()));
        var list = await test.VersionAsync(test.Keys.OrdersList(1, 10, null)!);
        var filtered = await test.VersionAsync(test.Keys.OrdersList(1, 10, OrderStatus.Completed)!);
        var dashboard = await test.VersionAsync(test.Keys.Dashboard);
        foreach (var version in new[] { first, other, list, filtered, dashboard })
            Assert.True(await test.WriteAsync(version, "42", DataTtl, default));

        await test.InvalidateAsync(firstId);
        foreach (var version in new[] { first, list, filtered, dashboard })
            Assert.Null(await test.Store.ReadAsync(version, default));
        Assert.Equal("42", await test.Store.ReadAsync(other, default));
        var updated = await test.VersionAsync(first.Address);
        Assert.Equal(first.Tokens[0], updated.Tokens[0]);
        Assert.NotEqual(first.Tokens[1], updated.Tokens[1]);
        await test.InvalidateAsync(firstId);
        var repeated = await test.VersionAsync(first.Address);
        Assert.NotEqual(updated.Tokens[1], repeated.Tokens[1]);
        Assert.False(await test.WriteAsync(updated, "43", DataTtl, default));
        Assert.Equal("42", await test.Store.ReadAsync(other, default));

        await test.InvalidateAsync(null);
        Assert.Null(await test.Store.ReadAsync(other, default));
        Assert.False(await test.WriteAsync(repeated, "43", DataTtl, default));
        var afterBulk = await test.VersionAsync(other.Address);
        Assert.NotEqual(other.Tokens[0], afterBulk.Tokens[0]);
        Assert.Equal(other.Tokens[1], afterBulk.Tokens[1]);
        Assert.Null(await test.Store.ReadAsync(afterBulk, default));
    }

    [RedisGenerationFact]
    public async Task Demo_modes_keep_real_postgresql_available_and_do_not_interrupt_invalidation()
    {
        await using var test = new RedisTest();
        var address = test.Keys.Dashboard;
        var before = await test.VersionAsync(address);
        using var factory = new DemoApiFactory(test.Options.Value).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>()));
        using var client = factory.CreateClient();

        async Task ReadDashboardAsync()
        {
            var dashboard = await client.GetFromJsonAsync<JsonElement>("/api/dashboard");
            Assert.True(dashboard.GetProperty("total").GetInt32() >= 0);
        }

        async Task SetModeAsync(string mode)
        {
            using var response = await client.PutAsJsonAsync("/api/redis/mode", new { mode });
            response.EnsureSuccessStatusCode();
        }

        async Task AssertStatsAsync(string mode, string breaker, long hits, long bypasses, long errors, long loads)
        {
            var stats = await client.GetFromJsonAsync<JsonElement>("/api/redis/stats");
            Assert.Equal(mode, stats.GetProperty("mode").GetString());
            Assert.True(stats.GetProperty("available").GetBoolean());
            Assert.Equal(breaker, stats.GetProperty("circuitBreaker").GetString());
            var total = stats.GetProperty("metrics").GetProperty("dashboard");
            Assert.Equal(hits, total.GetProperty("hits").GetInt64());
            Assert.Equal(bypasses, total.GetProperty("bypasses").GetInt64());
            Assert.Equal(errors, total.GetProperty("errors").GetInt64());
            Assert.Equal(loads, total.GetProperty("postgreSqlLoads").GetInt64());
        }

        var ready = await client.GetFromJsonAsync<JsonElement>("/api/redis/stats");
        Assert.True(ready.GetProperty("available").GetBoolean());
        Assert.True(ready.GetProperty("canChangeMode").GetBoolean());
        await ReadDashboardAsync();
        await ReadDashboardAsync();
        await AssertStatsAsync("enabled", "closed", 1, 0, 0, 1);
        Assert.NotNull(await test.Store.ReadAsync(before, default));

        await SetModeAsync("disabled");
        await ReadDashboardAsync();
        await AssertStatsAsync("disabled", "disabled", 1, 1, 0, 2);

        await SetModeAsync("simulatedFailure");
        for (var i = 0; i < 4; i++) await ReadDashboardAsync();
        await AssertStatsAsync("simulatedFailure", "open", 1, 2, 3, 6);
        await test.InvalidateAsync(null);
        Assert.Null(await test.Store.ReadAsync(before, default));
        var current = await test.VersionAsync(address);
        Assert.NotEqual(before.DataKey, current.DataKey);

        await SetModeAsync("enabled");
        await ReadDashboardAsync();
        await ReadDashboardAsync();
        await AssertStatsAsync("enabled", "closed", 2, 2, 3, 7);
        Assert.NotNull(await test.Store.ReadAsync(current, default));
    }

    [RedisGenerationFact]
    public async Task Lua_rejects_late_fill_and_leaves_existing_value_to_expire()
    {
        await using var test = new RedisTest();
        var address = test.Keys.Dashboard;
        var prior = await test.VersionAsync(address);
        var metrics = new OrderCacheMetrics();
        var cache = new RedisOrderCache(test.Store, test.Options, metrics, TimeProvider.System);
        var loadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = cache.GetOrCreateAsync(OrderCacheQuery.Dashboard, address, DataTtl, _ =>
        {
            loadStarted.SetResult();
            return response.Task.WaitAsync(timeout.Token);
        }, timeout.Token);

        await loadStarted.Task.WaitAsync(timeout.Token);
        await test.InvalidateAsync(null);
        response.SetResult(42);
        Assert.Equal(42, await pending);
        var snapshot = metrics.Snapshot(OrderCacheQuery.Dashboard);
        Assert.Equal((1L, 1L, 0L), (snapshot.Loads, snapshot.StaleWriteRejected, snapshot.Errors));
        var db = await test.DatabaseAsync();
        Assert.False(await db.KeyExistsAsync(prior.DataKey));

        var current = await test.VersionAsync(address);
        Assert.True(await test.WriteAsync(current, "43", TimeSpan.FromSeconds(2), default));
        var beforeRead = await db.KeyTimeToLiveAsync(current.DataKey);
        Assert.InRange(beforeRead!.Value, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(2));
        Assert.Equal("43", await test.Store.ReadAsync(current, default));
        Assert.True(await db.KeyTimeToLiveAsync(current.DataKey) <= beforeRead);
        await test.InvalidateAsync(null);
        Assert.True(await db.KeyExistsAsync(current.DataKey));
        Assert.Null(await test.Store.ReadAsync(current, default));
        await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token);
        Assert.False(await db.KeyExistsAsync(current.DataKey));
    }

    private sealed class DemoApiFactory(RedisCacheOptions redis) : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Database"] = Environment.GetEnvironmentVariable("TEST_DATABASE")
                        ?? throw new InvalidOperationException("Задайте TEST_DATABASE для изолированной базы PostgreSQL."),
                    ["RabbitMq:Username"] = "unused", ["RabbitMq:Password"] = "unused",
                    ["Redis:EnableDemoModeChanges"] = "true", ["Redis:Enabled"] = "true", ["Redis:ConnectionString"] = redis.ConnectionString,
                    ["Redis:KeyPrefix"] = redis.KeyPrefix, ["Redis:DashboardTtlSeconds"] = "60",
                    // The first PostgreSQL query compiles the EF model in this test host.
                    ["Redis:LockTtlMs"] = "15000",
                    ["Redis:OperationTimeoutMs"] = "2000", ["Redis:BypassSeconds"] = "60"
                }));
            return base.CreateHost(builder);
        }
    }

    private sealed class RedisTest : IAsyncDisposable
    {
        private readonly RedisConnection connection;
        private readonly HashSet<RedisKey> keysToClean = [];
        internal IOptions<RedisCacheOptions> Options { get; }
        internal RedisCacheKeys Keys { get; }
        internal RedisCacheStore Store { get; }

        internal RedisTest()
        {
            Options = Microsoft.Extensions.Options.Options.Create(new RedisCacheOptions
            {
                Enabled = true,
                KeyPrefix = $"orderflow:test:{Guid.NewGuid():N}",
                ConnectionString = Environment.GetEnvironmentVariable("TEST_REDIS_CONNECTION")
                    ?? throw new InvalidOperationException("Задайте TEST_REDIS_CONNECTION для изолированного Redis."),
                OperationTimeoutMs = 2000
            });
            connection = new RedisConnection(Options);
            Keys = new RedisCacheKeys(Options);
            Store = new RedisCacheStore(connection, Options);
        }

        internal async Task<IDatabase> DatabaseAsync() =>
            (await connection.GetConnectionAsync(default) ?? throw new InvalidOperationException("Тестовый Redis недоступен."))
            .GetDatabase();

        internal async Task<RedisCacheVersion> VersionAsync(RedisCacheAddress address)
        {
            var version = await Store.GetVersionAsync(address, default);
            Track(version);
            return version;
        }

        internal async Task<bool> WriteAsync(RedisCacheVersion version, string json, TimeSpan ttl, CancellationToken ct)
        {
            var owner = Guid.NewGuid().ToString("N");
            Assert.True(await Store.AcquireLockAsync(version, owner, TimeSpan.FromSeconds(5), ct));
            try { return await Store.WriteAsync(version, owner, json, ttl, ct) == CacheWriteResult.Written; }
            finally { await Store.ReleaseLockAsync(version, owner, ct); }
        }

        internal void Track(RedisCacheVersion version)
        {
            keysToClean.Add(version.DataKey);
            keysToClean.Add(version.LockKey);
            keysToClean.UnionWith(version.Address.Generations.Select(key => (RedisKey)key.Key));
        }

        internal Task InvalidateAsync(Guid? id)
        {
            keysToClean.UnionWith(Keys.ForInvalidation(id).Select(key => (RedisKey)key.Key));
            return new OrderCacheInvalidator(Store, Keys, Options).InvalidateAsync(new(id), default);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (keysToClean.Count > 0) await (await DatabaseAsync()).KeyDeleteAsync(keysToClean.ToArray());
            }
            finally { connection.Dispose(); }
        }
    }
}
