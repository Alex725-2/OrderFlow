using MassTransit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrderFlow.Infrastructure;
using OrderFlow.Infrastructure.Caching;
using OrderFlow.Worker;
using Xunit;

namespace OrderFlow.Tests;

public sealed class ConfigurationTests
{
    [Fact]
    public void Worker_transport_and_outbox_configuration_build_without_connecting()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
            ["ConnectionStrings:Database"] = "Host=localhost;Database=configuration_only;Username=unused;Password=unused",
            ["RabbitMq:Username"] = "configuration_only", ["RabbitMq:Password"] = "not_a_real_secret"
        });
        builder.Services.AddOrderDatabase(builder.Configuration);
        builder.Services.AddOrderRedis(builder.Configuration);
        builder.Services.AddOrderWorkerMessaging(builder.Configuration);
        using var host = builder.Build();
        var bus = host.Services.GetRequiredService<IBus>();
        Assert.Equal("rabbitmq", bus.Address.Scheme);
        Assert.NotNull(host.Services.GetRequiredService<OrderCacheInvalidator>());
    }
}
