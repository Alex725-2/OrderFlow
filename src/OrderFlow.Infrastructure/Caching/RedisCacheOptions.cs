namespace OrderFlow.Infrastructure.Caching;

public sealed class RedisCacheOptions
{
    public bool Enabled { get; set; }
    public string? ConnectionString { get; set; }
    public string KeyPrefix { get; set; } = "orderflow:v1:";
    public int DashboardTtlSeconds { get; set; } = 10;
    public int OrdersListTtlSeconds { get; set; } = 10;
    public int OrderDetailsTtlSeconds { get; set; } = 15;
    public int TtlJitterPercent { get; set; } = 20;
    public int ConnectTimeoutMs { get; set; } = 1000;
    public int OperationTimeoutMs { get; set; } = 250;
    public int FailureThreshold { get; set; } = 3;
    public int BypassSeconds { get; set; } = 10;
    public int LockTtlMs { get; set; } = 3000;
    public int LockWaitMs { get; set; } = 200;
    public int LockPollMs { get; set; } = 25;
}
