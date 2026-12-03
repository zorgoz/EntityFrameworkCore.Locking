using System.Linq.Expressions;

namespace EntityFrameworkCore.Locking.SqlServer.TableLock;

/// <summary>Native SQL Server table-lock requests.</summary>
public enum TableLockMode
{
    /// <summary>TABLOCK and HOLDLOCK: shared table locking with serializable transaction semantics.</summary>
    Shared,
    /// <summary>TABLOCKX: an exclusive table lock.</summary>
    Exclusive
}

/// <summary>Tags SQL Server queries for table locking.</summary>
public static class Extensions
{
    /// <summary>Requests a transaction-scoped lock on the mapped root table.</summary>
    /// <remarks>
    /// Requires an explicit EF transaction and registered SQL Server interception. Engine-tested
    /// on SQL Server 2017, 2019, 2022, and 2025; see the package README for tested builds.
    /// Shared uses TABLOCK with HOLDLOCK (SERIALIZABLE); Exclusive uses TABLOCKX. These are not
    /// PostgreSQL table-lock modes and do not necessarily block row-versioned readers.
    /// Use the standalone WithLockTimeout API for table-level no-wait: NOWAIT does not work
    /// with TABLOCK. The target must occur unambiguously in every generated command.
    /// </remarks>
    public static IQueryable<TEntity> WithTableLock<TEntity>(
        this IQueryable<TEntity> source, TableLockMode mode) where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        return LockMetadata.Add(source, null, true, (int)mode, 0);
    }

    /// <summary>Requests table locking for one mapped reference or collection navigation.</summary>
    /// <remarks>
    /// Has the same version, transaction, timeout, and isolation requirements as the root overload.
    /// Does not include the navigation or execute a standalone LOCK TABLE command. Its mapped
    /// table must already occur unambiguously in each generated SELECT. Missing targets, including
    /// incompatible split-query shapes, are rejected rather than silently ignored.
    /// </remarks>
    public static IQueryable<TEntity> WithTableLock<TEntity, TNavigation>(this IQueryable<TEntity> source,
        Expression<Func<TEntity, TNavigation>> navigation, TableLockMode mode) where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(navigation);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        return LockMetadata.Add(source, LockMetadata.NavigationName(navigation), true, (int)mode, 0);
    }
}
