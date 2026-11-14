using OrderFlow.Infrastructure;
using OrderFlow.Worker;

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();
builder.Services.AddOrderDatabase(builder.Configuration);
builder.Services.AddHostedService<RetentionService>();
builder.Services.AddOrderWorkerMessaging(builder.Configuration);
await builder.Build().RunAsync();
