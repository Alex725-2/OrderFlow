using Microsoft.EntityFrameworkCore;
using OrderFlow.Infrastructure;

namespace OrderFlow.Api;

internal static class OrderQueries
{
    internal static async Task<OrderPageResponse> ListAsync(
        OrderDbContext db, int page, int pageSize, OrderStatus? status, CancellationToken ct)
    {
        var query = db.Orders.AsNoTracking();
        if (status.HasValue) query = query.Where(x => x.Status == status);
        var total = await query.CountAsync(ct);
        var orders = await query.OrderByDescending(x => x.CreatedAt)
            .Skip((Math.Min(page, 10000) - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        if (orders.Count > 0)
        {
            var ids = orders.Select(x => x.Id).ToArray();
            var goOrders = (await db.PaymentSagas.Where(s => ids.Contains(s.OrderId))
                .Select(s => s.OrderId).ToListAsync(ct)).ToHashSet();
            foreach (var order in orders)
                if (goOrders.Contains(order.Id)) order.PaymentRoute = "Go";
        }
        return new(orders.Select(PublicText.ForDisplay).ToArray(), total, page, pageSize);
    }

    internal static async Task<Order?> DetailsAsync(OrderDbContext db, Guid id, CancellationToken ct)
    {
        var order = await db.Orders.AsNoTracking().Include(x => x.Events.OrderBy(e => e.Id))
            .SingleOrDefaultAsync(x => x.Id == id, ct);
        if (order is null) return null;
        if (await db.PaymentSagas.AnyAsync(x => x.OrderId == id, ct)) order.PaymentRoute = "Go";
        return PublicText.ForDisplay(order);
    }

    internal static async Task<DashboardResponse> DashboardAsync(OrderDbContext db, CancellationToken ct)
    {
        var counts = await db.Orders.GroupBy(x => x.Status)
            .Select(g => new { Status = g.Key, Count = g.Count(), Value = g.Sum(x => x.UnitPrice * x.Quantity) })
            .ToListAsync(ct);
        return new(
            counts.Sum(x => x.Count),
            counts.Where(x => x.Status is OrderStatus.Pending or OrderStatus.InventoryReserved).Sum(x => x.Count),
            counts.Where(x => x.Status == OrderStatus.Completed).Sum(x => x.Count),
            counts.Where(x => x.Status == OrderStatus.Failed).Sum(x => x.Count),
            counts.Where(x => x.Status == OrderStatus.Completed).Sum(x => x.Value));
    }
}
