using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EntityFrameworkCore.Locking.SqlServer;

/// <summary>Controls caching of SQL Server lock-hint rewrites, never session state.</summary>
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

    /// <summary>Gets or sets the cache key prefix used for row- and table-lock rewrites.</summary>
    public string KeyPrefix { get; set; } = "EFL";
}

/// <summary>Registers SQL Server locking and scoped lock-timeout interception.</summary>
public static class Configurator
{
    /// <summary>Registers the SQL Server lock interceptor and rewrite cache.</summary>
    public static IServiceCollection AddLockInterceptor(
        this IServiceCollection services,
        Action<LockCacheConfiguration>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var configuration = new LockCacheConfiguration();
        configure?.Invoke(configuration);
        if (configuration.ExpirationInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(configure), "Cache expiration must be positive.");
        services.AddMemoryCache();
        services.TryAddSingleton(configuration);
        services.TryAddSingleton<SqlServerLockInterceptor>();
        return services;
    }

    /// <summary>Adds SQL Server lock interception to a registered context's options.</summary>
    public static IServiceCollection AddContextLockInterceptor<TContext>(this IServiceCollection services)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
#if NET8_0
        services.AddDbContext<TContext>((serviceProvider, optionsBuilder) =>
            optionsBuilder.AddInterceptors(serviceProvider.GetRequiredService<SqlServerLockInterceptor>()));
        return services;
#else
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDbContextOptionsConfiguration<TContext>,
            LockInterceptorOptionsConfiguration<TContext>>());
        return services;
#endif
    }
}

#if !NET8_0
internal sealed class LockInterceptorOptionsConfiguration<TContext>(SqlServerLockInterceptor interceptor)
    : IDbContextOptionsConfiguration<TContext> where TContext : DbContext
{
    public void Configure(IServiceProvider serviceProvider, DbContextOptionsBuilder optionsBuilder)
        => optionsBuilder.AddInterceptors(interceptor);
}
#endif
