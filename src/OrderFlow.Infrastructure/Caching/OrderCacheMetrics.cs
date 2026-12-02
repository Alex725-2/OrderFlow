namespace OrderFlow.Infrastructure.Caching;

public enum OrderCacheQuery { Dashboard, OrdersList, OrderDetails }

public sealed record OrderCacheSnapshot(
    DateTimeOffset StartedAt, long Hits, long Misses, long Bypasses, long Errors,
    long Writes, long WriteErrors, long Loads, long RedisReads,
    TimeSpan RedisReadTime, TimeSpan LoadTime, long StaleWriteRejected,
    long LockAcquired, long LockContention, long LockWaitTimeout, long LockWriteRejected)
{
    public double? HitRatio => Hits + Misses == 0 ? null : (double)Hits / (Hits + Misses);
    public double? AverageRedisReadMs => RedisReads == 0 ? null : RedisReadTime.TotalMilliseconds / RedisReads;
    public double? AveragePostgreSqlLoadMs => Loads == 0 ? null : LoadTime.TotalMilliseconds / Loads;

    public static OrderCacheSnapshot Combine(IReadOnlyCollection<OrderCacheSnapshot> snapshots) => new(
        snapshots.Min(x => x.StartedAt), snapshots.Sum(x => x.Hits), snapshots.Sum(x => x.Misses),
        snapshots.Sum(x => x.Bypasses), snapshots.Sum(x => x.Errors), snapshots.Sum(x => x.Writes),
        snapshots.Sum(x => x.WriteErrors), snapshots.Sum(x => x.Loads), snapshots.Sum(x => x.RedisReads),
        TimeSpan.FromTicks(snapshots.Sum(x => x.RedisReadTime.Ticks)), TimeSpan.FromTicks(snapshots.Sum(x => x.LoadTime.Ticks)),
        snapshots.Sum(x => x.StaleWriteRejected), snapshots.Sum(x => x.LockAcquired), snapshots.Sum(x => x.LockContention),
        snapshots.Sum(x => x.LockWaitTimeout), snapshots.Sum(x => x.LockWriteRejected));
}

public sealed class OrderCacheMetrics
{
    private readonly DateTimeOffset startedAt = DateTimeOffset.UtcNow;
    private readonly Bucket[] buckets = [new(), new(), new()];

    public OrderCacheSnapshot Snapshot(OrderCacheQuery query)
    {
        var bucket = buckets[(int)query];
        lock (bucket)
        {
            return new(startedAt, bucket.Hits, bucket.Misses, bucket.Bypasses, bucket.Errors,
                bucket.Writes, bucket.WriteErrors, bucket.Loads, bucket.RedisReads,
                bucket.RedisReadTime, bucket.LoadTime, bucket.StaleWriteRejected,
                bucket.LockAcquired, bucket.LockContention, bucket.LockWaitTimeout, bucket.LockWriteRejected);
        }
    }

    internal void RecordRead(OrderCacheQuery query, TimeSpan elapsed)
    {
        var bucket = buckets[(int)query];
        lock (bucket)
        {
            bucket.RedisReads++;
            bucket.RedisReadTime += elapsed;
        }
    }

    internal void RecordLoad(OrderCacheQuery query, TimeSpan elapsed)
    {
        var bucket = buckets[(int)query];
        lock (bucket)
        {
            bucket.Loads++;
            bucket.LoadTime += elapsed;
        }
    }

    internal void Record(OrderCacheQuery query, CacheEvent cacheEvent)
    {
        var bucket = buckets[(int)query];
        lock (bucket)
        {
            switch (cacheEvent)
            {
                case CacheEvent.Hit: bucket.Hits++; break;
                case CacheEvent.Miss: bucket.Misses++; break;
                case CacheEvent.Bypass: bucket.Bypasses++; break;
                case CacheEvent.Error: bucket.Errors++; break;
                case CacheEvent.Write: bucket.Writes++; break;
                case CacheEvent.WriteError: bucket.WriteErrors++; bucket.Errors++; break;
                case CacheEvent.StaleWriteRejected: bucket.StaleWriteRejected++; break;
                case CacheEvent.LockAcquired: bucket.LockAcquired++; break;
                case CacheEvent.LockContention: bucket.LockContention++; break;
                case CacheEvent.LockWaitTimeout: bucket.LockWaitTimeout++; break;
                case CacheEvent.LockWriteRejected: bucket.LockWriteRejected++; break;
            }
        }
    }

    internal enum CacheEvent
    {
        Hit, Miss, Bypass, Error, Write, WriteError, StaleWriteRejected,
        LockAcquired, LockContention, LockWaitTimeout, LockWriteRejected
    }

    private sealed class Bucket
    {
        public long Hits, Misses, Bypasses, Errors, Writes, WriteErrors, Loads, RedisReads, StaleWriteRejected;
        public long LockAcquired, LockContention, LockWaitTimeout, LockWriteRejected;
        public TimeSpan RedisReadTime, LoadTime;
    }
}
