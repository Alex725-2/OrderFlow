using System.Globalization;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace OrderFlow.Infrastructure.Caching;

public sealed record RedisServerStats(string? Version, long? UptimeSeconds, long? UsedMemoryBytes,
    long? MaxMemoryBytes, long? KeyCount, long? EvictedKeys, long? ExpiredKeys);

public sealed record RedisDiagnosticsSnapshot(bool? Available, RedisServerStats? Server);

public sealed class RedisDiagnostics(RedisConnection connection, IOptions<RedisCacheOptions> options)
{
    public async Task<RedisDiagnosticsSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!options.Value.Enabled) return new(null, null);
        if (!await connection.PingAsync(cancellationToken)) return new(false, null);

        try
        {
            var multiplexer = await connection.GetConnectionAsync(cancellationToken);
            if (multiplexer is null) return new(true, null);
            var database = multiplexer.GetDatabase();
            // Секции фиксированы, а наружу передаются только поля из явного списка.
            var command = database.ExecuteAsync("INFO", "server", "memory", "stats", "keyspace");
            RedisConnection.ObserveFault(command);
            var info = (string?)await command.WaitAsync(TimeSpan.FromMilliseconds(options.Value.OperationTimeoutMs), cancellationToken);
            return new(true, info is null ? null : Parse(info, database.Database));
        }
        catch (Exception error) when (error is RedisException or TimeoutException or ObjectDisposedException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(true, null);
        }
    }

    internal static RedisServerStats Parse(string info, int database)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in info.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.IndexOf(':');
            if (separator > 0) fields[line[..separator]] = line[(separator + 1)..];
        }

        static long? Number(string? value) =>
            long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

        var db = fields.GetValueOrDefault($"db{database.ToString(CultureInfo.InvariantCulture)}");
        var count = db?.Split(',').FirstOrDefault(field => field.StartsWith("keys=", StringComparison.Ordinal));
        // INFO не выводит dbN для пустой базы. Учитываем это только при наличии секции Keyspace.
        var keyCount = count is not null ? Number(count[5..]) :
            db is null && info.Contains("# Keyspace", StringComparison.Ordinal) ? 0L : null;
        return new(fields.GetValueOrDefault("redis_version"), Number(fields.GetValueOrDefault("uptime_in_seconds")),
            Number(fields.GetValueOrDefault("used_memory")), Number(fields.GetValueOrDefault("maxmemory")),
            keyCount, Number(fields.GetValueOrDefault("evicted_keys")), Number(fields.GetValueOrDefault("expired_keys")));
    }
}
