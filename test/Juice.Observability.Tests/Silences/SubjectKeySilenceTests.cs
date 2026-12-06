using System.Net;
using Juice.Observability.Api.Endpoints;
using Juice.Observability.Data;
using Juice.Observability.Notifications;
using Juice.Observability.Rules.Notifications;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using static Juice.Observability.Tests.ProducerAdapterTests;

namespace Juice.Observability.Tests.Silences
{
    /// <summary>H1 slice C (W-30): a silence may name subject keys, matched exactly and ANDed with the rest of its scope.</summary>
    public class SubjectKeySilenceTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly DateTimeOffset Start = new(2026, 11, 2, 22, 0, 0, TimeSpan.Zero);
        private static readonly string InstanceA = "integration:" + new string('a', 32);
        private static readonly string InstanceB = "integration:" + new string('b', 32);

        private static Silence Silence(string[]? keys = null, string[]? rules = null, string? service = null, bool all = false) => new()
        {
            Comment = "x", CreatedBy = "x", SubjectKeys = keys ?? [], RuleKeys = rules ?? [], Service = service, AllAlerts = all, StartsAt = Start, EndsAt = Start.AddHours(2),
        };

        private static AlertContext Alert(string subject, string rule = "integration-health") => new(rule, subject, AlertSeverity.Warning);

        [Fact]
        public void Subject_key_matches_exactly_ordinal()
        {
            Assert.True(SilenceMatcher.Matches(Silence(keys: [InstanceA]), Alert(InstanceA)));
            Assert.False(SilenceMatcher.Matches(Silence(keys: [InstanceA]), Alert(InstanceB)));
            Assert.False(SilenceMatcher.Matches(Silence(keys: [InstanceA]), Alert(InstanceA.ToUpperInvariant())));
            Assert.False(SilenceMatcher.Matches(Silence(keys: [InstanceA]), Alert(InstanceA + "0")));
            Assert.False(SilenceMatcher.Matches(Silence(keys: ["host:db"]), Alert("host:db-1")));
            Assert.True(SilenceMatcher.Matches(Silence(keys: [InstanceB, InstanceA]), Alert(InstanceA)));
        }

        [Fact]
        public void Subject_and_rule_keys_are_anded()
        {
            Assert.True(SilenceMatcher.Matches(Silence(keys: [InstanceA], rules: ["integration-health"]), Alert(InstanceA)));
            Assert.False(SilenceMatcher.Matches(Silence(keys: [InstanceA], rules: ["errors"]), Alert(InstanceA)));
            Assert.False(SilenceMatcher.Matches(Silence(keys: [InstanceA], service: "orders"), Alert(InstanceA)));
            Assert.True(SilenceMatcher.Matches(Silence(keys: ["service:shop/orders@production"], service: "orders"), Alert("service:shop/orders@production", "errors")));
        }

        [Fact]
        public void Subject_keys_only_is_scope_allAlerts_with_subject_refused()
        {
            Assert.True(SilenceMatcher.HasScope(Silence(keys: [InstanceA])));
            Assert.False(SilenceMatcher.HasScope(Silence()));
            // The endpoint refuses allAlerts beside any scope, and a subject key is one.
            Assert.True(SilenceMatcher.HasScope(Silence(keys: [InstanceA], all: true)));
            // A row with no subject keys behaves as before.
            Assert.False(SilenceMatcher.Matches(Silence(), Alert(InstanceA)));
            Assert.True(SilenceMatcher.Matches(Silence(all: true), Alert(InstanceA)));
        }

        [Theory]
        [InlineData("integration:abc", false)]
        [InlineData("integration:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", false)]
        [InlineData("integration:aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", false)]
        [InlineData("service:", false)]
        [InlineData("host:", false)]
        [InlineData("orders", false)]
        [InlineData(" service:orders", false)]
        [InlineData("service:orders ", false)]
        [InlineData("service:or\nders", false)]
        [InlineData("service:shop/orders@production", true)]
        [InlineData("host:db-1", true)]
        [InlineData("integration:0123456789abcdef0123456789abcdef", true)]
        public void Format_is_checked(string key, bool valid) => Assert.Equal(valid, SilenceEndpoints.ValidSubjectKey(key));

        [Fact]
        public void Length_limit_is_300()
        {
            Assert.False(SilenceEndpoints.ValidSubjectKey("service:" + new string('x', 293)));
            Assert.True(SilenceEndpoints.ValidSubjectKey("service:" + new string('x', 292)));
        }

        // ─── stack ────────────────────────────────────────────────────────────

        private static async Task<(Guid Alert, Guid Transition)> FireIntegrationAsync(ScratchDatabase database, string subject)
        {
            await using var db = database.Context();
            var tenant = await TenantAsync(database);
            var now = DateTimeOffset.UtcNow;
            var rule = await db.Rules.SingleOrDefaultAsync(r => r.TenantId == tenant && r.Key == IntegrationHealthRule.Key, Ct);
            if (rule is null)
            {
                rule = new Rule { TenantId = tenant, Key = IntegrationHealthRule.Key, Name = "Integration health", Template = RuleTemplate.IntegrationHealth, Severity = AlertSeverity.Warning,
                    Definition = "{}", DefinitionHash = "h", LoadedAt = now, ManagedBy = ManagedBy.Platform };
                db.Rules.Add(rule);
            }
            var alert = new Alert
            {
                TenantId = tenant, RuleId = rule.Id, DedupKey = $"{rule.Key}|{subject}", SubjectKey = subject, SubjectType = HealthSubject.Integration, Severity = AlertSeverity.Warning,
                State = AlertState.Firing, BreachStartedAt = now, FiredAt = now, LastEvaluatedAt = now, LastValue = 1,
            };
            db.Alerts.Add(alert);
            var transition = new AlertTransition { TenantId = tenant, AlertId = alert.Id, FromState = AlertState.Pending, ToState = AlertState.Firing, At = now, Value = 1, Reason = "for_duration_met" };
            db.AlertTransitions.Add(transition);
            await db.SaveChangesAsync(Ct);
            return (alert.Id, transition.Id);
        }

        private static async Task<Guid> FiredAndSentAsync(WebApplicationFactory<Program> factory, ScratchDatabase database, string subject)
        {
            var (alert, transition) = await FireIntegrationAsync(database, subject);
            await PlanAsync(factory, database, transition);
            return alert;
        }

        private static async Task<bool> HeldAsync(ScratchDatabase database, Guid alert)
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand("SELECT held_at FROM notifications.correlations WHERE key = @key", connection);
            command.Parameters.AddWithValue("key", $"alert:{alert}");
            var held = await command.ExecuteScalarAsync(Ct);
            return held is not null and not DBNull;
        }

        private static async Task<(Caller Operator, Caller Viewer, string Silences, string Tenant)> CallersAsync(ScratchDatabase database, HttpClient client)
        {
            var (viewer, @operator, _, tenant) = await Caller.AllAsync(client, database);
            return (@operator, viewer, $"/api/v1/tenants/{tenant}/silences", $"/api/v1/tenants/{tenant}");
        }

        private static SilenceHoldPass Pass(WebApplicationFactory<Program> factory)
            => new(factory.Services.GetRequiredService<IServiceScopeFactory>(), Options.Create(new PlatformNotificationsOptions()), NullLogger<SilenceHoldPass>.Instance);

        [Fact]
        public async Task Bad_format_over_20_or_over_300_chars_400()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = Factory(database);
            using var client = factory.CreateClient();
            var (@operator, _, silences, _) = await CallersAsync(database, client);
            var ends = DateTimeOffset.UtcNow.AddHours(1);

            foreach (var keys in new[]
            {
                new[] { "integration:nothex" },
                new[] { "orders" },
                new[] { "service:" + new string('x', 293) },
                Enumerable.Range(0, 21).Select(i => $"host:h{i}").ToArray(),
            })
            {
                var refused = await @operator.PostAsync(silences, new { comment = "x", subjectKeys = keys, endsAt = ends });
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                Assert.Contains("ubject", await refused.Content.ReadAsStringAsync(Ct));
            }
            // allAlerts takes no other scope, a subject key included.
            Assert.Equal(HttpStatusCode.BadRequest, (await @operator.PostAsync(silences, new { comment = "x", allAlerts = true, subjectKeys = new[] { InstanceA }, endsAt = ends })).StatusCode);
            // 20 is allowed, and a repeated key is kept once.
            var twenty = await @operator.PostAsync(silences, new { comment = "x", subjectKeys = Enumerable.Range(0, 20).Select(i => $"host:h{i}").ToArray(), endsAt = ends });
            Assert.Equal(20, (await Caller.JsonAsync(twenty)).GetProperty("subjectKeys").GetArrayLength());
            var repeated = await @operator.PostAsync(silences, new { comment = "y", subjectKeys = new[] { InstanceA, InstanceA }, endsAt = ends });
            Assert.Single((await Caller.JsonAsync(repeated)).GetProperty("subjectKeys").EnumerateArray());
        }

        [Fact]
        public async Task Integration_alert_silenced_by_subject_key_other_instance_notified()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = Factory(database);
            using var client = factory.CreateClient();
            var (@operator, _, silences, _) = await CallersAsync(database, client);
            var a = await FiredAndSentAsync(factory, database, InstanceA);
            var b = await FiredAndSentAsync(factory, database, InstanceB);

            var created = await @operator.PostAsync(silences, new { comment = "instance A is being replaced", ruleKeys = new[] { IntegrationHealthRule.Key }, subjectKeys = new[] { InstanceA }, endsAt = DateTimeOffset.UtcNow.AddHours(1) });

            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            Assert.True(await HeldAsync(database, a));
            Assert.False(await HeldAsync(database, b));
        }

        [Fact]
        public async Task Subject_silence_holds_then_releases_on_end()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = Factory(database);
            using var client = factory.CreateClient();
            var (@operator, _, silences, _) = await CallersAsync(database, client);
            var a = await FiredAndSentAsync(factory, database, InstanceA);
            var id = (await Caller.JsonAsync(await @operator.PostAsync(silences, new { comment = "x", subjectKeys = new[] { InstanceA }, endsAt = DateTimeOffset.UtcNow.AddHours(1) }))).GetProperty("id").GetGuid();
            Assert.True(await HeldAsync(database, a));

            // Ended by time: the pass releases it.
            await using (var db = database.Context())
            {
                await db.Silences.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.EndsAt, DateTimeOffset.UtcNow.AddSeconds(-1)), Ct);
            }
            Assert.Equal(1, await Pass(factory).RunOnceAsync(Ct));
            Assert.False(await HeldAsync(database, a));

            // Cancelled: released in the cancel's own transaction.
            var b = await FiredAndSentAsync(factory, database, InstanceB);
            var second = (await Caller.JsonAsync(await @operator.PostAsync(silences, new { comment = "y", subjectKeys = new[] { InstanceB }, endsAt = DateTimeOffset.UtcNow.AddHours(1) }))).GetProperty("id").GetGuid();
            Assert.True(await HeldAsync(database, b));
            Assert.Equal(HttpStatusCode.NoContent, (await @operator.SendAsync(HttpMethod.Delete, $"{silences}/{second}")).StatusCode);
            Assert.False(await HeldAsync(database, b));
        }

        [Fact]
        public async Task Other_tenant_subject_key_matches_nothing()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = Factory(database);
            _ = factory.Server;
            var a = await FiredAndSentAsync(factory, database, InstanceA);
            await using (var db = database.Context())
            {
                var other = new PlatformTenant { Key = Guid.NewGuid().ToString(), DisplayName = "other" };
                db.Tenants.Add(other);
                await db.SaveChangesAsync(Ct);
                var now = DateTimeOffset.UtcNow;
                db.Silences.Add(new Silence { TenantId = other.Id, Kind = SilenceKind.Silence, Comment = "theirs", CreatedBy = "x", CreatedAt = now, StartsAt = now.AddMinutes(-1), EndsAt = now.AddHours(1), SubjectKeys = [InstanceA] });
                await db.SaveChangesAsync(Ct);
            }

            Assert.Equal(0, await Pass(factory).RunOnceAsync(Ct));

            Assert.False(await HeldAsync(database, a));
        }

        [Fact]
        public async Task Existing_silences_without_subject_keys_unchanged()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = Factory(database);
            using var client = factory.CreateClient();
            var (@operator, viewer, silences, _) = await CallersAsync(database, client);
            var (alert, transition) = await FireAsync(database);
            await PlanAsync(factory, database, transition);

            var created = await Caller.JsonAsync(await @operator.PostAsync(silences, new { comment = "orders", service = "shop/orders", endsAt = DateTimeOffset.UtcNow.AddHours(1) }));

            Assert.Equal(0, created.GetProperty("subjectKeys").GetArrayLength());
            Assert.True(await HeldAsync(database, alert));
            var listed = (await Caller.JsonAsync(await viewer.GetAsync(silences))).GetProperty("items")[0];
            Assert.Equal(0, listed.GetProperty("subjectKeys").GetArrayLength());
        }

        [Fact]
        public async Task Alert_notifications_view_lists_subject_silence()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = Factory(database);
            using var client = factory.CreateClient();
            var (@operator, viewer, silences, tenant) = await CallersAsync(database, client);
            var a = await FiredAndSentAsync(factory, database, InstanceA);
            var b = await FiredAndSentAsync(factory, database, InstanceB);
            await @operator.PostAsync(silences, new { comment = "A only", subjectKeys = new[] { InstanceA }, endsAt = DateTimeOffset.UtcNow.AddHours(1) });

            var forA = await Caller.JsonAsync(await viewer.GetAsync($"{tenant}/alerts/{a}/notifications"));
            var forB = await Caller.JsonAsync(await viewer.GetAsync($"{tenant}/alerts/{b}/notifications"));

            Assert.Equal(InstanceA, Assert.Single(forA.GetProperty("silences").EnumerateArray()).GetProperty("subjectKeys")[0].GetString());
            Assert.Equal(0, forB.GetProperty("silences").GetArrayLength());
        }

        [Fact]
        public async Task Alerts_list_marks_an_open_alert_held_by_a_silence_until_its_end()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = Factory(database);
            using var client = factory.CreateClient();
            var (@operator, viewer, silences, tenant) = await CallersAsync(database, client);
            var a = await FiredAndSentAsync(factory, database, InstanceA);
            var b = await FiredAndSentAsync(factory, database, InstanceB);
            var ends = DateTimeOffset.UtcNow.AddHours(1);
            await @operator.PostAsync(silences, new { comment = "A only", subjectKeys = new[] { InstanceA }, endsAt = ends });

            var items = (await Caller.JsonAsync(await viewer.GetAsync($"{tenant}/alerts"))).GetProperty("items").EnumerateArray().ToList();
            var held = items.Single(i => i.GetProperty("id").GetGuid() == a).GetProperty("heldUntil");
            Assert.InRange(held.GetDateTimeOffset(), ends.AddSeconds(-1), ends.AddSeconds(1));
            Assert.Equal(System.Text.Json.JsonValueKind.Null, items.Single(i => i.GetProperty("id").GetGuid() == b).GetProperty("heldUntil").ValueKind);
        }
    }
}
