using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace OrderFlow.Infrastructure;

public sealed class OrderDbContext(DbContextOptions<OrderDbContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderEvent> Events => Set<OrderEvent>();
    public DbSet<PaymentSaga> PaymentSagas => Set<PaymentSaga>();
    public DbSet<PaymentAdmission> PaymentAdmissions => Set<PaymentAdmission>();
    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasSequence<long>("PaymentAdmissionBudget").HasMax(20_000);
        model.Entity<Order>(e => {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.RequestId).IsUnique();
            e.HasIndex(x => x.CreatedAt);
            e.Property(x => x.CustomerName).HasMaxLength(60);
            e.Property(x => x.ProductId).HasMaxLength(40);
            e.Property(x => x.ProductName).HasMaxLength(100);
            e.Property(x => x.UnitPrice).HasPrecision(12, 2);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(30);
            e.Property(x => x.Scenario).HasConversion<string>().HasMaxLength(30);
            e.Ignore(x => x.Total);
            e.HasMany(x => x.Events).WithOne().HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<OrderEvent>(e => {
            e.HasKey(x => x.Id);
            e.Property(x => x.Type).HasMaxLength(60);
            e.Property(x => x.Description).HasMaxLength(500);
        });
        model.Entity<PaymentSaga>(e => {
            e.ToTable("PaymentSagas");
            e.HasKey(x => x.OrderId);
            e.HasOne<Order>().WithOne().HasForeignKey<PaymentSaga>(x => x.OrderId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.PaymentId).IsUnique();
            e.HasIndex(x => new { x.State, x.DeadlineAtUtc });
            e.Property(x => x.State).HasConversion<string>().HasMaxLength(30);
            e.Property(x => x.CancellationReason).HasMaxLength(64);
            e.Ignore(x => x.IsActive);
        });
        model.Entity<PaymentAdmission>(e => {
            e.ToTable("PaymentAdmissions");
            e.HasKey(x => x.RequestId);
            e.Property(x => x.RequestId).ValueGeneratedNever();
        });
        model.AddInboxStateEntity();
        model.AddOutboxMessageEntity();
        model.AddOutboxStateEntity();
    }
}
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<OrderDbContext>
{
    public OrderDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<OrderDbContext>()
        .UseNpgsql(Environment.GetEnvironmentVariable("ConnectionStrings__Database") ?? "Host=localhost;Database=orderflow;Username=unused;Password=unused").Options);
}
