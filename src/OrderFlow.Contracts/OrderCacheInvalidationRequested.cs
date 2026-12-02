namespace OrderFlow.Contracts;

// Отсутствие идентификатора обозначает массовую инвалидацию после удаления заказов.
public sealed record OrderCacheInvalidationRequested(Guid? OrderId);

public sealed record DeferredOrderCacheInvalidation(OrderCacheInvalidationRequested Request, int Delivery);
