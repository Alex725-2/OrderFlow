namespace OrderFlow.Infrastructure;

public enum OrderStatus { Pending, InventoryReserved, Completed, Failed }
public enum DemoScenario { Normal, TransientFailure, TerminalFailure, RetryExhausted }
public record Product(string Id, string Name, string Category, decimal Price, string Symbol);
public static class Catalog
{
    public static readonly IReadOnlyList<Product> Products = Array.AsReadOnly(new[] {
        new Product("headphones", "Студийные наушники", "Аудио", 129m, "◉"),
        new Product("keyboard", "Механическая клавиатура", "Рабочее место", 89m, "▦"),
        new Product("lamp", "Настольная лампа «Дуга»", "Освещение", 59m, "◠"),
        new Product("speaker", "Портативная колонка", "Аудио", 45m, "▥")
    });
}
public sealed class Order
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RequestId { get; set; }
    public string CustomerName { get; set; } = "";
    public string ProductId { get; set; } = "";
    public string ProductName { get; set; } = "";
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal Total => UnitPrice * Quantity;
    public OrderStatus Status { get; set; }
    public DemoScenario Scenario { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public int PaymentAttempts { get; set; }
    public string? FailureReason { get; set; }
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string PaymentRoute { get; set; } = "DotNet";
    public List<OrderEvent> Events { get; set; } = [];
    public bool ReserveInventory()
    {
        if (Status != OrderStatus.Pending) return false;
        Status = OrderStatus.InventoryReserved;
        Record("InventoryReserved", PublicText.InventoryReserved);
        return true;
    }
    public bool Complete(int attempts)
    {
        if (Status != OrderStatus.InventoryReserved) return false;
        PaymentAttempts = attempts;
        Status = OrderStatus.Completed;
        Record("PaymentSucceeded", PublicText.PaymentSucceeded(attempts));
        Record("OrderCompleted", PublicText.OrderCompleted);
        return true;
    }
    public bool Fail(string reason, int attempts)
    {
        if (Status is OrderStatus.Completed or OrderStatus.Failed) return false;
        Status = OrderStatus.Failed;
        PaymentAttempts = attempts;
        FailureReason = reason;
        Record("InventoryReleased", PublicText.InventoryReleased);
        Record("OrderFailed", reason);
        return true;
    }
    public void Record(string type, string description)
    {
        UpdatedAt = DateTimeOffset.UtcNow;
        Events.Add(new OrderEvent { OrderId = Id, Type = type, Description = description, Timestamp = UpdatedAt });
    }
}
public sealed class OrderEvent
{
    public long Id { get; set; }
    public Guid OrderId { get; set; }
    public string Type { get; set; } = "";
    public string Description { get; set; } = "";
    public DateTimeOffset Timestamp { get; set; }
}
public sealed record CreateOrderRequest(string CustomerName, string ProductId, int Quantity, DemoScenario Scenario)
{
    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(CustomerName) || CustomerName.Trim().Length is < 2 or > 60 || CustomerName.Any(char.IsControl))
            errors["customerName"] = ["Используйте вымышленное имя длиной от 2 до 60 символов без управляющих символов."];
        if (!Catalog.Products.Any(x => x.Id == ProductId)) errors["productId"] = ["Выберите товар из каталога."];
        if (Quantity is < 1 or > 10) errors["quantity"] = ["Количество должно быть от 1 до 10."];
        if (!Enum.IsDefined(Scenario)) errors["scenario"] = ["Неизвестный демонстрационный сценарий."];
        return errors;
    }
}
public sealed class PaymentUnavailableException() : Exception("Демонстрационный платёжный шлюз недоступен.");
public sealed class PaymentDeclinedException() : Exception("Демонстрационная оплата отклонена. Ошибка неустранима.");
public static class PaymentSimulator
{
    public const int RetryCount = 3;
    public static void Charge(DemoScenario scenario, int retryAttempt)
    {
        if (scenario == DemoScenario.TerminalFailure) throw new PaymentDeclinedException();
        if (scenario == DemoScenario.RetryExhausted || scenario == DemoScenario.TransientFailure && retryAttempt < 2)
            throw new PaymentUnavailableException();
    }
}
