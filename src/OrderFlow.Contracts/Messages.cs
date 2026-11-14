namespace OrderFlow.Contracts;

public record OrderCreated(Guid OrderId);
public record InventoryReserved(Guid OrderId);
public record OrderCompleted(Guid OrderId);
