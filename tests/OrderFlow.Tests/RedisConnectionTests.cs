using System.Reflection;
using Microsoft.Extensions.Options;
using OrderFlow.Infrastructure.Caching;
using StackExchange.Redis;
using Xunit;

namespace OrderFlow.Tests;

public sealed class RedisConnectionTests
{
    [Fact]
    public async Task Concurrent_waiters_share_attempt_and_one_can_cancel()
    {
        var pending = new TaskCompletionSource<IConnectionMultiplexer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var multiplexer = DispatchProxy.Create<IConnectionMultiplexer, MultiplexerProbe>();
        var calls = 0;
        using var connection = CreateConnection(() =>
        {
            Interlocked.Increment(ref calls);
            return pending.Task;
        });
        using var cancellation = new CancellationTokenSource();

        var cancelled = connection.GetConnectionAsync(cancellation.Token);
        var waiters = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => connection.GetConnectionAsync(CancellationToken.None)))
            .ToArray();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        pending.SetResult(multiplexer);

        Assert.All(await Task.WhenAll(waiters), result => Assert.Same(multiplexer, result));
        Assert.Equal(1, calls);
        connection.Dispose();
        connection.Dispose();
        Assert.Equal(1, ((MultiplexerProbe)(object)multiplexer).DisposeCount);
    }

    [Fact]
    public async Task Failed_attempt_can_be_retried_after_the_waiter_times_out()
    {
        var pending = new TaskCompletionSource<IConnectionMultiplexer>();
        var multiplexer = DispatchProxy.Create<IConnectionMultiplexer, MultiplexerProbe>();
        var calls = 0;
        using var connection = CreateConnection(() =>
            Interlocked.Increment(ref calls) == 1 ? pending.Task : Task.FromResult(multiplexer), 50);

        Assert.Null(await connection.GetConnectionAsync(CancellationToken.None));
        pending.SetException(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Test failure"));
        await Task.Delay(50);

        Assert.Same(multiplexer, await connection.GetConnectionAsync(CancellationToken.None));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Dispose_during_connect_closes_late_multiplexer_once()
    {
        var pending = new TaskCompletionSource<IConnectionMultiplexer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var multiplexer = DispatchProxy.Create<IConnectionMultiplexer, MultiplexerProbe>();
        using var connection = CreateConnection(() => pending.Task);

        var attempt = connection.GetConnectionAsync(CancellationToken.None);
        connection.Dispose();
        pending.SetResult(multiplexer);

        Assert.Null(await attempt);
        Assert.False(await connection.PingAsync());
        Assert.Equal(1, ((MultiplexerProbe)(object)multiplexer).DisposeCount);
    }

    private static RedisConnection CreateConnection(Func<Task<IConnectionMultiplexer>> connect, int connectTimeoutMs = 5000) =>
        new(Options.Create(new RedisCacheOptions
        {
            Enabled = true,
            ConnectionString = "redis.invalid:6379",
            ConnectTimeoutMs = connectTimeoutMs
        }), _ => connect());

    public class MultiplexerProbe : DispatchProxy
    {
        private int disposeCount;
        public int DisposeCount => Volatile.Read(ref disposeCount);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Assert.Equal(nameof(IDisposable.Dispose), targetMethod?.Name);
            Interlocked.Increment(ref disposeCount);
            return null;
        }
    }
}
