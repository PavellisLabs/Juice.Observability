using System.Collections.Immutable;
using Juice.Observability.Extensibility;
using Juice.Observability.Extensibility.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Juice.Observability.Tests.Analyzers
{
    /// <summary>JOI0003 on small compilations: <c>IAssessmentWriter&lt;T&gt;</c> may name only a producer type declared in the compilation being built (3a, HIGH 1).</summary>
    [Trait("Milestone", "3a-B")]
    public sealed class AssessmentWriterAnalyzerTests
    {
        private const string OtherModule = """
            namespace Other { public sealed class OtherProducer { } }
            """;

        private static readonly Lazy<ImmutableArray<MetadataReference>> References = new(() =>
        {
            var trusted = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!.Split(Path.PathSeparator);
            return [.. trusted.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)),
                MetadataReference.CreateFromFile(typeof(IAssessmentWriter<>).Assembly.Location)];
        });

        private static CSharpCompilation Compile(string name, string source, params MetadataReference[] more)
        {
            var compilation = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source, cancellationToken: TestContext.Current.CancellationToken)],
                [.. References.Value, .. more], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
            // A typo in a test source would pass for "not flagged".
            var errors = compilation.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
            return compilation;
        }

        private static async Task<List<Diagnostic>> RunAsync(string source)
        {
            var other = Compile("OtherModule", OtherModule).ToMetadataReference();
            var compilation = Compile("ModuleUnderTest", source, other);
            var analyzers = compilation.WithAnalyzers([new AssessmentWriterAnalyzer()]);
            return [.. (await analyzers.GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken)).Where(d => d.Id == AssessmentWriterAnalyzer.DiagnosticId)];
        }

        private static string Module(string body) => $$"""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Juice.Observability.Extensibility;
            using Microsoft.Extensions.DependencyInjection;

            public sealed class MyProducer { }

            public sealed class Uses
            {
                {{body}}
            }
            """;

        [Theory]
        [InlineData("public Uses(IAssessmentWriter<Other.OtherProducer> writer) { }")]
        [InlineData("public object Get(IServiceProvider sp) => sp.GetRequiredService<IAssessmentWriter<Other.OtherProducer>>();")]
        [InlineData("public object Get(IServiceProvider sp) => sp.GetService<IAssessmentWriter<Other.OtherProducer>>()!;")]
        [InlineData("public Uses([FromKeyedServices(\"pro-changes\")] IAssessmentWriter<Other.OtherProducer> writer) { }")]
        [InlineData("private IAssessmentWriter<Other.OtherProducer>? _field;")]
        [InlineData("public Type T => typeof(IAssessmentWriter<Other.OtherProducer>);")]
        [InlineData("public Uses(IAssessmentWriter<object> writer) { }")]
        [InlineData("public void Use<T>(IAssessmentWriter<T> writer) where T : class { }")]
        public async Task Naming_other_assemblys_producer_type_fails_buildAsync(string body)
        {
            var diagnostics = await RunAsync(Module(body));
            var one = Assert.Single(diagnostics);
            Assert.Equal(DiagnosticSeverity.Error, one.Severity);
        }

        [Theory]
        [InlineData("public Uses(IAssessmentWriter<MyProducer> writer) { }")]
        [InlineData("public object Get(IServiceProvider sp) => sp.GetRequiredService<IAssessmentWriter<MyProducer>>();")]
        [InlineData("public Uses([FromKeyedServices(\"x\")] IAssessmentWriter<Uses> writer) { }")]
        [InlineData("public Type T => typeof(IAssessmentWriter<>);")]
        [InlineData("public Task<AssessmentWriteResult> Write(IAssessmentWriter<MyProducer> w, Assessment a) => w.WriteAsync(Guid.Empty, a, CancellationToken.None);")]
        public async Task Own_type_compilesAsync(string body) => Assert.Empty(await RunAsync(Module(body)));

        [Fact]
        public async Task A_compilation_without_the_extensibility_package_is_not_analysedAsync()
        {
            var compilation = CSharpCompilation.Create("Plain", [CSharpSyntaxTree.ParseText("public sealed class A { }", cancellationToken: TestContext.Current.CancellationToken)],
                References.Value.RemoveAll(r => r.Display?.EndsWith("Juice.Observability.Extensibility.dll", StringComparison.OrdinalIgnoreCase) == true));
            var diagnostics = await compilation.WithAnalyzers([new AssessmentWriterAnalyzer()]).GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
            Assert.Empty(diagnostics);
        }
    }
}
