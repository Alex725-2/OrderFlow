namespace OrderFlow.Infrastructure.Caching;

internal static class RedisCacheTtl
{
    internal static TimeSpan WithJitter(TimeSpan ttl, int percent, double sample)
    {
        var factor = 1 + (2 * sample - 1) * (percent / 100d);
        return TimeSpan.FromTicks(Math.Max(1, (long)(ttl.Ticks * factor)));
    }
}
