using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace EntityFrameworkCore.Locking.Npgsql.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NullableReferenceNavigationAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "EFLK001";

    private static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Row-locked reference navigation may be nullable",
        "Reference navigation expression '{0}' is annotated nullable; EF can translate this navigation to an outer join, whose rows cannot be PostgreSQL-locked",
        "Entity Framework Core",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "C# nullable annotations are advisory for EF Core relationship translation. Verify that the runtime model requires this navigation; the interceptor still validates generated SQL.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Rule];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxNodeAction(AnalyzeInvocation, SyntaxKind.InvocationExpression);
    }

    private static void AnalyzeInvocation(SyntaxNodeAnalysisContext context)
    {
        var invocation = (InvocationExpressionSyntax)context.Node;
        if (context.SemanticModel.GetSymbolInfo(invocation, context.CancellationToken).Symbol is
                not IMethodSymbol method ||
            method.Name != "IncludeReferenceWithRowLock" ||
            method.ContainingType.ToDisplayString() !=
                "EntityFrameworkCore.Locking.Npgsql.RowLock.Extensions")
        {
            return;
        }

        ArgumentSyntax? navigation = null;
        NullableAnnotation returnAnnotation = NullableAnnotation.None;
        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            var expressionType = context.SemanticModel
                .GetTypeInfo(argument.Expression, context.CancellationToken)
                .ConvertedType as INamedTypeSymbol;
            var delegateType = expressionType?.TypeArguments.FirstOrDefault() as INamedTypeSymbol;

            if (expressionType is null ||
                expressionType.OriginalDefinition.ToDisplayString() !=
                    "System.Linq.Expressions.Expression<TDelegate>" ||
                delegateType?.DelegateInvokeMethod is null)
            {
                continue;
            }

            navigation = argument;
            returnAnnotation =
                delegateType.DelegateInvokeMethod.ReturnType.NullableAnnotation;
            break;
        }

        if (navigation is not null && returnAnnotation == NullableAnnotation.Annotated)
        {
            context.ReportDiagnostic(
                Diagnostic.Create(
                    Rule,
                    navigation.GetLocation(),
                    navigation.Expression.ToString()));
        }
    }
}
