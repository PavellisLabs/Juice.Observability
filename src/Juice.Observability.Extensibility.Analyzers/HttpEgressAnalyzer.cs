using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Juice.Observability.Extensibility.Analyzers
{
    /// <summary>
    /// JOI0001: an integration plugin reaches the network only through <c>IntegrationRunContext.Http</c>, so the destinations an admin listed are the only ones it can
    /// call. It works on symbols, so an alias, a <c>using static</c>, a fully qualified name and a target-typed <c>new()</c> are all seen.
    /// <para>
    /// Active in a compilation that declares a type implementing <c>IIntegrationPlugin</c> or <c>IIntegrationCollector</c>, or when the MSBuild property
    /// <c>JuiceIntegrationPlugin</c> is <c>true</c> (a helper project of a plugin). Banned: <c>HttpClient</c> and the handlers under it, sockets, <c>SslStream</c>,
    /// <c>WebRequest</c> and <c>WebClient</c>, <c>ClientWebSocket</c>, QUIC, <c>IHttpClientFactory</c> and <c>AddHttpClient</c>, <c>SmtpClient</c>, <c>Ping</c>,
    /// <c>Dns</c>, <c>Process</c> and <c>ProcessStartInfo</c>, and any type derived from one of them. Generated code is analyzed too.
    /// Exceptions and enums of those namespaces (<c>SocketException</c>, <c>SocketError</c>) open nothing, so they are allowed. Reflection and native code are left to review.
    /// </para>
    /// </summary>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class HttpEgressAnalyzer : DiagnosticAnalyzer
    {
        public const string DiagnosticId = "JOI0001";

        /// <summary>The MSBuild property that opts a project in (the package's props make it visible to the compiler as <c>build_property.JuiceIntegrationPlugin</c>).</summary>
        public const string OptInProperty = "JuiceIntegrationPlugin";

        public static readonly DiagnosticDescriptor Rule = new(
            DiagnosticId,
            "Integration plugins must use IntegrationRunContext.Http",
            "'{0}' opens a network path of its own; an integration plugin calls out only through IntegrationRunContext.Http",
            "Juice.Integrations",
            DiagnosticSeverity.Error,
            isEnabledByDefault: true,
            description: "Plugin calls leave only to the destinations an admin listed for the instance. Use IntegrationRunContext.Http (IIntegrationHttpClient) instead of HttpClient, sockets, WebRequest, web sockets or IHttpClientFactory.");

        private static readonly ImmutableHashSet<string> BannedTypes = ImmutableHashSet.Create(StringComparer.Ordinal,
            "System.Net.Http.HttpClient", "System.Net.Http.HttpMessageInvoker", "System.Net.Http.HttpClientHandler", "System.Net.Http.SocketsHttpHandler",
            "System.Net.Http.IHttpClientFactory", "System.Net.Security.SslStream", "System.Net.WebRequest", "System.Net.WebClient", "System.Net.WebSockets.ClientWebSocket",
            // Other ways out: mail, ICMP, DNS (a lookup can carry data out), and starting a process (which has a network of its own).
            "System.Net.Mail.SmtpClient", "System.Net.NetworkInformation.Ping", "System.Net.Dns", "System.Diagnostics.Process", "System.Diagnostics.ProcessStartInfo");

        private static readonly string[] BannedNamespaces = ["System.Net.Sockets", "System.Net.Quic"];

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(Rule);

        public override void Initialize(AnalysisContext context)
        {
            // Generated code is plugin code too: an auto-generated or *.g.cs file is no way round the rule.
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
            context.EnableConcurrentExecution();
            context.RegisterCompilationStartAction(start =>
            {
                if (!InScope(start.Compilation, start.Options.AnalyzerConfigOptionsProvider.GlobalOptions))
                {
                    return;
                }
                start.RegisterSyntaxNodeAction(Name, SyntaxKind.IdentifierName, SyntaxKind.GenericName);
                start.RegisterOperationAction(ImplicitNew, OperationKind.ObjectCreation);
            });
        }

        private static bool InScope(Compilation compilation, AnalyzerConfigOptions global)
        {
            if (global.TryGetValue("build_property." + OptInProperty, out var value) && string.Equals(value?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            var plugin = compilation.GetTypeByMetadataName("Juice.Observability.Extensibility.IIntegrationPlugin");
            var collector = compilation.GetTypeByMetadataName("Juice.Observability.Extensibility.IIntegrationCollector");
            if (plugin is null && collector is null)
            {
                return false;
            }
            return Implements(compilation.Assembly.GlobalNamespace, plugin, collector);
        }

        /// <summary>Whether a type declared in this compilation implements one of the plugin interfaces.</summary>
        private static bool Implements(INamespaceSymbol ns, INamedTypeSymbol? plugin, INamedTypeSymbol? collector)
        {
            foreach (var member in ns.GetMembers())
            {
                if (member is INamespaceSymbol child)
                {
                    if (Implements(child, plugin, collector))
                    {
                        return true;
                    }
                }
                else if (member is INamedTypeSymbol type && ImplementsInType(type, plugin, collector))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool ImplementsInType(INamedTypeSymbol type, INamedTypeSymbol? plugin, INamedTypeSymbol? collector)
        {
            foreach (var @interface in type.AllInterfaces)
            {
                var original = @interface.OriginalDefinition;
                if (SymbolEqualityComparer.Default.Equals(original, plugin) || SymbolEqualityComparer.Default.Equals(original, collector))
                {
                    return true;
                }
            }
            foreach (var nested in type.GetTypeMembers())
            {
                if (ImplementsInType(nested, plugin, collector))
                {
                    return true;
                }
            }
            return false;
        }

        private static void Name(SyntaxNodeAnalysisContext context)
        {
            var node = context.Node;
            // `var` binds to the type it stands for, which is reported where it is named (or by the call that made it).
            if (node is IdentifierNameSyntax { IsVar: true })
            {
                return;
            }
            // The right side of a qualified name or member access is reported by its own node; the left (a namespace or another type) by theirs.
            var symbol = context.SemanticModel.GetSymbolInfo(node, context.CancellationToken).Symbol;
            if (symbol is IAliasSymbol alias)
            {
                symbol = alias.Target;
            }
            string? banned = symbol switch
            {
                INamedTypeSymbol type when IsBannedType(type) => type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
                IMethodSymbol { MethodKind: MethodKind.Constructor } constructor when IsBannedType(constructor.ContainingType) => constructor.ContainingType.Name,
                IMethodSymbol method when method.Name == "AddHttpClient" => "AddHttpClient",
                _ => null,
            };
            if (banned is not null)
            {
                context.ReportDiagnostic(Diagnostic.Create(Rule, node.GetLocation(), banned));
            }
        }

        /// <summary>A target-typed <c>new()</c> names no type, so the constructor is looked at on its operation.</summary>
        private static void ImplicitNew(OperationAnalysisContext context)
        {
            if (context.Operation is IObjectCreationOperation { Syntax: ImplicitObjectCreationExpressionSyntax, Constructor: { } constructor } && IsBannedType(constructor.ContainingType))
            {
                context.ReportDiagnostic(Diagnostic.Create(Rule, context.Operation.Syntax.GetLocation(), constructor.ContainingType.Name));
            }
        }

        /// <summary>The type, or one it derives from, is banned (exceptions and enums are never: they open nothing).</summary>
        private static bool IsBannedType(INamedTypeSymbol type)
        {
            if (type.TypeKind == TypeKind.Enum || Derives(type, "System.Exception"))
            {
                return false;
            }
            for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
            {
                if (IsBannedExactly(current.OriginalDefinition))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsBannedExactly(INamedTypeSymbol type)
        {
            var ns = type.ContainingNamespace?.ToDisplayString();
            if (ns is null)
            {
                return false;
            }
            if (BannedTypes.Contains(ns + "." + type.MetadataName))
            {
                return true;
            }
            foreach (var banned in BannedNamespaces)
            {
                if (ns == banned || ns.StartsWith(banned + ".", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool Derives(INamedTypeSymbol type, string metadataName)
        {
            for (var current = type.BaseType; current is not null; current = current.BaseType)
            {
                if (current.ToDisplayString() == metadataName)
                {
                    return true;
                }
            }
            return false;
        }
    }
}
