using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using EntityFrameworkCore.Locking.Common;

namespace EntityFrameworkCore.Locking.Npgsql.RowLock;

public class LockCacheConfiguration
{
    public enum ExpirationIndicator
    {
        Absolute,
        Sliding
    }

    public TimeSpan ExpirationInterval { get; set; } = TimeSpan.FromMinutes(30);
    public ExpirationIndicator ExpirationKind { get; set; } = ExpirationIndicator.Sliding;
    public string KeyPrefix { get; set; } = "EFL";
}

public static class Configurator
{
    /// <summary>
    /// Adds lock interceptor infrastructure elements
    /// </summary>
    /// <param name="services"></param>
    /// <param name="configure"></param>
    /// <returns></returns>
    public static IServiceCollection AddLockInterceptor(this IServiceCollection services, Action<LockCacheConfiguration>? configure = null)
    {
        var cfg = new LockCacheConfiguration();

        configure?.Invoke(cfg);

        services.AddMemoryCache();
        services.TryAddSingleton<NpgsqlRowLockInterceptor>();
        services.TryAddSingleton(cfg);

        return services;
    }

    /// <summary>
    /// Adds interceptor to concrete context configuration
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="services"></param>
    /// <returns></returns>
    public static IServiceCollection AddContextLockInterceptor<T>(this IServiceCollection services)
        where T: DbContext
        => services.AddSingleton<IDbContextOptionsConfiguration<T>, LockInterceptorOptionsConfiguration<T>>();
}

public class LockInterceptorOptionsConfiguration<T>
    : InterceptorOptionsConfiguration<T, NpgsqlRowLockInterceptor> where T : DbContext;
