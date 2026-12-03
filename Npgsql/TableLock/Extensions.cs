using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;

namespace EntityFrameworkCore.Locking.Npgsql.TableLock;

/// <summary>
/// Specifies a PostgreSQL table-level lock mode.
/// </summary>
/// <remarks>
/// These modes lock relations, even when their names contain “ROW”. The tested
/// PostgreSQL major versions are 15 through 19.
/// </remarks>
public enum TableLockMode
{
    /// <summary>Allows reads and conflicts only with <see cref="AccessExclusive"/>.</summary>
    AccessShare,
    /// <summary>Supports row-locking operations and conflicts with <see cref="Exclusive"/> and <see cref="AccessExclusive"/>.</summary>
    RowShare,
    /// <summary>Allows writes to proceed concurrently, but conflicts with share and stronger modes.</summary>
    RowExclusive,
    /// <summary>Protects against concurrent schema changes and maintenance operations.</summary>
    ShareUpdateExclusive,
    /// <summary>Prevents concurrent data changes while allowing ordinary reads.</summary>
    Share,
    /// <summary>Prevents concurrent data changes and is held by only one transaction at a time.</summary>
    ShareRowExclusive,
    /// <summary>Allows only ordinary reads by other transactions.</summary>
    Exclusive,
    /// <summary>Conflicts with every other table-lock mode and blocks ordinary reads.</summary>
    AccessExclusive
}

/// <summary>
/// Specifies which inheritance descendants are included in a table-lock request.
/// </summary>
public enum TableLockScope
{
    /// <summary>Locks the named table and its descendants. This is the PostgreSQL default.</summary>
    Descendants,
    /// <summary>Locks only the named table.</summary>
    Only
}

/// <summary>
/// Specifies how a table-lock request handles conflicting locks.
/// </summary>
public enum TableLockWaitMode
{
    /// <summary>Waits for conflicting locks to be released.</summary>
    Wait,
    /// <summary>Fails immediately if the lock cannot be acquired.</summary>
    NoWait
}

/// <summary>
/// Adds transaction-scoped PostgreSQL table-lock requests to EF Core queries.
/// </summary>
public static class Extensions
{
    /// <summary>
    /// Requests a table-level lock for the table mapped to <typeparamref name="TEntity"/>.
    /// </summary>
    /// <typeparam name="TEntity">The entity type whose mapped table is locked.</typeparam>
    /// <param name="source">The query whose root entity determines the table.</param>
    /// <param name="mode">The PostgreSQL table-lock mode to acquire.</param>
    /// <param name="scope">Whether the table's descendants are also locked.</param>
    /// <param name="waitMode">Whether to wait for conflicting locks or fail immediately.</param>
    /// <returns>A composable query carrying the table-lock request.</returns>
    /// <remarks>
    /// A configured Npgsql table-lock interceptor acquires the lock immediately before the
    /// query executes, using the same open connection and transaction. Start an explicit
    /// transaction before executing the query; PostgreSQL holds the table lock until that
    /// transaction ends. The default scope includes inheritance descendants and the default
    /// wait behavior waits for conflicting locks. The lock mode is required because
    /// PostgreSQL's native default, <see cref="TableLockMode.AccessExclusive"/>, blocks
    /// ordinary reads.
    /// </remarks>
    public static IQueryable<TEntity> WithTableLock<TEntity>(
        this IQueryable<TEntity> source,
        TableLockMode mode,
        TableLockScope scope = TableLockScope.Descendants,
        TableLockWaitMode waitMode = TableLockWaitMode.Wait)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(source);
        Validate(mode, scope, waitMode);
        return AddMarker(source, typeof(TEntity), mode, scope, waitMode);
    }

    /// <summary>
    /// Requests a table-level lock for a mapped reference or collection navigation.
    /// </summary>
    /// <typeparam name="TEntity">The root entity type of the query.</typeparam>
    /// <typeparam name="TNavigation">The navigation's reference or collection type.</typeparam>
    /// <param name="source">The query whose composition carries the lock request.</param>
    /// <param name="navigation">An expression selecting one mapped navigation.</param>
    /// <param name="mode">The PostgreSQL table-lock mode to acquire.</param>
    /// <param name="scope">Whether the table's descendants are also locked.</param>
    /// <param name="waitMode">Whether to wait for conflicting locks or fail immediately.</param>
    /// <returns>A composable query carrying the table-lock request.</returns>
    /// <remarks>
    /// A configured Npgsql table-lock interceptor acquires the lock immediately before the
    /// query executes, using the same open connection and transaction. Start an explicit
    /// transaction before executing the query; PostgreSQL holds the table lock until that
    /// transaction ends. The default scope includes inheritance descendants and the default
    /// wait behavior waits for conflicting locks.
    /// </remarks>
    public static IQueryable<TEntity> WithTableLock<TEntity, TNavigation>(
        this IQueryable<TEntity> source,
        Expression<Func<TEntity, TNavigation>> navigation,
        TableLockMode mode,
        TableLockScope scope = TableLockScope.Descendants,
        TableLockWaitMode waitMode = TableLockWaitMode.Wait)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(navigation);

        var targetType = GetNavigationEntityType(navigation);
        Validate(mode, scope, waitMode);
        return AddMarker(source, targetType, mode, scope, waitMode);
    }

    /// <summary>
    /// Requests a <see cref="TableLockMode.Share"/> lock for a stable-read transaction.
    /// </summary>
    /// <typeparam name="TEntity">The entity type whose mapped table is locked.</typeparam>
    /// <param name="source">The query whose root entity determines the table.</param>
    /// <param name="scope">Whether the table's descendants are also locked.</param>
    /// <param name="waitMode">Whether to wait for conflicting locks or fail immediately.</param>
    /// <returns>A composable query carrying the stable-read lock request.</returns>
    /// <remarks>
    /// PostgreSQL documents this pattern when a transaction must prevent concurrent data
    /// changes while it reads a stable table view. Execute inside an explicit transaction.
    /// </remarks>
    public static IQueryable<TEntity> WithTableLockForStableRead<TEntity>(
        this IQueryable<TEntity> source,
        TableLockScope scope = TableLockScope.Descendants,
        TableLockWaitMode waitMode = TableLockWaitMode.Wait)
        where TEntity : class
        => source.WithTableLock(TableLockMode.Share, scope, waitMode);

    /// <summary>
    /// Requests a <see cref="TableLockMode.ShareRowExclusive"/> lock for a transaction that
    /// will read and then modify a table.
    /// </summary>
    /// <typeparam name="TEntity">The entity type whose mapped table is locked.</typeparam>
    /// <param name="source">The query whose root entity determines the table.</param>
    /// <param name="scope">Whether the table's descendants are also locked.</param>
    /// <param name="waitMode">Whether to wait for conflicting locks or fail immediately.</param>
    /// <returns>A composable query carrying the write-oriented lock request.</returns>
    /// <remarks>
    /// PostgreSQL documents this stronger, self-exclusive mode to avoid the deadlock that can
    /// occur when two transactions both acquire <see cref="TableLockMode.Share"/> and later
    /// try to modify the same table. Execute inside an explicit transaction.
    /// </remarks>
    public static IQueryable<TEntity> WithTableLockForWrite<TEntity>(
        this IQueryable<TEntity> source,
        TableLockScope scope = TableLockScope.Descendants,
        TableLockWaitMode waitMode = TableLockWaitMode.Wait)
        where TEntity : class
        => source.WithTableLock(TableLockMode.ShareRowExclusive, scope, waitMode);

    private static IQueryable<TEntity> AddMarker<TEntity>(
        IQueryable<TEntity> source,
        Type targetType,
        TableLockMode mode,
        TableLockScope scope,
        TableLockWaitMode waitMode)
    {
        var name = targetType.FullName
            ?? throw new ArgumentException("The lock target must have a fully qualified CLR type name.");
        return source.TagWith($"ADDTABLELOCK:{name}:{(int)mode}:{(int)scope}:{(int)waitMode}");
    }

    private static Type GetNavigationEntityType<TEntity, TNavigation>(
        Expression<Func<TEntity, TNavigation>> navigation)
    {
        Expression expression = navigation.Body;
        while (expression is UnaryExpression unary)
        {
            expression = unary.Operand;
        }

        if (expression is not MemberExpression { Expression: not null } member ||
            member.Expression != navigation.Parameters[0])
        {
            throw new ArgumentException(
                "The navigation must directly select one mapped reference or collection navigation.",
                nameof(navigation));
        }

        var navigationType = typeof(TNavigation);
        if (typeof(IEnumerable).IsAssignableFrom(navigationType) && navigationType != typeof(string))
        {
            var elementType = navigationType.IsGenericType
                ? navigationType.GetGenericArguments().FirstOrDefault()
                : navigationType.GetInterfaces()
                    .FirstOrDefault(type => type.IsGenericType &&
                        type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                    ?.GetGenericArguments()[0];

            if (elementType is null || elementType == typeof(char))
            {
                throw new ArgumentException(
                    "The collection navigation element type could not be determined.",
                    nameof(navigation));
            }

            return elementType;
        }

        return navigationType;
    }

    private static void Validate(
        TableLockMode mode,
        TableLockScope scope,
        TableLockWaitMode waitMode)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        if (!Enum.IsDefined(scope))
        {
            throw new ArgumentOutOfRangeException(nameof(scope));
        }

        if (!Enum.IsDefined(waitMode))
        {
            throw new ArgumentOutOfRangeException(nameof(waitMode));
        }
    }
}
