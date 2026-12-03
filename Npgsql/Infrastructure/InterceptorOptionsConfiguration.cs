using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace EntityFrameworkCore.Locking.Npgsql.Infrastructure;

public class InterceptorOptionsConfiguration<TDbContext, TInterceptor>
    : IDbContextOptionsConfiguration<TDbContext>
        where TDbContext : DbContext
        where TInterceptor : DbCommandInterceptor
{
    public void Configure(IServiceProvider serviceProvider, DbContextOptionsBuilder optionsBuilder)
        => optionsBuilder.AddInterceptors(serviceProvider.GetRequiredService<TInterceptor>());
}
