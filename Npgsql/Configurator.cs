using System;
using EntityFrameworkCore.Locking.Npgsql.RowLock;
using EntityFrameworkCore.Locking.Npgsql.TableLock;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EntityFrameworkCore.Locking.Npgsql;

/// <summary>
/// Configures cache behavior shared by the PostgreSQL row- and table-lock interceptors.
/// </summary>
public sealed class LockCacheConfiguration
{
    /// <summary>Specifies the cache expiration strategy.</summary>
    public enum ExpirationIndicator
    {
        /// <summary>Expires entries at a fixed time after creation.</summary>
        Absolute,
        /// <summary>Resets the expiration interval when an entry is accessed.</summary>
        Sliding
    }

    /// <summary>Gets or sets the cache expiration interval.</summary>
    public TimeSpan ExpirationInterval { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Gets or sets the cache expiration strategy.</summary>
    public ExpirationIndicator ExpirationKind { get; set; } = ExpirationIndicator.Sliding;

    /// <summary>Gets or sets the cache key prefix used by the row-lock interceptor.</summary>
    public string KeyPrefix { get; set; } = "EFL";
}

/// <summary>
/// Registers and configures the PostgreSQL row- and table-lock interceptors.
/// </summary>
public static class Configurator
{
    /// <summary>
    /// Registers shared lock infrastructure and both independent lock interceptors.
    /// </summary>
    public static IServiceCollection AddLockInterceptor(
        this IServiceCollection services,
        Action<LockCacheConfiguration>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var configuration = new LockCacheConfiguration();
        configure?.Invoke(configuration);

        services.AddMemoryCache();
        services.TryAddSingleton(configuration);
        services.TryAddSingleton<NpgsqlRowLockInterceptor>();
        services.TryAddSingleton<NpgsqlTableLockInterceptor>();
        return services;
    }

    /// <summary>
    /// Adds both PostgreSQL lock interceptors to the options for <typeparamref name="TContext"/>.
    /// </summary>
    public static IServiceCollection AddContextLockInterceptor<TContext>(
        this IServiceCollection services)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
#if NET8_0
        services.AddDbContext<TContext>((serviceProvider, optionsBuilder) =>
            optionsBuilder.AddInterceptors(
                serviceProvider.GetRequiredService<NpgsqlRowLockInterceptor>(),
                serviceProvider.GetRequiredService<NpgsqlTableLockInterceptor>()));
        return services;
#else
        return services.AddSingleton<IDbContextOptionsConfiguration<TContext>,
            LockInterceptorOptionsConfiguration<TContext>>();
#endif
    }
}

#if !NET8_0
internal sealed class LockInterceptorOptionsConfiguration<TContext>(
    NpgsqlRowLockInterceptor rowLockInterceptor,
    NpgsqlTableLockInterceptor tableLockInterceptor)
    : IDbContextOptionsConfiguration<TContext>
    where TContext : DbContext
{
    public void Configure(IServiceProvider serviceProvider, DbContextOptionsBuilder optionsBuilder)
        => optionsBuilder.AddInterceptors(rowLockInterceptor, tableLockInterceptor);
}
#endif
