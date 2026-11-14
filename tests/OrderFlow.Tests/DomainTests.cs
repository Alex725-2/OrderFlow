using OrderFlow.Infrastructure;
using Xunit;

namespace OrderFlow.Tests;

public sealed class DomainTests
{
    [Fact] public void Happy_path_preserves_price_and_history()
    {
        var order = new Order { UnitPrice = 129, Quantity = 2 };
        Assert.True(order.ReserveInventory());
        Assert.True(order.Complete(1));
        Assert.Equal(258, order.Total);
        Assert.Equal(OrderStatus.Completed, order.Status);
        Assert.Equal(new[] { "InventoryReserved", "PaymentSucceeded", "OrderCompleted" }, order.Events.Select(e => e.Type));
    }
    [Fact] public void Repeated_business_steps_are_no_ops()
    {
        var order = new Order();
        Assert.True(order.ReserveInventory()); Assert.False(order.ReserveInventory());
        Assert.True(order.Complete(1)); Assert.False(order.Complete(1)); Assert.False(order.Fail("late fault", 4));
        Assert.Equal(3, order.Events.Count);
    }
    [Fact] public void Terminal_failure_releases_inventory_once()
    {
        var order = new Order(); order.ReserveInventory();
        Assert.True(order.Fail("declined", 1)); Assert.False(order.Fail("duplicate", 1));
        Assert.False(order.Complete(1)); Assert.Equal(OrderStatus.Failed, order.Status);
        Assert.Single(order.Events, x => x.Type == "InventoryReleased");
    }
    [Theory]
    [InlineData("", "headphones", 1, DemoScenario.Normal)]
    [InlineData("A", "headphones", 1, DemoScenario.Normal)]
    [InlineData("Demo", "missing", 1, DemoScenario.Normal)]
    [InlineData("Demo", "headphones", 0, DemoScenario.Normal)]
    [InlineData("Demo", "headphones", 11, DemoScenario.Normal)]
    [InlineData("Demo", "headphones", 1, (DemoScenario)99)]
    [InlineData("Demo\nName", "headphones", 1, DemoScenario.Normal)]
    public void Invalid_requests_are_rejected(string name, string product, int quantity, DemoScenario scenario) => Assert.NotEmpty(new CreateOrderRequest(name, product, quantity, scenario).Validate());
    [Fact] public void Valid_request_is_accepted() => Assert.Empty(new CreateOrderRequest("Demo customer", "headphones", 2, DemoScenario.Normal).Validate());
    [Fact] public void Overlong_customer_is_rejected() => Assert.NotEmpty(new CreateOrderRequest(new string('a', 61), "headphones", 1, DemoScenario.Normal).Validate());
    [Theory] [InlineData(0)] [InlineData(1)]
    public void Transient_payment_fails_first_two_attempts(int retry) => Assert.Throws<PaymentUnavailableException>(() => PaymentSimulator.Charge(DemoScenario.TransientFailure, retry));
    [Fact] public void Transient_payment_recovers_on_third_attempt() => PaymentSimulator.Charge(DemoScenario.TransientFailure, 2);
    [Fact] public void Decline_is_a_distinct_non_retryable_exception() => Assert.Throws<PaymentDeclinedException>(() => PaymentSimulator.Charge(DemoScenario.TerminalFailure, 0));
    [Theory] [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public void Unavailable_gateway_never_succeeds(int retry) => Assert.Throws<PaymentUnavailableException>(() => PaymentSimulator.Charge(DemoScenario.RetryExhausted, retry));
}
