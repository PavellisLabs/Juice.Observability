using System.Text.Json;
using Juice.Observability.Api.Endpoints;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Rules;
using Juice.Observability.Signals;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Observability.Tests
{
    /// <summary>Obs #179: a PUT without <c>thresholdSource</c> keeps the stored one; an explicit null switches to fixed. No database.</summary>
    public sealed class RuleThresholdSourceKeepTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private abstract class Provider(string key) : IRuleThresholdProvider
        {
            public string Key => key;

            public ValueTask<IReadOnlyDictionary<string, RuleThreshold>> ResolveAsync(RuleSpec rule, JsonElement? settings, IReadOnlyCollection<string> subjectKeys,
                DateTimeOffset at, CancellationToken ct) => ValueTask.FromResult<IReadOnlyDictionary<string, RuleThreshold>>(new Dictionary<string, RuleThreshold>());
        }

        private sealed class BaselineProvider() : Provider("baseline.band");

        private sealed class DemoProvider() : Provider("demo.p95");

        /// <summary>What the 2.0 Console editor's <c>body()</c> sends for an error-rate rule: no thresholdSource.</summary>
        private const string EditorBody = """
            {"key":"err-rule","name":"Errors","template":"ErrorRate","severity":"Warning","service":"","environment":"","host":"","threshold":0.05,"recoveryThreshold":0.02,
             "minimumSamples":10,"schedule":"00:01:00","window":"00:05:00","forDuration":"00:02:00","recoveryDuration":"00:02:00","cooldown":"00:10:00","enabled":true}
            """;

        private static RuleDefinition Stored(string provider)
        {
            var rule = new RuleDefinition { Key = "err-rule", Name = "Errors", Template = RuleTemplate.ErrorRate, Threshold = 0.05, RecoveryThreshold = 0.02 };
            rule.ThresholdSource = new RuleThresholdSource { Provider = provider, Settings = JsonDocument.Parse("""{"percentile":95}""").RootElement.Clone() };
            return rule;
        }

        private static async Task<RuleDefinition> SaveAsync(string body, RuleDefinition? stored)
        {
            var (definition, problem) = await ReadAsync(body, stored);
            Assert.Null(problem);
            return definition!;
        }

        private static async Task<(RuleDefinition? Definition, IResult? Problem)> ReadAsync(string body, RuleDefinition? stored)
        {
            var registry = new RuleTemplateRegistry(BuiltInTemplates.Create(null), null, [new BaselineProvider(), new DemoProvider()],
                [new ModuleRuleContribution("baseline", typeof(BaselineProvider)), new ModuleRuleContribution("demo", typeof(DemoProvider))]);
            var services = new ServiceCollection().AddSingleton(SignalPacks.All).AddSingleton<IRuleTemplateRegistry>(registry).BuildServiceProvider();
            var http = new DefaultHttpContext { RequestServices = services };
            var (definition, problem, _, _) = await RuleAdminEndpoints.ReadAsync(JsonDocument.Parse(body).RootElement, "err-rule", http, TimeProvider.System, Ct, stored: stored?.ThresholdSource);
            return (definition, problem);
        }

        [Fact]
        public async Task Threshold_may_be_left_out_only_when_a_provider_supplies_it_Async()
        {
            var noThreshold = EditorBody.Replace("\"threshold\":0.05,\"recoveryThreshold\":0.02,", "");
            const string Source = ",\"thresholdSource\":{\"provider\":\"demo.p95\"}}";

            Assert.Equal(0, (await SaveAsync(noThreshold.Replace("\"enabled\":true}", "\"enabled\":true" + Source), null)).Threshold);
            // A PUT that keeps the stored source (omitted) also may.
            Assert.Equal("demo.p95", (await SaveAsync(noThreshold, Stored("demo.p95"))).ThresholdSource?.Provider);
            Assert.NotNull((await ReadAsync(noThreshold, null)).Problem);
            Assert.NotNull((await ReadAsync(noThreshold.Replace("\"enabled\":true}", "\"enabled\":true,\"thresholdSource\":{\"provider\":\"fixed\"}}"), null)).Problem);
        }

        [Fact]
        public async Task Old_console_save_keeps_baseline_source_Async()
        {
            var stored = Stored("baseline.band");

            var saved = await SaveAsync(EditorBody, stored);

            Assert.Equal("baseline.band", saved.ThresholdSource?.Provider);
            Assert.Equal("""{"percentile":95}""", saved.ThresholdSource?.Settings?.GetRawText());
            Assert.Equal(stored.Hash(), saved.Hash());
        }

        [Fact]
        public async Task Keep_on_omit_applies_to_module_provider_too_Async()
            => Assert.Equal("demo.p95", (await SaveAsync(EditorBody, Stored("demo.p95"))).ThresholdSource?.Provider);

        [Theory]
        [InlineData("thresholdSource")]
        [InlineData("ThresholdSource")]
        public async Task Explicit_null_switches_to_fixed_Async(string name)
        {
            var saved = await SaveAsync(EditorBody.Replace("\"enabled\":true}", $"\"enabled\":true,\"{name}\":null}}"), Stored("baseline.band"));

            Assert.Null(saved.ThresholdSource);
        }

        [Fact]
        public async Task A_given_source_replaces_the_stored_one_Async()
        {
            var saved = await SaveAsync(EditorBody.Replace("\"enabled\":true}", "\"enabled\":true,\"thresholdSource\":{\"provider\":\"demo.p95\",\"settings\":null}}"), Stored("baseline.band"));

            Assert.Equal("demo.p95", saved.ThresholdSource?.Provider);
            Assert.Null(saved.ThresholdSource?.Settings);
        }

        /// <summary>Through the real PUT: UpdateAsync hands the stored source to ReadAsync. Needs the local stack (skipped in CI).</summary>
        [Fact]
        public async Task Put_without_threshold_source_keeps_it_and_null_switches_to_fixed_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, services: s =>
                s.AddSingleton<IRuleThresholdProvider>(new BaselineProvider()).AddSingleton(new ModuleRuleContribution("baseline", typeof(BaselineProvider))));
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            var url = $"/api/v1/tenants/{tenant}/rules";
            var withSource = JsonSerializer.Deserialize<Dictionary<string, object>>(EditorBody)!;
            withSource["thresholdSource"] = new { provider = "baseline.band", settings = new { percentile = 95 } };
            var created = await Caller.JsonAsync(await admin.PostAsync(url, withSource));
            var etag = created.GetProperty("etag").GetString()!;

            var kept = await admin.PutAsync($"{url}/err-rule", JsonSerializer.Deserialize<Dictionary<string, object>>(EditorBody)!, etag);

            Assert.Equal(System.Net.HttpStatusCode.OK, kept.StatusCode);
            var keptRule = await Caller.JsonAsync(kept);
            Assert.Equal("baseline.band", keptRule.GetProperty("definition").GetProperty("thresholdSource").GetProperty("provider").GetString());
            Assert.Equal(etag, keptRule.GetProperty("etag").GetString());

            var nulled = withSource.ToDictionary(p => p.Key, p => p.Value);
            nulled["thresholdSource"] = null!;
            var fixedRule = await Caller.JsonAsync(await admin.PutAsync($"{url}/err-rule", nulled, etag));
            Assert.False(fixedRule.GetProperty("definition").TryGetProperty("thresholdSource", out _));
        }

        /// <summary>Keep-on-omit merges only after the If-Match check: a save from a stale read is still refused. Needs the local stack.</summary>
        [Fact]
        public async Task If_match_still_refuses_stale_save_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, services: s =>
                s.AddSingleton<IRuleThresholdProvider>(new BaselineProvider()).AddSingleton(new ModuleRuleContribution("baseline", typeof(BaselineProvider))));
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            var url = $"/api/v1/tenants/{tenant}/rules";
            var withSource = JsonSerializer.Deserialize<Dictionary<string, object>>(EditorBody)!;
            withSource["thresholdSource"] = new { provider = "baseline.band", settings = new { percentile = 95 } };
            var stale = (await Caller.JsonAsync(await admin.PostAsync(url, withSource))).GetProperty("etag").GetString()!;
            var renamed = JsonSerializer.Deserialize<Dictionary<string, object>>(EditorBody)!;
            renamed["name"] = "Errors, renamed";
            var current = (await Caller.JsonAsync(await admin.PutAsync($"{url}/err-rule", renamed, stale))).GetProperty("etag").GetString()!;
            Assert.NotEqual(stale, current);

            var refused = await admin.PutAsync($"{url}/err-rule", JsonSerializer.Deserialize<Dictionary<string, object>>(EditorBody)!, stale);

            Assert.Equal(System.Net.HttpStatusCode.PreconditionFailed, refused.StatusCode);
            var saved = await Caller.JsonAsync(await admin.PutAsync($"{url}/err-rule", renamed, current));
            Assert.Equal("Errors, renamed", saved.GetProperty("definition").GetProperty("name").GetString());
            Assert.Equal("baseline.band", saved.GetProperty("definition").GetProperty("thresholdSource").GetProperty("provider").GetString());
        }
    }
}
