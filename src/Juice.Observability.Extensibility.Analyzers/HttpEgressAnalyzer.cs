using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Juice.Observability.Extensibility.Analyzers
{
    /// <summary>
    /// JOI0001: an integration plugin reaches the network only through <c>IntegrationRunContext.Http</c>. Skeleton: the rule arrives with its tests.
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class HttpEgressAnalyzer : DiagnosticAnalyzer
    {
        public const string DiagnosticId = "JOI0001";

        public static readonly DiagnosticDescriptor Rule = new(
            DiagnosticId,
            "Integration plugins must use IntegrationRunContext.Http",
            "'{0}' opens a network path of its own; an integration plugin calls out only through IntegrationRunContext.Http",
            "Juice.Integrations",
            DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            description: "Plugin calls leave only to the destinations an admin listed for the instance. Use IntegrationRunContext.Http (IIntegrationHttpClient) instead of HttpClient, sockets, WebRequest, web sockets or IHttpClientFactory.");

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(Rule);

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
        }
    }
}
