using Juice.Observability.Api;
using Juice.Observability.Api.Modules;
using Juice.Observability.Data;
using Juice.Observability.Tests.CoreServices;
using Juice.Observability.Tests.Modules;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Juice.Observability.Tests.M5Seams
{
    /// <summary>
    /// What a site says about the data of a moved feature it holds and no module reads (core 2.0 M5, W-29): listed in <c>/modules</c> <c>unclaimed</c>, logged once, left as it is.
    /// While the core carries a feature itself it reads the rows, so nothing is unclaimed.
    /// </summary>
    [Trait("Milestone", "C2-M5")]
    public sealed class UnclaimedTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
            var (low, high) = CorrelationDecision.Pair(first.Id, second.Id);
            db.AddRange(rule, first, second);
            db.CorrelationDecisions.Add(new CorrelationDecision { TenantId = tenant, FirstAlertId = low, SecondAlertId = high, Decision = CorrelationDecisionKind.Dismissed, Score = 0.6, WeightsVersion = "phase9-1", Reason = "no", DecidedBy = "erin", DecidedAt = now });
            db.LoadRuns.Add(new LoadRun { TenantId = tenant, Name = "soak", StartedAt = now, StartedBy = "erin" });
            db.EscalationPolicies.Add(new EscalationPolicy { TenantId = tenant, Key = "pager", Name = "pager", UpdatedAt = now });
            db.AgentEnrollmentTokens.Add(new AgentEnrollmentToken { TenantId = tenant, TokenHash = "00", CreatedBy = "erin", CreatedAt = now, ExpiresAt = now.AddHours(1) });
            await db.SaveChangesAsync(Ct);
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
                Assert.Equal(CoreMovedFeatures.Switched.Order(StringComparer.Ordinal), (await CompositionTests.UnclaimedAsync(host))!.Order(StringComparer.Ordinal));
            }
            var warnings = capture.At(LogLevel.Warning).Where(e => e.Category.EndsWith("MovedFeatureProbe", StringComparison.Ordinal)).Select(e => e.Message).ToList();
            Assert.All(CoreMovedFeatures.Switched, f => Assert.Single(warnings, w => w.Contains($"holds {f} data", StringComparison.Ordinal)));
            await using (var db = database.Context())
            {
                Assert.Equal((1, 1, 1, 1), (await db.CorrelationDecisions.CountAsync(Ct), await db.LoadRuns.CountAsync(Ct), await db.EscalationPolicies.CountAsync(Ct), await db.AgentEnrollmentTokens.CountAsync(Ct)));
            }

            // The core still carrying a feature reads its rows: nothing is unclaimed, nothing logged.
            var carried = new LogCapture();
            await using (var host = await ModuleTestHost.StartAsync(b => b.Services.AddSingleton<ILoggerProvider>(carried), database))
            {
                await host.App.Services.GetRequiredService<ModuleRegistry>().Probed!;
                Assert.Empty((await CompositionTests.UnclaimedAsync(host))!);
            }
            Assert.DoesNotContain(carried.At(LogLevel.Warning), e => e.Category.EndsWith("MovedFeatureProbe", StringComparison.Ordinal));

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
