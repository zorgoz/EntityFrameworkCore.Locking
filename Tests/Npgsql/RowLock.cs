using System.Data.Common;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using EntityFrameworkCore.Locking.Npgsql.RowLock;
using EntityFrameworkCore.Locking.Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace EntityFrameworkCore.Locking.Npgsql.Tests.Npgsql;

/// <summary>
/// Verifies the row-locking extension methods' generated PostgreSQL syntax before server testing.
/// </summary>
/// <remarks>
/// These tests are the first, syntax-only assessment tier and do not connect to Docker or a
/// database. Each case prepares a minimal EF Core model and composes a query through the public
/// <c>WithRowLock</c> API. EF Core translation, Npgsql SQL generation, and this project's command
/// interceptor are one opaque black box; the test neither prescribes nor inspects an individual
/// translation or interception stage. It assesses only the final observable SQL. A case passes
/// when the exact expected locking clause, target-table alias, wait mode, and number of clauses
/// appear in that output. Run this tier before the Testcontainers-backed tier; a failed result
/// stops the intended validation sequence so invalid syntax is not submitted to PostgreSQL.
/// </remarks>
public sealed class RowLock
{
    private static readonly MethodInfo RewriteCommand =
        typeof(NpgsqlRowLockInterceptor).GetMethod(
            "GetModifiedCommand",
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("The row-lock command rewriter was not found.");

    public static TheoryData<LockStrength, string> RowLockStrengths =>
        new()
        {
            { LockStrength.Update, "FOR UPDATE" },
            { LockStrength.NoKeyUpdate, "FOR NO KEY UPDATE" },
            { LockStrength.Share, "FOR SHARE" },
            { LockStrength.KeyShare, "FOR KEY SHARE" }
        };

    public static TheoryData<WaitMode, string> WaitModes =>
        new()
        {
            { WaitMode.None, string.Empty },
            { WaitMode.NoWait, "NOWAIT" },
            { WaitMode.SkipLocked, "SKIP LOCKED" }
        };

    [Theory]
    [MemberData(nameof(RowLockStrengths))]
    public void DbSet_overload_generates_each_row_lock_strength(LockStrength strength, string clause)
    {
        using var context = CreateContext();

        var sql = Rewrite(context, context.Parents.WithRowLock(strength));

        var alias = TableAlias(sql, "Parents");
        Assert.Contains($"{clause} OF {alias}", sql);
        Assert.Single(
            SplitLines(sql),
            line => line.StartsWith(clause, StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(WaitModes))]
    public void DbSet_overload_generates_each_wait_mode(WaitMode waitMode, string suffix)
    {
        using var context = CreateContext();

        var sql = Rewrite(context, context.Parents.WithRowLock(LockStrength.Update, waitMode));

        var alias = TableAlias(sql, "Parents");
        var expected = string.IsNullOrEmpty(suffix)
            ? $"FOR UPDATE OF {alias}"
            : $"FOR UPDATE OF {alias} {suffix}";

        Assert.Contains(expected, sql);
        if (waitMode == WaitMode.None)
        {
            Assert.DoesNotContain("NOWAIT", sql);
            Assert.DoesNotContain("SKIP LOCKED", sql);
        }
    }

    [Fact]
    public void Reference_include_api_locks_the_included_table()
    {
        using var context = CreateContext();

        var query = context.Parents
            .IncludeReferenceWithRowLock(
                parent => parent.Owner,
                LockStrength.Share,
                WaitMode.NoWait);

        var sql = Rewrite(context, query);
        var alias = TableAlias(sql, "Owners");

        Assert.Contains($"FOR SHARE OF {alias} NOWAIT", sql);
        Assert.Single(
            SplitLines(sql),
            line => line.StartsWith("FOR ", StringComparison.Ordinal));
    }

    [Fact]
    public void Collection_include_target_is_rejected()
    {
        using var context = CreateContext();

        var exception = Assert.Throws<ArgumentException>(
            () => context.Parents.IncludeReferenceWithRowLock(
                parent => parent.Children,
                LockStrength.KeyShare,
                WaitMode.SkipLocked));

        Assert.Equal("navigation", exception.ParamName);
        Assert.Contains("collection", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Optional_reference_outer_join_is_rejected_before_execution()
    {
        using var context = CreateContext();
        var query = context.Parents
            .IncludeReferenceWithRowLock(
                parent => parent.OptionalOwner,
                LockStrength.Share);

        var exception = Assert.Throws<InvalidOperationException>(
            () => Rewrite(context, query));

        Assert.Contains("nullable side of an outer join", exception.Message);
    }

    [Fact]
    public void Fluent_combination_targets_root_and_required_reference()
    {
        using var context = CreateContext();

        var query = context.Parents
            .WithRowLock(LockStrength.Update, WaitMode.NoWait)
            .IncludeReferenceWithRowLock(
                parent => parent.Owner,
                LockStrength.Share,
                WaitMode.SkipLocked)
            .Include(parent => parent.Children)
            .Where(parent => parent.Id > 0)
            .OrderBy(parent => parent.Id);

        var sql = Rewrite(context, query);
        var ownerAlias = TableAlias(sql, "Owners");
        var parentAlias = TableAlias(sql, "Parents");

        Assert.Contains($"FOR UPDATE OF {parentAlias} NOWAIT", sql);
        Assert.Contains($"FOR SHARE OF {ownerAlias} SKIP LOCKED", sql);
        Assert.Equal(2, SplitLines(sql).Count(line => line.StartsWith("FOR ", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Produces final row-lock SQL for use by the server acceptance tests.
    /// </summary>
    /// <param name="strength">The locking strength requested through the public query extension.</param>
    /// <param name="waitMode">The wait-mode option requested through the same public extension.</param>
    /// <returns>The complete SQL command after the row-lock tag has been rewritten.</returns>
    /// <remarks>
    /// The helper creates an isolated EF Core context and composes a query through the public API.
    /// The query then traverses the opaque translation pipeline owned by EF Core, the Npgsql provider,
    /// and this library's interceptor, using the observable command path expected by an application.
    /// The returned SQL is the only translation artifact assessed by the PostgreSQL engine tests; no
    /// assertion is made about an internal expression tree, provider visitor, query cache, or
    /// interception mechanism.
    /// </remarks>
    internal static string GenerateRowLockSql(LockStrength strength, WaitMode waitMode)
    {
        using var context = CreateContext();
        return Rewrite(context, context.Parents.WithRowLock(strength, waitMode));
    }

    /// <summary>
    /// Produces row-lock SQL for a reference include whose included relation is the lock target.
    /// </summary>
    /// <returns>A two-table command containing a <c>Parents</c> to <c>Owners</c> join.</returns>
    /// <remarks>
    /// The public reference-include overload requests <c>FOR SHARE NOWAIT</c> for the owner
    /// relation. This helper exposes the complete emitted command without assessing how EF Core or
    /// the interceptor composed it.
    /// </remarks>
    internal static string GenerateReferenceIncludeRowLockSql()
    {
        using var context = CreateContext();
        var query = context.Parents
            .IncludeReferenceWithRowLock(
                parent => parent.Owner,
                LockStrength.Share,
                WaitMode.NoWait);

        return Rewrite(context, query);
    }

    /// <summary>
    /// Produces row-lock SQL for a collection include whose element relation is the lock target.
    /// </summary>
    /// <returns>A two-table command containing a <c>Parents</c> to <c>Children</c> join.</returns>
    /// <remarks>
    /// The public <see cref="DbSet{TEntity}"/> overload locks the preserved <c>Parents</c> relation
    /// while the collection include contributes a nullable outer join. Locking the collection side
    /// itself is covered by the syntax tier, but PostgreSQL rejects a row-lock clause on a
    /// nullable outer-join relation. The emitted command is therefore a valid server-side
    /// collection-include assessment without changing query shape.
    /// </remarks>
    internal static string GenerateCollectionIncludeRowLockSql()
    {
        using var context = CreateContext();
        var query = context.Parents
            .WithRowLock(LockStrength.KeyShare, WaitMode.SkipLocked)
            .Include(parent => parent.Children);

        return Rewrite(context, query);
    }

    /// <summary>
    /// Produces a complex query that locks two relations in one EF Core command.
    /// </summary>
    /// <returns>
    /// A three-table command with separate lock clauses for the parent and owner relations.
    /// </returns>
    /// <remarks>
    /// The fluent query combines a reference and collection include, filters, and sorts the root
    /// entity, then requests <c>FOR UPDATE NOWAIT</c> for parents and
    /// <c>FOR SHARE SKIP LOCKED</c> for owners. The child navigation remains the nullable side of a
    /// collection outer join and is intentionally not used as a PostgreSQL lock target. Only the
    /// emitted command is assessed.
    /// </remarks>
    internal static string GenerateCombinedIncludeRowLockSql()
    {
        using var context = CreateContext();
        var query = context.Parents
            .WithRowLock(LockStrength.Update, WaitMode.NoWait);
        query = query
            .IncludeReferenceWithRowLock(
                parent => parent.Owner,
                LockStrength.Share,
                WaitMode.SkipLocked);
        var combined = query
            .Include(parent => parent.Children)
            .Where(parent => parent.Id > 0)
            .OrderBy(parent => parent.Id);

        return Rewrite(context, combined);
    }

    /// <summary>
    /// Executes a split query through the public locking APIs and captures every rewritten reader
    /// command.
    /// </summary>
    /// <param name="connectionString">A ready PostgreSQL connection string.</param>
    /// <param name="asyncExecution">Whether to materialize through the asynchronous reader path.</param>
    /// <returns>The final SQL for each command generated by EF Core for the query.</returns>
    /// <remarks>
    /// The row-lock interceptor and capture interceptor run in their production order. A
    /// collection include composed with <c>AsSplitQuery</c> produces a root command and one child
    /// command while the returned SQL proves how lock directives are propagated to each command.
    /// </remarks>
    internal static async Task<IReadOnlyList<string>> ExecuteSplitRowLockQuery(
        string connectionString,
        bool asyncExecution = true)
    {
        var capture = new CommandCaptureInterceptor();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var rowLock = new NpgsqlRowLockInterceptor(
            NullLogger<NpgsqlRowLockInterceptor>.Instance,
            new LockCacheConfiguration(),
            cache);
        await using var context = CreateContext(connectionString, rowLock, capture);

        await context.Database.OpenConnectionAsync();
        await context.Database.ExecuteSqlRawAsync(
            """
            CREATE TEMP TABLE "Owners" ("Id" integer PRIMARY KEY);
            INSERT INTO "Owners" ("Id") VALUES (1);
            CREATE TEMP TABLE "Parents" (
                "Id" integer PRIMARY KEY,
                "OwnerId" integer NOT NULL,
                "OptionalOwnerId" integer NULL
            );
            INSERT INTO "Parents" ("Id", "OwnerId", "OptionalOwnerId") VALUES (1, 1, NULL);
            CREATE TEMP TABLE "Children" ("Id" integer PRIMARY KEY, "ParentId" integer NOT NULL);
            INSERT INTO "Children" ("Id", "ParentId") VALUES (1, 1);
            """);

        var query = context.Parents
            .WithRowLock(LockStrength.Update, WaitMode.NoWait)
            .IncludeReferenceWithRowLock(
                parent => parent.Owner,
                LockStrength.Share,
                WaitMode.SkipLocked)
            .Include(parent => parent.Children)
            .AsSplitQuery();
        await using var transaction = await context.Database.BeginTransactionAsync();
        var results = asyncExecution
            ? await query.ToListAsync()
            : query.ToList();

        Assert.NotEmpty(results);
        await transaction.CommitAsync();
        return capture.Commands;
    }

    private static RowLockContext CreateContext(
        string connectionString =
            "Host=localhost;Database=row_lock_tests;Username=test;Password=test",
        params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<RowLockContext>()
            .UseNpgsql(connectionString)
            .AddInterceptors(interceptors)
            .Options;

        return new RowLockContext(options);
    }

    private static string Rewrite<TEntity>(
        RowLockContext context,
        IQueryable<TEntity> query)
    {
        DbCommand command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = query.ToQueryString();

        try
        {
            return (string)(RewriteCommand.Invoke(null, [command, context])
                ?? throw new InvalidOperationException("The row-lock command rewriter returned null."));
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }

    private static string TableAlias(string sql, string tableName)
    {
        var match = Regex.Match(
            sql,
            $"""(?:FROM|JOIN)\s+"{Regex.Escape(tableName)}"\s+AS\s+(?<alias>[a-z]\w*)""",
            RegexOptions.IgnoreCase);

        Assert.True(match.Success, $"Could not find table {tableName} in generated SQL:{Environment.NewLine}{sql}");
        return match.Groups["alias"].Value;
    }

    private static string[] SplitLines(string value) =>
        value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

    private sealed class CommandCaptureInterceptor : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            if (command.CommandText.Contains("-- ADDLOCK:", StringComparison.Ordinal))
            {
                Commands.Add(command.CommandText);
            }

            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("-- ADDLOCK:", StringComparison.Ordinal))
            {
                Commands.Add(command.CommandText);
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class RowLockContext(DbContextOptions<RowLockContext> options) : DbContext(options)
    {
        public DbSet<Parent> Parents => Set<Parent>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Parent>().ToTable("Parents");
            modelBuilder.Entity<Owner>().ToTable("Owners");
            modelBuilder.Entity<Child>().ToTable("Children");
            modelBuilder.Entity<Parent>().HasOne(parent => parent.Owner)
                .WithMany(owner => owner.Parents)
                .HasForeignKey(parent => parent.OwnerId);
            modelBuilder.Entity<Parent>().HasOne(parent => parent.OptionalOwner)
                .WithMany()
                .HasForeignKey(parent => parent.OptionalOwnerId);
            modelBuilder.Entity<Parent>().HasMany(parent => parent.Children)
                .WithOne(child => child.Parent)
                .HasForeignKey(child => child.ParentId);
        }
    }

    private sealed class Parent
    {
        public int Id { get; set; }
        public int OwnerId { get; set; }
        public int? OptionalOwnerId { get; set; }
        public Owner Owner { get; set; } = null!;
        public Owner? OptionalOwner { get; set; }
        public ICollection<Child> Children { get; set; } = [];
    }

    private sealed class Owner
    {
        public int Id { get; set; }
        public ICollection<Parent> Parents { get; set; } = [];
    }

    private sealed class Child
    {
        public int Id { get; set; }
        public int ParentId { get; set; }
        public Parent Parent { get; set; } = null!;
    }
}

[Collection(PostgreSqlEngineCollection.Name)]
/// <summary>
/// Performs black-box PostgreSQL acceptance checks for complete generated row-locking syntax.
/// </summary>
/// <remarks>
/// The test receives connection strings from <see cref="PostgreSqlEngineFixture"/>. PostgreSQL
/// 15, 16, 17, 18, and 19 are assessed one at a time using the same seven-command set: four
/// single-table option combinations plus reference-include, collection-include, and fluent
/// three-table cases. Before a server connection is used, the syntax-tier assertions must accept
/// all requested clauses. A separate split-query case executes the fluent root/reference lock
/// graph so every forked reader command is assessed through the actual interceptor path.
/// LINQ composition, EF Core translation, Npgsql SQL generation, and the command interceptor are
/// treated as one black box. PostgreSQL is a second black box at the external boundary. The test
/// prepares only the table shapes required by the emitted SELECT statements and asks the server
/// to parse and plan that observable SQL; it does not test concurrency, internal translation
/// decisions, or the runtime effects of acquiring a row lock.
/// </remarks>
public sealed class PostgreSqlEngineTests(PostgreSqlEngineFixture fixture)
{
    /// <summary>
    /// Verifies that a real EF Core split materialization rewrites every generated reader command.
    /// </summary>
    /// <param name="majorVersion">The PostgreSQL major that executes the split query.</param>
    [Theory]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    public async Task Split_query_rewrites_each_forked_command(int majorVersion)
    {
        var commands = await RowLock.ExecuteSplitRowLockQuery(
            fixture.ConnectionString(majorVersion.ToString()));

        AssertSplitCommands(commands);
    }

    /// <summary>
    /// Verifies that split-query rewriting also covers the synchronous reader path.
    /// </summary>
    [Fact]
    public async Task Synchronous_split_query_rewrites_each_forked_command()
    {
        var commands = await RowLock.ExecuteSplitRowLockQuery(
            fixture.ConnectionString("19"),
            asyncExecution: false);

        AssertSplitCommands(commands);
    }

    private static void AssertSplitCommands(IReadOnlyList<string> commands)
    {
        Assert.Equal(2, commands.Count);

        var childCommand = Assert.Single(
            commands,
            command => command.Contains("JOIN \"Children\"", StringComparison.Ordinal));
        var rootCommand = Assert.Single(
            commands,
            command => !command.Contains("JOIN \"Children\"", StringComparison.Ordinal));

        Assert.All(
            commands,
            command =>
            {
                Assert.Contains("FOR UPDATE OF p NOWAIT", command);
                Assert.Equal(
                    1,
                    command.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .Count(line => line.StartsWith("FOR UPDATE OF ", StringComparison.Ordinal)));
            });
        Assert.All(commands, command => Assert.Contains("FOR SHARE OF o SKIP LOCKED", command));
        Assert.DoesNotContain("Children", rootCommand);
        Assert.Contains("Children", childCommand);
    }

    /// <summary>
    /// Verifies that one supported PostgreSQL major accepts the complete row-lock syntax matrix.
    /// </summary>
    /// <param name="majorVersion">
    /// The PostgreSQL major to connect to through the Testcontainers fixture.
    /// </param>
    /// <returns>A task that completes after every generated locking command is accepted.</returns>
    /// <remarks>
    /// Preparation has two stages. First, the test builds seven EF Core queries covering
    /// <c>FOR UPDATE</c>, <c>FOR NO KEY UPDATE</c>, <c>FOR SHARE</c>, <c>FOR KEY SHARE</c>,
    /// <c>NOWAIT</c>, and <c>SKIP LOCKED</c> and permits the combined EF Core/Npgsql/interceptor
    /// black box to translate them. Four commands use one table; the remaining three exercise a
    /// reference join, a collection join whose preserved root relation is locked, and a three-table
    /// fluent combination with two valid table-scoped lock clauses. PostgreSQL does not permit locking
    /// the nullable side of an outer join, so collection-include cases target a preserved relation
    /// rather than the collection table. The test assesses the resulting commands only by requiring every
    /// expected clause and modifier to be present. Second, after connecting, it verifies that the
    /// server reports the requested major version and creates temporary <c>Parents</c>,
    /// <c>Owners</c>, and <c>Children</c> tables with the columns selected by the commands.
    /// <para>
    /// Each command is submitted as <c>EXPLAIN &lt;generated SQL&gt;</c>. Prefixing with
    /// <c>EXPLAIN</c> forces PostgreSQL to parse, analyze, and plan the statement while avoiding
    /// execution of lock acquisition and result retrieval, which keeps the assessment focused on
    /// server acceptance of syntax and query structure.
    /// </para>
    /// <para>
    /// The test passes only when black-box translation produces every expected clause, the server
    /// major matches the row's expected version, all seven representative emitted commands are
    /// accepted by every member of the 15-19 version matrix, and no connection, DDL, preparation,
    /// parsing, or planning operation throws. Any missing observable clause, wrong version, missing
    /// prerequisite, or PostgreSQL error fails the test. Internal EF Core, Npgsql, and interceptor
    /// behavior is deliberately outside the acceptance criteria. The connection and temporary table
    /// are session-scoped and are cleaned by connection disposal; the fixture subsequently stops
    /// and removes the container.
    /// </para>
    /// </remarks>
    [Theory]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    public async Task PostgreSql_accepts_complete_generated_locking_syntax(int majorVersion)
    {
        (LockStrength Strength, WaitMode WaitMode, string Clause)[] simpleCases =
        [
            (LockStrength.Update, WaitMode.None, "FOR UPDATE OF p"),
            (LockStrength.NoKeyUpdate, WaitMode.NoWait, "FOR NO KEY UPDATE OF p NOWAIT"),
            (LockStrength.Share, WaitMode.SkipLocked, "FOR SHARE OF p SKIP LOCKED"),
            (LockStrength.KeyShare, WaitMode.SkipLocked, "FOR KEY SHARE OF p SKIP LOCKED")
        ];

        var simpleSql = simpleCases
            .Select(testCase => (
                Sql: RowLock.GenerateRowLockSql(testCase.Strength, testCase.WaitMode),
                Clauses: new[] { testCase.Clause }));
        var complexSql = new[]
        {
            (
                Sql: RowLock.GenerateReferenceIncludeRowLockSql(),
                Clauses: new[] { "FOR SHARE OF o NOWAIT" }),
            (
                Sql: RowLock.GenerateCollectionIncludeRowLockSql(),
                Clauses: new[] { "FOR KEY SHARE OF p SKIP LOCKED" }),
            (
                Sql: RowLock.GenerateCombinedIncludeRowLockSql(),
                Clauses: new[] { "FOR UPDATE OF p NOWAIT", "FOR SHARE OF o SKIP LOCKED" })
        };
        var generatedSql = simpleSql
            .Concat(complexSql)
            .ToArray();

        Assert.All(generatedSql, item =>
        {
            foreach (var clause in item.Clauses)
            {
                Assert.Contains(clause, item.Sql);
            }
        });

        await using var connection = new NpgsqlConnection(fixture.ConnectionString(majorVersion.ToString()));
        await connection.OpenAsync();
        Assert.Equal(majorVersion, connection.PostgreSqlVersion.Major);

        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TEMP TABLE "Owners" ("Id" integer PRIMARY KEY);
            INSERT INTO "Owners" ("Id") VALUES (1);
            CREATE TEMP TABLE "Parents" (
                "Id" integer PRIMARY KEY,
                "OwnerId" integer NOT NULL,
                "OptionalOwnerId" integer NULL
            );
            INSERT INTO "Parents" ("Id", "OwnerId", "OptionalOwnerId") VALUES (1, 1, NULL);
            CREATE TEMP TABLE "Children" ("Id" integer PRIMARY KEY, "ParentId" integer NOT NULL);
            INSERT INTO "Children" ("Id", "ParentId") VALUES (1, 1);
            """;
        await command.ExecuteNonQueryAsync();

        foreach (var item in generatedSql)
        {
            command.CommandText = $"EXPLAIN {item.Sql}";
            await command.ExecuteNonQueryAsync();
        }
    }
}
