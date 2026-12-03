using System;
using System.Collections;
using System.Linq.Expressions;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace EntityFrameworkCore.Locking.Npgsql.RowLock;

/// <summary>
/// Specifies the PostgreSQL row-lock mode applied to rows matched by a query.
/// </summary>
/// <remarks>
/// A value other than <see cref="None"/> is translated to the corresponding PostgreSQL
/// <c>FOR</c> locking clause when the command is executed by the configured interceptor.
/// The complete locking feature set is supported on PostgreSQL 9.5 and later.
/// </remarks>
public enum LockStrength
{
    /// <summary>
    /// Indicates that no lock strength has been selected.
    /// </summary>
    /// <remarks>
    /// This value is reserved as an unset/default marker and is not a valid argument to
    /// <see cref="Extensions.WithRowLock{TEntity}(DbSet{TEntity}, LockStrength, WaitMode)"/>.
    /// </remarks>
    None = 0,

    /// <summary>
    /// Requests the strongest row lock, corresponding to <c>FOR UPDATE</c>.
    /// </summary>
    /// <remarks>
    /// The lock prevents concurrent transactions from updating, deleting, or otherwise
    /// taking an incompatible lock on the selected rows.
    /// </remarks>
    Update,

    /// <summary>
    /// Requests an exclusive row lock that permits compatible key-share locks, corresponding
    /// to <c>FOR NO KEY UPDATE</c>.
    /// </summary>
    /// <remarks>
    /// The complete locking feature set is supported on PostgreSQL 9.5 and later. This mode is
    /// commonly used by updates that do not modify key columns.
    /// </remarks>
    NoKeyUpdate,

    /// <summary>
    /// Requests a shared row lock, corresponding to <c>FOR SHARE</c>.
    /// </summary>
    /// <remarks>
    /// The lock prevents concurrent updates or deletes while allowing compatible share and
    /// key-share locks.
    /// </remarks>
    Share,

    /// <summary>
    /// Requests the weakest row lock, corresponding to <c>FOR KEY SHARE</c>.
    /// </summary>
    /// <remarks>
    /// The complete locking feature set is supported on PostgreSQL 9.5 and later. This mode blocks
    /// changes to key columns while permitting transactions that take
    /// <see cref="NoKeyUpdate"/> locks.
    /// </remarks>
    KeyShare
}

/// <summary>
/// Specifies how a PostgreSQL row-lock request handles rows that are already locked by
/// another transaction.
/// </summary>
/// <remarks>
/// The selected mode is applied in addition to the <see cref="LockStrength"/> when the
/// interceptor appends the PostgreSQL locking clause.
/// The complete locking feature set, including <see cref="SkipLocked"/>, is supported on
/// PostgreSQL 9.5 and later.
/// </remarks>
public enum WaitMode
{
    /// <summary>
    /// Waits for an incompatible row lock to be released.
    /// </summary>
    None = 0,

    /// <summary>
    /// Fails immediately when an incompatible row lock is encountered, corresponding to
    /// <c>NOWAIT</c>.
    /// </summary>
    NoWait,

    /// <summary>
    /// Excludes rows that are currently locked by an incompatible transaction, corresponding
    /// to <c>SKIP LOCKED</c>.
    /// </summary>
    /// <remarks>
    /// The complete locking feature set is supported on PostgreSQL 9.5 and later. Query ordering
    /// and result order can affect which currently unlocked rows are returned, so this mode is
    /// not suitable when a complete result set must be guaranteed.
    /// </remarks>
    SkipLocked
}

/// <summary>
/// Provides extensions that request PostgreSQL row locking for Entity Framework Core queries.
/// </summary>
public static class Extensions
{
    /// <summary>
    /// Tags a query over a <see cref="DbSet{TEntity}"/> so the interceptor locks its entity rows.
    /// </summary>
    /// <typeparam name="TEntity">The entity type whose mapped table rows are locked.</typeparam>
    /// <param name="dbSet">The entity set that starts the query.</param>
    /// <param name="lockStrength">The PostgreSQL row-lock strength to request.</param>
    /// <param name="waitMode">
    /// The behavior to use when an incompatible lock is already held. The default is to wait.
    /// </param>
    /// <returns>A query that carries the row-lock tag and can be composed further.</returns>
    /// <remarks>
    /// The lock is applied only if the row-lock interceptor and the context options configuration
    /// are registered. It is acquired when the query executes, so the operation should run inside
    /// a transaction; PostgreSQL releases the lock when that transaction ends. This method targets
    /// <typeparamref name="TEntity"/> and does not execute the query itself. When EF Core forks a
    /// query with <c>AsSplitQuery</c>, the interceptor applies the lock to every generated reader
    /// command that contains the target table.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="dbSet"/> is <see langword="null"/>.
    /// </exception>
    public static IQueryable<TEntity> WithRowLock<TEntity>(this DbSet<TEntity> dbSet, LockStrength lockStrength, WaitMode waitMode = WaitMode.None)
        where TEntity: class
    {
        return dbSet.TagWith($"ADDLOCK:{typeof(TEntity).FullName}:{(int)lockStrength}:{(int)waitMode}");
    }

    /// <summary>
    /// Tags a composed query so the interceptor locks rows from its root entity table.
    /// </summary>
    /// <typeparam name="TEntity">The root entity type whose mapped table rows are locked.</typeparam>
    /// <param name="source">The query that supplies the root entity.</param>
    /// <param name="lockStrength">The PostgreSQL row-lock strength to request.</param>
    /// <param name="waitMode">The behavior when an incompatible row lock is already held.</param>
    /// <returns>A query that carries the row-lock tag and can be composed further.</returns>
    public static IQueryable<TEntity> WithRowLock<TEntity>(
        this IQueryable<TEntity> source,
        LockStrength lockStrength,
        WaitMode waitMode = WaitMode.None)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.TagWith($"ADDLOCK:{typeof(TEntity).FullName}:{(int)lockStrength}:{(int)waitMode}");
    }

    /// <summary>
    /// Includes a reference navigation and requests a PostgreSQL row lock for that referenced
    /// entity.
    /// </summary>
    /// <typeparam name="TEntity">The root entity type of the query.</typeparam>
    /// <typeparam name="TReference">The referenced entity type whose rows are locked.</typeparam>
    /// <param name="source">The query that supplies the root entity.</param>
    /// <param name="navigation">An expression selecting one reference navigation.</param>
    /// <param name="lockStrength">The PostgreSQL row-lock strength to request.</param>
    /// <param name="waitMode">
    /// The behavior to use when an incompatible lock is already held. The default is to wait.
    /// </param>
    /// <returns>
    /// An includable query whose next <c>ThenInclude</c> can continue from
    /// <typeparamref name="TReference"/>.
    /// </returns>
    /// <remarks>
    /// <para>
    /// This operation is intentionally reference-only. A collection expression is rejected before
    /// EF Core translates the query because collection <c>Include</c> normally produces a nullable
    /// outer-join side, and PostgreSQL does not permit row locking that side. Lock collection
    /// element rows through <see cref="WithRowLock{TEntity}(DbSet{TEntity}, LockStrength, WaitMode)"/>
    /// on their own <see cref="DbSet{TEntity}"/> in the same transaction.
    /// </para>
    /// <para>
    /// EF Core determines INNER versus OUTER join shape from the finalized runtime model and query
    /// composition, not from C# type arguments or nullable annotations alone. A reference declared
    /// non-nullable may still translate to an outer join through model configuration, and a
    /// nullable annotation is advisory rather than a complete definition of EF relationship
    /// requiredness. The Npgsql analyzer therefore reports only a warning for an explicitly
    /// nullable reference expression. The row-lock interceptor performs an additional check after
    /// SQL generation and rejects recognized nullable outer-join lock targets before PostgreSQL
    /// receives the command.
    /// </para>
    /// <para>
    /// If model metadata, provider translation, nesting, or later query composition creates a
    /// shape not recognized by the interceptor's outer-join guard, PostgreSQL can still reject the
    /// command. The method does not perform a complete SQL parse and does not silently convert a
    /// LEFT JOIN to an INNER JOIN, because doing so would discard root rows and change semantics.
    /// With <c>AsSplitQuery</c>, EF Core propagates the request to the reader commands for which
    /// it is generated; the interceptor applies the requested lock in every such command that
    /// contains the target table. This locks the target relation on a per-command basis and does
    /// not make a split materialization into one atomic graph snapshot.
    /// </para>
    /// <para>
    /// Execute the query inside a transaction. PostgreSQL holds row locks until that transaction
    /// ends. Normal transaction isolation rules apply; materializing or composing multiple
    /// commands does not make them one atomic graph snapshot.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="source"/> or <paramref name="navigation"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="navigation"/> selects a collection rather than a reference entity.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Final provider SQL places the target on a nullable outer-join side recognized by the
    /// interceptor, or the target cannot be resolved safely.
    /// </exception>
    public static IIncludableQueryable<TEntity, TReference> IncludeReferenceWithRowLock<TEntity, TReference>(
        this IQueryable<TEntity> source,
        Expression<Func<TEntity, TReference>> navigation,
        LockStrength lockStrength,
        WaitMode waitMode = WaitMode.None)
        where TEntity : class
        where TReference : class?
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(navigation);

        if (typeof(IEnumerable).IsAssignableFrom(typeof(TReference)) && typeof(TReference) != typeof(string))
        {
            throw new ArgumentException(
                $"Navigation type {typeof(TReference).Name} is a collection and cannot be row-locked through a single-query Include. Lock the element type through its DbSet in the same transaction.",
                nameof(navigation));
        }

        var tagged = source.TagWith($"ADDLOCK:{typeof(TReference).FullName}:{(int)lockStrength}:{(int)waitMode}");
        return tagged.Include(navigation);
    }
}
