using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using MassTransit;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OrderFlow.Contracts;
using OrderFlow.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();
builder.Services.AddOrderDatabase(builder.Configuration);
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
    o.AddFixedWindowLimiter("create", x => { x.PermitLimit = 20; x.Window = TimeSpan.FromMinutes(1); x.QueueLimit = 0; });
});
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 4096);
builder.Services.AddMassTransit(x => {
    x.ConfigureOutbox(producer: true);
    x.UsingRabbitMq((context, cfg) => cfg.ConfigureRabbit(builder.Configuration));
});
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
app.MapGet("/health/live", () => Results.Ok(new { status = "alive" }));
app.MapGet("/health/ready", async (OrderDbContext db, CancellationToken ct) =>
    await db.Database.CanConnectAsync(ct) ? Results.Ok(new { status = "ready" }) : Results.StatusCode(503));
var api = app.MapGroup("/api").RequireRateLimiting("read");
api.MapGet("/products", () => Catalog.Products);
api.MapGet("/orders", async (OrderDbContext db, int? page, int? pageSize, OrderStatus? status, CancellationToken ct) => {
    var p = Math.Max(1, page ?? 1);
    var size = Math.Clamp(pageSize ?? 20, 1, 50);
    var query = db.Orders.AsNoTracking();
    if (status.HasValue) query = query.Where(x => x.Status == status);
    var total = await query.CountAsync(ct);
    var orders = await query.OrderByDescending(x => x.CreatedAt).Skip((Math.Min(p, 10000) - 1) * size).Take(size).ToListAsync(ct);
    return Results.Ok(new { items = orders.Select(PublicText.ForDisplay), total, page = p, pageSize = size });
});
api.MapGet("/orders/{id:guid}", async (Guid id, OrderDbContext db, CancellationToken ct) => {
    var order = await db.Orders.AsNoTracking().Include(x => x.Events.OrderBy(e => e.Id)).SingleOrDefaultAsync(x => x.Id == id, ct);
    return order is null ? Results.NotFound() : Results.Ok(PublicText.ForDisplay(order));
});
api.MapGet("/dashboard", async (OrderDbContext db, CancellationToken ct) => {
    var counts = await db.Orders.GroupBy(x => x.Status).Select(g => new { Status = g.Key, Count = g.Count(), Value = g.Sum(x => x.UnitPrice * x.Quantity) }).ToListAsync(ct);
    return Results.Ok(new {
        total = counts.Sum(x => x.Count),
        processing = counts.Where(x => x.Status is OrderStatus.Pending or OrderStatus.InventoryReserved).Sum(x => x.Count),
        completed = counts.Where(x => x.Status == OrderStatus.Completed).Sum(x => x.Count),
        failed = counts.Where(x => x.Status == OrderStatus.Failed).Sum(x => x.Count),
        revenue = counts.Where(x => x.Status == OrderStatus.Completed).Sum(x => x.Value)
    });
});
api.MapPost("/orders", async (CreateOrderRequest request, HttpContext http, OrderDbContext db, IPublishEndpoint publisher, ILogger<Program> logger, CancellationToken ct) => {
    var errors = request.Validate();
    if (!Guid.TryParse(http.Request.Headers["Idempotency-Key"], out var requestId) || requestId == Guid.Empty)
        errors["idempotencyKey"] = [PublicText.IdempotencyRequired];
    if (errors.Count > 0) return Results.ValidationProblem(errors, title: PublicText.ValidationTitle);
    static bool Matches(Order o, CreateOrderRequest r) => o.CustomerName == r.CustomerName.Trim() && o.ProductId == r.ProductId && o.Quantity == r.Quantity && o.Scenario == r.Scenario;
    var previous = await db.Orders.AsNoTracking().SingleOrDefaultAsync(x => x.RequestId == requestId, ct);
    if (previous is not null) return Matches(previous, request) ? Results.Ok(PublicText.ForDisplay(previous)) : Results.Conflict(new { detail = PublicText.IdempotencyConflict });
    var product = Catalog.Products.Single(x => x.Id == request.ProductId);
    var order = new Order { RequestId = requestId, CustomerName = request.CustomerName.Trim(), ProductId = product.Id, ProductName = product.Name, Quantity = request.Quantity, UnitPrice = product.Price, Scenario = request.Scenario };
    order.Record("OrderCreated", PublicText.OrderCreated);
    db.Orders.Add(order);
    await publisher.Publish(new OrderCreated(order.Id), ct);
    try { await db.SaveChangesAsync(ct); }
    catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
    {
        db.ChangeTracker.Clear();
        previous = await db.Orders.AsNoTracking().SingleAsync(x => x.RequestId == requestId, ct);
        return Matches(previous, request) ? Results.Ok(PublicText.ForDisplay(previous)) : Results.Conflict(new { detail = PublicText.IdempotencyConflict });
    }
    logger.LogInformation("Created order {OrderId} with scenario {Scenario}", order.Id, order.Scenario);
    return Results.Created($"/api/orders/{order.Id}", order);
}).RequireRateLimiting("create");
await app.RunAsync();
public partial class Program;
