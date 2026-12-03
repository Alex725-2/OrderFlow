using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using static OrderFlow.Infrastructure.Caching.OrderCacheMetrics;

namespace OrderFlow.Infrastructure.Caching;

public enum RedisDemoMode { Enabled, Disabled, SimulatedFailure }

public sealed class RedisOrderCache
{
    private static readonly JsonSerializerOptions jsonOptions = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers = { type =>
            {
                // Неполный JSON не должен превращаться в заказ со значениями по умолчанию.
                foreach (var property in type.Properties)
                    if (property.Set is not null) property.IsRequired = true;
            } }
        }
    };

    private readonly IRedisCacheStore store;
    private readonly RedisCacheOptions settings;
    private readonly OrderCacheMetrics metrics;
    private readonly TimeProvider clock;
    private readonly object gate = new();
    private int failures;
    private long epoch;
    private long? openedAt;
    private RedisDemoMode mode;

    internal RedisOrderCache(IRedisCacheStore store, IOptions<RedisCacheOptions> options,
        OrderCacheMetrics metrics, TimeProvider clock)
    {
        this.store = store;
        settings = options.Value;
        mode = settings.Enabled ? RedisDemoMode.Enabled : RedisDemoMode.Disabled;
        this.metrics = metrics;
        this.clock = clock;
    }

    public async Task<T> GetOrCreateAsync<T>(OrderCacheQuery query, RedisCacheAddress? address, TimeSpan ttl,
        Func<CancellationToken, Task<T>> load, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (address is null || !TryEnter(out var attemptEpoch, out var attemptMode))
        {
            metrics.Record(query, CacheEvent.Bypass);
            return await LoadAsync(query, load, cancellationToken);
        }

        var redisSucceeded = false;
        var miss = false;
        string? leaseOwner = null;
        RedisCacheVersion? version = null;
        try
        {
            try
            {
                var cached = await ReadAsync(query, address, attemptMode, cancellationToken);
                version = cached.Version;
                var json = cached.Json;
                if (json is null)
                {
                    miss = true;
                    var owner = Guid.NewGuid().ToString("N");
                    if (await store.AcquireLockAsync(version, owner, TimeSpan.FromMilliseconds(settings.LockTtlMs), cancellationToken))
                    {
                        leaseOwner = owner;
                        metrics.Record(query, CacheEvent.LockAcquired);
                        // Между первым промахом и захватом блокировки другой запрос мог заполнить кэш.
                        json = await ReadVersionAsync(query, version, cancellationToken);
                    }
                    else
                    {
                        metrics.Record(query, CacheEvent.LockContention);
                        json = await WaitForValueAsync(query, version, cancellationToken);
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (json is not null)
                {
                    var value = JsonSerializer.Deserialize<T>(json, jsonOptions);
                    if (value is null) throw new JsonException();
                    metrics.Record(query, CacheEvent.Hit);
                    redisSucceeded = true;
                    return value;
                }
                redisSucceeded = true;
            }
            catch (Exception error) when (IsCacheFailure(error))
            {
                cancellationToken.ThrowIfCancellationRequested();
                metrics.Record(query, CacheEvent.Error);
                Complete(attemptEpoch, failed: true);
            }

            if (miss) metrics.Record(query, CacheEvent.Miss);
            var result = await LoadAsync(query, load, cancellationToken);
            if (result is null || !redisSucceeded || version is null || leaseOwner is null) return result;

            redisSucceeded = false;
            try
            {
                var json = JsonSerializer.Serialize(result, jsonOptions);
                var expiry = RedisCacheTtl.WithJitter(ttl, settings.TtlJitterPercent, Random.Shared.NextDouble());
                // Сохраняем только с версией, полученной до чтения PostgreSQL.
                var written = await store.WriteAsync(version, leaseOwner, json, expiry, cancellationToken);
                redisSucceeded = true;
                metrics.Record(query, written switch
                {
                    CacheWriteResult.Written => CacheEvent.Write,
                    CacheWriteResult.StaleGeneration => CacheEvent.StaleWriteRejected,
                    _ => CacheEvent.LockWriteRejected
                });
            }
            catch (Exception error) when (IsCacheFailure(error))
            {
                cancellationToken.ThrowIfCancellationRequested();
                metrics.Record(query, CacheEvent.WriteError);
                Complete(attemptEpoch, failed: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            if (leaseOwner is not null && version is not null)
            {
                try
                {
                    // При отмене запроса всё равно пытаемся снять свою блокировку в пределах таймаута Redis.
                    await store.ReleaseLockAsync(version, leaseOwner, CancellationToken.None);
                }
                catch (Exception error) when (IsCacheFailure(error))
                {
                    metrics.Record(query, CacheEvent.Error);
                    if (redisSucceeded) Complete(attemptEpoch, failed: true);
                    redisSucceeded = false;
                }
            }
            if (redisSucceeded) Complete(attemptEpoch, failed: false);
        }
    }

    private async Task<string?> WaitForValueAsync(OrderCacheQuery query, RedisCacheVersion version, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(settings.LockWaitMs);
        try
        {
            while (true)
            {
                await Task.Delay(settings.LockPollMs, budget.Token);
                var json = await ReadVersionAsync(query, version, budget.Token);
                budget.Token.ThrowIfCancellationRequested();
                if (json is not null) return json;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            metrics.Record(query, CacheEvent.LockWaitTimeout);
            metrics.Record(query, CacheEvent.Bypass);
            return null;
        }
    }

    private async Task<string?> ReadVersionAsync(OrderCacheQuery query, RedisCacheVersion version, CancellationToken cancellationToken)
    {
        var start = Stopwatch.GetTimestamp();
        try { return await store.ReadAsync(version, cancellationToken); }
        finally { metrics.RecordRead(query, Stopwatch.GetElapsedTime(start)); }
    }

    private async Task<(RedisCacheVersion Version, string? Json)> ReadAsync(
        OrderCacheQuery query, RedisCacheAddress address, RedisDemoMode attemptMode, CancellationToken cancellationToken)
    {
        var start = Stopwatch.GetTimestamp();
        try
        {
            if (attemptMode == RedisDemoMode.SimulatedFailure)
                throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Демонстрационная имитация сбоя Redis.");
            var version = await store.GetVersionAsync(address, cancellationToken);
            return (version, await store.ReadAsync(version, cancellationToken));
        }
        finally { metrics.RecordRead(query, Stopwatch.GetElapsedTime(start)); }
    }

    private async Task<T> LoadAsync<T>(OrderCacheQuery query, Func<CancellationToken, Task<T>> load, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = Stopwatch.GetTimestamp();
        try
        {
            var result = await load(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        finally { metrics.RecordLoad(query, Stopwatch.GetElapsedTime(start)); }
    }

    private bool TryEnter(out long attemptEpoch, out RedisDemoMode attemptMode)
    {
        lock (gate)
        {
            attemptEpoch = epoch;
            attemptMode = mode;
            if (mode == RedisDemoMode.Disabled) return false;
            if (openedAt is not long start) return true;
            if (clock.GetElapsedTime(start) < TimeSpan.FromSeconds(settings.BypassSeconds)) return false;
            openedAt = null;
            failures = 0;
            return true;
        }
    }

    public RedisDemoMode Mode
    {
        get { lock (gate) return mode; }
    }

    public bool TrySetMode(RedisDemoMode next)
    {
        if (!Enum.IsDefined(next) || (next == RedisDemoMode.Enabled && !settings.Enabled)) return false;
        lock (gate)
        {
            if (mode == next) return true;
            mode = next;
            // Запрос продолжает работу в принятом режиме, но не меняет выключатель нового режима.
            epoch++;
            openedAt = null;
            failures = 0;
            return true;
        }
    }

    public string CircuitBreakerState => GetDemoStatus().CircuitBreaker;

    public (RedisDemoMode Mode, string CircuitBreaker) GetDemoStatus()
    {
        lock (gate)
        {
            if (mode == RedisDemoMode.Disabled) return (mode, "disabled");
            return (mode, openedAt is long start && clock.GetElapsedTime(start) < TimeSpan.FromSeconds(settings.BypassSeconds)
                ? "open" : "closed");
        }
    }

    private void Complete(long attemptEpoch, bool failed)
    {
        lock (gate)
        {
            // Завершения старых запросов не сбрасывают состояние после открытия обхода.
            if (attemptEpoch != epoch) return;
            failures = failed ? failures + 1 : 0;
            if (failures < settings.FailureThreshold) return;
            openedAt = clock.GetTimestamp();
            epoch++;
        }
    }

    private static bool IsCacheFailure(Exception error) =>
        error is RedisException or TimeoutException or ObjectDisposedException or JsonException or NotSupportedException;
}
