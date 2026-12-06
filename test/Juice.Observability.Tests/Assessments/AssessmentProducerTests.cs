using Juice.Observability.Api;
using Juice.Observability.Api.Assessments;
using Juice.Observability.Api.Evidence;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Observability.Tests.Assessments
{
    /// <summary>
    /// Producer identity and the writer's refusals (3a slice B, review HIGH 1). The host binds a writer to the module that registered the producer type, so
    /// an <c>ai-x</c> module can't write as <c>pro-changes</c>. No database: the store and the evidence resolver are fakes.
    /// </summary>
    [Trait("Milestone", "3a-B")]
    public sealed class AssessmentProducerTests
    {
        private static readonly Guid Tenant = Guid.CreateVersion7(), Subject = Guid.CreateVersion7();
        private static readonly EvidenceRef Ref = EvidenceRef.Of("alert", Guid.CreateVersion7());

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static AssessmentClaim Claim(ClaimKind kind = ClaimKind.Hypothesis, params EvidenceRef[] evidence)
            => new(kind, "Latency rose after the deploy", evidence.Length == 0 ? [Ref] : evidence, 0.5, null);

        private static Assessment Valid(string producer, string kind, Func<Assessment, Assessment>? change = null)
        {
            var assessment = new Assessment("latency-1", producer, kind, "1.0", EvidenceTarget.Alert, Subject, DateTimeOffset.UtcNow, "Latency is up", "Checkout is slow", "medium",
                "Two signals agree", [Claim(kind == "rule" ? ClaimKind.Observed : ClaimKind.Hypothesis)], [Claim(ClaimKind.Recommended)], ["Check p95 after rollback"]);
            return change?.Invoke(assessment) ?? assessment;
        }

        private static WebApplication Host(FakeStore store, FakeResolver resolver, Action<WebApplicationBuilder> modules)
            => CoreHost.Build(b =>
            {
                b.Services.AddScoped<IAssessmentStore>(_ => store);
                b.Services.AddScoped<IEvidenceResolver>(_ => resolver);
                modules(b);
            });

        private static WebApplication Both(FakeStore store, FakeResolver resolver) => Host(store, resolver, b => { b.AddObservabilityModule<AiModule>(); b.AddObservabilityModule<ProModule>(); });

        private static Task<AssessmentWriteResult> WriteAsync<T>(WebApplication app, Assessment assessment, Guid? tenant = null) where T : class
        {
            using var scope = app.Services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<IAssessmentWriter<T>>().WriteAsync(tenant ?? Tenant, assessment, Ct);
        }

        /// <summary>One write through a fresh host with the <c>pro-changes</c> (rule) or <c>ai-x</c> (ai) module, so a test names only what differs.</summary>
        private static async Task<AssessmentWriteResult> Write(Func<Assessment, Assessment> change, FakeStore? store = null, FakeResolver? resolver = null, string kind = "rule", Guid? tenant = null)
        {
            var ai = kind == "ai";
            using var app = Host(store ?? new FakeStore(), resolver ?? new FakeResolver(), b => { if (ai) b.AddObservabilityModule<AiModule>(); else b.AddObservabilityModule<ProModule>(); });
            var assessment = change(Valid(ai ? "ai-x.guess" : "pro-changes.changes", kind));
            return ai ? await WriteAsync<GuessProducer>(app, assessment, tenant) : await WriteAsync<ChangesProducer>(app, assessment, tenant);
        }

        [Fact]
        public async Task Writer_refuses_Producer_or_Kind_other_than_bindingAsync()
        {
            var (store, resolver) = (new FakeStore(), new FakeResolver());
            using var app = Both(store, resolver);

            // The review's attack: ai-x writing as pro-changes, kind rule, an Observed claim.
            var attack = await WriteAsync<GuessProducer>(app, Valid("pro-changes.changes", "rule"));
            Assert.Equal(new AssessmentWriteResult(AssessmentWriteStatus.Refused, "producer"), attack);
            Assert.Equal("producer", (await WriteAsync<GuessProducer>(app, Valid("pro-changes", "rule"))).Reason);
            // Its own name with another kind is no better, nor is another module's writer used with this module's name.
            Assert.Equal("producer", (await WriteAsync<GuessProducer>(app, Valid("ai-x.guess", "rule"))).Reason);
            Assert.Equal("producer", (await WriteAsync<ChangesProducer>(app, Valid("ai-x.guess", "ai"))).Reason);
            Assert.Empty(store.Saved);
            Assert.Empty(resolver.Tenants);

            Assert.Equal(AssessmentWriteStatus.Stored, (await WriteAsync<GuessProducer>(app, Valid("ai-x.guess", "ai"))).Status);
            Assert.Equal(AssessmentWriteStatus.Stored, (await WriteAsync<ChangesProducer>(app, Valid("pro-changes.changes", "rule"))).Status);
            Assert.Equal(2, store.Saved.Count);
        }

        [Fact]
        public void No_plain_or_keyed_IAssessmentWriter_is_resolvable()
        {
            var builder = CoreHost.CreateBuilder();
            builder.Services.AddJuiceObservability(builder.Configuration);
            builder.AddObservabilityModule<AiModule>();
            builder.AddObservabilityModule<ProModule>();

            // The only registrations are the closed generics of the registered producer types; none is keyed.
            var writers = builder.Services.Where(d => d.ServiceType.Name.StartsWith("IAssessmentWriter", StringComparison.Ordinal)).ToList();
            Assert.Equal(new HashSet<Type> { typeof(IAssessmentWriter<GuessProducer>), typeof(IAssessmentWriter<ChangesProducer>) }, writers.Select(d => d.ServiceType).ToHashSet());
            Assert.All(writers, d => Assert.False(d.IsKeyedService));
            using var app = builder.Build();
            using var scope = app.Services.CreateScope();
            Assert.Null(scope.ServiceProvider.GetService<IAssessmentWriter<object>>());
            Assert.Null(scope.ServiceProvider.GetService<IAssessmentWriter<SecondProducer>>());
            Assert.Null(scope.ServiceProvider.GetKeyedService<IAssessmentWriter<GuessProducer>>("ai-x"));
        }

        [Fact]
        public void Producer_type_from_another_assembly_refuses_start()
        {
            var e = Assert.Throws<ModuleCompositionException>(() => CoreHost.Build(b => b.AddObservabilityModule<ForeignTypeModule>()));
            Assert.Contains("another assembly", e.Message);
            Assert.Contains("foreign-type", e.Message);
        }

        [Fact]
        public void Same_producer_type_registered_twice_refuses_start()
        {
            var twice = Assert.Throws<ModuleCompositionException>(() => CoreHost.Build(b => b.AddObservabilityModule<TwiceModule>()));
            Assert.Contains("twice", twice.Message);
            // Another module can't take the type a module registered, and the refused module leaves nothing behind.
            var builder = CoreHost.CreateBuilder();
            builder.Services.AddJuiceObservability(builder.Configuration);
            builder.AddObservabilityModule<ProModule>();
            var thief = Assert.Throws<ModuleCompositionException>(() => builder.AddObservabilityModule<ThiefModule>());
            Assert.Contains("thief-module", thief.Message);
            Assert.Single(builder.Services, d => d.ServiceType == typeof(IAssessmentWriter<ChangesProducer>));
        }

        [Fact]
        public void Ai_module_registering_rule_kind_refuses_start()
            => Assert.Contains("ai-*", Assert.Throws<ModuleCompositionException>(() => CoreHost.Build(b => b.AddObservabilityModule<AiRuleModule>())).Message);

        [Fact]
        public void Non_ai_module_registering_ai_kind_refuses_start()
            => Assert.Contains("ai-*", Assert.Throws<ModuleCompositionException>(() => CoreHost.Build(b => b.AddObservabilityModule<PlainAiModule>())).Message);

        [Fact]
        public void Bad_name_unknown_kind_and_the_cap_refuse_start()
        {
            Assert.Contains("Bad_Name", Assert.Throws<ModuleCompositionException>(() => CoreHost.Build(b => b.AddObservabilityModule<BadNameModule>())).Message);
            Assert.Contains("magic", Assert.Throws<ModuleCompositionException>(() => CoreHost.Build(b => b.AddObservabilityModule<BadKindModule>())).Message);
            Assert.Contains("more than 10", Assert.Throws<ModuleCompositionException>(() => CoreHost.Build(b => b.AddObservabilityModule<TooManyModule>())).Message);
        }

        [Fact]
        public async Task Each_producer_kind_fixture_is_storedAsync()
        {
            var store = new FakeStore();
            // The statistical and correlation kinds follow the rules of any non-ai kind; rule and ai are the bound writers.
            Assert.Equal(AssessmentWriteStatus.Stored, (await Write(a => a with { Claims = [Claim(ClaimKind.Statistical), Claim(ClaimKind.Correlated)] }, store)).Status);
            Assert.Equal(AssessmentWriteStatus.Stored, (await Write(a => a with { Claims = [Claim(ClaimKind.Hypothesis), Claim(ClaimKind.Correlated)] }, store, kind: "ai")).Status);
            Assert.Equal(2, store.Saved.Count);
        }

        [Fact]
        public async Task Unresolvable_purged_and_foreign_tenant_refs_are_refusedAsync()
        {
            var resolver = new FakeResolver();
            resolver.Answers[Ref] = EvidenceResolution.NotFound;
            var store = new FakeStore();
            Assert.Equal("unresolvable-ref", (await Write(a => a, store, resolver)).Reason);
            resolver.Answers[Ref] = EvidenceResolution.Gone;
            Assert.Equal("unresolvable-ref", (await Write(a => a, store, resolver)).Reason);
            Assert.Empty(store.Saved);

            // The refs are resolved in the tenant of the write, never another.
            var tenant = Guid.CreateVersion7();
            var seen = new FakeResolver();
            Assert.Equal(AssessmentWriteStatus.Stored, (await Write(a => a, resolver: seen, tenant: tenant)).Status);
            Assert.Equal([tenant], seen.Tenants);
        }

        [Fact]
        public async Task Refs_that_are_not_canonical_are_refusedAsync()
        {
            var store = new FakeStore();
            var id = Guid.CreateVersion7().ToString("D");
            AssessmentClaim Cited(string kind, string text) => Claim(ClaimKind.Hypothesis, new EvidenceRef(kind, text));

            Assert.Equal("unresolvable-ref", (await Write(a => a with { Claims = [Cited("alert", id.ToUpperInvariant())] }, store)).Reason);
            Assert.Equal("unresolvable-ref", (await Write(a => a with { Claims = [Cited("alert", " " + id)] }, store)).Reason);
            Assert.Equal("unresolvable-ref", (await Write(a => a with { Claims = [Cited("ALERT", id)] }, store)).Reason);
            Assert.Equal("unresolvable-ref", (await Write(a => a with { Claims = [Cited("alert", id + "/")] }, store)).Reason);
            var window = EvidenceRef.MetricWindow("http.server.duration", Subject, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, 60);
            Assert.Equal("unresolvable-ref", (await Write(a => a with { Claims = [Cited("metric-window", window.Id + "/")] }, store)).Reason);
            Assert.Empty(store.Saved);

            Assert.Equal(AssessmentWriteStatus.Stored, (await Write(a => a with { Claims = [Cited("alert", id)] }, store)).Status);
        }

        [Fact]
        public async Task A_rewrite_that_would_move_the_assessment_is_refusedAsync()
        {
            var store = new FakeStore { Moved = true };
            Assert.Equal("subject", (await Write(a => a, store)).Reason);
            Assert.Empty(store.Saved);
        }

        [Fact]
        public async Task Subject_outside_the_tenant_is_refused_and_nothing_is_storedAsync()
        {
            var store = new FakeStore { SubjectExists = false };
            var resolver = new FakeResolver();
            Assert.Equal("subject", (await Write(a => a, store, resolver)).Reason);
            Assert.Empty(store.Saved);
            Assert.Empty(resolver.Tenants);
        }

        [Fact]
        public async Task Hypothesis_without_ref_is_uncitedAsync()
        {
            var store = new FakeStore();
            var uncited = new AssessmentClaim(ClaimKind.Hypothesis, "maybe the deploy", [], 0.3, null);
            Assert.Equal("uncited", (await Write(a => a with { Claims = [uncited] }, store)).Reason);
            Assert.Equal("uncited", (await Write(a => a with { Actions = [uncited with { Kind = ClaimKind.Recommended }] }, store)).Reason);
            Assert.Empty(store.Saved);
        }

        [Fact]
        public async Task Claim_kinds_are_checked_per_producer_kindAsync()
        {
            var store = new FakeStore();
            Assert.Equal("claim-kind", (await Write(a => a with { Claims = [Claim(ClaimKind.Observed)] }, store, kind: "ai")).Reason);
            Assert.Equal("claim-kind", (await Write(a => a with { Claims = [Claim(ClaimKind.Statistical)] }, store, kind: "ai")).Reason);
            Assert.Equal("claim-kind", (await Write(a => a with { Claims = [Claim(ClaimKind.Confirmed)] }, store)).Reason);
            Assert.Equal("claim-kind", (await Write(a => a with { Claims = [Claim(ClaimKind.Confirmed)] }, store, kind: "ai")).Reason);
            Assert.Equal("claim-kind", (await Write(a => a with { Claims = [Claim(ClaimKind.Recommended)] }, store)).Reason);
            Assert.Equal("claim-kind", (await Write(a => a with { Actions = [Claim(ClaimKind.Observed)] }, store)).Reason);
            Assert.Empty(store.Saved);
        }

        [Theory]
        [InlineData("a‮b")]
        [InlineData("a⁦b")]
        [InlineData("a\nb")]
        [InlineData("a\0b")]
        [InlineData("")]
        public async Task Bidi_and_control_text_is_refused_in_every_fieldAsync(string bad)
        {
            var store = new FakeStore();
            var results = new[]
            {
                await Write(a => a with { Finding = bad }, store), await Write(a => a with { Impact = bad }, store),
                await Write(a => a with { ConfidenceBasis = bad }, store), await Write(a => a with { Verification = [bad] }, store),
                await Write(a => a with { Claims = [Claim() with { Text = bad }] }, store), await Write(a => a with { Claims = [Claim() with { Gap = bad }] }, store),
            };
            Assert.All(results, r => Assert.Equal("text", r.Reason));
            Assert.Empty(store.Saved);
        }

        [Fact]
        public async Task Write_while_db_down_throws_not_stores_partialAsync()
        {
            var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Juice.Observability.Data.PlatformDbContext>();
            Juice.Observability.Data.PlatformDbContext.Configure(options, "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=1");
            await using var db = new Juice.Observability.Data.PlatformDbContext(options.Options);
            var binding = new AssessmentProducerBinding("pro-changes", "pro-changes.changes", "rule", typeof(ChangesProducer));
            var writer = new AssessmentWriter<ChangesProducer>(binding, new AssessmentStore(db, TimeProvider.System), new FakeResolver());
            await Assert.ThrowsAnyAsync<Exception>(() => writer.WriteAsync(Tenant, Valid("pro-changes.changes", "rule"), Ct));
        }

        [Fact]
        public async Task Boundary_lengths_512_ok_513_refused_and_markup_is_stored_as_textAsync()
        {
            var store = new FakeStore();
            Assert.Equal(AssessmentWriteStatus.Stored, (await Write(a => a with { Finding = new string('f', 512), Verification = [new string('v', 256)] }, store)).Status);
            Assert.Equal("text", (await Write(a => a with { Finding = new string('f', 513) }, store)).Reason);
            Assert.Equal("text", (await Write(a => a with { Verification = [new string('v', 257)] }, store)).Reason);
            Assert.Equal("text", (await Write(a => a with { Claims = [.. Enumerable.Repeat(Claim(), 21)] }, store)).Reason);
            Assert.Equal("text", (await Write(a => a with { Actions = [.. Enumerable.Repeat(Claim(ClaimKind.Recommended), 11)] }, store)).Reason);
            Assert.Equal("text", (await Write(a => a with { Verification = [.. Enumerable.Repeat("x", 11)] }, store)).Reason);
            var tooMany = Enumerable.Range(0, 21).Select(_ => EvidenceRef.Of("alert", Guid.CreateVersion7())).ToArray();
            Assert.Equal("text", (await Write(a => a with { Claims = [Claim(ClaimKind.Observed, tooMany)] }, store)).Reason);
            Assert.Equal("text", (await Write(a => a with { ConfidenceLevel = "certain" }, store)).Reason);

            var markup = "<img src=x onerror=alert(1)> & \"quotes\"";
            Assert.Equal(AssessmentWriteStatus.Stored, (await Write(a => a with { Finding = markup }, store)).Status);
            Assert.Equal(markup, store.Saved[^1].Assessment.Finding);
        }
    }
}
