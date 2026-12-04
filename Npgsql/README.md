# EntityFrameworkCore.Locking.Npgsql

PostgreSQL-specific row and table locking extensions for EF Core 10 / .NET 10.
Engine-tested against PostgreSQL 15, 16, 17, 18, and 19.
The complete row-locking feature set requires PostgreSQL 9.5 or later, but
engine-acceptance coverage is limited to the officially supported majors above.

```csharp
using EntityFrameworkCore.Locking.Npgsql;
using EntityFrameworkCore.Locking.Npgsql.RowLock;
using EntityFrameworkCore.Locking.Npgsql.TableLock;

services.AddLockInterceptor();
services.AddDbContext<AppContext>(options => options.UseNpgsql(connectionString));
services.AddContextLockInterceptor<AppContext>();

await using var transaction = await context.Database.BeginTransactionAsync();
var orders = await context.Orders
    .WithRowLock(LockStrength.Update, WaitMode.SkipLocked)
    .WithTableLock(TableLockMode.Share, TableLockScope.Only)
    .Where(order => order.Pending)
    .ToListAsync();
await transaction.CommitAsync();
```

## Row locks

`WithRowLock` accepts:

| API value | PostgreSQL clause |
|---|---|
| `LockStrength.Update` | `FOR UPDATE` |
| `LockStrength.NoKeyUpdate` | `FOR NO KEY UPDATE` |
| `LockStrength.Share` | `FOR SHARE` |
| `LockStrength.KeyShare` | `FOR KEY SHARE` |

`WaitMode.NoWait` adds `NOWAIT`; `WaitMode.SkipLocked` adds `SKIP LOCKED`.
The default waits for incompatible locks.

`IncludeReferenceWithRowLock` includes and targets a required reference
navigation. Collection navigations are rejected: a collection `Include` normally
creates a nullable outer-join side, and PostgreSQL does not permit locking that
side. Lock collection element rows through their own `DbSet` in the same
transaction. Runtime model checks also reject recognized nullable reference
targets; they do not silently replace an outer join with an inner join.

Multiple lock requests can target the root and included reference tables.
With `AsSplitQuery`, generated reader commands are rewritten independently when
they contain a requested target. Split materialization is not one atomic graph
snapshot.

## Table locks

`WithTableLock` supports every PostgreSQL table-lock mode:

`AccessShare`, `RowShare`, `RowExclusive`, `ShareUpdateExclusive`, `Share`,
`ShareRowExclusive`, `Exclusive`, and `AccessExclusive`.

`TableLockScope.Descendants` emits the default relation-and-descendants syntax;
`TableLockScope.Only` adds `ONLY`. `TableLockWaitMode.NoWait` adds `NOWAIT`.
The navigation overload can target a mapped reference or collection element
table without adding that navigation to the query:

```csharp
var query = context.Orders
    .WithTableLock(order => order.Lines, TableLockMode.RowExclusive,
        TableLockScope.Only, TableLockWaitMode.NoWait);
```

Use `WithTableLockForStableRead` for `SHARE` mode, or
`WithTableLockForWrite` for the self-exclusive `SHARE ROW EXCLUSIVE` mode. The
interceptor executes table-lock statements on the query's connection and
transaction immediately before the reader command. The query is not itself
converted into a standalone `LOCK TABLE` query.

All locking requests require an explicit EF transaction, and locks remain held
until that transaction ends. PostgreSQL's transaction isolation and locking
rules still apply; these extensions do not substitute an isolation level or
change a query's result semantics.

## Cache configuration

Generated row- and table-lock artifacts are cached in memory. These are the
defaults:

```csharp
services.AddLockInterceptor(cache =>
{
    cache.ExpirationInterval = TimeSpan.FromMinutes(30);
    cache.ExpirationKind = LockCacheConfiguration.ExpirationIndicator.Sliding;
    cache.KeyPrefix = "EFL";
});
```

`Sliding` renews the idle lifetime on access. `Absolute` expires an entry after
the configured lifetime even if it is frequently used. `KeyPrefix` partitions
the row-lock rewrite cache while the table-lock cache retains its provider/model
isolation.

The package includes a Roslyn analyzer that warns about explicitly nullable
reference-navigation row-lock targets. Provider-generated SQL remains the
authoritative check because EF model metadata and query composition determine
the final join shape.

## Package symbols

The package uses standard .NET SDK packaging and reproducible-build settings.
Portable symbols and Source Link metadata are produced according to the
checkout's Git remote and CI/source publication configuration.

## Validation

The syntax tier runs without a database. It verifies final row-lock clauses and
tests table-lock statements against PostgreSQL's documented `LOCK` grammar.

The engine tier uses official Testcontainers PostgreSQL images for majors 15
through 19. It checks that PostgreSQL accepts the complete generated SQL and
result shapes, not lock conflict or concurrency behavior. Docker must be
available and able to pull/start every configured image; unavailable engines
fail rather than silently skipping coverage.

Run syntax tests from the repository root:

```console
dotnet test ./Tests/Npgsql/Tests.csproj --filter "FullyQualifiedName~.RowLock.|FullyQualifiedName~.TableLock.|FullyQualifiedName~NullableReferenceNavigationAnalyzerTests"
```

Run the complete matrix when Docker is available:

```console
dotnet test ./Tests/Npgsql/Tests.csproj
```

Official references:

- [SELECT locking clause](https://www.postgresql.org/docs/current/sql-select.html#SQL-FOR-UPDATE-SHARE)
- [LOCK statement](https://www.postgresql.org/docs/current/sql-lock.html)
- [Explicit locking](https://www.postgresql.org/docs/current/explicit-locking.html)
- [Npgsql](https://www.npgsql.org/)
