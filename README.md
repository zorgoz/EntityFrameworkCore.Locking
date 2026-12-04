# EntityFrameworkCore.Locking

Provider-specific row and table locking for EF Core 8 and 10 on .NET 8 and 10.

## Packages

| Provider | Package | Tested versions |
|---|---|---|
| PostgreSQL | `zorgoz.EntityFrameworkCore.Locking.Npgsql` | 15, 16, 17, 18, 19 |
| SQL Server | `zorgoz.EntityFrameworkCore.Locking.SqlServer` | 2017, 2019, 2022, 2025 |

Install the package for your database provider:

```console
dotnet add package zorgoz.EntityFrameworkCore.Locking.Npgsql
# or
dotnet add package zorgoz.EntityFrameworkCore.Locking.SqlServer
```

## Usage

Register the provider's interceptor before registering its EF Core context:

```csharp
using EntityFrameworkCore.Locking.Npgsql;
using EntityFrameworkCore.Locking.Npgsql.RowLock;
using EntityFrameworkCore.Locking.Npgsql.TableLock;

services.AddLockInterceptor();
services.AddDbContext<AppContext>(options => options.UseNpgsql(connectionString));
services.AddContextLockInterceptor<AppContext>();
```

Run locking queries inside an explicit transaction:

```csharp
await using var transaction = await context.Database.BeginTransactionAsync();

var orders = await context.Orders
    .WithRowLock(LockStrength.Update, WaitMode.SkipLocked)
    .WithTableLock(TableLockMode.Share, TableLockScope.Only)
    .Where(order => order.Pending)
    .ToListAsync();

await transaction.CommitAsync();
```

SQL Server uses provider-native names and semantics:

```csharp
using EntityFrameworkCore.Locking.SqlServer;
using EntityFrameworkCore.Locking.SqlServer.RowLock;
using EntityFrameworkCore.Locking.SqlServer.TableLock;

services.AddLockInterceptor();
services.AddDbContext<AppContext>(options => options.UseSqlServer(connectionString));
services.AddContextLockInterceptor<AppContext>();

var orders = await context.Orders
    .WithRowLock(RowLockMode.Update, RowLockWaitMode.ReadPast)
    .WithLockTimeout(TimeSpan.Zero)
    .ToListAsync();
```

See the [SQL Server package README](SqlServer/README.md) for native hint semantics,
timeout behavior, compatibility restrictions, and cache configuration.

## Notes

- Locking requires an explicit database transaction.
- APIs, SQL syntax, and concurrency semantics are provider-specific; PostgreSQL modes
  are not aliases for SQL Server hints.
- Tests verify generated syntax and acceptance by supported database engine versions;
  they do not claim database concurrency behavior.

## License

MIT
