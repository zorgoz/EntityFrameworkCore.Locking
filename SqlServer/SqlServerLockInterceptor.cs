using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace EntityFrameworkCore.Locking.SqlServer;

internal sealed class SqlServerLockInterceptor(
    LockCacheConfiguration configuration, IMemoryCache cache, ILogger<SqlServerLockInterceptor> logger)
    : DbCommandInterceptor
{
    private sealed class ExecutionScope(LockTimeoutScope timeout)
    {
        internal LockTimeoutScope Timeout { get; } = timeout;
        internal TimeoutDataReader? Reader { get; set; }
        internal void Dispose()
        {
            if (Reader is not null) Reader.Dispose(); else Timeout.Dispose();
        }
        internal ValueTask DisposeAsync() => Reader is not null ? Reader.DisposeAsync() : Timeout.DisposeAsync();
    }

    private readonly ConcurrentDictionary<DbCommand, ExecutionScope> scopes = new();

    private RewriteResult? Prepare(DbCommand command, DbContext? context)
    {
        if (command.Connection is not null) LockTimeoutScope.EnsureAvailable(command.Connection);
        if (!SqlLockRewriter.IsTagged(command.CommandText)) return null;
        if (context?.Database.ProviderName != "Microsoft.EntityFrameworkCore.SqlServer" ||
            command.Connection is not SqlConnection)
            throw new InvalidOperationException("SQL Server locking requires the Microsoft SQL Server EF provider and SqlClient.");
        var key = (configuration.KeyPrefix, typeof(SqlLockRewriter), context.Model, command.CommandText);
        var rewrite = cache.GetOrCreate(key, entry =>
        {
            if (configuration.ExpirationKind == LockCacheConfiguration.ExpirationIndicator.Absolute)
                entry.AbsoluteExpirationRelativeToNow = configuration.ExpirationInterval;
            else
                entry.SlidingExpiration = configuration.ExpirationInterval;
            return SqlLockRewriter.Rewrite(command.CommandText, context.Model);
        }) ?? throw new InvalidOperationException("Missing SQL Server lock rewrite.");
        if (rewrite.HasLocks)
        {
            var transaction = context.Database.CurrentTransaction?.GetDbTransaction();
            if (transaction is null || !ReferenceEquals(transaction, command.Transaction))
                throw new InvalidOperationException("SQL Server lock requests require an explicit EF transaction used by the query.");
            if (rewrite.HasReadPast && transaction.IsolationLevel is not IsolationLevel.ReadCommitted and not IsolationLevel.RepeatableRead)
                throw new InvalidOperationException("READPAST requires READ COMMITTED or REPEATABLE READ isolation.");
        }
        command.CommandText = rewrite.Sql;
        return rewrite;
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        var rewrite = Prepare(command, eventData.Context);
        if (rewrite?.Timeout is int milliseconds)
            scopes[command] = new(LockTimeoutScope.Enter(new SqlTimeoutSession(command, logger), milliseconds));
        return result;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        var rewrite = Prepare(command, eventData.Context);
        if (rewrite?.Timeout is int milliseconds)
            scopes[command] = new(await LockTimeoutScope.EnterAsync(
                new SqlTimeoutSession(command, logger), milliseconds, cancellationToken).ConfigureAwait(false));
        return result;
    }

    public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
    {
        if (!scopes.TryGetValue(command, out var scope)) return result;
        scope.Reader = new TimeoutDataReader(result, scope.Timeout, () => scopes.TryRemove(command, out _));
        return scope.Reader;
    }

    public override ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default) =>
        new(ReaderExecuted(command, eventData, result));

    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData)
    {
        if (!scopes.TryRemove(command, out var scope)) return;
        try { scope.Dispose(); }
        catch (Exception cleanup) { throw new AggregateException(eventData.Exception, cleanup); }
    }

    public override async Task CommandFailedAsync(
        DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        if (!scopes.TryRemove(command, out var scope)) return;
        try { await scope.DisposeAsync().ConfigureAwait(false); }
        catch (Exception cleanup) { throw new AggregateException(eventData.Exception, cleanup); }
    }

    public override void CommandCanceled(DbCommand command, CommandEndEventData eventData)
    {
        if (!scopes.TryRemove(command, out var scope)) return;
        try { scope.Dispose(); }
        catch (Exception cleanup) { throw new AggregateException(new OperationCanceledException(), cleanup); }
    }

    public override async Task CommandCanceledAsync(
        DbCommand command, CommandEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (!scopes.TryRemove(command, out var scope)) return;
        try { await scope.DisposeAsync().ConfigureAwait(false); }
        catch (Exception cleanup) { throw new AggregateException(new OperationCanceledException(cancellationToken), cleanup); }
    }

    private static void RejectNonReader(DbCommand command)
    {
        if (command.Connection is not null) LockTimeoutScope.EnsureAvailable(command.Connection);
        if (SqlLockRewriter.IsTagged(command.CommandText))
            throw new InvalidOperationException("SQL Server locking tags support SELECT reader queries only.");
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        RejectNonReader(command);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        RejectNonReader(command);
        return new(result);
    }

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        RejectNonReader(command);
        return result;
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        RejectNonReader(command);
        return new(result);
    }
}
