using System.Data;
using System.Data.Common;
using EntityFrameworkCore.Locking.SqlServer.RowLock;
using EntityFrameworkCore.Locking.SqlServer.TableLock;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace EntityFrameworkCore.Locking.SqlServer.Tests;

[Trait("Tier", "Engine")]
public sealed class EngineTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(2017, 14)]
    [InlineData(2019, 15)]
    [InlineData(2022, 16)]
    [InlineData(2025, 17)]
    public async Task Server_accepts_native_combinations_and_restores_session_state(int year, int major)
    {
        await using var container = await SqlServerEngineFixture.Start(year);
        var masterString = container.GetConnectionString();
        await Execute(masterString, "CREATE DATABASE [LockingAcceptance];");
        var connectionString = new SqlConnectionStringBuilder(masterString) { InitialCatalog = "LockingAcceptance" }.ConnectionString;
        var capture = new CaptureCommands();
        await using (var context = TestContext.Online(connectionString, major * 10, capture))
        {
            await context.Database.EnsureCreatedAsync();
            context.Orders.AddRange(
                new Order { Id = 1, Owner = new Owner { Id = 1 }, Lines = [new Line { Id = 1 }] },
                new Order { Id = 2 }, new Order { Id = 3 });
            await context.SaveChangesAsync();
        }

        foreach (var rcsi in new[] { false, true })
        {
            await Execute(masterString,
                $"ALTER DATABASE [LockingAcceptance] SET READ_COMMITTED_SNAPSHOT {(rcsi ? "ON" : "OFF")} WITH ROLLBACK IMMEDIATE;");
            await using var context = TestContext.Online(connectionString, major * 10, capture);
            await context.Database.OpenConnectionAsync();
            var actualMajor = await context.Database.SqlQueryRaw<int>(
                "SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS int) AS [Value]").SingleAsync();
            Assert.Equal(major, actualMajor);
            var build = await context.Database.SqlQueryRaw<string>(
                "SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)) AS [Value]").SingleAsync();
            output.WriteLine($"SQL Server {year}: {build}; RCSI={rcsi}; compatibility={major * 10}");
            await context.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 912;");

            foreach (var isolation in new[] { IsolationLevel.ReadCommitted, IsolationLevel.RepeatableRead })
            {
                await using var transaction = await context.Database.BeginTransactionAsync(isolation);
                foreach (var mode in Enum.GetValues<RowLockMode>())
                foreach (var wait in Enum.GetValues<RowLockWaitMode>())
                {
                    var rows = await context.Orders.WithRowLock(mode, wait)
                        .WithLockTimeout(TimeSpan.FromMilliseconds(125)).OrderBy(o => o.Id).Take(2).ToListAsync();
                    Assert.Equal([1, 2], rows.Select(o => o.Id));
                    SyntaxTests.ParseAllVersions(capture.LastTagged);
                    Assert.Equal(912, await Timeout(context));
                }
                foreach (var mode in Enum.GetValues<TableLockMode>())
                {
                    var rows = context.Orders.WithTableLock(mode).WithLockTimeout(TimeSpan.Zero).ToList();
                    Assert.Equal(3, rows.Count);
                    Assert.Equal(912, await Timeout(context));
                }

                var combined = await context.Orders.WithRowLock(RowLockMode.Update)
                    .IncludeReferenceWithRowLock(o => o.Owner, RowLockMode.Exclusive, RowLockWaitMode.NoWait)
                    .Include(o => o.Lines)
                    .WithTableLock(o => o.Lines, TableLockMode.Shared)
                    .WithLockTimeout(TimeSpan.Zero)
                    .OrderBy(o => o.Id).Take(2).ToListAsync();
                Assert.Equal([1, 2], combined.Select(o => o.Id));
                Assert.Single(combined[0].Lines);
                Assert.NotNull(combined[0].Owner);
                Assert.Equal(3, SyntaxTests.ParseAllVersions(capture.LastTagged).Count(t => t.TableHints.Count != 0));

                var split = await context.Orders.WithRowLock(RowLockMode.Update)
                    .WithLockTimeout(TimeSpan.Zero).Include(o => o.Lines).AsSplitQuery()
                    .OrderBy(o => o.Id).ToListAsync();
                Assert.Equal(3, split.Count);
                Assert.Single(split[0].Lines);
                Assert.Equal(912, await Timeout(context));
                await transaction.RollbackAsync();
            }

            foreach (var milliseconds in new[] { 0, 7, -1 })
            {
                var rows = await context.Orders.FromSqlRaw(
                        "SELECT @@LOCK_TIMEOUT AS [Id], CAST(NULL AS int) AS [OwnerId]")
                    .WithLockTimeout(TimeSpan.FromMilliseconds(milliseconds)).AsNoTracking().ToListAsync();
                Assert.Equal(milliseconds, Assert.Single(rows).Id);
                Assert.Equal(912, await Timeout(context));
            }

            await using (var stream = context.Orders.WithLockTimeout(TimeSpan.Zero)
                .OrderBy(o => o.Id).AsAsyncEnumerable().GetAsyncEnumerator())
                Assert.True(await stream.MoveNextAsync());
            Assert.Equal(912, await Timeout(context));
            using (var stream = context.Orders.WithLockTimeout(TimeSpan.Zero)
                .OrderBy(o => o.Id).AsEnumerable().GetEnumerator())
                Assert.True(stream.MoveNext());
            Assert.Equal(912, await Timeout(context));

            await Assert.ThrowsAsync<SqlException>(() => context.Orders.FromSqlRaw(
                    "SELECT [MissingColumn] AS [Id], CAST(NULL AS int) AS [OwnerId] FROM [dbo].[Orders]")
                .WithLockTimeout(TimeSpan.Zero).ToListAsync());
            Assert.Equal(912, await Timeout(context));
            Assert.Throws<SqlException>(() => context.Orders.FromSqlRaw(
                    "SELECT [MissingColumn] AS [Id], CAST(NULL AS int) AS [OwnerId] FROM [dbo].[Orders]")
                .WithLockTimeout(TimeSpan.Zero).ToList());
            Assert.Equal(912, await Timeout(context));

            await Assert.ThrowsAsync<InvalidCastException>(() => context.Orders.FromSqlRaw(
                    "SELECT 99 AS [Id], N'not an integer' AS [OwnerId]")
                .WithLockTimeout(TimeSpan.Zero).AsNoTracking().ToListAsync());
            Assert.Equal(912, await Timeout(context));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                context.Orders.WithRowLock(RowLockMode.Update).ToListAsync());
            await using (var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    context.Orders.WithRowLock(RowLockMode.Update, RowLockWaitMode.ReadPast).ToListAsync());
                await transaction.RollbackAsync();
            }
            await VerifyCancellation(connectionString, major * 10);
            await VerifyDownstreamInterceptorFailure(connectionString, major * 10);
            SqlConnection.ClearPool((SqlConnection)context.Database.GetDbConnection());
        }
    }

    private static async Task VerifyCancellation(string connectionString, int compatibility)
    {
        using var cancellation = new CancellationTokenSource();
        await using var context = TestContext.Online(connectionString, compatibility, new CancelAfterOpen(cancellation));
        await context.Database.OpenConnectionAsync();
        await context.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 731;");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.Orders
            .TagWith("cancel-after-open").WithLockTimeout(TimeSpan.Zero).ToListAsync(cancellation.Token));
        Assert.Equal(731, await Timeout(context));
    }

    private static async Task VerifyDownstreamInterceptorFailure(string connectionString, int compatibility)
    {
        await using var context = TestContext.Online(connectionString, compatibility, new ThrowAfterOpen());
        await context.Database.OpenConnectionAsync();
        await context.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 623;");
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => context.Orders
            .TagWith("fail-after-open").WithLockTimeout(TimeSpan.Zero).ToListAsync());
        Assert.Equal("Downstream interceptor failed.", failure.Message);
        Assert.Equal(623, await Timeout(context));
    }

    private static Task<int> Timeout(TestContext context) => context.Database
        .SqlQueryRaw<int>("SELECT @@LOCK_TIMEOUT AS [Value]").SingleAsync();

    private static async Task Execute(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class CaptureCommands : DbCommandInterceptor
    {
        internal string LastTagged { get; private set; } = "";
        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            if (SqlLockRewriter.IsTagged(command.CommandText)) LastTagged = command.CommandText;
            return result;
        }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
            => new(ReaderExecuting(command, eventData, result));
    }

    private sealed class CancelAfterOpen(CancellationTokenSource cancellation) : DbCommandInterceptor
    {
        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("-- cancel-after-open", StringComparison.Ordinal)) cancellation.Cancel();
            return new(result);
        }
    }

    private sealed class ThrowAfterOpen : DbCommandInterceptor
    {
        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("-- fail-after-open", StringComparison.Ordinal))
                throw new InvalidOperationException("Downstream interceptor failed.");
            return new(result);
        }
    }
}
