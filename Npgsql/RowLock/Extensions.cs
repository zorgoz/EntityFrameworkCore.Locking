using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace EntityFrameworkCore.Locking.Npgsql.RowLock;

public enum LockStrength
{
    None = 0,
    Update,
    NoKeyUpdate,
    Share,
    KeyShare
}

public enum WaitMode
{
    None = 0,
    NoWait,
    SkipLocked
}

public static class Extensions
{
    public static IQueryable<TEntity> WithRowLock<TEntity>(this DbSet<TEntity> dbSet, LockStrength lockStrength, WaitMode waitMode = WaitMode.None) 
        where TEntity: class
    {
        return dbSet.TagWith($"ADDLOCK:{typeof(TEntity).FullName}:{(int)lockStrength}:{(int)waitMode}");
    }

    public static IQueryable<TEntity> WithRowLock<TEntity, T>(this IIncludableQueryable<TEntity, T> dbSet, LockStrength lockStrength, WaitMode waitMode = WaitMode.None) 
        where T : class
        where TEntity : class
    {
        return dbSet.TagWith($"ADDLOCK:{typeof(T).FullName}:{(int)lockStrength}:{(int)waitMode}");
    }

    public static IQueryable<TEntity> WithRowLock<TEntity, T, TOther>(this IIncludableQueryable<TEntity, T> dbSet, LockStrength lockStrength, WaitMode waitMode = WaitMode.None) 
        where T : class, ICollection<TOther>
        where TEntity : class
    {
        return dbSet.TagWith($"ADDLOCK:{typeof(TOther).FullName}:{(int)lockStrength}:{(int)waitMode}");
    }
}
