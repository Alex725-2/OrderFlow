using OrderFlow.Infrastructure;

namespace OrderFlow.Api;

internal sealed record OrderPageResponse(IReadOnlyList<Order> Items, int Total, int Page, int PageSize);
internal sealed record DashboardResponse(int Total, int Processing, int Completed, int Failed, decimal Revenue);
