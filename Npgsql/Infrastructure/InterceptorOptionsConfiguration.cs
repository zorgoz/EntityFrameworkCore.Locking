#if !NET8_0
using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace EntityFrameworkCore.Locking.Npgsql.Infrastructure;

/// <summary>Configures an EF Core context with an interceptor resolved from dependency injection.</summary>
/// <typeparam name="TDbContext">The EF Core context type.</typeparam>
/// <typeparam name="TInterceptor">The command interceptor type.</typeparam>
public class InterceptorOptionsConfiguration<TDbContext, TInterceptor>
    : IDbContextOptionsConfiguration<TDbContext>
        where TDbContext : DbContext
        where TInterceptor : DbCommandInterceptor
{
    /// <inheritdoc />
    public void Configure(IServiceProvider serviceProvider, DbContextOptionsBuilder optionsBuilder)
        => optionsBuilder.AddInterceptors(serviceProvider.GetRequiredService<TInterceptor>());
}
#endif
