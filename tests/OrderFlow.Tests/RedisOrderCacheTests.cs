using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using OrderFlow.Infrastructure;
using OrderFlow.Infrastructure.Caching;
using StackExchange.Redis;
using Xunit;
using Order = OrderFlow.Infrastructure.Order;

namespace OrderFlow.Tests;

public sealed class RedisOrderCacheTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(10);
    private static readonly RedisCacheAddress Address = new RedisCacheKeys(Options.Create(new RedisCacheOptions())).Dashboard;
    private const OrderCacheQuery Query = OrderCacheQuery.Dashboard;

    [Fact]
    public void Keys_use_existing_pagination_normalization_and_limit_eligibility()
    {
        var keys = new RedisCacheKeys(Options.Create(new RedisCacheOptions { KeyPrefix = "demo:v2" }));
        Assert.Equal("demo:v2:data:dashboard", keys.Dashboard.DataPrefix);
        Assert.Equal((1, 20), RedisCacheKeys.NormalizeOrdersList(null, null));
        Assert.Equal((1, 10), RedisCacheKeys.NormalizeOrdersList(-5, 10));
        Assert.Equal((10001, 50), RedisCacheKeys.NormalizeOrdersList(10001, 99));
        Assert.Equal("demo:v2:data:orders:status:all:page:1:size:10", keys.OrdersList(1, 10, null)!.DataPrefix);
        Assert.Equal("demo:v2:data:orders:status:Completed:page:1:size:10", keys.OrdersList(1, 10, OrderStatus.Completed)!.DataPrefix);
        Assert.Equal(keys.OrdersList(1, 10, OrderStatus.Failed)!.Generations.Single(),
            keys.OrdersList(1, 10, OrderStatus.Completed)!.Generations.Single());
        Assert.Null(keys.OrdersList(2, 10, null));
        Assert.Null(keys.OrdersList(1, 20, null));
        Assert.Null(keys.OrdersList(1, 10, (OrderStatus)99));
        var id = Guid.Parse("AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA");
        Assert.Equal("demo:v2:data:order:aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", keys.OrderDetails(id).DataPrefix);
        Assert.Equal(keys.OrderDetails(id).Generations[0], keys.OrderDetails(Guid.Empty).Generations[0]);
        Assert.NotEqual(keys.OrderDetails(id).Generations[1], keys.OrderDetails(Guid.Empty).Generations[1]);
    }

    [Theory]
    [InlineData(20, 0, 8)]
    [InlineData(20, 0.5, 10)]
    [InlineData(20, 1, 12)]
    [InlineData(0, 0, 10)]
    [InlineData(0, 1, 10)]
    public void Jitter_is_symmetric(int percent, double sample, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), RedisCacheTtl.WithJitter(Ttl, percent, sample));

    [Fact]
    public async Task Miss_fills_with_expiry_and_hit_avoids_loader_and_write()
    {
        var fixture = new Fixture();
        var started = DateTimeOffset.UtcNow;
        var result = await fixture.GetAsync(_ => Task.FromResult(42));
        Assert.Equal(42, result);
        Assert.Equal("42", fixture.Store.Value);
        Assert.InRange(fixture.Store.Expiry, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(12));
        Assert.Equal(42, await fixture.GetAsync<int>(_ => throw new InvalidOperationException()));
        var snapshot = fixture.Metrics.Snapshot(Query);
        Assert.Equal((1L, 1L, 0L, 1L, 1L, 3L), (snapshot.Hits, snapshot.Misses, snapshot.Errors,
            snapshot.Writes, snapshot.Loads, snapshot.RedisReads));
        Assert.Equal(0.5, snapshot.HitRatio);
        Assert.Equal(1, snapshot.LockAcquired);
        Assert.True(snapshot.StartedAt <= started);
        Assert.True(snapshot.RedisReadTime >= TimeSpan.Zero);
        Assert.True(snapshot.LoadTime >= TimeSpan.Zero);
        Assert.Equal(0, fixture.Metrics.Snapshot(OrderCacheQuery.OrderDetails).Loads);
        Assert.Null(fixture.Metrics.Snapshot(OrderCacheQuery.OrderDetails).HitRatio);
    }

    [Fact]
    public async Task Order_round_trip_preserves_http_fields_enum_and_event_order()
    {
        var fixture = new Fixture();
        var order = new Order
        {
            RequestId = Guid.NewGuid(), CustomerName = "Покупатель", Status = OrderStatus.Completed,
            Scenario = DemoScenario.TransientFailure, UnitPrice = 19.25m, Quantity = 2,
            Events = [
                new() { Id = 1, Type = "OrderCreated", Description = "Заказ создан" },
                new() { Id = 2, Type = "OrderCompleted", Description = "Заказ завершён" }
            ]
        };
        var original = await fixture.GetAsync(_ => Task.FromResult(order));
        var cached = await fixture.GetAsync<Order>(_ => throw new InvalidOperationException());
        var http = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        http.Converters.Add(new JsonStringEnumConverter());
        var json = JsonSerializer.Serialize(cached, http);
        Assert.Equal(JsonSerializer.Serialize(original, http), json);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal("Completed", root.GetProperty("status").GetString());
        Assert.Equal("TransientFailure", root.GetProperty("scenario").GetString());
        Assert.Equal(order.RequestId, root.GetProperty("requestId").GetGuid());
        Assert.Equal(38.50m, root.GetProperty("total").GetDecimal());
        Assert.Equal(new long[] { 1, 2 }, root.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("id").GetInt64()));
    }

    [Fact]
    public async Task Missing_order_is_not_cached()
    {
        var fixture = new Fixture();
        Assert.Null(await fixture.GetAsync(_ => Task.FromResult<Order?>(null)));
        Assert.Equal(0, fixture.Store.Writes);
        Assert.Equal(1, fixture.Metrics.Snapshot(Query).Misses);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Disabled_or_ineligible_request_bypasses_redis(bool enabled, bool eligible)
    {
        var fixture = new Fixture(enabled);
        Assert.Equal(42, await fixture.Cache.GetOrCreateAsync(Query, eligible ? Address : null, Ttl, _ => Task.FromResult(42), default));
        Assert.Equal(0, fixture.Store.Reads);
        Assert.Equal(1, fixture.Metrics.Snapshot(Query).Bypasses);
    }

    [Fact]
    public async Task Demo_modes_keep_metrics_and_restore_cache_after_simulated_failure()
    {
        var fixture = new Fixture();
        Assert.Equal(RedisDemoMode.Enabled, fixture.Cache.Mode);
        Assert.Equal(42, await fixture.GetAsync(_ => Task.FromResult(42)));
        Assert.True(fixture.Cache.TrySetMode(RedisDemoMode.Disabled));
        Assert.Equal("disabled", fixture.Cache.CircuitBreakerState);
        Assert.Equal(43, await fixture.GetAsync(_ => Task.FromResult(43)));
        Assert.Equal(0, fixture.Metrics.Snapshot(Query).Errors);
        Assert.Equal(1, fixture.Store.Reads);
        Assert.True(fixture.Cache.TrySetMode(RedisDemoMode.SimulatedFailure));
        for (var i = 0; i < 4; i++)
            Assert.Equal(43, await fixture.GetAsync(_ => Task.FromResult(43)));
        Assert.Equal("open", fixture.Cache.CircuitBreakerState);
        Assert.Equal(1, fixture.Store.Reads);
        Assert.True(fixture.Cache.TrySetMode(RedisDemoMode.SimulatedFailure));
        Assert.Equal("open", fixture.Cache.CircuitBreakerState);

        Assert.True(fixture.Cache.TrySetMode(RedisDemoMode.Enabled));
        Assert.Equal("closed", fixture.Cache.CircuitBreakerState);
        Assert.Equal(42, await fixture.GetAsync<int>(_ => throw new InvalidOperationException()));
        var totals = fixture.Metrics.Snapshot(Query);
        Assert.Equal((1L, 1L, 2L, 3L, 6L), (totals.Hits, totals.Writes, totals.Bypasses, totals.Errors, totals.Loads));
    }

    [Fact]
    public async Task Completion_from_previous_mode_cannot_open_current_breaker()
    {
        var fixture = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Store.WriteError = new TimeoutException();
        var pending = fixture.GetAsync(async _ =>
        {
            entered.SetResult();
            await resume.Task;
            return 42;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await Task.Run(() => fixture.Cache.TrySetMode(RedisDemoMode.SimulatedFailure)));
        for (var i = 0; i < 2; i++)
            Assert.Equal(43, await fixture.GetAsync(_ => Task.FromResult(43)));
        resume.SetResult();
        Assert.Equal(42, await pending);
        Assert.Equal("closed", fixture.Cache.CircuitBreakerState);
        Assert.Equal(43, await fixture.GetAsync(_ => Task.FromResult(43)));
        Assert.Equal("open", fixture.Cache.CircuitBreakerState);
        Assert.Equal(1, fixture.Metrics.Snapshot(Query).WriteErrors);
    }

    [Fact]
    public async Task Unavailable_redis_falls_back_to_loader()
    {
        var fixture = new Fixture();
        fixture.Store.ReadError = new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Test failure");
        Assert.Equal(42, await fixture.GetAsync(_ => Task.FromResult(42)));
        Assert.Equal(1, fixture.Metrics.Snapshot(Query).Errors);
        Assert.Equal(0, fixture.Store.Writes);
    }

    [Fact]
    public async Task Write_failure_returns_loaded_value_and_counts_failure()
    {
        var fixture = new Fixture();
        fixture.Store.WriteError = new TimeoutException();
        Assert.Equal(42, await fixture.GetAsync(_ => Task.FromResult(42)));
        var snapshot = fixture.Metrics.Snapshot(Query);
        Assert.Equal((1L, 1L, 1L, 1L, 0L), (snapshot.Misses, snapshot.Loads, snapshot.Errors, snapshot.WriteErrors, snapshot.Writes));
    }

    [Fact]
    public async Task Invalidation_during_each_source_load_rejects_writes_without_opening_breaker()
    {
        var fixture = new Fixture();
        for (var i = 0; i < 4; i++)
        {
            var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var result = fixture.GetAsync(_ => pending.Task);
            fixture.Store.Token = Guid.NewGuid().ToString("N");
            pending.SetResult(42);
            Assert.Equal(42, await result);
        }

        Assert.Equal(43, await fixture.GetAsync(_ => Task.FromResult(43)));
        Assert.Equal(43, await fixture.GetAsync<int>(_ => throw new InvalidOperationException()));
        var snapshot = fixture.Metrics.Snapshot(Query);
        Assert.Equal((4L, 0L, 0L, 0L, 5L), (snapshot.StaleWriteRejected, snapshot.Errors,
            snapshot.WriteErrors, snapshot.Bypasses, snapshot.Loads));
    }

    [Fact]
    public async Task Invalidation_between_snapshot_and_read_rejects_old_hit()
    {
        var fixture = new Fixture();
        fixture.Store.Value = "42";
        fixture.Store.OnRead = () => fixture.Store.Token = Guid.NewGuid().ToString("N");

        Assert.Equal(43, await fixture.GetAsync(_ => Task.FromResult(43)));
        var snapshot = fixture.Metrics.Snapshot(Query);
        Assert.Equal((0L, 1L, 1L, 1L), (snapshot.Hits, snapshot.Misses, snapshot.Loads, snapshot.StaleWriteRejected));
    }

    [Fact]
    public async Task Owner_rechecks_cache_before_loading()
    {
        var fixture = new Fixture();
        fixture.Store.OnAcquire = () => fixture.Store.Value = "42";

        Assert.Equal(42, await fixture.GetAsync<int>(_ => throw new InvalidOperationException()));
        Assert.Null(fixture.Store.Owner);
        Assert.Equal(1, fixture.Store.Releases);
        var snapshot = fixture.Metrics.Snapshot(Query);
        Assert.Equal((1L, 0L, 0L, 1L), (snapshot.Hits, snapshot.Misses, snapshot.Loads, snapshot.LockAcquired));
    }

    [Fact]
    public async Task Contending_request_uses_value_filled_by_owner()
    {
        var fixture = new Fixture(waitMs: 2000);
        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = fixture.GetAsync(_ => pending.Task);
        var follower = fixture.GetAsync<int>(_ => throw new InvalidOperationException());
        pending.SetResult(42);

        Assert.Equal(42, await owner);
        Assert.Equal(42, await follower);
        var snapshot = fixture.Metrics.Snapshot(Query);
        Assert.Equal((1L, 1L, 1L, 1L, 0L), (snapshot.Hits, snapshot.Misses, snapshot.Loads,
            snapshot.LockContention, snapshot.LockWaitTimeout));
    }

    [Fact]
    public async Task Contention_timeout_loads_once_and_never_writes_or_releases_foreign_lock()
    {
        var fixture = new Fixture(waitMs: 50);
        fixture.Store.Owner = "other";

        Assert.Equal(42, await fixture.GetAsync(_ => Task.FromResult(42)).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("other", fixture.Store.Owner);
        Assert.Equal(0, fixture.Store.Releases);
        var snapshot = fixture.Metrics.Snapshot(Query);
        Assert.Equal((1L, 1L, 1L, 1L, 0L, 0L), (snapshot.LockContention, snapshot.LockWaitTimeout, snapshot.Bypasses,
            snapshot.Loads, snapshot.Writes, snapshot.Errors));
    }

    [Fact]
    public async Task Expired_owner_cannot_write_or_release_replacement_lock()
    {
        var fixture = new Fixture();
        Assert.Equal(42, await fixture.GetAsync(_ =>
        {
            fixture.Store.Owner = "replacement";
            return Task.FromResult(42);
        }));

        Assert.Equal("replacement", fixture.Store.Owner);
        Assert.Null(fixture.Store.Value);
        var snapshot = fixture.Metrics.Snapshot(Query);
        Assert.Equal((1L, 0L, 0L), (snapshot.LockWriteRejected, snapshot.StaleWriteRejected, snapshot.Errors));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancellation_releases_only_confirmed_ownership(bool ownsLock)
    {
        var fixture = new Fixture(waitMs: 2000);
        using var cancellation = new CancellationTokenSource();
        if (!ownsLock) fixture.Store.Owner = "other";
        var request = fixture.GetAsync<int>(async token =>
        {
            Assert.True(ownsLock);
            await Task.Delay(Timeout.Infinite, token);
            return 42;
        }, cancellation.Token);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        Assert.Equal(ownsLock ? null : "other", fixture.Store.Owner);
        Assert.Equal(ownsLock ? 1 : 0, fixture.Store.Releases);
        Assert.Equal(0, fixture.Metrics.Snapshot(Query).LockWaitTimeout);
    }

    [Fact]
    public async Task Unavailable_lock_store_falls_back_to_postgre_sql()
    {
        var fixture = new Fixture();
        fixture.Store.AcquireError = new TimeoutException();

        Assert.Equal(42, await fixture.GetAsync(_ => Task.FromResult(42)));
        var snapshot = fixture.Metrics.Snapshot(Query);
        Assert.Equal((1L, 1L, 0L), (snapshot.Loads, snapshot.Errors, snapshot.Writes));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("null")]
    public async Task Corrupt_payload_loads_from_source_and_is_counted_as_error(string json)
    {
        var fixture = new Fixture();
        fixture.Store.Value = json;
        var order = new Order();
        Assert.Same(order, await fixture.GetAsync(_ => Task.FromResult(order)));
        var snapshot = fixture.Metrics.Snapshot(Query);
        Assert.Equal((1L, 0L, 0L, 1L), (snapshot.Errors, snapshot.Hits, snapshot.Misses, snapshot.Loads));
    }

    [Fact]
    public async Task Cancellation_during_read_reaches_caller_without_loading()
    {
        var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        fixture.Store.OnRead = cancellation.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.GetAsync<int>(_ => throw new InvalidOperationException(), cancellation.Token));
        var snapshot = fixture.Metrics.Snapshot(Query);
        Assert.Equal((0L, 0L, 0L), (snapshot.Errors, snapshot.Loads, snapshot.Writes));
    }

    [Fact]
    public async Task Source_exception_propagates_even_if_it_matches_a_cache_error_type()
    {
        var fixture = new Fixture();
        var failure = new TimeoutException();
        var thrown = await Assert.ThrowsAsync<TimeoutException>(() => fixture.GetAsync<int>(_ => throw failure));
        Assert.Same(failure, thrown);
        var snapshot = fixture.Metrics.Snapshot(Query);
        Assert.Equal((1L, 0L, 0L), (snapshot.Loads, snapshot.Errors, snapshot.Writes));
    }

    [Fact]
    public async Task Repeated_write_errors_open_bypass_and_expiry_allows_recovery()
    {
        var fixture = new Fixture();
        fixture.Store.WriteError = new TimeoutException();
        for (var i = 0; i < 3; i++)
            await fixture.GetAsync(_ => Task.FromResult(42));
        Assert.Equal("open", fixture.Cache.CircuitBreakerState);

        fixture.Store.WriteError = null;
        fixture.Clock.Advance(9);
        Assert.Equal(42, await fixture.GetAsync(_ => Task.FromResult(42)));
        Assert.Equal(3, fixture.Store.Reads);
        fixture.Clock.Advance(1);
        Assert.Equal("closed", fixture.Cache.CircuitBreakerState);
        Assert.Equal(42, await fixture.GetAsync(_ => Task.FromResult(42)));
        Assert.Equal(42, await fixture.GetAsync<int>(_ => throw new InvalidOperationException()));
        var snapshot = fixture.Metrics.Snapshot(Query);
        Assert.Equal((1L, 4L, 1L, 3L, 1L, 5L), (snapshot.Hits, snapshot.Misses, snapshot.Bypasses,
            snapshot.Errors, snapshot.Writes, snapshot.Loads));
    }

    [Fact]
    public async Task Failed_reads_open_bypass_even_while_source_loads_are_pending()
    {
        var fixture = new Fixture();
        fixture.Store.ReadError = new TimeoutException();
        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = Enumerable.Range(0, 3).Select(_ => fixture.GetAsync(_ => pending.Task)).ToArray();

        Assert.Equal(42, await fixture.GetAsync(_ => Task.FromResult(42)));
        Assert.Equal(3, fixture.Store.Reads);
        Assert.Equal(1, fixture.Metrics.Snapshot(Query).Bypasses);
        pending.SetResult(42);
        Assert.All(await Task.WhenAll(loads), result => Assert.Equal(42, result));
        Assert.Equal(4, fixture.Metrics.Snapshot(Query).Loads);
    }

    private sealed class Fixture
    {
        internal FakeStore Store { get; } = new();
        internal TestClock Clock { get; } = new();
        internal OrderCacheMetrics Metrics { get; } = new();
        internal RedisOrderCache Cache { get; }

        internal Fixture(bool enabled = true, int waitMs = 200) =>
            Cache = new(Store, Options.Create(new RedisCacheOptions { Enabled = enabled, LockWaitMs = waitMs }), Metrics, Clock);

        internal Task<T> GetAsync<T>(Func<CancellationToken, Task<T>> load, CancellationToken ct = default) =>
            Cache.GetOrCreateAsync(Query, Address, Ttl, load, ct);
    }

    private sealed class TestClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        internal void Advance(int seconds) => ticks += TimeSpan.FromSeconds(seconds).Ticks;
    }

    private sealed class FakeStore : IRedisCacheStore
    {
        public Task RotateAsync(IReadOnlyList<RedisGenerationKey> keys, CancellationToken cancellationToken) =>
            throw new InvalidOperationException();
        internal string Token = Guid.NewGuid().ToString("N");
        internal string? Value;
        internal Exception? ReadError, WriteError, AcquireError;
        internal Action? OnRead, OnAcquire;
        internal int Reads, Writes;
        internal TimeSpan Expiry;
        internal string? Owner;
        internal int Releases;
        public Task<RedisCacheVersion> GetVersionAsync(RedisCacheAddress address, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(new RedisCacheVersion(address, [Token]));
        }

        public Task<string?> ReadAsync(RedisCacheVersion version, CancellationToken cancellationToken)
        {
            OnRead?.Invoke();
            return ReadError is null
                ? Task.FromResult(version.Tokens[0] == Token ? Value : null)
                : Task.FromException<string?>(ReadError);
        }

        public Task<CacheWriteResult> WriteAsync(RedisCacheVersion version, string owner, string json, TimeSpan ttl, CancellationToken cancellationToken)
        {
            Writes++;
            if (WriteError is not null) return Task.FromException<CacheWriteResult>(WriteError);
            if (version.Tokens[0] != Token) return Task.FromResult(CacheWriteResult.StaleGeneration);
            if (owner != Owner) return Task.FromResult(CacheWriteResult.LockLost);
            Value = json;
            Expiry = ttl;
            return Task.FromResult(CacheWriteResult.Written);
        }

        public Task<bool> AcquireLockAsync(RedisCacheVersion version, string owner, TimeSpan ttl, CancellationToken cancellationToken)
        {
            if (AcquireError is not null) return Task.FromException<bool>(AcquireError);
            if (Interlocked.CompareExchange(ref Owner, owner, null) is not null) return Task.FromResult(false);
            OnAcquire?.Invoke();
            return Task.FromResult(true);
        }

        public Task<bool> ReleaseLockAsync(RedisCacheVersion version, string owner, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Releases);
            return Task.FromResult(ReferenceEquals(Interlocked.CompareExchange(ref Owner, null, owner), owner));
        }
    }
}
