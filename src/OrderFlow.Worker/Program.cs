using OrderFlow.Infrastructure;
using OrderFlow.Infrastructure.Caching;
using OrderFlow.Worker;

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();
builder.Services.AddOrderDatabase(builder.Configuration);
builder.Services.AddOrderRedis(builder.Configuration);
builder.Services.AddHostedService<RetentionService>();
builder.Services.AddHostedService<PaymentDeadlineService>();
builder.Services.AddOrderWorkerMessaging(builder.Configuration);
await builder.Build().RunAsync();
