using EntityFrameworkCore.Locking.SqlServer.RowLock;
using EntityFrameworkCore.Locking.SqlServer.TableLock;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using Xunit;

namespace EntityFrameworkCore.Locking.SqlServer.Tests;

[Trait("Tier", "Syntax")]
public sealed class SyntaxTests
{
    // Official grammar: SELECT -> FROM <table_source> -> WITH (<table_hint>, ...).
    // https://learn.microsoft.com/sql/t-sql/queries/select-transact-sql
    // https://learn.microsoft.com/sql/t-sql/queries/from-transact-sql
    // https://learn.microsoft.com/sql/t-sql/queries/hints-transact-sql-table
    internal static List<NamedTableReference> ParseAllVersions(string sql)
    {
        List<NamedTableReference>? result = null;
        foreach (TSqlParser parser in new TSqlParser[]
                 { new TSql140Parser(true), new TSql150Parser(true), new TSql160Parser(true), new TSql170Parser(true) })
        {
            var fragment = parser.Parse(new StringReader(sql), out var errors);
            Assert.Empty(errors);
            var visitor = new SqlLockRewriter.TableVisitor();
            fragment.Accept(visitor);
            result = visitor.Tables;
        }
        return result!;
    }

    internal static RewriteResult Rewrite<T>(TestContext context, IQueryable<T> query) =>
        SqlLockRewriter.Rewrite(query.ToQueryString(), context.Model);

    [Theory]
    [InlineData(RowLockMode.Update, "UPDLOCK")]
    [InlineData(RowLockMode.Exclusive, "XLOCK")]
    [InlineData(RowLockMode.RepeatableRead, "REPEATABLEREAD")]
    public void Root_api_emits_native_mode_on_all_supported_grammars(RowLockMode mode, string expected)
    {
        using var context = TestContext.Offline();
        var result = Rewrite(context, context.Orders.WithRowLock(mode));
        var table = Assert.Single(ParseAllVersions(result.Sql));
        Assert.Equal("o", table.Alias.Value);
        Assert.Equal(["ROWLOCK", expected], HintNames(table));
        Assert.True(result.HasLocks);
    }

    [Theory]
    [InlineData(RowLockWaitMode.Wait, null)]
    [InlineData(RowLockWaitMode.NoWait, "NOWAIT")]
    [InlineData(RowLockWaitMode.ReadPast, "READPAST")]
    public void Composed_root_supports_native_wait_modes(RowLockWaitMode wait, string? hint)
    {
        using var context = TestContext.Offline();
        var result = Rewrite(context, context.Orders.Where(o => o.Id > 0).WithRowLock(RowLockMode.Update, wait));
        var hints = HintNames(Assert.Single(ParseAllVersions(result.Sql)));
        Assert.Equal(hint is null ? ["ROWLOCK", "UPDLOCK"] : new[] { "ROWLOCK", "UPDLOCK", hint }, hints);
        Assert.Equal(wait == RowLockWaitMode.ReadPast, result.HasReadPast);
    }

    [Theory]
    [InlineData(TableLockMode.Shared, "TABLOCK", "HOLDLOCK")]
    [InlineData(TableLockMode.Exclusive, "TABLOCKX", null)]
    public void Table_root_uses_native_hints(TableLockMode mode, string first, string? second)
    {
        using var context = TestContext.Offline();
        var result = Rewrite(context, context.Orders.WithTableLock(mode));
        Assert.Equal(second is null ? [first] : new[] { first, second },
            HintNames(Assert.Single(ParseAllVersions(result.Sql))));
    }

    [Fact]
    public void Reference_api_preserves_nullable_join_and_escaped_table()
    {
        using var context = TestContext.Offline();
        var result = Rewrite(context, context.Orders.IncludeReferenceWithRowLock(
            o => o.Owner, RowLockMode.Exclusive, RowLockWaitMode.NoWait));
        var tables = ParseAllVersions(result.Sql);
        Assert.Contains("LEFT JOIN", result.Sql);
        Assert.Empty(tables.Single(t => t.SchemaObject.BaseIdentifier.Value == "Orders").TableHints);
        Assert.Equal(["ROWLOCK", "XLOCK", "NOWAIT"],
            HintNames(tables.Single(t => t.SchemaObject.BaseIdentifier.Value == "Owner]s")));
    }

    [Fact]
    public void Navigation_table_api_targets_existing_collection()
    {
        using var context = TestContext.Offline();
        var result = Rewrite(context, context.Orders.Include(o => o.Lines)
            .WithTableLock(o => o.Lines, TableLockMode.Shared));
        var tables = ParseAllVersions(result.Sql);
        Assert.Equal(["TABLOCK", "HOLDLOCK"], HintNames(tables.Single(t => t.SchemaObject.BaseIdentifier.Value == "Lines")));
        Assert.Empty(tables.Single(t => t.SchemaObject.BaseIdentifier.Value == "Orders").TableHints);
    }

    [Fact]
    public void Combined_fluent_calls_keep_distinct_targets_and_query_shape()
    {
        using var context = TestContext.Offline();
        var query = context.Orders.WithRowLock(RowLockMode.Update, RowLockWaitMode.ReadPast)
            .IncludeReferenceWithRowLock(o => o.Owner, RowLockMode.Exclusive, RowLockWaitMode.NoWait)
            .Include(o => o.Lines)
            .WithTableLock(o => o.Lines, TableLockMode.Shared)
            .WithLockTimeout(TimeSpan.FromMilliseconds(125))
            .Where(o => o.Id > 0).OrderBy(o => o.Id).Take(3);
        var result = Rewrite(context, query);
        var tables = ParseAllVersions(result.Sql);
        Assert.Equal(3, tables.Count);
        Assert.Equal(125, result.Timeout);
        Assert.Equal(["ROWLOCK", "UPDLOCK", "READPAST"], HintNames(tables.Single(t => t.SchemaObject.BaseIdentifier.Value == "Orders")));
        Assert.Equal(["ROWLOCK", "XLOCK", "NOWAIT"], HintNames(tables.Single(t => t.SchemaObject.BaseIdentifier.Value == "Owner]s")));
        Assert.Equal(["TABLOCK", "HOLDLOCK"], HintNames(tables.Single(t => t.SchemaObject.BaseIdentifier.Value == "Lines")));
        Assert.Contains("TOP(", result.Sql);
        Assert.Contains("ORDER BY", result.Sql);
    }

    [Fact]
    public void Rewriting_is_idempotent_and_preserves_nonlocking_hints_and_literals()
    {
        using var context = TestContext.Offline();
        var sql = context.Orders.WithRowLock(RowLockMode.Update).ToQueryString();
        sql = sql.Replace("AS [o]", "AS [o] WITH (INDEX(1))", StringComparison.Ordinal);
        sql += "\n-- FROM [dbo].[Orders] AS [fake]\n";
        var first = SqlLockRewriter.Rewrite(sql, context.Model);
        Assert.Equal(first.Sql, SqlLockRewriter.Rewrite(first.Sql, context.Model).Sql);
        var table = Assert.Single(ParseAllVersions(first.Sql));
        Assert.Equal(["INDEX", "ROWLOCK", "UPDLOCK"], HintNames(table));
        Assert.EndsWith("-- FROM [dbo].[Orders] AS [fake]\n", first.Sql);
    }

    [Fact]
    public void Conflicts_duplicate_requests_and_missing_targets_are_handled_explicitly()
    {
        using var context = TestContext.Offline();
        var duplicate = Rewrite(context, context.Orders.WithRowLock(RowLockMode.Update).WithRowLock(RowLockMode.Update));
        Assert.Equal(2, Assert.Single(ParseAllVersions(duplicate.Sql)).TableHints.Count);
        Assert.Throws<InvalidOperationException>(() => Rewrite(context,
            context.Orders.WithRowLock(RowLockMode.Update).WithRowLock(RowLockMode.Exclusive)));
        Assert.Throws<InvalidOperationException>(() => Rewrite(context,
            context.Orders.WithRowLock(RowLockMode.Update).WithTableLock(TableLockMode.Shared)));
        Assert.Throws<InvalidOperationException>(() => Rewrite(context,
            context.Orders.WithTableLock(o => o.Owner, TableLockMode.Shared)));
        var sql = context.Orders.WithRowLock(RowLockMode.Update).ToQueryString()
            .Replace("AS [o]", "AS [o] WITH (NOLOCK)", StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => SqlLockRewriter.Rewrite(sql, context.Model));
    }

    [Fact]
    public void Self_joins_are_not_silently_broadened()
    {
        using var context = TestContext.Offline();
        var query = context.Orders.WithRowLock(RowLockMode.Update)
            .Join(context.Orders, a => a.OwnerId, b => b.OwnerId, (a, b) => new { a.Id, Other = b.Id });
        Assert.Throws<InvalidOperationException>(() => Rewrite(context, query));
    }

    [Fact]
    public void Invalid_arguments_and_navigation_shapes_fail_at_composition()
    {
        using var context = TestContext.Offline();
        Assert.Throws<ArgumentOutOfRangeException>(() => context.Orders.WithRowLock((RowLockMode)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => context.Orders.WithRowLock(RowLockMode.Update, (RowLockWaitMode)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => context.Orders.WithTableLock((TableLockMode)99));
        Assert.Throws<ArgumentException>(() => context.Orders.IncludeReferenceWithRowLock(o => o.Lines, RowLockMode.Update));
        Assert.Throws<ArgumentException>(() => context.Orders.WithTableLock(o => o.Owner!.Id, TableLockMode.Shared));
        Assert.Throws<ArgumentNullException>(() => ((IQueryable<Order>)null!).WithLockTimeout(TimeSpan.Zero));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(42)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public void Standalone_timeout_preserves_SQL_and_roundtrips_exact_milliseconds(int milliseconds)
    {
        using var context = TestContext.Offline();
        var result = Rewrite(context, context.Orders.WithLockTimeout(TimeSpan.FromMilliseconds(milliseconds)));
        Assert.Equal(milliseconds, result.Timeout);
        Assert.False(result.HasLocks);
        Assert.Empty(Assert.Single(ParseAllVersions(result.Sql)).TableHints);
    }

    [Fact]
    public void Timeout_last_call_wins_even_for_A_B_A_without_mutating_previous_query()
    {
        using var context = TestContext.Offline();
        var original = context.Orders.TagWith("keep me").WithLockTimeout(TimeSpan.FromMilliseconds(12));
        var modified = original.WithLockTimeout(TimeSpan.Zero).WithLockTimeout(TimeSpan.FromMilliseconds(12));
        Assert.Equal(12, Rewrite(context, modified).Timeout);
        Assert.Equal(12, Rewrite(context, original).Timeout);
        Assert.Contains("-- keep me", modified.ToQueryString());
        Assert.Single(modified.ToQueryString().Split('\n'), l => l.StartsWith("-- " + LockMetadata.TimeoutPrefix));
        Assert.Throws<ArgumentOutOfRangeException>(() => original.WithLockTimeout(TimeSpan.FromTicks(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => original.WithLockTimeout(TimeSpan.FromMilliseconds(-2)));
        Assert.Throws<ArgumentOutOfRangeException>(() => original.WithLockTimeout(TimeSpan.FromMilliseconds((double)int.MaxValue + 1)));
    }

    [Fact]
    public void Merged_source_timeouts_require_a_final_override()
    {
        using var context = TestContext.Offline();
        var query = context.Orders.WithLockTimeout(TimeSpan.Zero)
            .Join(context.Owners.WithLockTimeout(TimeSpan.FromSeconds(1)), o => o.OwnerId, o => o.Id, (o, _) => o);
        Assert.Throws<InvalidOperationException>(() => Rewrite(context, query));
        Assert.Equal(10, Rewrite(context, query.WithLockTimeout(TimeSpan.FromMilliseconds(10))).Timeout);
    }

    [Fact]
    public void Untagged_SQL_is_unchanged_and_nonselect_tags_are_rejected()
    {
        using var context = TestContext.Offline();
        const string sql = "SELECT N'FROM [dbo].[Orders] AS [fake]' AS [Text];";
        Assert.Equal(sql, SqlLockRewriter.Rewrite(sql, context.Model).Sql);
        var tag = context.Orders.WithLockTimeout(TimeSpan.Zero).ToQueryString().Split('\n')[0];
        Assert.Throws<InvalidOperationException>(() => SqlLockRewriter.Rewrite(tag + "\nDELETE FROM [dbo].[Orders];", context.Model));
    }

    [Fact]
    public void Missing_split_targets_unmapped_roots_and_invalid_markers_fail_explicitly()
    {
        using var context = TestContext.Offline();
        Assert.Throws<InvalidOperationException>(() => Rewrite(context, context.Orders
            .Include(o => o.Lines).AsSplitQuery().WithTableLock(o => o.Lines, TableLockMode.Shared)));
        Assert.Throws<InvalidOperationException>(() => Rewrite(context, context.Orders
            .Select(o => new Projection { Id = o.Id }).WithRowLock(RowLockMode.Update)));
        Assert.Throws<InvalidOperationException>(() => SqlLockRewriter.Rewrite(
            "-- EFLSS_LOCK:not-base64!\nSELECT 1;", context.Model));
    }

    [Fact]
    public void Multi_table_inheritance_is_rejected_rather_than_partially_locked()
    {
        using var context = new InheritanceContext();
        var sql = context.Set<DerivedRow>().WithRowLock(RowLockMode.Update).ToQueryString();
        Assert.Throws<InvalidOperationException>(() => SqlLockRewriter.Rewrite(sql, context.Model));
    }

    [Fact]
    public void Existing_hint_comments_and_nested_query_aliases_remain_valid()
    {
        using var context = TestContext.Offline();
        var sql = context.Orders.WithRowLock(RowLockMode.Update).ToQueryString()
            .Replace("AS [o]", "AS [o] WITH /* preserve meaning */ (INDEX(1))", StringComparison.Ordinal);
        var result = SqlLockRewriter.Rewrite(sql, context.Model);
        Assert.Contains("/* preserve meaning */", result.Sql);
        Assert.Equal(["INDEX", "ROWLOCK", "UPDLOCK"], HintNames(Assert.Single(ParseAllVersions(result.Sql))));
        var nested = Rewrite(context, context.Orders.WithRowLock(RowLockMode.Exclusive)
            .Where(o => context.Lines.Any(l => l.OrderId == o.Id)));
        var tables = ParseAllVersions(nested.Sql);
        Assert.Empty(tables.Single(t => t.SchemaObject.BaseIdentifier.Value == "Lines").TableHints);
        Assert.Equal(["ROWLOCK", "XLOCK"], HintNames(tables.Single(t => t.SchemaObject.BaseIdentifier.Value == "Orders")));
    }

    [Fact]
    public void Final_timeout_overrides_requests_embedded_in_a_subquery_expression()
    {
        using var context = TestContext.Offline();
        var query = context.Orders.Where(o => context.Owners.WithLockTimeout(TimeSpan.Zero)
            .Any(owner => owner.Id == o.OwnerId)).WithLockTimeout(TimeSpan.FromMilliseconds(10));
        Assert.Equal(10, Rewrite(context, query).Timeout);
    }

    [Fact]
    public async Task Engine_gate_fails_before_container_start_when_syntax_has_not_passed()
    {
        var previous = Environment.GetEnvironmentVariable("EFLSS_SYNTAX_ASSEMBLY");
        try
        {
            Environment.SetEnvironmentVariable("EFLSS_SYNTAX_ASSEMBLY", null);
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => SqlServerEngineFixture.Start(2017));
            Assert.Contains("full SQL Server syntax tier", failure.Message);
        }
        finally { Environment.SetEnvironmentVariable("EFLSS_SYNTAX_ASSEMBLY", previous); }
    }

    [Fact]
    public void Common_table_expression_names_are_not_mistaken_for_physical_targets()
    {
        using var context = new InheritanceContext();
        var marker = context.Set<BaseRow>().WithRowLock(RowLockMode.Update).ToQueryString().Split('\n')[0];
        var failure = Assert.Throws<InvalidOperationException>(() => SqlLockRewriter.Rewrite(
            marker + "\nWITH [BaseRows] AS (SELECT 1 AS [Id]) SELECT [Id] FROM [BaseRows];", context.Model));
        Assert.Contains("common table expression", failure.Message);
    }

    [Fact]
    public void Provider_registration_does_not_duplicate_context_interception()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddLockInterceptor();
        services.AddDbContext<TestContext>(options => options.UseSqlServer(
            "Server=localhost;Database=syntax;Integrated Security=true;TrustServerCertificate=true"));
        services.AddContextLockInterceptor<TestContext>();
        services.AddContextLockInterceptor<TestContext>();
        using var provider = services.BuildServiceProvider();
        using var context = provider.GetRequiredService<TestContext>();
        Assert.Contains("EFLSS_LOCK:", context.Orders.WithRowLock(RowLockMode.Update).ToQueryString());
    }

    internal static string[] HintNames(NamedTableReference table) =>
        table.TableHints.Select(h => h.HintKind.ToString().ToUpperInvariant()).ToArray();

    private sealed class Projection { public int Id { get; set; } }
    private class BaseRow { public int Id { get; set; } }
    private sealed class DerivedRow : BaseRow { public string Value { get; set; } = ""; }
    private sealed class InheritanceContext : DbContext
    {
        protected override void OnConfiguring(DbContextOptionsBuilder options) => options.UseSqlServer(
            "Server=localhost;Database=syntax;Integrated Security=true;TrustServerCertificate=true");
        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.Entity<BaseRow>().UseTptMappingStrategy().ToTable("BaseRows");
            builder.Entity<DerivedRow>().ToTable("DerivedRows");
        }
    }
}
