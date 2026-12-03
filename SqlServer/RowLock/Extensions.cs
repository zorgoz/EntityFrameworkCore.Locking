using System.Collections;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace EntityFrameworkCore.Locking.SqlServer.RowLock;

/// <summary>Native SQL Server row/key lock modes, not PostgreSQL lock strengths.</summary>
public enum RowLockMode
{
    /// <summary>ROWLOCK and UPDLOCK: update locks retained until transaction completion.</summary>
    Update,
    /// <summary>ROWLOCK and XLOCK: exclusive locks retained until transaction completion.</summary>
    Exclusive,
    /// <summary>ROWLOCK and REPEATABLEREAD: retained shared locks with repeatable-read semantics.</summary>
    RepeatableRead
}

/// <summary>Controls waiting for incompatible locks on a targeted table reference.</summary>
public enum RowLockWaitMode
{
    /// <summary>No extra hint; uses the effective connection lock timeout.</summary>
    Wait,
    /// <summary>Adds NOWAIT, failing immediately on an incompatible lock.</summary>
    NoWait,
    /// <summary>
    /// Adds READPAST. Skips row locks, not page locks; requires compatible READ COMMITTED or
    /// REPEATABLE READ isolation and locking/row-versioning configuration. Not SKIP LOCKED.
    /// </summary>
    ReadPast
}

/// <summary>Tags SQL Server entity queries for transaction-scoped row/key locking.</summary>
public static class Extensions
{
    /// <summary>Requests native row/key locking for the query's mapped root table.</summary>
    /// <remarks>
    /// Requires an explicit EF transaction and registered SQL Server interception. Engine-tested
    /// on SQL Server 2017, 2019, 2022, and 2025; tested builds are listed in the package README.
    /// ROWLOCK controls granularity, not lock strength, can lock index keys, does not prevent
    /// escalation, and cannot target clustered columnstore tables. Versioned readers can still
    /// read committed versions. READPAST has isolation/RCSI prerequisites and never skips page locks.
    /// Ambiguous, absent, or multi-table targets and conflicting requests are rejected.
    /// </remarks>
    public static IQueryable<TEntity> WithRowLock<TEntity>(this IQueryable<TEntity> source,
        RowLockMode mode, RowLockWaitMode waitMode = RowLockWaitMode.Wait) where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(source);
        Validate(mode, waitMode);
        return LockMetadata.Add(source, null, false, (int)mode, (int)waitMode);
    }

    /// <summary>Includes one mapped reference and requests native row/key locking for its table.</summary>
    /// <remarks>
    /// Uses the same SQL Server versions, transaction requirements, granularity limitations, and
    /// READPAST prerequisites as WithRowLock. Nullable references are permitted; SQL Server's
    /// own join rules apply. Collection expressions are not references. A table must resolve
    /// unambiguously in each generated reader command, so split queries with absent reference
    /// targets are rejected rather than silently left unlocked.
    /// </remarks>
    public static IIncludableQueryable<TEntity, TReference> IncludeReferenceWithRowLock<TEntity, TReference>(
        this IQueryable<TEntity> source, Expression<Func<TEntity, TReference>> navigation,
        RowLockMode mode, RowLockWaitMode waitMode = RowLockWaitMode.Wait)
        where TEntity : class where TReference : class?
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(navigation);
        if (typeof(IEnumerable).IsAssignableFrom(typeof(TReference)))
            throw new ArgumentException("Select a reference, not a collection navigation.", nameof(navigation));
        Validate(mode, waitMode);
        return LockMetadata.Add(source, LockMetadata.NavigationName(navigation), false, (int)mode, (int)waitMode)
            .Include(navigation);
    }

    private static void Validate(RowLockMode mode, RowLockWaitMode wait)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (!Enum.IsDefined(wait)) throw new ArgumentOutOfRangeException(nameof(wait));
    }
}
