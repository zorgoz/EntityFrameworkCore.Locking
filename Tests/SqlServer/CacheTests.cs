using EntityFrameworkCore.Locking.SqlServer.RowLock;
using EntityFrameworkCore.Locking.SqlServer.TableLock;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EntityFrameworkCore.Locking.SqlServer.Tests;

[Trait("Tier", "Syntax")]
public sealed class CacheTests
{
    [Theory]
    [InlineData(LockCacheConfiguration.ExpirationIndicator.Absolute, false)]
    [InlineData(LockCacheConfiguration.ExpirationIndicator.Absolute, true)]
    [InlineData(LockCacheConfiguration.ExpirationIndicator.Sliding, false)]
    [InlineData(LockCacheConfiguration.ExpirationIndicator.Sliding, true)]
    public void Registration_applies_expiration_policy_to_rewrites(
        LockCacheConfiguration.ExpirationIndicator kind, bool tableLock)
    {
        using var cache = new RecordingCache();
        using var services = Register(cache, "configured", kind);
        using var context = TestContext.Offline();

        Prepare(services, context, Sql(context, tableLock));

        var entry = Assert.Single(cache.Entries);
        var interval = TimeSpan.FromMinutes(7);
        Assert.Equal(kind == LockCacheConfiguration.ExpirationIndicator.Absolute ? interval : (TimeSpan?)null,
            entry.AbsoluteExpirationRelativeToNow);
        Assert.Equal(kind == LockCacheConfiguration.ExpirationIndicator.Sliding ? interval : (TimeSpan?)null,
            entry.SlidingExpiration);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Prefix_partitions_rewrites_and_equal_prefixes_reuse_them(bool tableLock)
    {
        using var cache = new RecordingCache();
        using var first = Register(cache, "first");
        using var same = Register(cache, "first");
        using var other = Register(cache, "other");
        using var context = TestContext.Offline();
        var sql = Sql(context, tableLock);

        Prepare(first, context, sql);
        Prepare(same, context, sql);
        Assert.Single(cache.Entries);

        Prepare(other, context, sql);
        Assert.Equal(2, cache.Entries.Count);
    }

    [Fact]
    public void Cache_key_retains_provider_model_and_sql_isolation()
    {
        using var cache = new RecordingCache();
        using var services = Register(cache, "shared");
        using var first = SeparateModelContext();
        using var second = SeparateModelContext();
        var sql = Sql(first, false);
        Assert.NotSame(first.Model, second.Model);

        Prepare(services, first, sql);
        var entry = Assert.Single(cache.Entries);
        Assert.Equal(("shared", typeof(SqlLockRewriter), first.Model, sql), entry.Key);

        Prepare(services, second, sql);
        Prepare(services, first, sql + Environment.NewLine);
        Assert.Equal(3, cache.Entries.Count);
    }

    private static ServiceProvider Register(
        RecordingCache cache, string prefix,
        LockCacheConfiguration.ExpirationIndicator kind = LockCacheConfiguration.ExpirationIndicator.Sliding)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMemoryCache>(cache);
        services.AddLockInterceptor(options =>
        {
            options.ExpirationInterval = TimeSpan.FromMinutes(7);
            options.ExpirationKind = kind;
            options.KeyPrefix = prefix;
        });
        return services.BuildServiceProvider();
    }

    private static string Sql(TestContext context, bool tableLock) => tableLock
        ? context.Orders.WithTableLock(TableLockMode.Exclusive).ToQueryString()
        : context.Orders.WithRowLock(RowLockMode.Update).ToQueryString();

    private static void Prepare(IServiceProvider services, TestContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        var eventData = new CommandEventData(null!, (_, _) => string.Empty,
            command.Connection!, command, sql, context, DbCommandMethod.ExecuteReader,
            Guid.NewGuid(), Guid.NewGuid(), false, false, DateTimeOffset.UtcNow, CommandSource.LinqQuery);

        // Rewriting is cached before the transaction guard; no server is needed.
        var error = Assert.Throws<InvalidOperationException>(() =>
            services.GetRequiredService<SqlServerLockInterceptor>()
                .ReaderExecuting(command, eventData, default));
        Assert.Contains("explicit EF transaction", error.Message);
    }

    private static TestContext SeparateModelContext() => new(new DbContextOptionsBuilder<TestContext>()
        .UseSqlServer("Server=localhost;Database=syntax;Integrated Security=true;TrustServerCertificate=true")
        .ReplaceService<IModelCacheKeyFactory, SeparateModelCacheKeyFactory>()
        .Options);

    private sealed class SeparateModelCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => (context, designTime);
    }

    private sealed class RecordingCache : IMemoryCache
    {
        private readonly MemoryCache cache = new(new MemoryCacheOptions());
        internal List<ICacheEntry> Entries { get; } = [];

        public ICacheEntry CreateEntry(object key)
        {
            var entry = cache.CreateEntry(key);
            Entries.Add(entry);
            return entry;
        }

        public bool TryGetValue(object key, out object? value) => cache.TryGetValue(key, out value);
        public void Remove(object key) => cache.Remove(key);
        public void Dispose() => cache.Dispose();
    }
}
