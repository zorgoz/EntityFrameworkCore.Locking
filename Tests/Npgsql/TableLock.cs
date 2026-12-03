using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using EntityFrameworkCore.Locking.Npgsql.RowLock;
using EntityFrameworkCore.Locking.Npgsql.TableLock;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace EntityFrameworkCore.Locking.Npgsql.Tests.Npgsql;

/// <summary>
/// Checks emitted PostgreSQL table-lock statements against the documented LOCK grammar.
/// These tests do not require a database or Docker.
/// </summary>
public sealed class TableLock
{
    public static TheoryData<TableLockMode, string> Modes =>
        new()
        {
            { TableLockMode.AccessShare, "ACCESS SHARE" },
            { TableLockMode.RowShare, "ROW SHARE" },
            { TableLockMode.RowExclusive, "ROW EXCLUSIVE" },
            { TableLockMode.ShareUpdateExclusive, "SHARE UPDATE EXCLUSIVE" },
            { TableLockMode.Share, "SHARE" },
            { TableLockMode.ShareRowExclusive, "SHARE ROW EXCLUSIVE" },
            { TableLockMode.Exclusive, "EXCLUSIVE" },
            { TableLockMode.AccessExclusive, "ACCESS EXCLUSIVE" }
        };

    [Theory]
    [MemberData(nameof(Modes))]
    public void DbSet_api_generates_each_documented_table_lock_mode(
        TableLockMode mode,
        string sqlMode)
    {
        using var context = CreateContext();

        var commands = Generate(context, context.Parents.WithTableLock(mode));

        var command = Assert.Single(commands);
        Assert.Equal($"LOCK TABLE \"Parents\"* IN {sqlMode} MODE", command);
        TableLockSyntaxAnalyzer.AssertAccepted(command);
    }

    [Theory]
    [InlineData(TableLockScope.Descendants, TableLockWaitMode.Wait, "LOCK TABLE \"Parents\"* IN SHARE MODE")]
    [InlineData(TableLockScope.Descendants, TableLockWaitMode.NoWait, "LOCK TABLE \"Parents\"* IN SHARE MODE NOWAIT")]
    [InlineData(TableLockScope.Only, TableLockWaitMode.Wait, "LOCK TABLE ONLY \"Parents\" IN SHARE MODE")]
    [InlineData(TableLockScope.Only, TableLockWaitMode.NoWait, "LOCK TABLE ONLY \"Parents\" IN SHARE MODE NOWAIT")]
    public void DbSet_api_generates_scope_and_wait_options(
        TableLockScope scope,
        TableLockWaitMode waitMode,
        string expected)
    {
        using var context = CreateContext();

        var command = Assert.Single(
            Generate(context, context.Parents.WithTableLock(TableLockMode.Share, scope, waitMode)));

        Assert.Equal(expected, command);
        TableLockSyntaxAnalyzer.AssertAccepted(command);
    }

    [Fact]
    public void Navigation_api_targets_collection_element_table()
    {
        using var context = CreateContext();

        var command = Assert.Single(
            Generate(context, context.Parents.WithTableLock(
                parent => parent.Children,
                TableLockMode.RowExclusive)));

        Assert.Equal("LOCK TABLE \"Children\"* IN ROW EXCLUSIVE MODE", command);
        TableLockSyntaxAnalyzer.AssertAccepted(command);
    }

    [Fact]
    public void Stable_read_helper_uses_share_mode()
    {
        using var context = CreateContext();

        var command = Assert.Single(Generate(context, context.Parents.WithTableLockForStableRead()));

        Assert.Equal("LOCK TABLE \"Parents\"* IN SHARE MODE", command);
    }

    [Fact]
    public void Write_helper_uses_share_row_exclusive_mode()
    {
        using var context = CreateContext();

        var command = Assert.Single(Generate(context, context.Parents.WithTableLockForWrite()));

        Assert.Equal("LOCK TABLE \"Parents\"* IN SHARE ROW EXCLUSIVE MODE", command);
    }

    [Fact]
    public void Fluent_requests_preserve_order_and_coexist_with_row_lock_tags()
    {
        using var context = CreateContext();

        var query = context.Parents
            .WithRowLock(LockStrength.Update)
            .WithTableLock(TableLockMode.Share, TableLockScope.Only)
            .WithTableLock<Parent, Owner>(
                parent => parent.Owner,
                TableLockMode.RowShare,
                waitMode: TableLockWaitMode.NoWait);

        var commands = Generate(context, query);

        Assert.Equal(
            [
                "LOCK TABLE ONLY \"Parents\" IN SHARE MODE",
                "LOCK TABLE \"Owners\"* IN ROW SHARE MODE NOWAIT"
            ],
            commands);
        Assert.All(commands, TableLockSyntaxAnalyzer.AssertAccepted);
    }

    [Fact]
    public void Combined_row_and_multiple_table_lock_requests_preserve_each_option()
    {
        using var context = CreateContext();

        var query = context.Parents
            .WithRowLock(LockStrength.Update, WaitMode.NoWait)
            .WithTableLock(TableLockMode.Share, TableLockScope.Only)
            .WithTableLock<Parent, Owner>(
                parent => parent.Owner,
                TableLockMode.RowShare,
                TableLockScope.Descendants,
                TableLockWaitMode.NoWait)
            .WithTableLock<Parent, ICollection<Child>>(
                parent => parent.Children,
                TableLockMode.ShareRowExclusive,
                TableLockScope.Only)
            .Where(parent => parent.Id > 0);

        var commands = Generate(context, query);

        Assert.Equal(
            [
                "LOCK TABLE ONLY \"Parents\" IN SHARE MODE",
                "LOCK TABLE \"Owners\"* IN ROW SHARE MODE NOWAIT",
                "LOCK TABLE ONLY \"Children\" IN SHARE ROW EXCLUSIVE MODE"
            ],
            commands);
        Assert.All(commands, TableLockSyntaxAnalyzer.AssertAccepted);
    }

    [Fact]
    public void Invalid_mode_is_rejected_when_composing_query()
    {
        using var context = CreateContext();

        Assert.Throws<ArgumentOutOfRangeException>(
            () => context.Parents.WithTableLock((TableLockMode)99));
    }

    private static List<string> Generate<TEntity>(RowLockContext context, IQueryable<TEntity> query) =>
        TableLockSyntaxAnalyzer.Generate(context, query.ToQueryString());

    private static RowLockContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<RowLockContext>()
            .UseNpgsql("Host=localhost;Database=table_lock_tests;Username=test;Password=test")
            .Options;
        return new RowLockContext(options);
    }

    private sealed class RowLockContext(DbContextOptions<RowLockContext> options) : DbContext(options)
    {
        public DbSet<Parent> Parents => Set<Parent>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Parent>().ToTable("Parents");
            modelBuilder.Entity<Owner>().ToTable("Owners");
            modelBuilder.Entity<Child>().ToTable("Children");
            modelBuilder.Entity<Parent>()
                .HasMany(parent => parent.Children)
                .WithOne()
                .HasForeignKey(child => child.ParentId);
            modelBuilder.Entity<Parent>()
                .HasOne(parent => parent.Owner)
                .WithMany()
                .HasForeignKey(parent => parent.OwnerId);
        }
    }

    internal static class TableLockSyntaxAnalyzer
    {
        private static readonly MethodInfo GenerateLockCommands =
            typeof(TableLockMode).Assembly.GetType(
                "EntityFrameworkCore.Locking.Npgsql.TableLock.NpgsqlTableLockInterceptor",
                throwOnError: true)!
            .GetMethod(
                "GenerateLockCommands",
                BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("The table-lock command generator was not found.");

        internal static List<string> Generate(DbContext context, string commandText) =>
            (List<string>)(GenerateLockCommands.Invoke(null, [commandText, context])
                ?? throw new InvalidOperationException("The table-lock command generator returned null."));

        internal static void AssertAccepted(string command)
        {
            const string grammar =
                "^LOCK TABLE (?<scope>ONLY )?" +
                "(?<name>\"[^\"]+\"(?:\\.\"[^\"]+\")?)" +
                "(?<descendants>\\*)? IN " +
                "(?:ACCESS SHARE|ROW SHARE|ROW EXCLUSIVE|SHARE UPDATE EXCLUSIVE|SHARE|SHARE ROW EXCLUSIVE|EXCLUSIVE|ACCESS EXCLUSIVE)" +
                " MODE(?: NOWAIT)?$";

            Assert.Matches(grammar, command);
        }
    }

    private sealed class Parent
    {
        public int Id { get; set; }
        public int OwnerId { get; set; }
        public Owner Owner { get; set; } = null!;
        public ICollection<Child> Children { get; set; } = [];
    }

    private sealed class Owner
    {
        public int Id { get; set; }
    }

    private sealed class Child
    {
        public int Id { get; set; }
        public int ParentId { get; set; }
    }
}
