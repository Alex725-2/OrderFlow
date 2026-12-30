using OrderFlow.Infrastructure;
using OrderFlow.Infrastructure.Caching;
using OrderFlow.Worker;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(builder.Configuration["Diagnostics:ListenUrl"] ?? "http://127.0.0.1:8082");
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();
builder.Services.AddOrderDatabase(builder.Configuration);
builder.Services.AddOrderRedis(builder.Configuration);
builder.Services.AddHostedService<RetentionService>();
builder.Services.AddHostedService<PaymentDeadlineService>();
builder.Services.AddOrderWorkerMessaging(builder.Configuration);
var app = builder.Build();
app.MapGet("/health/live", () => Results.Ok());
app.MapGet("/health/ready", async (OrderDbContext db, HealthCheckService health, CancellationToken ct) =>
{
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeout.CancelAfter(TimeSpan.FromSeconds(2));
    try
    {
        var ready = await db.Database.CanConnectAsync(timeout.Token) &&
            (await health.CheckHealthAsync(cancellationToken: timeout.Token)).Status == HealthStatus.Healthy;
        return ready ? Results.Ok() : Results.StatusCode(503);
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    {
        return Results.StatusCode(503);
    }
});
await app.RunAsync();
