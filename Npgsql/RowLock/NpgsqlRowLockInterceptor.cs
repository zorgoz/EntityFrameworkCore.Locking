using System;
using System.Data.Common;
using System.Threading.Tasks;
using System.Threading;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using System.Linq;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using System.IO.Hashing;
using EntityFrameworkCore.Locking.Npgsql.Infrastructure;
using EntityFrameworkCore.Locking.Npgsql;

namespace EntityFrameworkCore.Locking.Npgsql.RowLock;

internal static partial class Loggers
{
    [LoggerMessage(LogLevel.Debug, "Lock interceptor initialized")]
    public static partial void Initialized(ILogger logger);
    
    [LoggerMessage(LogLevel.Debug, "Interceptor hit with command '{command}'")]
    public static partial void Hit(ILogger logger, string command);
    
    [LoggerMessage(LogLevel.Debug, "Interceptor skipped command '{command}'")]
    public static partial void Skipped(ILogger logger, string command);
    
    [LoggerMessage(LogLevel.Trace, "Interceptor with key '{key}' served from cache: {fromCache}")]
    public static partial void Served(ILogger logger, string key, bool fromCache);
}

/// <summary>Rewrites tagged Npgsql reader commands to add PostgreSQL row-lock clauses.</summary>
public sealed class NpgsqlRowLockInterceptor : DbCommandInterceptor
{
    private static readonly Dictionary<LockStrength, string> strengths =
        new()
        {
            [LockStrength.Update] = "FOR UPDATE",
            [LockStrength.Share] = "FOR SHARE",
            [LockStrength.NoKeyUpdate] = "FOR NO KEY UPDATE",
            [LockStrength.KeyShare] = "FOR KEY SHARE"
        };

    private static readonly Dictionary<WaitMode, string> waitModes =
        new()
        {
            [WaitMode.NoWait] = "NOWAIT",
            [WaitMode.SkipLocked] = "SKIP LOCKED"
        };
    private readonly ILogger<NpgsqlRowLockInterceptor> logger;
    private readonly LockCacheConfiguration configuration;
    private readonly IMemoryCache cache;

    private static readonly Regex selectScope = new(@"\(?\s*\bSELECT\b.+?FROM", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.ExplicitCapture | RegexOptions.Singleline);
    private static readonly Regex tableUsage = new(@"(?:(?<from>FROM)|(?:(?<joinKind>LEFT|RIGHT|FULL|INNER)\s+)?(?:OUTER\s+)?(?<join>JOIN))\s+(?<tn>(?:""[^""]+""|\w+)(?:\.(?:""[^""]+""|\w+))?)(?:\s+AS\s+(?<alias>(?:""[^""]+""|\w+)))?", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.NonBacktracking | RegexOptions.ExplicitCapture | RegexOptions.Singleline);

    /// <summary>Initializes a row-lock interceptor.</summary>
    /// <param name="logger">The logger used for rewrite diagnostics.</param>
    /// <param name="configuration">The cache configuration.</param>
    /// <param name="cache">The rewrite cache.</param>
    public NpgsqlRowLockInterceptor(
        ILogger<NpgsqlRowLockInterceptor> logger,
        LockCacheConfiguration configuration,
        IMemoryCache cache
        )
    {
        Loggers.Initialized(logger);
        this.logger = logger;
        this.configuration = configuration;
        this.cache = cache;
    }

    /// <inheritdoc />
    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        ModifyCommand(command, eventData.Context);

        return result;
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        ModifyCommand(command, eventData.Context);

        return new ValueTask<InterceptionResult<DbDataReader>>(result);
    }

    private class LockDefinition(LockStrength lockStrength, WaitMode waitMode)
    {
        public LockStrength Strength { get; } = lockStrength;
        public WaitMode WaitMode { get; } = waitMode;
        public string? Alias { get; set; }
    }
    private class TableReference(LockDefinition firstLock)
    {
        public List<LockDefinition> Locks { get; } = [firstLock];
        public int Count { get; set; }
    }

    private void ModifyCommand(DbCommand command, DbContext? dbContext)
    {
        Loggers.Hit(logger, command.CommandText);

        if (!command.CommandText.Contains("-- ADDLOCK:"))
        {
            Loggers.Skipped(logger, command.CommandText);
            return;
        }

        if (dbContext is null) throw new InvalidOperationException("Cannot continue without dbContext");

        if (dbContext.Database.GetDbConnection().GetType().Name != "NpgsqlConnection") throw new InvalidOperationException("This interceptor is for NpgSql driver only!");

        var hash = XxHash128.Hash(Encoding.UTF8.GetBytes(command.CommandText));
        var cacheKey = $"{configuration.KeyPrefix}:{dbContext.GetType().GUID:N}:{hash.ToHexString()}";

        bool cached = true;
        var modified = cache.GetOrCreate(cacheKey, entry =>
        {
            if (configuration.ExpirationKind == LockCacheConfiguration.ExpirationIndicator.Absolute)
            {
                entry.AbsoluteExpirationRelativeToNow = configuration.ExpirationInterval;
            }
            else
            {
                entry.SlidingExpiration = configuration.ExpirationInterval;
            }

            cached = false;

            return GetModifiedCommand(command, dbContext);
        });

        command.CommandText = modified;

        Loggers.Served(logger, cacheKey, cached);
    }

    private static string GetModifiedCommand(DbCommand command, DbContext dbContext)
    {
        var sqlGenerationHelper = dbContext.GetService<ISqlGenerationHelper>();

        Dictionary<string, TableReference> definitions = [];

        var lastTagEnd = -1;
        foreach (var line in command.CommandText.SpanSplit('\n'))
        {
            if (line.Token.StartsWith("-- ")) lastTagEnd = line.StartIndex + line.Token.Length;

            if (line.Token.StartsWith("-- ADDLOCK:"))
            {
                var i = 0;
                ReadOnlySpan<char> entity = default!;
                LockStrength strength = LockStrength.None;
                WaitMode waitMode = WaitMode.None;

                foreach (var token in line.Token.SpanSplit(':'))
                {
                    switch (i)
                    {
                        case 0: // ADDLOCK
                            break;
                        case 1: // entity
                            entity = token;
                            break;
                        case 2: // strength
                            strength = (LockStrength)int.Parse(token.Token);
                            break;
                        case 3: // waitMode
                            waitMode = (WaitMode)int.Parse(token.Token);
                            break;
                        default:
                            throw new InvalidOperationException("Invalid ADDLOCK directive");
                    }

                    i++;
                }

                if (i < 4) throw new InvalidOperationException("Invalid ADDLOCK directive");

                var entityType = dbContext.Model.FindEntityType(entity.ToString()) ?? throw new InvalidOperationException($"Entity type {entity} not found");
                var tableName = entityType.GetTableName() ?? throw new InvalidOperationException($"Entity {entity} is not mapped to a table");

                var qualifiedTableName = sqlGenerationHelper.DelimitIdentifier(tableName, entityType.GetSchema());

                if (definitions.TryGetValue(qualifiedTableName, out var references) && references is not null)
                {
                    references.Locks.Add(new LockDefinition(strength, waitMode));
                }
                else
                {
                    definitions[qualifiedTableName] = new TableReference(new LockDefinition(strength, waitMode));
                }
            }
        }

        if (definitions.Count == 0) return command.CommandText;

        var commandOnly = command.CommandText;
        Dictionary<(int start, int end), bool> scopes = [];

        foreach (var scope in selectScope.Matches(commandOnly).Cast<Match>())
        {
            int scopeStart = 0, scopeEnd = 0;

            if (scope.ValueSpan[0] == '(')
            {
                scopeStart = scope.Index + 1;
                // find the matching closing parenthesis
                int depth = 1;
                for (int i = scope.Index + 1; i < commandOnly.Length; i++)
                {
                    if (commandOnly[i] == '(')
                    {
                        depth++;
                    }
                    else if (commandOnly[i] == ')')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            scopeEnd = i - 1;
                            break;
                        }
                    }
                }
            }
            else
            {
                scopeStart = scope.Index;
                scopeEnd = commandOnly.Length;
            }

            scopes.Add((scopeStart, scopeEnd), false);
        }

        SortedDictionary<int, List<LockDefinition>> positional = [];

        foreach(var scope in scopes.OrderByDescending(x => x.Key.start))
        {
            var scopeSql = commandOnly[scope.Key.start..scope.Key.end];
            var hasFullOrRightOuterJoin = Regex.IsMatch(
                scopeSql,
                @"\b(?:RIGHT|FULL)(?:\s+OUTER)?\s+JOIN\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            // gather applicable lock based on scope end in text            
            foreach (var table in tableUsage.Matches(scopeSql).Cast<Match>())
            {
                var tableIndex = scope.Key.start + table.Index;
                if (scopes.Any(x =>
                    x.Key != scope.Key &&
                    x.Value &&
                    tableIndex >= x.Key.start &&
                    tableIndex <= x.Key.end))
                {
                    continue;
                }

                if (!definitions.TryGetValue(table.Groups["tn"].Value, out var references)) continue; // not a table we're interested in

                var joinKind = table.Groups["joinKind"].Value;
                if (hasFullOrRightOuterJoin ||
                    joinKind.Equals("LEFT", StringComparison.OrdinalIgnoreCase) ||
                    joinKind.Equals("FULL", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Cannot lock table {table.Groups["tn"].Value} through alias '{table.Groups["alias"].Value}': " +
                        "the generated SQL places or may place the target on the nullable side of an outer join. " +
                        "Query and lock that entity through its DbSet in the same transaction.");
                }

                var idx = references.Count++;
                var alias = table.Groups["alias"].Value;
                references.Locks[idx].Alias = alias.Length > 0 ? alias : null;

                if (positional.TryGetValue(scope.Key.end, out var locks))
                {
                    locks.Add(references.Locks[idx]);
                }
                else
                {
                    positional[scope.Key.end] = [references.Locks[idx]];
                }

                scopes[scope.Key] = true;
            }
        }

        // create new query
        int lastPos = 0;
        StringBuilder newQuery = new();
        foreach (var locksInPosition in positional)
        {
            newQuery.Append(commandOnly[lastPos..locksInPosition.Key]);

            foreach (var lockDef in locksInPosition.Value)
            {
                newQuery.AppendLine();
                newQuery.Append(strengths[lockDef.Strength]);
                if (lockDef.Alias is not null)
                {
                    newQuery.Append($" OF {lockDef.Alias}");
                }
                if (lockDef.WaitMode != WaitMode.None)
                {
                    newQuery.Append(' ');
                    newQuery.Append(waitModes[lockDef.WaitMode]);
                }
            }

            lastPos = locksInPosition.Key + 1;
        }

        if (lastPos < commandOnly.Length) newQuery.Append(commandOnly[lastPos..]);

        return newQuery.ToString();
    }
}
