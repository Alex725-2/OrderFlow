using Microsoft.Extensions.Options;
using OrderFlow.Contracts;

namespace OrderFlow.Infrastructure.Caching;

public sealed class OrderCacheInvalidator
{
    private readonly IRedisCacheStore store;
    private readonly RedisCacheKeys keys;
    private readonly RedisCacheOptions settings;

    internal OrderCacheInvalidator(IRedisCacheStore store, RedisCacheKeys keys, IOptions<RedisCacheOptions> options)
    {
        this.store = store;
        this.keys = keys;
        settings = options.Value;
    }

    public Task InvalidateAsync(OrderCacheInvalidationRequested request, CancellationToken cancellationToken) =>
        settings.Enabled ? store.RotateAsync(keys.ForInvalidation(request.OrderId), cancellationToken) : Task.CompletedTask;
}
