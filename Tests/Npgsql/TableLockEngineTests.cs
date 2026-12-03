using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using EntityFrameworkCore.Locking.Npgsql;
using EntityFrameworkCore.Locking.Npgsql.RowLock;
using EntityFrameworkCore.Locking.Npgsql.TableLock;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace EntityFrameworkCore.Locking.Npgsql.Tests.Npgsql;

[Collection(PostgreSqlEngineCollection.Name)]
public sealed class TableLockEngineTests(PostgreSqlEngineFixture fixture)
{
    private static readonly IReadOnlyDictionary<TableLockMode, string> ServerModes =
        new Dictionary<TableLockMode, string>
        {
            [TableLockMode.AccessShare] = "AccessShareLock",
            [TableLockMode.RowShare] = "RowShareLock",
            [TableLockMode.RowExclusive] = "RowExclusiveLock",
            [TableLockMode.ShareUpdateExclusive] = "ShareUpdateExclusiveLock",
            [TableLockMode.Share] = "ShareLock",
            [TableLockMode.ShareRowExclusive] = "ShareRowExclusiveLock",
            [TableLockMode.Exclusive] = "ExclusiveLock",
            [TableLockMode.AccessExclusive] = "AccessExclusiveLock"
        };

    [Theory]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    public async Task PostgreSql_accepts_all_table_lock_modes(int majorVersion)
    {
        await using var provider = CreateProvider(fixture.ConnectionString(majorVersion.ToString()));
        await using var context = provider.GetRequiredService<TableLockContext>();
        VerifySyntaxTier(context);

        await context.Database.OpenConnectionAsync();
        await context.Database.ExecuteSqlRawAsync(
            """
            CREATE TEMP TABLE "TableLockRows" ("Id" integer PRIMARY KEY, "OwnerId" integer NULL);
            INSERT INTO "TableLockRows" ("Id") VALUES (1);
            """);

        await using var transaction = await context.Database.BeginTransactionAsync();
        Assert.Equal(majorVersion, ((NpgsqlConnection)context.Database.GetDbConnection()).PostgreSqlVersion.Major);

        foreach (var (mode, serverMode) in ServerModes)
        {
            var waitMode = mode == TableLockMode.AccessExclusive
                ? TableLockWaitMode.NoWait
                : TableLockWaitMode.Wait;
            var rows = await context.TableLockRows
                .WithTableLock(mode, TableLockScope.Only, waitMode)
                .Where(row => row.Id == 1)
                .ToListAsync();

            Assert.Single(rows);
            Assert.True(
                await HoldsLockAsync(context, "TableLockRows", serverMode),
                $"PostgreSQL did not report {serverMode} for {mode}.");
        }

        await transaction.RollbackAsync();
    }

    [Theory]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    public async Task Scope_controls_descendant_table_locks(int majorVersion)
    {
        await using var provider = CreateProvider(fixture.ConnectionString(majorVersion.ToString()));
        await using var context = provider.GetRequiredService<TableLockContext>();
        VerifySyntaxTier(context);

        await context.Database.OpenConnectionAsync();
        await context.Database.ExecuteSqlRawAsync(
            """
            CREATE TEMP TABLE "TableLockRows" ("Id" integer PRIMARY KEY, "OwnerId" integer NULL);
            CREATE TEMP TABLE "TableLockChild" () INHERITS ("TableLockRows");
            INSERT INTO "TableLockRows" ("Id") VALUES (1);
            INSERT INTO "TableLockChild" ("Id") VALUES (2);
            """);

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            var rows = await context.TableLockRows
                .WithTableLock(TableLockMode.Share, TableLockScope.Descendants)
                .Where(row => row.Id > 0)
                .ToListAsync();

            Assert.Equal(2, rows.Count);
            Assert.True(await HoldsLockAsync(context, "TableLockChild", "ShareLock"));
            await transaction.RollbackAsync();
        }

        await using (var transaction = await context.Database.BeginTransactionAsync())
        {
            var rows = await context.TableLockRows
                .WithTableLock(TableLockMode.Share, TableLockScope.Only)
                .Where(row => row.Id == 1)
                .ToListAsync();

            Assert.Single(rows);
            Assert.False(await HoldsLockAsync(context, "TableLockChild", "ShareLock"));
            await transaction.RollbackAsync();
        }
    }

    [Fact]
    public async Task Table_lock_requires_an_explicit_transaction()
    {
        await using var provider = CreateProvider(fixture.ConnectionString("19"));
        await using var context = provider.GetRequiredService<TableLockContext>();
        VerifySyntaxTier(context);

        await context.Database.OpenConnectionAsync();
        await context.Database.ExecuteSqlRawAsync(
            """CREATE TEMP TABLE "TableLockRows" ("Id" integer PRIMARY KEY, "OwnerId" integer NULL); INSERT INTO "TableLockRows" ("Id") VALUES (1);""");

        var query = context.TableLockRows.WithTableLock(TableLockMode.Share);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await query.ToListAsync());
        Assert.Contains("explicit EF Core transaction", exception.Message);
    }

    [Fact]
    public async Task Table_and_row_lock_markers_coexist_in_one_transaction()
    {
        await using var provider = CreateProvider(fixture.ConnectionString("19"));
        await using var context = provider.GetRequiredService<TableLockContext>();
        VerifySyntaxTier(context);

        await context.Database.OpenConnectionAsync();
        await context.Database.ExecuteSqlRawAsync(
            """CREATE TEMP TABLE "TableLockRows" ("Id" integer PRIMARY KEY, "OwnerId" integer NULL); INSERT INTO "TableLockRows" ("Id") VALUES (1);""");

        await using var transaction = await context.Database.BeginTransactionAsync();
        var rows = await context.TableLockRows
            .WithTableLock(TableLockMode.Share)
            .WithRowLock(LockStrength.Update)
            .Where(row => row.Id == 1)
            .ToListAsync();

        Assert.Single(rows);
        Assert.True(await HoldsLockAsync(context, "TableLockRows", "ShareLock"));
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task Combined_row_and_multiple_table_locks_are_held_in_one_transaction()
    {
        await using var provider = CreateProvider(fixture.ConnectionString("19"));
        await using var context = provider.GetRequiredService<TableLockContext>();
        VerifySyntaxTier(context);

        await context.Database.OpenConnectionAsync();
        await context.Database.ExecuteSqlRawAsync(
            """
            CREATE TEMP TABLE "TableLockOwners" ("Id" integer PRIMARY KEY);
            CREATE TEMP TABLE "TableLockRows" ("Id" integer PRIMARY KEY, "OwnerId" integer NOT NULL);
            CREATE TEMP TABLE "TableLockChildren" ("Id" integer PRIMARY KEY, "ParentId" integer NOT NULL);
            INSERT INTO "TableLockOwners" ("Id") VALUES (1);
            INSERT INTO "TableLockRows" ("Id", "OwnerId") VALUES (1, 1);
            INSERT INTO "TableLockChildren" ("Id", "ParentId") VALUES (1, 1);
            """);

        await using var transaction = await context.Database.BeginTransactionAsync();
        var rows = await context.TableLockRows
            .WithRowLock(LockStrength.Update, WaitMode.NoWait)
            .WithTableLock(TableLockMode.Share, TableLockScope.Only)
            .WithTableLock<TableLockRow, TableLockOwner>(
                row => row.Owner,
                TableLockMode.RowShare,
                TableLockScope.Descendants,
                TableLockWaitMode.NoWait)
            .WithTableLock<TableLockRow, ICollection<TableLockChild>>(
                row => row.Children,
                TableLockMode.ShareRowExclusive,
                TableLockScope.Only)
            .Where(row => row.Id == 1)
            .ToListAsync();

        Assert.Single(rows);
        Assert.True(await HoldsLockAsync(context, "TableLockRows", "ShareLock"));
        Assert.True(await HoldsLockAsync(context, "TableLockRows", "RowShareLock"));
        Assert.True(await HoldsLockAsync(context, "TableLockOwners", "RowShareLock"));
        Assert.True(await HoldsLockAsync(context, "TableLockChildren", "ShareRowExclusiveLock"));
        await transaction.RollbackAsync();
    }

    private static void VerifySyntaxTier(TableLockContext context)
    {
        foreach (var mode in Enum.GetValues<TableLockMode>())
        {
            foreach (var scope in Enum.GetValues<TableLockScope>())
            {
                foreach (var waitMode in Enum.GetValues<TableLockWaitMode>())
                {
                    var query = context.TableLockRows
                        .WithTableLock(mode, scope, waitMode)
                        .Where(row => row.Id > 0);
                    var commands = TableLock.TableLockSyntaxAnalyzer.Generate(context, query.ToQueryString());
                    Assert.Single(commands);
                    TableLock.TableLockSyntaxAnalyzer.AssertAccepted(commands[0]);
                }
            }
        }

        var combined = context.TableLockRows
            .WithRowLock(LockStrength.Update)
            .WithTableLock(TableLockMode.Share, TableLockScope.Only, TableLockWaitMode.NoWait)
            .Where(row => row.Id > 0);
        foreach (var command in TableLock.TableLockSyntaxAnalyzer.Generate(context, combined.ToQueryString()))
        {
            TableLock.TableLockSyntaxAnalyzer.AssertAccepted(command);
        }

        var multipleTables = context.TableLockRows
            .WithRowLock(LockStrength.Update, WaitMode.NoWait)
            .WithTableLock(TableLockMode.Share, TableLockScope.Only)
            .WithTableLock<TableLockRow, TableLockOwner>(
                row => row.Owner,
                TableLockMode.RowShare,
                TableLockScope.Descendants,
                TableLockWaitMode.NoWait)
            .WithTableLock<TableLockRow, ICollection<TableLockChild>>(
                row => row.Children,
                TableLockMode.ShareRowExclusive,
                TableLockScope.Only)
            .Where(row => row.Id > 0);
        var multipleTableCommands =
            TableLock.TableLockSyntaxAnalyzer.Generate(context, multipleTables.ToQueryString());
        Assert.Collection(
            multipleTableCommands,
            command =>
            {
                Assert.Equal("LOCK TABLE ONLY \"TableLockRows\" IN SHARE MODE", command);
                TableLock.TableLockSyntaxAnalyzer.AssertAccepted(command);
            },
            command =>
            {
                Assert.Equal("LOCK TABLE \"TableLockOwners\"* IN ROW SHARE MODE NOWAIT", command);
                TableLock.TableLockSyntaxAnalyzer.AssertAccepted(command);
            },
            command =>
            {
                Assert.Equal("LOCK TABLE ONLY \"TableLockChildren\" IN SHARE ROW EXCLUSIVE MODE", command);
                TableLock.TableLockSyntaxAnalyzer.AssertAccepted(command);
            });
    }

    private static ServiceProvider CreateProvider(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLockInterceptor();
        services.AddContextLockInterceptor<TableLockContext>();
        services.AddDbContext<TableLockContext>(options => options.UseNpgsql(connectionString));
        return services.BuildServiceProvider();
    }

    private static async Task<bool> HoldsLockAsync(
        TableLockContext context,
        string tableName,
        string mode)
    {
        await using var command = (NpgsqlCommand)context.Database.GetDbConnection().CreateCommand();
        command.Transaction = (NpgsqlTransaction?)context.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText =
            """
            SELECT EXISTS (
                SELECT 1
                FROM pg_locks
                WHERE pid = pg_backend_pid()
                  AND relation = to_regclass(@tableName)
                  AND mode = @mode
            )
            """;
        command.Parameters.AddWithValue("tableName", $"\"{tableName}\"");
        command.Parameters.AddWithValue("mode", mode);
        return (bool)(await command.ExecuteScalarAsync()
            ?? throw new InvalidOperationException("The PostgreSQL lock query returned no result."));
    }

    private sealed class TableLockContext(DbContextOptions<TableLockContext> options) : DbContext(options)
    {
        public DbSet<TableLockRow> TableLockRows => Set<TableLockRow>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<TableLockRow>().ToTable("TableLockRows");
            modelBuilder.Entity<TableLockOwner>().ToTable("TableLockOwners");
            modelBuilder.Entity<TableLockChild>().ToTable("TableLockChildren");
            modelBuilder.Entity<TableLockRow>()
                .HasOne(row => row.Owner)
                .WithMany()
                .HasForeignKey(row => row.OwnerId);
            modelBuilder.Entity<TableLockRow>()
                .HasMany(row => row.Children)
                .WithOne()
                .HasForeignKey(child => child.ParentId);
        }
    }

    private sealed class TableLockRow
    {
        public int Id { get; set; }
        public int? OwnerId { get; set; }
        public TableLockOwner Owner { get; set; } = null!;
        public ICollection<TableLockChild> Children { get; set; } = [];
    }

    private sealed class TableLockOwner
    {
        public int Id { get; set; }
    }

    private sealed class TableLockChild
    {
        public int Id { get; set; }
        public int ParentId { get; set; }
    }
}
