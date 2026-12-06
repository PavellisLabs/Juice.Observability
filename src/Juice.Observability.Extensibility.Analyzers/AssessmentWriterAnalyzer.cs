using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Juice.Observability.Extensibility.Analyzers
{
    /// <summary>
    /// JOI0003: a module names <c>IAssessmentWriter&lt;T&gt;</c> only for a producer type declared in its own project. The host binds each writer to the module that registered
    /// <c>T</c>, so another assembly's producer type is a way to write as another module. Every place the interface is named is seen (a constructor parameter,
    /// <c>GetService&lt;&gt;</c>, <c>[FromKeyedServices]</c>, a field, <c>typeof</c>), and so is a type parameter, which names no type of this project.
    /// Reflection (<c>MakeGenericType</c>) is left to review, as for JOI0001.
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class AssessmentWriterAnalyzer : DiagnosticAnalyzer
    {
        public const string DiagnosticId = "JOI0003";

        public static readonly DiagnosticDescriptor Rule = new(
            DiagnosticId,
            "An assessment writer is for a producer type of the module's own project",
            "'{0}' names a producer type that is not declared in this project; IAssessmentWriter<T> is for a type of your own module",
            "Juice.Assessments",
            DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            description: "A module writes assessments as its own producers only. Register a type of this project with AddAssessmentProducer<T> and ask for IAssessmentWriter<T> of that type.");

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(Rule);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
            context.EnableConcurrentExecution();
            context.RegisterCompilationStartAction(start =>
            {
                var writer = start.Compilation.GetTypeByMetadataName("Juice.Observability.Extensibility.IAssessmentWriter`1");
                if (writer is null)
                {
                    return;
                }
                start.RegisterSyntaxNodeAction(c => Name(c, writer, start.Compilation.Assembly), SyntaxKind.GenericName);
            });
        }

        private static void Name(SyntaxNodeAnalysisContext context, INamedTypeSymbol writer, IAssemblySymbol own)
        {
            var node = (GenericNameSyntax)context.Node;
            if (context.SemanticModel.GetSymbolInfo(node, context.CancellationToken).Symbol is not INamedTypeSymbol { IsUnboundGenericType: false, TypeArguments.Length: 1 } type
                || !SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, writer))
            {
                return;
            }
            var argument = type.TypeArguments[0];
            if (argument is not INamedTypeSymbol || !SymbolEqualityComparer.Default.Equals(argument.ContainingAssembly, own))
            {
                context.ReportDiagnostic(Diagnostic.Create(Rule, node.GetLocation(), argument.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)));
            }
        }
    }
}
