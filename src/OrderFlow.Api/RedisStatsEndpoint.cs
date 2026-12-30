using Microsoft.Extensions.Options;
using OrderFlow.Infrastructure.Caching;

namespace OrderFlow.Api;

internal static class RedisStatsEndpoint
{
    internal static bool CanChangeMode(IHostEnvironment environment, IConfiguration config) =>
        environment.IsDevelopment() && config.GetValue("Redis:EnableDemoModeChanges", false);

    internal sealed record ModeRequest(string? Mode);

    internal static IResult GetMode(RedisOrderCache cache) => Results.Ok(new { mode = ModeName(cache.Mode) });

    internal static IResult SetMode(ModeRequest request, RedisOrderCache cache)
    {
        RedisDemoMode? mode = request.Mode switch
        {
            "enabled" => RedisDemoMode.Enabled,
            "disabled" => RedisDemoMode.Disabled,
            "simulatedFailure" => RedisDemoMode.SimulatedFailure,
            _ => null
        };
        if (mode is null)
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["mode"] = ["Допустимые режимы Redis: enabled, disabled, simulatedFailure."]
            }, title: "Некорректный режим Redis.");
        if (!cache.TrySetMode(mode.Value))
            return Results.Conflict(new { detail = "Штатное кэширование Redis выключено в конфигурации API." });
        return Results.Ok(new { mode = ModeName(mode.Value) });
    }

    private static string ModeName(RedisDemoMode mode) => mode switch
    {
        RedisDemoMode.Enabled => "enabled",
        RedisDemoMode.Disabled => "disabled",
        RedisDemoMode.SimulatedFailure => "simulatedFailure",
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    internal static async Task<IResult> GetAsync(IOptions<RedisCacheOptions> options, RedisDiagnostics diagnostics,
        RedisOrderCache cache, OrderCacheMetrics metrics, IHostEnvironment environment, IConfiguration config,
        CancellationToken cancellationToken)
    {
        var redis = await diagnostics.ReadAsync(cancellationToken);
        var settings = options.Value;
        var dashboard = metrics.Snapshot(OrderCacheQuery.Dashboard);
        var ordersList = metrics.Snapshot(OrderCacheQuery.OrdersList);
        var orderDetails = metrics.Snapshot(OrderCacheQuery.OrderDetails);
        var total = OrderCacheSnapshot.Combine([dashboard, ordersList, orderDetails]);
        var (mode, circuitBreaker) = cache.GetDemoStatus();
        return Results.Ok(new
        {
            enabled = settings.Enabled,
            redis.Available,
            mode = ModeName(mode),
            canChangeMode = CanChangeMode(environment, config),
            circuitBreaker,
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
