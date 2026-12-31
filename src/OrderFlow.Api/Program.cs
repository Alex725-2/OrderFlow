using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using MassTransit;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using OrderFlow.Api;
using OrderFlow.Contracts;
using OrderFlow.Infrastructure;
using OrderFlow.Infrastructure.Caching;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();
builder.Services.AddOrderDatabase(builder.Configuration);
builder.Services.AddSingleton(PaymentRouting.Read(builder.Configuration));
builder.Services.AddSingleton<PaymentStatusGateway>();
builder.Services.AddSingleton<DiagnosticsSnapshot>();
builder.Services.AddHttpClient("diagnostics", client => client.MaxResponseContentBufferSize = 4096)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails(o => o.CustomizeProblemDetails = context => {
    var status = context.ProblemDetails.Status ?? context.HttpContext.Response.StatusCode;
    context.ProblemDetails.Title = PublicText.ErrorTitle(status);
    context.ProblemDetails.Detail = PublicText.ErrorDetail(status);
});
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = false);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddRateLimiter(o => {
    o.RejectionStatusCode = 429;
    // Global limits intentionally avoid trusting spoofable client IP headers behind proxies.
    o.AddFixedWindowLimiter("read", x => { x.PermitLimit = 600; x.Window = TimeSpan.FromMinutes(1); x.QueueLimit = 0; });
    o.AddFixedWindowLimiter("health", x => { x.PermitLimit = 90; x.Window = TimeSpan.FromMinutes(1); x.QueueLimit = 0; });
    o.AddFixedWindowLimiter("create-go", x => { x.PermitLimit = 10; x.Window = TimeSpan.FromMinutes(1); x.QueueLimit = 0; });
    o.AddFixedWindowLimiter("create", x => { x.PermitLimit = 20; x.Window = TimeSpan.FromMinutes(1); x.QueueLimit = 0; });
});
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 4096);
builder.Services.AddMassTransit(x => {
    x.ConfigureOutbox(producer: true);
    x.UsingRabbitMq((context, cfg) => cfg.ConfigureRabbit(builder.Configuration));
});
if (!args.Contains("--migrate")) builder.Services.AddOrderRedis(builder.Configuration);
var app = builder.Build();
if (args.Contains("--migrate"))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<OrderDbContext>().Database.MigrateAsync();
    return;
}
app.UseExceptionHandler();
app.Use(async (context, next) => {
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Cache-Control"] = "no-store";
    context.Response.Headers["Content-Language"] = "ru";
    await next();
});
app.UseStatusCodePages(async context => {
    var status = context.HttpContext.Response.StatusCode;
    await Results.Problem(statusCode: status, title: PublicText.ErrorTitle(status), detail: PublicText.ErrorDetail(status))
        .ExecuteAsync(context.HttpContext);
});
app.UseRateLimiter();
if (app.Environment.IsDevelopment()) { app.UseSwagger(); app.UseSwaggerUI(); }
app.MapGet("/health/live", () => Results.Ok(new { status = "alive" })).RequireRateLimiting("health");
app.MapGet("/health/ready", async (OrderDbContext db, CancellationToken ct) =>
    await db.Database.CanConnectAsync(ct) ? Results.Ok(new { status = "ready" }) : Results.StatusCode(503)).RequireRateLimiting("health");
var api = app.MapGroup("/api").RequireRateLimiting("read");
api.MapGet("/redis/stats", RedisStatsEndpoint.GetAsync);
api.MapGet("/redis/mode", RedisStatsEndpoint.GetMode);
if (RedisStatsEndpoint.CanChangeMode(app.Environment, app.Configuration))
    api.MapPut("/redis/mode", RedisStatsEndpoint.SetMode).RequireRateLimiting("health");
api.MapGet("/diagnostics", async (DiagnosticsSnapshot snapshot, CancellationToken ct) =>
    Results.Ok(await snapshot.ReadAsync(ct)));
api.MapGet("/products", () => Catalog.Products);
api.MapPaymentEndpoints(app.Environment.IsDevelopment() &&
    app.Configuration.GetValue("Payments:EnableLocalCancellation", false));
api.MapGet("/orders", async (OrderDbContext db, RedisOrderCache cache, RedisCacheKeys keys,
    IOptions<RedisCacheOptions> redis, int? page, int? pageSize, OrderStatus? status, CancellationToken ct) => {
    var (p, size) = RedisCacheKeys.NormalizeOrdersList(page, pageSize);
    var response = await cache.GetOrCreateAsync(OrderCacheQuery.OrdersList, keys.OrdersList(p, size, status),
        TimeSpan.FromSeconds(redis.Value.OrdersListTtlSeconds), token => OrderQueries.ListAsync(db, p, size, status, token), ct);
    return Results.Ok(response);
});
api.MapGet("/orders/{id:guid}", async (Guid id, OrderDbContext db, RedisOrderCache cache, RedisCacheKeys keys,
    IOptions<RedisCacheOptions> redis, CancellationToken ct) => {
    var order = await cache.GetOrCreateAsync(OrderCacheQuery.OrderDetails, keys.OrderDetails(id),
        TimeSpan.FromSeconds(redis.Value.OrderDetailsTtlSeconds), token => OrderQueries.DetailsAsync(db, id, token), ct);
    return order is null ? Results.NotFound() : Results.Ok(order);
});
api.MapGet("/dashboard", async (OrderDbContext db, RedisOrderCache cache, RedisCacheKeys keys,
    IOptions<RedisCacheOptions> redis, CancellationToken ct) => {
    var response = await cache.GetOrCreateAsync(OrderCacheQuery.Dashboard, keys.Dashboard,
        TimeSpan.FromSeconds(redis.Value.DashboardTtlSeconds), token => OrderQueries.DashboardAsync(db, token), ct);
    return Results.Ok(response);
});
api.MapPost("/orders", async (CreateOrderRequest request, HttpContext http, OrderDbContext db, IPublishEndpoint publisher, ILogger<Program> logger, CancellationToken ct) => {
    var errors = request.Validate();
    if (!Guid.TryParse(http.Request.Headers["Idempotency-Key"], out var requestId) || requestId == Guid.Empty)
        errors["idempotencyKey"] = [PublicText.IdempotencyRequired];
    if (errors.Count > 0) return Results.ValidationProblem(errors, title: PublicText.ValidationTitle);
    static bool Matches(Order o, CreateOrderRequest r) => o.CustomerName == r.CustomerName.Trim() && o.ProductId == r.ProductId && o.Quantity == r.Quantity && o.Scenario == r.Scenario;
    var previous = await db.Orders.AsNoTracking().SingleOrDefaultAsync(x => x.RequestId == requestId, ct);
    if (previous is not null)
        return Matches(previous, request) && !await db.PaymentSagas.AnyAsync(x => x.OrderId == previous.Id, ct)
            ? Results.Ok(PublicText.ForDisplay(previous)) : Results.Conflict(new { detail = PublicText.IdempotencyConflict });
    if (await db.PaymentAdmissions.AnyAsync(x => x.RequestId == requestId, ct))
        return Results.Conflict(new { detail = PublicText.IdempotencyConflict });
    var product = Catalog.Products.Single(x => x.Id == request.ProductId);
    var order = new Order { RequestId = requestId, CustomerName = request.CustomerName.Trim(), ProductId = product.Id, ProductName = product.Name, Quantity = request.Quantity, UnitPrice = product.Price, Scenario = request.Scenario };
    order.Record("OrderCreated", PublicText.OrderCreated);
    db.Orders.Add(order);
    await publisher.Publish(new OrderCreated(order.Id), ct);
    await publisher.Publish(new OrderCacheInvalidationRequested(order.Id), ct);
    try { await db.SaveChangesAsync(ct); }
    catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
    {
        db.ChangeTracker.Clear();
        previous = await db.Orders.AsNoTracking().SingleAsync(x => x.RequestId == requestId, ct);
        return Matches(previous, request) && !await db.PaymentSagas.AnyAsync(x => x.OrderId == previous.Id, ct)
            ? Results.Ok(PublicText.ForDisplay(previous)) : Results.Conflict(new { detail = PublicText.IdempotencyConflict });
    }
    logger.LogInformation("Created order {OrderId} with scenario {Scenario}", order.Id, order.Scenario);
    return Results.Created($"/api/orders/{order.Id}", order);
}).RequireRateLimiting("create");
await app.RunAsync();
public partial class Program;
