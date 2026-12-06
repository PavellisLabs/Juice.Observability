using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Juice.Observability.Data;
using Juice.Observability.Rules;
using Juice.Observability.Tests.Baselines;
using Microsoft.EntityFrameworkCore;

// Not "…Tests.BaselineReads": that namespace would hide the BaselineReads class from the tests beside it.
namespace Juice.Observability.Tests.BaselineReadsTests
{
    /// <summary>Phase 2a slice B against the stack's PostgreSQL: <c>GET /baselines</c>, the rule list's baseline fields, and the per-tenant cap on the API's saves.</summary>
    [Trait("Milestone", "2a")]
    public sealed class BaselineApiTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private const string Subject = BaselineStoreTests.Subject;

        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

        /// <summary>A definition as the Console sends it.</summary>
        private static JsonElement Body(RuleDefinition definition) => JsonSerializer.SerializeToElement(definition, Web);

        private static RuleDefinition Baseline(string key, string settings = "{}", Action<RuleDefinition>? configure = null) => BaselineStoreTests.Baseline(key, settings, configure);

        private static async Task<PlatformTenant> OtherTenantAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            var other = new PlatformTenant { Key = "0193f0aa-0000-7000-8000-0000000000b2", DisplayName = "other" };
            db.Tenants.Add(other);
            await db.SaveChangesAsync(Ct);
            return other;
        }

        private static async Task<Service> ServiceAsync(ScratchDatabase database, Guid tenant)
        {
            await using var db = database.Context();
            var now = DateTimeOffset.UtcNow;
            var service = new Service { TenantId = tenant, Namespace = "shop", Name = "orders", FirstSeen = now, LastSeen = now };
            db.Services.Add(service);
            await db.SaveChangesAsync(Ct);
            return service;
        }

        /// <summary>Learned rows on the rule's current definition, as the worker writes them.</summary>
        private static async Task LearnAsync(ScratchDatabase database, Rule rule, params RuleBaseline[] rows)
        {
            await using var db = database.Context();
            var now = DateTimeOffset.UtcNow;
            db.RuleBaselineCursors.Add(new RuleBaselineCursor
            {
                TenantId = rule.TenantId, RuleId = rule.Id, SourceHash = BaselineSettings.SourceHash(RuleDefinition.FromJson(rule.Definition)), LearningFrom = now.AddDays(-14), SampledTo = now,
            });
            db.RuleBaselines.AddRange(rows.Select(r => new RuleBaseline
            {
                TenantId = rule.TenantId, RuleId = rule.Id, SubjectKey = r.SubjectKey, Bucket = r.Bucket, Centre = r.Centre, Mad = r.Mad, Count = r.Count, LearnedDays = r.LearnedDays, ComputedAt = now,
            }));
            await db.SaveChangesAsync(Ct);
        }

        private static RuleBaseline Row(int learnedDays = 14, int count = 4000, short bucket = -1, string subject = Subject)
            => new() { SubjectKey = subject, Bucket = bucket, Centre = 0.004, Mad = 0.001, Count = count, LearnedDays = learnedDays, ComputedAt = default };

        // ─── GET /baselines ───

        [Fact]
        public async Task Bands_show_ready_learning_and_insufficient_on_5_minute_marks_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (tenant, ready) = await BaselineStoreTests.AddRuleAsync(database, Baseline("a-ready"));
            var (_, learning) = await BaselineStoreTests.AddRuleAsync(database, Baseline("b-learning"));
            var (_, insufficient) = await BaselineStoreTests.AddRuleAsync(database, Baseline("c-insufficient"));
            await LearnAsync(database, ready, Row());
            await LearnAsync(database, learning, Row(learnedDays: 3));
            await LearnAsync(database, insufficient, Row(count: 100));
            var service = await ServiceAsync(database, tenant);
            await using var factory = new ApiTests.ApiFactory(database);
            using var client = factory.CreateClient();
            var (viewer, _, _, _) = await Caller.AllAsync(client, database);
            var path = $"/api/v1/tenants/{tenant}/baselines?serviceId={service.Id}";

            var body = await Caller.JsonAsync(await viewer.GetAsync($"{path}&environment=production&from=2026-12-08T14:03:27Z&to=2026-12-08T15:00:00Z"));

            var bands = body.GetProperty("items").EnumerateArray().ToList();
            Assert.Equal(["a-ready", "b-learning", "c-insufficient"], bands.Select(b => b.GetProperty("ruleKey").GetString()));
            Assert.Equal(["Ready", "Learning", "Insufficient"], bands.Select(b => b.GetProperty("state").GetString()));
            var first = bands[0];
            Assert.Equal((Subject, "ErrorRate", "none", "UTC", 3.0, true, 14, 7),
                (first.GetProperty("subjectKey").GetString(), first.GetProperty("template").GetString(), first.GetProperty("seasonality").GetString(),
                 first.GetProperty("timeZone").GetString(), first.GetProperty("deviations").GetDouble(), first.GetProperty("firesAbove").GetBoolean(),
                 first.GetProperty("learnedDays").GetInt32(), first.GetProperty("minimumDays").GetInt32()));
            var points = first.GetProperty("points").EnumerateArray().ToList();
            Assert.Equal(11, points.Count);
            Assert.Equal(new DateTimeOffset(2026, 12, 8, 14, 5, 0, TimeSpan.Zero), points[0].GetProperty("at").GetDateTimeOffset());
            Assert.Equal(0.004, points[0].GetProperty("centre").GetDouble());
            Assert.All(bands[1].GetProperty("points").EnumerateArray(), p => Assert.Equal(JsonValueKind.Null, p.GetProperty("centre").ValueKind));

            // The environment as typed: any case, edge spaces.
            Assert.Equal(body.GetRawText(), (await Caller.JsonAsync(await viewer.GetAsync($"{path}&environment=Production%20&from=2026-12-08T14:03:27Z&to=2026-12-08T15:00:00Z"))).GetRawText());
            // One rule; the default window is the last 6 h.
            var one = await Caller.JsonAsync(await viewer.GetAsync($"{path}&environment=production&rule=a-ready"));
            Assert.Equal(72, Assert.Single(one.GetProperty("items").EnumerateArray()).GetProperty("points").GetArrayLength());
        }

        [Fact]
        public async Task A_weekly_band_keeps_5_minute_points_across_a_DST_change_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (tenant, rule) = await BaselineStoreTests.AddRuleAsync(database, Baseline("weekly", """{"seasonality":"weekly","history":14}"""));
            await LearnAsync(database, rule, [.. Enumerable.Range(0, 168).Select(b => Row(count: 24, bucket: (short)b))]);
            var service = await ServiceAsync(database, tenant);
            await using var factory = new ApiTests.ApiFactory(database, settings: new Dictionary<string, string> { ["Platform:TimeZone"] = "Europe/Berlin" });
            using var client = factory.CreateClient();
            var (viewer, _, _, _) = await Caller.AllAsync(client, database);

            // Sunday 25 Oct 2026: Berlin goes from 03:00 CEST back to 02:00 CET at 01:00 UTC.
            var band = Assert.Single((await Caller.JsonAsync(await viewer.GetAsync(
                $"/api/v1/tenants/{tenant}/baselines?serviceId={service.Id}&environment=production&from=2026-10-24T23:00:00Z&to=2026-10-25T03:00:00Z"))).GetProperty("items").EnumerateArray());

            var at = band.GetProperty("points").EnumerateArray().Select(p => p.GetProperty("at").GetDateTimeOffset()).ToList();
            Assert.Equal(48, at.Count);
            Assert.All(at.Zip(at.Skip(1)), pair => Assert.Equal(TimeSpan.FromMinutes(5), pair.Second - pair.First));
            Assert.Equal(("Ready", "weekly", "Europe/Berlin"), (band.GetProperty("state").GetString(), band.GetProperty("seasonality").GetString(), band.GetProperty("timeZone").GetString()));
        }

        [Fact]
        public async Task Bad_windows_other_tenants_and_anonymous_callers_are_refused_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var other = await OtherTenantAsync(database);
            var (tenant, mine) = await BaselineStoreTests.AddRuleAsync(database, Baseline("mine"));
            await LearnAsync(database, mine, Row());
            // Tenant B: its own service and a rule only it has, learned on the same subject.
            var (_, theirs) = await BaselineStoreTests.AddRuleAsync(database, Baseline("theirs"), tenant: other.Id);
            await LearnAsync(database, theirs, Row());
            var service = await ServiceAsync(database, tenant);
            var theirService = await ServiceAsync(database, other.Id);
            await using var factory = new ApiTests.ApiFactory(database);
            using var client = factory.CreateClient();
            var (viewer, _, _, _) = await Caller.AllAsync(client, database);
            var path = $"/api/v1/tenants/{tenant}/baselines";
            var scope = $"serviceId={service.Id}&environment=production";

            Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"{path}?{scope}&from=2026-12-08T15:00:00Z&to=2026-12-08T15:00:00Z")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"{path}?{scope}&from=2026-12-01T00:00:00Z&to=2026-12-08T00:00:01Z")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync($"{path}?serviceId={service.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await viewer.GetAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"{path}?serviceId={theirService.Id}&environment=production")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"{path}?{scope}&rule=theirs")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"{path}?resourceId={Guid.NewGuid()}")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"{path}?{scope}", Ct)).StatusCode);
            // Only this tenant's rule, though tenant B learned the same subject.
            var bands = (await Caller.JsonAsync(await viewer.GetAsync($"{path}?{scope}"))).GetProperty("items").EnumerateArray();
            Assert.Equal(["mine"], bands.Select(b => b.GetProperty("ruleKey").GetString()));
        }

        // ─── the rule list ───

        [Fact]
        public async Task Rule_list_shows_learning_firing_and_false_positive_share_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var other = await OtherTenantAsync(database);
            var (tenant, noisy) = await BaselineStoreTests.AddRuleAsync(database, Baseline("a-noisy"));
            var (_, quiet) = await BaselineStoreTests.AddRuleAsync(database, Baseline("b-quiet"));
            var (_, fixedRule) = await BaselineStoreTests.AddRuleAsync(database, Baseline("c-fixed", configure: r => r.ThresholdSource = null));
            var (_, theirs) = await BaselineStoreTests.AddRuleAsync(database, Baseline("a-noisy"), tenant: other.Id);
            await LearnAsync(database, noisy, Row(), Row(learnedDays: 3, subject: "service:shop/billing@production"));
            var now = DateTimeOffset.UtcNow;
            var n = 0;
            async Task AlertAsync(Rule rule, TimeSpan agoFired, TimeSpan? lasted, bool acked = false)
            {
                await using var db = database.Context();
                var firedAt = now - agoFired;
                db.Alerts.Add(new Alert
                {
                    TenantId = rule.TenantId, RuleId = rule.Id, DedupKey = $"{rule.Key}|{n++}", SubjectKey = Subject, SubjectType = HealthSubject.Service, Severity = AlertSeverity.Warning,
                    State = lasted is null ? AlertState.Firing : AlertState.Resolved, BreachStartedAt = firedAt, FiredAt = firedAt, ResolvedAt = firedAt + lasted, LastEvaluatedAt = now,
                    AcknowledgedAt = acked ? firedAt.AddMinutes(1) : null, AcknowledgedBy = acked ? "erin" : null,
                });
                await db.SaveChangesAsync(Ct);
            }
            // a-noisy: 10 fired in 7 days, 3 short and unacked, 1 short but acked, 1 open; not counted: one fired 8 days ago, other rules', tenant B's.
            for (var i = 0; i < 3; i++) await AlertAsync(noisy, TimeSpan.FromHours(i + 1), TimeSpan.FromMinutes(10));
            await AlertAsync(noisy, TimeSpan.FromHours(5), TimeSpan.FromMinutes(5), acked: true);
            for (var i = 0; i < 5; i++) await AlertAsync(noisy, TimeSpan.FromDays(i + 1), TimeSpan.FromHours(1));
            await AlertAsync(noisy, TimeSpan.FromMinutes(30), null);
            await AlertAsync(noisy, TimeSpan.FromDays(8), TimeSpan.FromMinutes(1));
            for (var i = 0; i < 4; i++) await AlertAsync(quiet, TimeSpan.FromHours(i + 1), TimeSpan.FromMinutes(1));
            await AlertAsync(fixedRule, TimeSpan.FromHours(1), TimeSpan.FromMinutes(1));
            for (var i = 0; i < 5; i++) await AlertAsync(theirs, TimeSpan.FromHours(i + 1), TimeSpan.FromMinutes(1));
            await using var factory = new ApiTests.ApiFactory(database);
            using var client = factory.CreateClient();
            var (viewer, _, _, _) = await Caller.AllAsync(client, database);

            var rules = (await Caller.JsonAsync(await viewer.GetAsync($"/api/v1/tenants/{tenant}/rules"))).GetProperty("items").EnumerateArray()
                .ToDictionary(r => r.GetProperty("key").GetString()!, r => r.GetProperty("baseline"));

            var a = rules["a-noisy"];
            Assert.Equal((2, 1, 3, 7, 10, 0.3), (a.GetProperty("subjects").GetInt32(), a.GetProperty("ready").GetInt32(), a.GetProperty("learnedDays").GetInt32(),
                a.GetProperty("minimumDays").GetInt32(), a.GetProperty("firedLast7Days").GetInt32(), a.GetProperty("falsePositiveShare").GetDouble()));
            Assert.Equal((JsonValueKind.String, false, false), (a.GetProperty("computedAt").ValueKind, a.GetProperty("stale").GetBoolean(), rules["b-quiet"].GetProperty("stale").GetBoolean()));
            var b = rules["b-quiet"];
            Assert.Equal((0, 4, JsonValueKind.Null, JsonValueKind.Null), (b.GetProperty("subjects").GetInt32(), b.GetProperty("firedLast7Days").GetInt32(),
                b.GetProperty("falsePositiveShare").ValueKind, b.GetProperty("computedAt").ValueKind));
            Assert.Equal(JsonValueKind.Null, rules["c-fixed"].ValueKind);
        }

        // ─── the cap on the API's saves ───

        [Fact]
        public async Task Api_refuses_baseline_rule_over_tenant_cap_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            for (var i = 0; i < 3; i++) await BaselineStoreTests.AddRuleAsync(database, Baseline($"b-{i}"));
            var (tenant, _) = await BaselineStoreTests.AddRuleAsync(database, Baseline("fixed", configure: r => r.ThresholdSource = null));
            await using var factory = new ApiTests.ApiFactory(database, settings: new Dictionary<string, string> { ["Baselines:MaxRules"] = "3" });
            using var client = factory.CreateClient();
            var (_, _, admin, _) = await Caller.AllAsync(client, database);
            var rules = $"/api/v1/tenants/{tenant}/rules";
            static async Task AssertRefusedAsync(HttpResponseMessage response)
            {
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Contains("at most 3 enabled baseline rules", (await response.Content.ReadAsStringAsync(Ct)));
            }

            await AssertRefusedAsync(await admin.PostAsync(rules, Body(Baseline("b-new"))));
            // A disabled one is created; enabling it is refused; so is switching the fixed rule to baseline.
            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsync(rules, Body(Baseline("b-off", configure: r => r.Enabled = false)))).StatusCode);
            await AssertRefusedAsync(await admin.PutAsync($"{rules}/b-off", Body(Baseline("b-off"))));
            await AssertRefusedAsync(await admin.PutAsync($"{rules}/fixed", Body(Baseline("fixed"))));
            // A save of a rule already counted fits.
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsync($"{rules}/b-0", Body(Baseline("b-0", """{"deviations":4}""")))).StatusCode);

            await using var db = database.Context();
            Assert.False((await db.Rules.SingleAsync(r => r.Key == "b-off", Ct)).Enabled);
            Assert.Null(RuleDefinition.FromJson((await db.Rules.SingleAsync(r => r.Key == "fixed", Ct)).Definition).ThresholdSource);
        }

        [Fact]
        public async Task Concurrent_creates_at_99_make_100_never_101_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            Guid tenant = default;
            for (var i = 0; i < 99; i++) (tenant, _) = await BaselineStoreTests.AddRuleAsync(database, Baseline($"b-{i:000}"));
            await using var factory = new ApiTests.ApiFactory(database);
            using var client = factory.CreateClient();
            var (_, _, admin, _) = await Caller.AllAsync(client, database);

            var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => admin.PostAsync($"/api/v1/tenants/{tenant}/rules", Body(Baseline($"race-{i}")))));

            Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
            Assert.Equal(5, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
            await using var db = database.Context();
            Assert.Equal(100, await db.Rules.CountAsync(r => r.TenantId == tenant && r.Enabled, Ct));
        }
    }
}
