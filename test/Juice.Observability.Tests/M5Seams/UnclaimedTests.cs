using Juice.Observability.Api;
using Juice.Observability.Api.Modules;
using Juice.Observability.Data;
using Juice.Observability.Tests.CoreOnly;
using Juice.Observability.Tests.CoreServices;
using Juice.Observability.Tests.Modules;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Juice.Observability.Tests.M5Seams
{
    /// <summary>
    /// What a site says about the data of a moved feature it holds and no module reads (core 2.0 M5, W-29): listed in <c>/modules</c> <c>unclaimed</c>, logged once, left as it is.
    /// While the core carries a feature itself (escalation and agents, behind their switches) it reads the rows, so nothing is unclaimed; correlation and capacity have no
    /// code in the core since D1, so their rows are reported whatever the switches say.
    /// </summary>
    [Trait("Milestone", "C2-M5")]
    public sealed class UnclaimedTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly string[] AllFour = [CoreMovedFeatures.Correlation, CoreMovedFeatures.Capacity, CoreMovedFeatures.Escalation, CoreMovedFeatures.Agents];

        private static Task<int> CountAsync(PlatformDbContext db, string table) => table switch
        {
            "correlation_decisions" => db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM correlation_decisions").SingleAsync(Ct),
            "load_runs" => db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM load_runs").SingleAsync(Ct),
            _ => throw new ArgumentOutOfRangeException(nameof(table)),
        };

        /// <summary>One row in the first table of each moved feature (the tables the 1.x and 2.0-alpha builds wrote).</summary>
        private static async Task SeedAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            var tenant = (await db.Tenants.SingleAsync(Ct)).Id;
            var now = DateTimeOffset.UtcNow;
            var rule = new Rule { TenantId = tenant, Key = "errors", Name = "errors", Template = RuleTemplate.ErrorRate, Definition = "{}", DefinitionHash = "h", LoadedAt = now, ManagedBy = ManagedBy.Api };
            Alert NewAlert(string key) => new()
            {
                TenantId = tenant, RuleId = rule.Id, DedupKey = $"errors|{key}", SubjectKey = key, SubjectType = HealthSubject.Service, Severity = AlertSeverity.Warning,
                State = AlertState.Firing, BreachStartedAt = now, FiredAt = now, LastEvaluatedAt = now,
            };
            var (first, second) = (NewAlert("service:a@production"), NewAlert("service:b@production"));
            db.AddRange(rule, first, second);
            db.EscalationPolicies.Add(new EscalationPolicy { TenantId = tenant, Key = "pager", Name = "pager", UpdatedAt = now });
            await db.SaveChangesAsync(Ct);
            // The correlation and capacity tables have no entity in the core's model since D1: their rows are written by SQL, as an alpha database holds them.
            await MovedRows.AddDecisionAsync(db, tenant, first.Id, second.Id, null, Ct);
            await MovedRows.AddLoadRunAsync(db, tenant, "soak", Ct);
            // The core's model has no agent entity left (D2): the row is the table's own, as a 1.x or alpha build wrote it.
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO agent_enrollment_tokens (id, tenant_id, token_hash, created_by, created_at, expires_at)
                VALUES ({Guid.CreateVersion7()}, {tenant}, '00', 'erin', {now}, {now.AddHours(1)})
                """, Ct);
        }

        private static async Task<long> AgentTokensAsync(ScratchDatabase database)
        {
            await using var connection = new Npgsql.NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new Npgsql.NpgsqlCommand("SELECT count(*) FROM agent_enrollment_tokens", connection);
            return Convert.ToInt64(await command.ExecuteScalarAsync(Ct));
        }

        [Fact]
        public async Task Unclaimed_lists_each_moved_feature_with_rows()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await SeedAsync(database);
            var features = M5.Off([.. CoreMovedFeatures.Switched]);

            // A site with none of the four modules says so for each, once a start, and leaves every row.
            var capture = new LogCapture();
            await using (var host = await ModuleTestHost.StartAsync(b => b.Services.AddSingleton<ILoggerProvider>(capture), database, settings: features))
            {
                await host.App.Services.GetRequiredService<ModuleRegistry>().Probed!;
                Assert.Equal(AllFour.Order(StringComparer.Ordinal), (await CompositionTests.UnclaimedAsync(host))!.Order(StringComparer.Ordinal));
            }
            var warnings = capture.At(LogLevel.Warning).Where(e => e.Category.EndsWith("MovedFeatureProbe", StringComparison.Ordinal)).Select(e => e.Message).ToList();
            Assert.All(AllFour, f => Assert.Single(warnings, w => w.Contains($"holds {f} data", StringComparison.Ordinal)));
            await using (var db = database.Context())
            {
                Assert.Equal((1, 1, 1), (await CountAsync(db, "correlation_decisions"), await CountAsync(db, "load_runs"), await db.EscalationPolicies.CountAsync(Ct)));
            }
            Assert.Equal(1, await AgentTokensAsync(database));

            // The core still carrying escalation reads its rows: only correlation and capacity (D1) and agents (D2), which have no code in the core, are unclaimed and logged.
            var carried = new LogCapture();
            await using (var host = await ModuleTestHost.StartAsync(b => b.Services.AddSingleton<ILoggerProvider>(carried), database))
            {
                await host.App.Services.GetRequiredService<ModuleRegistry>().Probed!;
                Assert.Equal(["agents", "capacity", "correlation"], (await CompositionTests.UnclaimedAsync(host))!.Order(StringComparer.Ordinal));
            }
            var carriedWarnings = carried.At(LogLevel.Warning).Where(e => e.Category.EndsWith("MovedFeatureProbe", StringComparison.Ordinal)).Select(e => e.Message).ToList();
            Assert.Equal(3, carriedWarnings.Count);
            Assert.DoesNotContain(carriedWarnings, w => w.Contains("holds escalation data", StringComparison.Ordinal));

            // A module for each: the same.
            var claimed = new LogCapture();
            await using (var host = await ModuleTestHost.StartAsync(b =>
            {
                b.AddObservabilityModule<CorrelationStub>();
                b.AddObservabilityModule<CapacityStub>();
                b.AddObservabilityModule<EscalationStub>();
                b.AddObservabilityModule<SwitchTests.AgentsStub>();
                b.Services.AddSingleton<ILoggerProvider>(claimed);
            }, database, settings: features))
            {
                await host.App.Services.GetRequiredService<ModuleRegistry>().Probed!;
                Assert.Empty((await CompositionTests.UnclaimedAsync(host))!);
            }
            Assert.DoesNotContain(claimed.At(LogLevel.Warning), e => e.Category.EndsWith("MovedFeatureProbe", StringComparison.Ordinal));
        }
    }
}
