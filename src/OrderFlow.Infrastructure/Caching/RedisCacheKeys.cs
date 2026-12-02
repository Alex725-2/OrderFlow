using Microsoft.Extensions.Options;

namespace OrderFlow.Infrastructure.Caching;

public sealed class RedisCacheKeys(IOptions<RedisCacheOptions> options)
{
    private const int IndividualGenerationTtlMs = 300_000;

    public RedisCacheAddress Dashboard => new(Data("dashboard"), [DashboardGeneration]);
    public RedisCacheAddress OrderDetails(Guid id) => new(Data($"order:{id:D}"), [AllDetailsGeneration, DetailGeneration(id)]);

    public RedisCacheAddress? OrdersList(int page, int pageSize, OrderStatus? status) =>
        page == 1 && pageSize == 10 && (!status.HasValue || Enum.IsDefined(status.Value))
            ? new(Data(FormattableString.Invariant($"orders:status:{status?.ToString() ?? "all"}:page:{page}:size:{pageSize}")), [ListsGeneration])
            : null;

    public static (int Page, int PageSize) NormalizeOrdersList(int? page, int? pageSize) =>
        (Math.Max(1, page ?? 1), Math.Clamp(pageSize ?? 20, 1, 50));

    internal IReadOnlyList<RedisGenerationKey> ForInvalidation(Guid? orderId) =>
        [DashboardGeneration, ListsGeneration, orderId is Guid id ? DetailGeneration(id) : AllDetailsGeneration];

    private RedisGenerationKey DashboardGeneration => Generation("dashboard");
    private RedisGenerationKey ListsGeneration => Generation("orders");
    private RedisGenerationKey AllDetailsGeneration => Generation("order:all");
    private RedisGenerationKey DetailGeneration(Guid id) => Generation($"order:{id:D}", IndividualGenerationTtlMs);
    private RedisGenerationKey Generation(string suffix, int ttlMs = 0) => new(WithPrefix($"gen:{suffix}"), ttlMs);
    private string Data(string suffix) => WithPrefix($"data:{suffix}");
    private string WithPrefix(string suffix) => $"{options.Value.KeyPrefix.TrimEnd(':')}:{suffix}";
}

public sealed class RedisCacheAddress
{
    internal RedisCacheAddress(string dataPrefix, RedisGenerationKey[] generations)
    {
        DataPrefix = dataPrefix;
        Generations = generations;
    }

    internal string DataPrefix { get; }
    internal IReadOnlyList<RedisGenerationKey> Generations { get; }
}

internal sealed record RedisGenerationKey(string Key, int TtlMs);

internal sealed record RedisCacheVersion(RedisCacheAddress Address, string[] Tokens)
{
    internal string DataKey => $"{Address.DataPrefix}:g:{string.Join(':', Tokens)}";
    internal string LockKey => $"{DataKey}:lock";
}
