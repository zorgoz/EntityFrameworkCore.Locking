using System.Collections.Immutable;
using EntityFrameworkCore.Locking.Npgsql.Analyzers;
using EntityFrameworkCore.Locking.Npgsql.RowLock;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace EntityFrameworkCore.Locking.Npgsql.Tests.Npgsql;

public sealed class NullableReferenceNavigationAnalyzerTests
{
    private static readonly ImmutableArray<MetadataReference> MetadataReferences =
        CreateMetadataReferences();

    [Fact]
    public async Task Explicitly_nullable_reference_reports_warning()
    {
        var diagnostics = await AnalyzeAsync(
            """
            #nullable enable
            using System.Linq;
            using EntityFrameworkCore.Locking.Npgsql.RowLock;
            using Microsoft.EntityFrameworkCore;

            public sealed class Parent
            {
                public Owner? Owner { get; set; }
            }

            public sealed class Owner;

            public sealed class Consumer
            {
                public static IQueryable<Parent> Query(DbSet<Parent> parents)
                    => parents.IncludeReferenceWithRowLock(
                        parent => parent.Owner,
                        LockStrength.Share,
                        WaitMode.NoWait);
            }
            """);

        var diagnostic = Assert.Single(
            diagnostics,
            item => item.Id == NullableReferenceNavigationAnalyzer.DiagnosticId);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
    }

    [Fact]
    public async Task Non_nullable_reference_does_not_report_warning()
    {
        var diagnostics = await AnalyzeAsync(
            """
            #nullable enable
            using System.Linq;
            using EntityFrameworkCore.Locking.Npgsql.RowLock;
            using Microsoft.EntityFrameworkCore;

            public sealed class Parent
            {
                public Owner Owner { get; set; } = null!;
            }

            public sealed class Owner;

            public sealed class Consumer
            {
                public static IQueryable<Parent> Query(DbSet<Parent> parents)
                    => parents.IncludeReferenceWithRowLock(
                        parent => parent.Owner,
                        LockStrength.Share);
            }
            """);

        Assert.DoesNotContain(
            diagnostics,
            item => item.Id == NullableReferenceNavigationAnalyzer.DiagnosticId);
    }

    [Fact]
    public async Task Oblivious_nullable_context_does_not_report_warning()
    {
        var diagnostics = await AnalyzeAsync(
            """
            #nullable disable
            using System.Linq;
            using EntityFrameworkCore.Locking.Npgsql.RowLock;
            using Microsoft.EntityFrameworkCore;

            public sealed class Parent
            {
                public Owner Owner { get; set; }
            }

            public sealed class Owner;

            public sealed class Consumer
            {
                public static IQueryable<Parent> Query(DbSet<Parent> parents)
                    => parents.IncludeReferenceWithRowLock(
                        parent => parent.Owner,
                        LockStrength.Share);
            }
            """);

        Assert.DoesNotContain(
            diagnostics,
            item => item.Id == NullableReferenceNavigationAnalyzer.DiagnosticId);
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source)
    {
        var compilation = CSharpCompilation.Create(
            "AnalyzerConsumer",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview))],
            MetadataReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var compilationDiagnostics = compilation.GetDiagnostics();
        Assert.DoesNotContain(
            compilationDiagnostics,
            diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        var analyzer = new NullableReferenceNavigationAnalyzer();
        return await compilation
            .WithAnalyzers([analyzer])
            .GetAnalyzerDiagnosticsAsync();
    }

    private static ImmutableArray<MetadataReference> CreateMetadataReferences()
    {
        var trustedAssemblies =
            (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        var builder = ImmutableArray.CreateBuilder<MetadataReference>();

        foreach (var path in trustedAssemblies.Split(Path.PathSeparator))
        {
            builder.Add(MetadataReference.CreateFromFile(path));
        }

        builder.Add(MetadataReference.CreateFromFile(typeof(Extensions).Assembly.Location));
        builder.Add(MetadataReference.CreateFromFile(typeof(DbSet<>).Assembly.Location));
        return builder.ToImmutable();
    }
}
