using Microsoft.Extensions.Options;
using OrderFlow.Infrastructure.Caching;

namespace OrderFlow.Api;

internal static class RedisStatsEndpoint
{
    internal static async Task<IResult> GetAsync(IOptions<RedisCacheOptions> options, RedisDiagnostics diagnostics,
        RedisOrderCache cache, OrderCacheMetrics metrics, CancellationToken cancellationToken)
    {
        var redis = await diagnostics.ReadAsync(cancellationToken);
        var settings = options.Value;
        var dashboard = metrics.Snapshot(OrderCacheQuery.Dashboard);
        var ordersList = metrics.Snapshot(OrderCacheQuery.OrdersList);
        var orderDetails = metrics.Snapshot(OrderCacheQuery.OrderDetails);
        var total = OrderCacheSnapshot.Combine([dashboard, ordersList, orderDetails]);
        return Results.Ok(new
        {
            enabled = settings.Enabled,
            redis.Available,
            circuitBreaker = cache.CircuitBreakerState,
            metricsScope = "api-process",
            cacheInvalidations = (long?)null,
            cacheInvalidationsScope = "worker-process-unavailable",
            startedAt = total.StartedAt,
            generatedAt = DateTimeOffset.UtcNow,
            ttl = new { settings.DashboardTtlSeconds, settings.OrdersListTtlSeconds, settings.OrderDetailsTtlSeconds, settings.TtlJitterPercent },
            @lock = new { ttlMs = settings.LockTtlMs, waitMs = settings.LockWaitMs, pollMs = settings.LockPollMs },
            metrics = new { total = MetricFields(total), dashboard = MetricFields(dashboard), ordersList = MetricFields(ordersList), orderDetails = MetricFields(orderDetails) },
            redis.Server
        });
    }

    private static object MetricFields(OrderCacheSnapshot value) => new
    {
        value.Hits, value.Misses, value.HitRatio, value.Bypasses, value.Errors, value.Writes, value.WriteErrors,
        postgreSqlLoads = value.Loads, value.StaleWriteRejected, value.LockAcquired, value.LockContention,
        value.LockWaitTimeout, value.LockWriteRejected, value.AverageRedisReadMs, value.AveragePostgreSqlLoadMs
    };
}
