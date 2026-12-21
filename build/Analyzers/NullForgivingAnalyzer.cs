using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace MicroVM.Analyzers;

/// <summary>
/// Reports every use of the null-forgiving operator (<c>x!</c>). Handle the null case instead: a check,
/// <c>?? throw</c>, or a type that says what is really nullable.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NullForgivingAnalyzer : DiagnosticAnalyzer
{
    public const string Id = "NNF001";

    static readonly DiagnosticDescriptor Rule = new(
        Id,
        "Do not use the null-forgiving operator",
        "The null-forgiving operator '!' is not allowed; handle the null case instead",
        "Nullability",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Null-forgiving hides possible nulls from the compiler. Check for null, throw with a clear message, or change the declared type."
    );

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxNodeAction(
            c => c.ReportDiagnostic(Diagnostic.Create(Rule, c.Node.GetLastToken().GetLocation())),
            SyntaxKind.SuppressNullableWarningExpression
        );
    }
}
