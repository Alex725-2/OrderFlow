using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace OrderFlow.Infrastructure.Caching;

public static class RedisServiceCollectionExtensions
{
    public static IServiceCollection AddOrderRedis(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RedisCacheOptions>()
            .Bind(configuration.GetSection("Redis"))
            .Validate(o => !string.IsNullOrWhiteSpace(o.KeyPrefix) && !o.KeyPrefix.Any(char.IsWhiteSpace),
                "Redis:KeyPrefix должен быть задан и не должен содержать пробелы.")
            .Validate(o => o.DashboardTtlSeconds > 0 && o.OrdersListTtlSeconds > 0 && o.OrderDetailsTtlSeconds > 0,
                "Все значения TTL в секции Redis должны быть положительными.")
            .Validate(o => o.TtlJitterPercent is >= 0 and < 100,
                "Redis:TtlJitterPercent должен быть от 0 до 99.")
            .Validate(o => o.ConnectTimeoutMs > 0 && o.OperationTimeoutMs > 0,
                "Таймауты Redis должны быть положительными.")
            .Validate(o => o.FailureThreshold > 0 && o.BypassSeconds > 0,
                "Redis:FailureThreshold и Redis:BypassSeconds должны быть положительными.")
            .Validate(o => o.LockTtlMs > 0 && o.LockWaitMs > 0 && o.LockPollMs > 0 && o.LockPollMs <= o.LockWaitMs,
                "Таймауты блокировки Redis должны быть положительными, а интервал опроса не больше времени ожидания.")
            .Validate(o => !o.Enabled || HasValidConnectionString(o.ConnectionString),
                "При включённом Redis требуется корректная Redis:ConnectionString с адресом сервера.")
            .ValidateOnStart();
        services.AddSingleton<RedisConnection>();
        services.AddSingleton<RedisCacheKeys>();
        services.AddSingleton<OrderCacheMetrics>();
        services.AddSingleton<RedisDiagnostics>();
        services.AddSingleton<IRedisCacheStore, RedisCacheStore>();
        services.AddSingleton(provider => new OrderCacheInvalidator(
            provider.GetRequiredService<IRedisCacheStore>(), provider.GetRequiredService<RedisCacheKeys>(),
            provider.GetRequiredService<IOptions<RedisCacheOptions>>()));
        services.AddSingleton(provider => new RedisOrderCache(
            provider.GetRequiredService<IRedisCacheStore>(),
            provider.GetRequiredService<IOptions<RedisCacheOptions>>(),
            provider.GetRequiredService<OrderCacheMetrics>(), TimeProvider.System));
        return services;
    }

    private static bool HasValidConnectionString(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString)) return false;
        try
        {
            return ConfigurationOptions.Parse(connectionString).EndPoints.Count > 0;
        }
        catch (ArgumentException) { return false; }
        catch (FormatException) { return false; }
        catch (OverflowException) { return false; }
    }
}
