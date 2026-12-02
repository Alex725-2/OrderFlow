using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace OrderFlow.Infrastructure.Caching;

internal interface IRedisCacheStore
{
    Task<RedisCacheVersion> GetVersionAsync(RedisCacheAddress address, CancellationToken cancellationToken);
    Task<string?> ReadAsync(RedisCacheVersion version, CancellationToken cancellationToken);
    Task<CacheWriteResult> WriteAsync(RedisCacheVersion version, string owner, string json, TimeSpan ttl, CancellationToken cancellationToken);
    Task<bool> AcquireLockAsync(RedisCacheVersion version, string owner, TimeSpan ttl, CancellationToken cancellationToken);
    Task<bool> ReleaseLockAsync(RedisCacheVersion version, string owner, CancellationToken cancellationToken);
    Task RotateAsync(IReadOnlyList<RedisGenerationKey> keys, CancellationToken cancellationToken);
}

internal enum CacheWriteResult { LockLost = -1, StaleGeneration = 0, Written = 1 }

internal sealed class RedisCacheStore(RedisConnection connection, IOptions<RedisCacheOptions> options) : IRedisCacheStore
{
    public async Task<RedisCacheVersion> GetVersionAsync(RedisCacheAddress address, CancellationToken cancellationToken)
    {
        var result = await EvaluateAsync(RedisCacheScripts.GetOrInitialize, GenerationKeys(address.Generations),
            FreshTokens(address.Generations), cancellationToken);
        return new(address, ((RedisResult[])result!).Select(token => (string)token!).ToArray());
    }

    public async Task<string?> ReadAsync(RedisCacheVersion version, CancellationToken cancellationToken) =>
        (string?)await EvaluateAsync(RedisCacheScripts.ReadCurrent, VersionKeys(version),
            version.Tokens.Select(token => (RedisValue)token).ToArray(), cancellationToken);

    public async Task<CacheWriteResult> WriteAsync(RedisCacheVersion version, string owner, string json, TimeSpan ttl, CancellationToken cancellationToken)
    {
        RedisValue[] arguments = [.. version.Tokens.Select(token => (RedisValue)token), json, Milliseconds(ttl), owner];
        return (CacheWriteResult)(int)await EvaluateAsync(RedisCacheScripts.WriteCurrent,
            [.. VersionKeys(version), version.LockKey], arguments, cancellationToken);
    }

    public async Task<bool> AcquireLockAsync(RedisCacheVersion version, string owner, TimeSpan ttl, CancellationToken cancellationToken)
    {
        var database = await GetDatabaseAsync(cancellationToken);
        var result = await WaitForCommandAsync(database.ExecuteAsync("SET", version.LockKey, owner, "NX", "PX", Milliseconds(ttl)), cancellationToken);
        return !result.IsNull;
    }

    public async Task<bool> ReleaseLockAsync(RedisCacheVersion version, string owner, CancellationToken cancellationToken) =>
        (int)await EvaluateAsync(RedisCacheScripts.ReleaseLock, [version.LockKey], [owner], cancellationToken) == 1;

    private static long Milliseconds(TimeSpan ttl) => Math.Max(1L, ttl.Ticks / TimeSpan.TicksPerMillisecond);

    public async Task RotateAsync(IReadOnlyList<RedisGenerationKey> keys, CancellationToken cancellationToken)
    {
        await EvaluateAsync(RedisCacheScripts.Rotate, GenerationKeys(keys), FreshTokens(keys), cancellationToken);
    }

    private static RedisKey[] GenerationKeys(IReadOnlyList<RedisGenerationKey> keys) =>
        keys.Select(key => (RedisKey)key.Key).ToArray();

    private static RedisKey[] VersionKeys(RedisCacheVersion version) =>
        [.. GenerationKeys(version.Address.Generations), version.DataKey];

    private static RedisValue[] FreshTokens(IReadOnlyList<RedisGenerationKey> keys)
    {
        var args = new RedisValue[keys.Count * 2];
        for (var i = 0; i < keys.Count; i++)
        {
            args[i * 2] = Guid.NewGuid().ToString("N");
            args[i * 2 + 1] = keys[i].TtlMs;
        }
        return args;
    }

    private async Task<RedisResult> EvaluateAsync(string script, RedisKey[] keys, RedisValue[] args, CancellationToken cancellationToken)
    {
        var database = await GetDatabaseAsync(cancellationToken);
        var result = await WaitForCommandAsync(database.ScriptEvaluateAsync(script, keys, args), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private async Task<IDatabase> GetDatabaseAsync(CancellationToken cancellationToken)
    {
        var multiplexer = await connection.GetConnectionAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return multiplexer?.GetDatabase() ??
            throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Redis недоступен.");
    }

    private async Task<T> WaitForCommandAsync<T>(Task<T> command, CancellationToken cancellationToken)
    {
        // Отмена ожидания не отзывает отправленную команду. Наблюдаем и её поздний сбой.
        RedisConnection.ObserveFault(command);
        return await command.WaitAsync(TimeSpan.FromMilliseconds(options.Value.OperationTimeoutMs), cancellationToken);
    }
}
