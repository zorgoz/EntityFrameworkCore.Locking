using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace EntityFrameworkCore.Locking.SqlServer.Tests;

internal sealed class TestContext(DbContextOptions<TestContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<Owner> Owners => Set<Owner>();
    public DbSet<Line> Lines => Set<Line>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.Entity<Order>().ToTable("Orders", "dbo");
        builder.Entity<Owner>().ToTable("Owner]s", "dbo");
        builder.Entity<Line>().ToTable("Lines", "dbo");
        builder.Entity<Order>().Property(o => o.Id).ValueGeneratedNever();
        builder.Entity<Owner>().Property(o => o.Id).ValueGeneratedNever();
        builder.Entity<Line>().Property(o => o.Id).ValueGeneratedNever();
        builder.Entity<Order>().HasOne(o => o.Owner).WithMany().HasForeignKey(o => o.OwnerId);
        builder.Entity<Order>().HasMany(o => o.Lines).WithOne().HasForeignKey(l => l.OrderId);
    }

    internal static TestContext Offline() => new(new DbContextOptionsBuilder<TestContext>()
        .UseSqlServer("Server=localhost;Database=syntax;Integrated Security=true;TrustServerCertificate=true")
        .Options);

    internal static TestContext Online(string connectionString, int compatibility, params IInterceptor[] extra) =>
        new(new DbContextOptionsBuilder<TestContext>()
            .UseSqlServer(connectionString, o => o.UseCompatibilityLevel(compatibility))
            .AddInterceptors(new SqlServerLockInterceptor(new(), new MemoryCache(new MemoryCacheOptions()),
                NullLogger<SqlServerLockInterceptor>.Instance))
            .AddInterceptors(extra)
            .Options);
}

internal sealed class Order
{
    public int Id { get; set; }
    public int? OwnerId { get; set; }
    public Owner? Owner { get; set; }
    public List<Line> Lines { get; set; } = [];
}

internal sealed class Owner
{
    public int Id { get; set; }
}

internal sealed class Line
{
    public int Id { get; set; }
    public int OrderId { get; set; }
}
