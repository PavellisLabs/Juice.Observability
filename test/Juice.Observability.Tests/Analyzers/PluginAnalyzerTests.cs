using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Juice.Observability.Extensibility;
using Juice.Observability.Extensibility.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Juice.Observability.Tests.Analyzers
{
    /// <summary>
    /// JOI0001 on small compilations (I3, decision 6): the analyzer runs where a type implements <c>IIntegrationPlugin</c> or <c>IIntegrationCollector</c>, or where the
    /// project opted in, and flags raw HTTP and sockets by symbol. Not an analyzer of this project (its own <c>sample.jobs</c> plugin lives beside HTTP test code).
    /// </summary>
    [Trait("Milestone", "INT-I3")]
    public sealed class PluginAnalyzerTests
    {
        private const string Plugin = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Juice.Observability.Extensibility;

            public sealed class MyPlugin : IIntegrationPlugin
            {
                public async Task<ValidationReport> ValidateAsync(IntegrationRunContext context, CancellationToken ct)
                {
                    BODY
                    return new ValidationReport(true, []);
                }
            }
            """;

        private static string WithBody(string body, string usings = "") => (usings + "\n" + Plugin).Replace("BODY", body);

        private static readonly Lazy<ImmutableArray<MetadataReference>> References = new(() =>
        {
            var trusted = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!.Split(Path.PathSeparator);
            return [.. trusted.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)),
                MetadataReference.CreateFromFile(typeof(IIntegrationPlugin).Assembly.Location)];
        });

        private sealed class Options(IReadOnlyDictionary<string, string> global) : AnalyzerConfigOptionsProvider
        {
            private sealed class Bag(IReadOnlyDictionary<string, string> values) : AnalyzerConfigOptions
            {
                public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
            }

            private readonly Bag _bag = new(global);

            public override AnalyzerConfigOptions GlobalOptions => _bag;

            public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => _bag;

            public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => _bag;
        }

        private static async Task<List<Diagnostic>> RunAsync(string source, bool referenceExtensibility = true, string? optIn = null)
        {
            var references = referenceExtensibility ? References.Value : References.Value.RemoveAll(r => r.Display?.EndsWith("Juice.Observability.Extensibility.dll", StringComparison.OrdinalIgnoreCase) == true);
            var compilation = CSharpCompilation.Create("PluginUnderTest", [CSharpSyntaxTree.ParseText(source, cancellationToken: TestContext.Current.CancellationToken)], references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
            // The source must compile apart from what the analyzer says: a typo in a test would pass for "not flagged".
            var errors = compilation.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
            var global = new Dictionary<string, string>();
            if (optIn is not null)
            {
                global["build_property.JuiceIntegrationPlugin"] = optIn;
            }
            var analyzers = compilation.WithAnalyzers([new HttpEgressAnalyzer()], new AnalyzerOptions([], new Options(global)));
            return [.. (await analyzers.GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken)).Where(d => d.Id == HttpEgressAnalyzer.DiagnosticId)];
        }

        [Fact]
        public async Task Plugin_assembly_new_HttpClient_JOI0001()
        {
            var found = await RunAsync(WithBody("using var client = new System.Net.Http.HttpClient();"));
            var diagnostic = Assert.Single(found);
            Assert.Equal("JOI0001", diagnostic.Id);
            Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
            Assert.Contains("HttpClient", diagnostic.GetMessage());
            // A target-typed new, and the handlers under it.
            Assert.NotEmpty(await RunAsync(WithBody("System.Net.Http.HttpClient client = new();")));
            Assert.NotEmpty(await RunAsync(WithBody("using var h = new System.Net.Http.HttpClientHandler();")));
            Assert.NotEmpty(await RunAsync(WithBody("using var h = new System.Net.Http.SocketsHttpHandler();")));
            Assert.NotEmpty(await RunAsync(WithBody("using var h = new System.Net.Http.HttpMessageInvoker(new System.Net.Http.SocketsHttpHandler());")));
        }

        [Fact]
        public async Task Socket_TcpClient_WebRequest_HttpClientFactory_flagged()
        {
            Assert.NotEmpty(await RunAsync(WithBody("using var c = new System.Net.Sockets.TcpClient();")));
            Assert.NotEmpty(await RunAsync(WithBody("using var c = new System.Net.Sockets.UdpClient();")));
            Assert.NotEmpty(await RunAsync(WithBody("using var s = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);")));
            Assert.NotEmpty(await RunAsync(WithBody("System.Net.Sockets.NetworkStream? n = null; _ = n;")));
            Assert.NotEmpty(await RunAsync(WithBody("System.Net.Security.SslStream? s = null; _ = s;")));
            Assert.NotEmpty(await RunAsync(WithBody("var r = System.Net.WebRequest.Create(\"https://example.com\");")));
            Assert.NotEmpty(await RunAsync(WithBody("var r = System.Net.HttpWebRequest.Create(\"https://example.com\");")));
            Assert.NotEmpty(await RunAsync(WithBody("using var w = new System.Net.WebClient();")));
            Assert.NotEmpty(await RunAsync(WithBody("using var w = new System.Net.WebSockets.ClientWebSocket();")));
            Assert.NotEmpty(await RunAsync(WithBody("System.Net.Http.IHttpClientFactory? f = null; _ = f;")));
            Assert.NotEmpty(await RunAsync(WithBody("var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection(); Microsoft.Extensions.DependencyInjection.HttpClientFactoryServiceCollectionExtensions.AddHttpClient(services);")));
            Assert.NotEmpty(await RunAsync(WithBody("var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection(); services.AddHttpClient(\"x\");", "using Microsoft.Extensions.DependencyInjection;")));
            Assert.NotEmpty(await RunAsync(WithBody("var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection(); services.AddHttpClient<MyPlugin>();", "using Microsoft.Extensions.DependencyInjection;")));
            // A type derived from a banned one, declared and used.
            Assert.NotEmpty(await RunAsync(WithBody("using var c = new Mine();") + "\npublic sealed class Mine : System.Net.Http.HttpClient { }"));
        }

        [Fact]
        public async Task Alias_and_fully_qualified_use_flagged()
        {
            Assert.NotEmpty(await RunAsync(WithBody("using var c = new Client();", "using Client = System.Net.Http.HttpClient;")));
            Assert.NotEmpty(await RunAsync(WithBody("using var c = new Tcp();", "using Tcp = System.Net.Sockets.TcpClient;")));
            Assert.NotEmpty(await RunAsync(WithBody("using var c = new System.Net.Http.HttpClient();")));
            Assert.NotEmpty(await RunAsync(WithBody("using var c = new global::System.Net.Http.HttpClient();")));
            Assert.NotEmpty(await RunAsync(WithBody("using var c = new HttpClient();", "using System.Net.Http;")));
            Assert.NotEmpty(await RunAsync(WithBody("var t = typeof(System.Net.Http.HttpClient); _ = t;")));
        }

        [Fact]
        public async Task Non_plugin_assembly_not_flagged()
        {
            const string helper = """
                using System.Net.Http;

                public static class Helper
                {
                    public static HttpClient Make() => new HttpClient();
                }
                """;
            // The assembly implements no plugin type: it may do as it likes.
            Assert.Empty(await RunAsync(helper));
            // Referencing the Extensibility package is not enough, and neither is a plugin type used rather than implemented.
            Assert.Empty(await RunAsync(helper + "\npublic sealed class Uses { public IIntegrationPluginHolder? H; }\npublic sealed class IIntegrationPluginHolder { }"));
            Assert.Empty(await RunAsync(helper, referenceExtensibility: false));
        }

        [Fact]
        public async Task Opt_in_property_flags_helper_project()
        {
            const string helper = """
                public static class Helper
                {
                    public static System.Net.Http.HttpClient Make() => new System.Net.Http.HttpClient();
                }
                """;
            Assert.Empty(await RunAsync(helper));
            Assert.NotEmpty(await RunAsync(helper, optIn: "true"));
            Assert.NotEmpty(await RunAsync(helper, optIn: "True"));
            // Opting in works without a reference to the contract too (a helper project that never sees the plugin interfaces).
            Assert.NotEmpty(await RunAsync(helper, referenceExtensibility: false, optIn: "true"));
            Assert.Empty(await RunAsync(helper, optIn: "false"));
        }

        [Fact]
        public async Task Plugin_implementing_collector_only_is_in_scope()
        {
            const string collector = """
                using System.Threading;
                using System.Threading.Tasks;
                using Juice.Observability.Extensibility;

                public sealed class Collect : IIntegrationCollector
                {
                    public Task<CollectionOutcome> CollectAsync(IntegrationRunContext context, ICollectionSinks sinks, CancellationToken ct)
                    {
                        using var c = new System.Net.Http.HttpClient();
                        return Task.FromResult(new CollectionOutcome(CollectionResult.Succeeded));
                    }
                }
                """;
            Assert.NotEmpty(await RunAsync(collector));
        }

        [Fact]
        public async Task Using_IIntegrationHttpClient_clean()
        {
            var body = """
                var response = await context.Http.SendAsync(new IntegrationHttpRequest(System.Net.Http.HttpMethod.Get, new Uri("https://jobs.example/api"))
                {
                    Credential = new IntegrationCredential.Bearer("apiToken"),
                    Content = new System.Net.Http.StringContent("{}"),
                    Headers = new System.Collections.Generic.Dictionary<string, string> { ["Accept"] = "application/json" },
                }, ct);
                try { _ = response.StatusCode; }
                catch (IntegrationEgressException e) when (e.Reason == IntegrationEgressRefusal.NotListed) { }
                using var span = context.Telemetry.Executions.StartActivity("collect");
                var uri = new UriBuilder("https://jobs.example"); _ = System.Net.IPAddress.Loopback; _ = uri;
                """;
            Assert.Empty(await RunAsync(WithBody(body)));
        }

        [Fact]
        public async Task Exceptions_and_enums_of_the_banned_namespaces_are_not_flagged()
        {
            Assert.Empty(await RunAsync(WithBody("try { } catch (System.Net.Sockets.SocketException e) when (e.SocketErrorCode == System.Net.Sockets.SocketError.TimedOut) { }")));
        }
    }
}
