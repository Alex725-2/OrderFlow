using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderFlow.Contracts;
using OrderFlow.Infrastructure.Caching;
using OrderFlow.Worker;
using Xunit;

namespace OrderFlow.Tests;

public sealed class OrderCacheInvalidationTests
{
    [Fact]
    public async Task Repeated_invalidation_rotates_only_the_target_generations()
    {
        var id = Guid.NewGuid();
        var expected = new[] {
            "orderflow:v1:gen:dashboard",
            "orderflow:v1:gen:orders",
            $"orderflow:v1:gen:order:{id:D}"
        };
        var store = new StoreProbe();
        using var cancellation = new CancellationTokenSource();
        var invalidator = Create(store);

        await invalidator.InvalidateAsync(new(id), cancellation.Token);
        await invalidator.InvalidateAsync(new(id), cancellation.Token);

        Assert.Equal(expected, store.LastRotated.Select(key => key.Key));
        Assert.Equal(new[] { 0, 0, 300_000 }, store.LastRotated.Select(key => key.TtlMs));
        Assert.Equal(2, store.Calls);
        Assert.Equal(cancellation.Token, store.LastToken);
    }

    [Fact]
    public async Task Retention_invalidation_rotates_shared_detail_generation()
    {
        const string prefix = "demo:custom:";
        var store = new StoreProbe();

        await Create(store, prefix: prefix).InvalidateAsync(new OrderCacheInvalidationRequested(null), default);

        Assert.Equal(new[] { $"{prefix}gen:dashboard", $"{prefix}gen:orders", $"{prefix}gen:order:all" },
            store.LastRotated.Select(key => key.Key));
    }

    [Fact]
    public async Task Disabled_redis_is_not_called_and_enabled_failure_is_propagated()
    {
        var error = new TimeoutException();
        var store = new StoreProbe { Failure = error };
        var request = new OrderCacheInvalidationRequested(Guid.NewGuid());

        await Create(store, enabled: false).InvalidateAsync(request, default);
        Assert.Equal(0, store.Calls);
        Assert.Same(error, await Assert.ThrowsAsync<TimeoutException>(() => Create(store).InvalidateAsync(request, default)));
    }

    [Fact]
    public async Task MassTransit_consumer_retries_then_processes_the_deferred_message()
    {
        var store = new StoreProbe { FailuresRemaining = 2 };
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(Create(store));
        builder.Services.AddMassTransit(registration =>
        {
            registration.AddConsumer<OrderCacheInvalidationConsumer>();
            registration.UsingInMemory((context, bus) => bus.ReceiveEndpoint("invalidation-test", endpoint =>
            {
                endpoint.UseMessageRetry(retry => retry.Immediate(1));
                endpoint.ConfigureConsumer<OrderCacheInvalidationConsumer>(context);
            }));
        });
        using var host = builder.Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await host.StartAsync(timeout.Token);
        try
        {
            await host.Services.GetRequiredService<IBus>().Publish(
                new OrderCacheInvalidationRequested(Guid.NewGuid()), timeout.Token);
            await store.Rotated.Task.WaitAsync(timeout.Token);
            Assert.Equal(3, store.Calls);
        }
        finally { await host.StopAsync(); }
    }

    private static OrderCacheInvalidator Create(StoreProbe store, bool enabled = true, string prefix = "orderflow:v1:")
    {
        var options = Options.Create(new RedisCacheOptions { Enabled = enabled, KeyPrefix = prefix });
        return new(store, new RedisCacheKeys(options), options);
    }

    private sealed class StoreProbe : IRedisCacheStore
    {
        internal IReadOnlyList<RedisGenerationKey> LastRotated = [];
        internal CancellationToken LastToken;
        internal int Calls;
        internal Exception? Failure;
        internal int FailuresRemaining;
        internal TaskCompletionSource Rotated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RotateAsync(IReadOnlyList<RedisGenerationKey> keys, CancellationToken cancellationToken)
        {
            Calls++;
            LastRotated = keys;
            LastToken = cancellationToken;
            if (Failure is not null) return Task.FromException(Failure);
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                return Task.FromException(new TimeoutException());
            }
            Rotated.TrySetResult();
            return Task.CompletedTask;
        }

        public Task<RedisCacheVersion> GetVersionAsync(RedisCacheAddress address, CancellationToken cancellationToken) => throw new InvalidOperationException();
        public Task<string?> ReadAsync(RedisCacheVersion version, CancellationToken cancellationToken) => throw new InvalidOperationException();
        public Task<bool> AcquireLockAsync(RedisCacheVersion version, string owner, TimeSpan ttl, CancellationToken cancellationToken) => throw new InvalidOperationException();
        public Task<bool> ReleaseLockAsync(RedisCacheVersion version, string owner, CancellationToken cancellationToken) => throw new InvalidOperationException();
        public Task<CacheWriteResult> WriteAsync(RedisCacheVersion version, string owner, string json, TimeSpan ttl, CancellationToken cancellationToken) => throw new InvalidOperationException();
    }
}
