using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO.Hashing;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EntityFrameworkCore.Locking.Npgsql.Infrastructure;
using EntityFrameworkCore.Locking.Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace EntityFrameworkCore.Locking.Npgsql.TableLock;

internal sealed class NpgsqlTableLockInterceptor : DbCommandInterceptor
{
    private readonly LockCacheConfiguration configuration;
    private readonly IMemoryCache cache;
    private readonly ILogger<NpgsqlTableLockInterceptor> logger;

    public NpgsqlTableLockInterceptor(
        ILogger<NpgsqlTableLockInterceptor> logger,
        LockCacheConfiguration configuration,
        IMemoryCache cache)
    {
        this.logger = logger;
        this.configuration = configuration;
        this.cache = cache;
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        AcquireLocks(command, eventData.Context);
        return result;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        await AcquireLocksAsync(command, eventData.Context, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private void AcquireLocks(DbCommand command, DbContext? context)
    {
        if (!command.CommandText.Contains("-- ADDTABLELOCK:", StringComparison.Ordinal))
        {
            return;
        }

        var lockCommands = ResolveLockCommands(command, context);
        if (lockCommands.Count == 0)
        {
            return;
        }

        foreach (var lockCommandText in lockCommands)
        {
            using var lockCommand = CreateLockCommand(command, lockCommandText);
            logger.LogDebug("Acquiring PostgreSQL table lock with command '{Command}'", lockCommand.CommandText);
            lockCommand.ExecuteNonQuery();
        }
    }

    private async Task AcquireLocksAsync(
        DbCommand command,
        DbContext? context,
        CancellationToken cancellationToken)
    {
        if (!command.CommandText.Contains("-- ADDTABLELOCK:", StringComparison.Ordinal))
        {
            return;
        }

        var lockCommands = ResolveLockCommands(command, context);
        if (lockCommands.Count == 0)
        {
            return;
        }

        foreach (var lockCommandText in lockCommands)
        {
            await using var lockCommand = CreateLockCommand(command, lockCommandText);
            logger.LogDebug("Acquiring PostgreSQL table lock with command '{Command}'", lockCommand.CommandText);
            await lockCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private List<string> ResolveLockCommands(DbCommand command, DbContext? context)
    {
        if (context is null)
        {
            throw new InvalidOperationException("A DbContext is required to resolve the table-lock target.");
        }

        if (command.Connection?.GetType().Name != "NpgsqlConnection")
        {
            throw new InvalidOperationException("The table-lock interceptor requires an Npgsql connection.");
        }

        var transaction = context.Database.CurrentTransaction?.GetDbTransaction();
        if (transaction is null || !ReferenceEquals(transaction, command.Transaction))
        {
            throw new InvalidOperationException(
                "PostgreSQL table locks require an explicit EF Core transaction that is also used by the query.");
        }

        var cacheKey = CreateCacheKey(command.CommandText, context.GetType());
        return cache.GetOrCreate(cacheKey, entry =>
        {
            if (configuration.ExpirationKind == LockCacheConfiguration.ExpirationIndicator.Absolute)
            {
                entry.AbsoluteExpirationRelativeToNow = configuration.ExpirationInterval;
            }
            else
            {
                entry.SlidingExpiration = configuration.ExpirationInterval;
            }

            return GenerateLockCommands(command.CommandText, context);
        }) ?? [];
    }

    internal static List<string> GenerateLockCommands(string commandText, DbContext context) =>
        ParseRequests(commandText, context)
            .Select(RenderLockCommand)
            .ToList();

    private static string CreateCacheKey(string commandText, Type contextType)
    {
        var hash = XxHash128.Hash(Encoding.UTF8.GetBytes(commandText)).ToHexString();
        return $"TABLE:{contextType.GUID:N}:{hash}";
    }

    private static List<LockRequest> ParseRequests(string commandText, DbContext context)
    {
        var sqlGenerationHelper = context.GetService<ISqlGenerationHelper>();
        var requests = new List<LockRequest>();

        foreach (var line in commandText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var marker = line.TrimStart();
            if (!marker.StartsWith("-- ADDTABLELOCK:", StringComparison.Ordinal))
            {
                continue;
            }

            var parts = marker["-- ADDTABLELOCK:".Length..].Split(':');
            if (parts.Length != 4 ||
                !Enum.TryParse<TableLockMode>(parts[1], out var mode) ||
                !Enum.IsDefined(mode) ||
                !Enum.TryParse<TableLockScope>(parts[2], out var scope) ||
                !Enum.IsDefined(scope) ||
                !Enum.TryParse<TableLockWaitMode>(parts[3], out var waitMode) ||
                !Enum.IsDefined(waitMode))
            {
                throw new InvalidOperationException("Invalid PostgreSQL table-lock query marker.");
            }

            var entityType = context.Model.FindEntityType(parts[0])
                ?? throw new InvalidOperationException($"Table-lock entity type '{parts[0]}' was not found in the EF Core model.");
            var tableName = entityType.GetTableName()
                ?? throw new InvalidOperationException($"Entity type '{parts[0]}' is not mapped to a table.");

            requests.Add(new LockRequest(
                sqlGenerationHelper.DelimitIdentifier(tableName, entityType.GetSchema()),
                mode,
                scope,
                waitMode));
        }

        return requests;
    }

    private static DbCommand CreateLockCommand(DbCommand queryCommand, string commandText)
    {
        var lockCommand = queryCommand.Connection!.CreateCommand();
        lockCommand.Transaction = queryCommand.Transaction;
        lockCommand.CommandText = commandText;
        return lockCommand;
    }

    private static string RenderLockCommand(LockRequest request)
    {
        var scope = request.Scope == TableLockScope.Only ? "ONLY " : string.Empty;
        var descendants = request.Scope == TableLockScope.Descendants ? "*" : string.Empty;
        return $"LOCK TABLE {scope}{request.TableName}{descendants} IN {ModeSql[request.Mode]} MODE" +
            (request.WaitMode == TableLockWaitMode.NoWait ? " NOWAIT" : string.Empty);
    }

    private static readonly IReadOnlyDictionary<TableLockMode, string> ModeSql =
        new Dictionary<TableLockMode, string>
        {
            [TableLockMode.AccessShare] = "ACCESS SHARE",
            [TableLockMode.RowShare] = "ROW SHARE",
            [TableLockMode.RowExclusive] = "ROW EXCLUSIVE",
            [TableLockMode.ShareUpdateExclusive] = "SHARE UPDATE EXCLUSIVE",
            [TableLockMode.Share] = "SHARE",
            [TableLockMode.ShareRowExclusive] = "SHARE ROW EXCLUSIVE",
            [TableLockMode.Exclusive] = "EXCLUSIVE",
            [TableLockMode.AccessExclusive] = "ACCESS EXCLUSIVE"
        };

    private sealed record LockRequest(
        string TableName,
        TableLockMode Mode,
        TableLockScope Scope,
        TableLockWaitMode WaitMode);
}
