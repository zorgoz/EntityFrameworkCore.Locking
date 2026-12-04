# zorgoz.EntityFrameworkCore.Locking.SqlServer

SQL Server-specific row/key and table-locking extensions for EF Core 8 and 10
on .NET 8 and 10.
Engine-tested against SQL Server 2017 (14.0.3456.2), 2019 (15.0.4430.1),
2022 (16.0.4325.4), and 2025 (17.0.5065.9), with RCSI enabled and disabled.
Official container images are pinned by digest in the engine fixture.
No ESU-only, Azure SQL, or Synapse support is claimed.

```csharp
using EntityFrameworkCore.Locking.SqlServer;
using EntityFrameworkCore.Locking.SqlServer.RowLock;
using EntityFrameworkCore.Locking.SqlServer.TableLock;

services.AddLockInterceptor();
services.AddDbContext<AppContext>(options => options.UseSqlServer(connectionString));
services.AddContextLockInterceptor<AppContext>();

await using var transaction = await context.Database.BeginTransactionAsync();
var orders = await context.Orders
    .WithRowLock(RowLockMode.Update, RowLockWaitMode.ReadPast)
    .WithLockTimeout(TimeSpan.Zero)
    .Where(order => order.Pending)
    .ToListAsync();
await transaction.CommitAsync();
```

`WithRowLock` accepts Update (`ROWLOCK, UPDLOCK`), Exclusive (`ROWLOCK, XLOCK`),
and RepeatableRead (`ROWLOCK, REPEATABLEREAD`). Optional NoWait adds `NOWAIT`;
ReadPast adds `READPAST`. `IncludeReferenceWithRowLock` includes and targets a
mapped reference. These are native SQL Server modes, not PostgreSQL equivalents.

`WithTableLock` accepts Shared (`TABLOCK, HOLDLOCK`) or Exclusive (`TABLOCKX`).
Its navigation overload targets a table already present in the query; it does not
include that navigation or issue an independent `LOCK TABLE` command.
Shared table locking has SERIALIZABLE semantics. Use `WithLockTimeout(TimeSpan.Zero)`
for table-level no-wait: `NOWAIT` does not work with `TABLOCK`.
SQL Server can ignore hints when the query plan does not access the target table.

All lock requests require an explicit EF transaction. Locks can be on index keys
instead of rows. ROWLOCK does not prevent escalation, and cannot be used on a
clustered columnstore table. Row-versioned readers can still read committed versions.
READPAST skips row locks, not page locks, and requires compatible READ COMMITTED or
REPEATABLE READ isolation and database row-versioning settings. No isolation setting
or hint is silently substituted to make a request work.

`WithLockTimeout` is a standalone root/DbSet query tag, not a navigation option.
Accepts zero (no-wait), exact integer milliseconds up to Int32.MaxValue, or
`Timeout.InfiniteTimeSpan`. The last call wins, including A -> B -> A. Conflicting
timeouts inherited from joined query sources require an explicit final root call.
Conflicting lock requests on one physical target are rejected; identical requests coalesce.

**Caution:** LOCK_TIMEOUT is connection-wide and distinct from CommandTimeout.
The previous setting is saved for each command and restored after the reader closes,
including failures and cancellation. Dispose streaming enumerators promptly and do
not run concurrent commands on the same connection, including MARS commands.
Restoration failure is surfaced, and an unsafe connection is excluded from reuse.
Positive timeouts do not override a per-table NOWAIT hint.

Targets must resolve to one physical table and one SQL occurrence. Ambiguous self-joins,
unmapped/multi-table targets, missing navigation targets, and split-query commands
without their requested target are rejected, not silently broadened or ignored.
Nullable reference joins are not subject to PostgreSQL's outer-join restriction.
Only SELECT reader commands are supported; ExecuteUpdate/ExecuteDelete are not.
Query tags are not runtime parameters of compiled queries.

## Rewrite cache configuration

Cache options match the PostgreSQL provider. These are the defaults:

```csharp
services.AddLockInterceptor(cache =>
{
    cache.ExpirationInterval = TimeSpan.FromMinutes(30);
    cache.ExpirationKind = LockCacheConfiguration.ExpirationIndicator.Sliding;
    cache.KeyPrefix = "EFL";
});
```

`Sliding` renews the idle lifetime on access; `Absolute` expires a rewrite after
the configured interval regardless of access. The interval must be positive.
`KeyPrefix` partitions the unified row- and table-lock rewrite cache while
preserving provider, EF model, and SQL isolation. Session timeout state is never cached.

## Package symbols

The package embeds portable symbols and all source documents and uses reproducible-build
settings, including compiler metadata. Source Link URLs are generated
from the checkout's configured Git remote; publishing linked sources also requires
the corresponding commit to be available in that repository.

## Validation

Run `.\Tests\SqlServer\Test.ps1` from the repository root. The full syntax/contract
tier must pass before any engine containers start. Direct engine runs without the
gate fail explicitly. Docker must support Linux x86-64 containers; missing images
or unavailable engines fail rather than silently skipping coverage.

Tier 1 validates final SQL against Microsoft's SELECT -> FROM -> table-hint grammar
using ScriptDom, plus AST target assertions and lifecycle contracts.
Tier 2 checks acceptance/result shape and timeout restoration, not locking behavior.

Official references:

- [SELECT grammar](https://learn.microsoft.com/en-us/sql/t-sql/queries/select-transact-sql)
- [FROM grammar](https://learn.microsoft.com/en-us/sql/t-sql/queries/from-transact-sql)
- [Hints and restrictions](https://learn.microsoft.com/en-us/sql/t-sql/queries/hints-transact-sql-table)
- [LOCK_TIMEOUT](https://learn.microsoft.com/en-us/sql/t-sql/statements/set-lock-timeout-transact-sql)
- [ScriptDom](https://github.com/microsoft/SqlScriptDOM)
