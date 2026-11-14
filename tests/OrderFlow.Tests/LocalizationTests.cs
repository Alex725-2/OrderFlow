using System.Text.Json;
using System.Text.Json.Serialization;
using OrderFlow.Infrastructure;
using Xunit;

namespace OrderFlow.Tests;

public sealed class LocalizationTests
{
    [Fact]
    public void Catalog_and_validation_are_Russian_without_changing_product_ids_or_prices()
    {
        Assert.Equal(new[] { "headphones", "keyboard", "lamp", "speaker" }, Catalog.Products.Select(p => p.Id));
        Assert.Equal(129m, Catalog.Products[0].Price);
        Assert.Equal("Студийные наушники", Catalog.Products[0].Name);
        foreach (var product in Catalog.Products) {
            Assert.Matches("[А-Яа-яЁё]", product.Name);
            Assert.Matches("[А-Яа-яЁё]", product.Category);
        }
        var errors = new CreateOrderRequest("", "unknown", 0, (DemoScenario)99).Validate();
        Assert.Equal(4, errors.Count);
        Assert.Equal("Количество должно быть от 1 до 10.", errors["quantity"][0]);
        foreach (var error in errors.Values.SelectMany(e => e)) Assert.Matches("[А-Яа-яЁё]", error);
    }
    [Fact]
    public void New_business_history_is_Russian_but_event_names_stay_unchanged()
    {
        var order = new Order();
        order.Record("OrderCreated", PublicText.OrderCreated);
        order.ReserveInventory();
        order.Record("PaymentRetried", PublicText.PaymentRetried(2));
        order.Complete(3);
        Assert.Equal(new[] { "OrderCreated", "InventoryReserved", "PaymentRetried", "PaymentSucceeded", "OrderCompleted" }, order.Events.Select(e => e.Type));
        foreach (var item in order.Events) Assert.Matches("[А-Яа-яЁё]", item.Description);
        Assert.Contains("Номер попытки: 3", order.Events.Single(e => e.Type == "PaymentSucceeded").Description);
    }
    [Fact]
    public void Historical_English_records_are_localized_for_display()
    {
        var order = new Order { ProductId = "keyboard", ProductName = "Mechanical keyboard", Status = OrderStatus.Failed, Scenario = DemoScenario.TerminalFailure, PaymentAttempts = 1,
            FailureReason = "Synthetic payment declined. Terminal failures are not retried." };
        order.Record("OrderCreated", "Order and outgoing event committed atomically to PostgreSQL. Awaiting worker delivery.");
        order.Record("OrderFailed", order.FailureReason);
        var displayed = PublicText.ForDisplay(order);
        Assert.Equal("Механическая клавиатура", displayed.ProductName);
        Assert.Equal(PublicText.PaymentDeclined, displayed.FailureReason);
        Assert.Equal(PublicText.OrderCreated, displayed.Events[0].Description);
        Assert.Equal(PublicText.PaymentDeclined, displayed.Events[1].Description);
        Assert.Equal(OrderStatus.Failed, displayed.Status);
        Assert.Equal(DemoScenario.TerminalFailure, displayed.Scenario);
    }
    [Fact]
    public void Historical_retry_summary_preserves_attempt_count()
    {
        var order = new Order { PaymentAttempts = 3 };
        order.Record("PaymentRetried", "Payment recovered after 2 transient failures.");
        order.Record("PaymentSucceeded", "Synthetic payment accepted on attempt 3. No money moved.");
        PublicText.ForDisplay(order);
        Assert.Contains("Число повторов: 2", order.Events[0].Description);
        Assert.Contains("Номер попытки: 3", order.Events[1].Description);
    }
    [Theory]
    [InlineData(400)] [InlineData(404)] [InlineData(405)] [InlineData(409)]
    [InlineData(413)] [InlineData(415)] [InlineData(429)] [InlineData(500)] [InlineData(503)]
    public void Public_HTTP_errors_are_Russian(int status)
    {
        Assert.Matches("[А-Яа-яЁё]", PublicText.ErrorTitle(status));
        Assert.Matches("[А-Яа-яЁё]", PublicText.ErrorDetail(status));
    }
    [Fact]
    public void Public_failure_messages_are_Russian_and_serialized_enum_values_are_stable()
    {
        Assert.Matches("[А-Яа-яЁё]", PublicText.PaymentDeclined);
        Assert.Matches("[А-Яа-яЁё]", PublicText.PaymentFailed);
        Assert.Matches("[А-Яа-яЁё]", PublicText.InventoryFailed);
        var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        Assert.Equal("\"InventoryReserved\"", JsonSerializer.Serialize(OrderStatus.InventoryReserved, options));
        Assert.Equal("\"TransientFailure\"", JsonSerializer.Serialize(DemoScenario.TransientFailure, options));
    }
}
