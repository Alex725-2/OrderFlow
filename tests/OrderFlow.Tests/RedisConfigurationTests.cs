using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderFlow.Infrastructure.Caching;
using Xunit;

namespace OrderFlow.Tests;

public sealed class RedisConfigurationTests
{
    [Fact]
    public async Task Disabled_redis_has_defaults_and_does_not_connect()
    {
        using var services = CreateServices();
        var options = services.GetRequiredService<IOptions<RedisCacheOptions>>().Value;
        var connection = services.GetRequiredService<RedisConnection>();

        Assert.False(options.Enabled);
        Assert.Null(options.ConnectionString);
        Assert.Equal((10, 10, 15, 20), (options.DashboardTtlSeconds, options.OrdersListTtlSeconds,
            options.OrderDetailsTtlSeconds, options.TtlJitterPercent));
        using var scope = services.CreateScope();
        Assert.Same(connection, scope.ServiceProvider.GetRequiredService<RedisConnection>());
        Assert.False(await connection.PingAsync());
    }

    [Fact]
    public void Enabled_redis_binds_options_without_opening_a_connection_during_registration()
    {
        using var services = CreateServices(("Enabled", "true"), ("ConnectionString", "redis.invalid:6379"),
            ("KeyPrefix", "test:"), ("DashboardTtlSeconds", "25"), ("ConnectTimeoutMs", "500"),
            ("OperationTimeoutMs", "100"));

        Assert.NotNull(services.GetRequiredService<RedisConnection>());
        var options = services.GetRequiredService<IOptions<RedisCacheOptions>>().Value;
        Assert.True(options.Enabled);
        Assert.Equal("test:", options.KeyPrefix);
        Assert.Equal((25, 500, 100), (options.DashboardTtlSeconds, options.ConnectTimeoutMs, options.OperationTimeoutMs));
    }

    [Theory]
    [InlineData("DashboardTtlSeconds", "0")]
    [InlineData("OrdersListTtlSeconds", "-1")]
    [InlineData("OrderDetailsTtlSeconds", "0")]
    [InlineData("TtlJitterPercent", "-1")]
    [InlineData("TtlJitterPercent", "100")]
    [InlineData("ConnectTimeoutMs", "0")]
    [InlineData("OperationTimeoutMs", "-1")]
    [InlineData("FailureThreshold", "0")]
    [InlineData("BypassSeconds", "0")]
    [InlineData("LockTtlMs", "0")]
    [InlineData("LockWaitMs", "0")]
    [InlineData("LockPollMs", "201")]
    [InlineData("KeyPrefix", "invalid prefix")]
    public void Invalid_settings_are_rejected(string key, string value)
    {
        using var services = CreateServices((key, value));
        Assert.Throws<OptionsValidationException>(() => services.GetRequiredService<IOptions<RedisCacheOptions>>().Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("password=secret-placeholder")]
    [InlineData("redis:6379,unknownOption=secret-placeholder")]
    public void Enabled_redis_requires_valid_connection_string(string? connectionString)
    {
        using var services = CreateServices(("Enabled", "true"), ("ConnectionString", connectionString));
        var error = Assert.Throws<OptionsValidationException>(() => services.GetRequiredService<IOptions<RedisCacheOptions>>().Value);
        Assert.DoesNotContain("secret-placeholder", error.Message);
    }

    private static ServiceProvider CreateServices(params (string Key, string? Value)[] configuration)
    {
        var settings = new ConfigurationBuilder()
            .AddInMemoryCollection(configuration.ToDictionary(pair => $"Redis:{pair.Key}", pair => pair.Value))
            .Build();
        return new ServiceCollection().AddOrderRedis(settings).BuildServiceProvider();
    }
}
