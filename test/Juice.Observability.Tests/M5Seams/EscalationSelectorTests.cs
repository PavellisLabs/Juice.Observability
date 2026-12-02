using Juice.Observability.Api;
using Juice.Observability.Api.Modules;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Notifications;
using Juice.Observability.Tests.Modules;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using static Juice.Observability.Tests.ProducerAdapterTests;

namespace Juice.Observability.Tests.M5Seams
{
    /// <summary>
    /// The escalation selector of the host (core 2.0 M5, W-29): a module's returns only a policy key, and the core checks the pipeline has it and sets the label. On the local
    /// stack, through the producer adapter. The core selects nothing itself since D3: the adapter tests that need a policy name one with a test selector.
    /// </summary>
    [Trait("Milestone", "C2-M5")]
    public sealed class EscalationSelectorTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed class Constant(string? key) : IAlertEscalationSelector
        {
            public Task<string?> SelectAsync(AlertEscalationContext alert, CancellationToken ct) => Task.FromResult(key);
        }

        private sealed class Recording : IAlertEscalationSelector
        {
            public static volatile AlertEscalationContext? Seen;

            public Task<string?> SelectAsync(AlertEscalationContext alert, CancellationToken ct)
            {
                Seen = alert;
                return Task.FromResult<string?>(null);
            }
        }

        private sealed class Throwing : IAlertEscalationSelector
        {
            public Task<string?> SelectAsync(AlertEscalationContext alert, CancellationToken ct) => throw new InvalidOperationException("the selector's own failure");
        }

        private static WebApplicationFactory<Program> Factory(ScratchDatabase database, LogCapture logs, Action<IServiceCollection>? selector)
            => new ApiTests.ApiFactory(database, settings: new Dictionary<string, string>(Quiet())
            {
                ["Notifications:ConsoleUrl"] = "https://console.example/",
            }).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILoggerProvider>(logs);
                if (selector is not null)
                {
                    services.RemoveAll<IAlertEscalationSelector>();
                    selector(services);
                }
            }));

        [Fact]
        public async Task Selector_key_in_pipeline_sets_the_label_and_is_told_the_alert()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = Factory(database, new LogCapture(), s => s.AddScoped<IAlertEscalationSelector>(_ => new Constant("on-call")));
            _ = factory.Server;
            await PipelinePolicyAsync(factory, "on-call");
            var (alert, transition) = await FireAsync(database);

            await PlanAsync(factory, database, transition);

            Assert.Equal("on-call", Assert.Single(await RequestsAsync(database)).Labels[ObservabilityTypes.EscalationPolicyLabel]);

            // What the selector is told: the alert, its rule, severity, environment and the labels its notification carries (and not the policy label, which it decides).
            await using var recording = Factory(database, new LogCapture(), s => s.AddScoped<IAlertEscalationSelector, Recording>());
            _ = recording.Server;
            var (second, secondTransition) = await FireSecondAsync(database);
            await PlanAsync(recording, database, secondTransition);
            var seen = Recording.Seen!;
            Assert.Equal((second, "orders-errors", "Critical", "production", "service:shop/payments@production"), (seen.AlertId, seen.RuleKey, seen.Severity, seen.Environment, seen.SubjectKey));
            Assert.Equal("alert.firing", seen.Labels["event"]);
            Assert.False(seen.Labels.ContainsKey(ObservabilityTypes.EscalationPolicyLabel));
            Assert.NotEqual(alert, seen.AlertId);
        }

        private static async Task<(Guid Alert, Guid Transition)> FireSecondAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            var tenant = await TenantAsync(database);
            var rule = await db.Rules.AsNoTracking().FirstAsync(Ct);
            var now = DateTimeOffset.UtcNow;
            var alert = new Alert
            {
                TenantId = tenant, RuleId = rule.Id, DedupKey = "orders-errors|service:shop/payments@production", SubjectKey = "service:shop/payments@production", SubjectType = HealthSubject.Service,
                Severity = AlertSeverity.Critical, State = AlertState.Firing, BreachStartedAt = now, FiredAt = now, LastEvaluatedAt = now, LastValue = 0.4,
            };
            db.Alerts.Add(alert);
            var transition = new AlertTransition { TenantId = tenant, AlertId = alert.Id, FromState = AlertState.Pending, ToState = AlertState.Firing, At = now, Value = 0.4, Reason = "for_duration_met" };
            db.AlertTransitions.Add(transition);
            await db.SaveChangesAsync(Ct);
            return (alert.Id, transition.Id);
        }

        [Fact]
        public async Task Selector_key_missing_in_pipeline_logged_no_label()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var logs = new LogCapture();
            await using var factory = Factory(database, logs, s => s.AddScoped<IAlertEscalationSelector>(_ => new Constant("ghost-policy")));
            _ = factory.Server;
            var (alert, transition) = await FireAsync(database);

            await PlanAsync(factory, database, transition);

            // The notification goes out, with no policy to escalate by, and the log says which key the pipeline lacks.
            var request = Assert.Single(await RequestsAsync(database));
            Assert.False(request.Labels.ContainsKey(ObservabilityTypes.EscalationPolicyLabel));
            Assert.Contains(logs.At(LogLevel.Warning), e => e.Message.Contains("ghost-policy", StringComparison.Ordinal) && e.Message.Contains(alert.ToString(), StringComparison.Ordinal));
        }

        /// <summary>A selector that reads through the alert's own connection and transaction: its failing statement aborts it (25P02), so the alert's writes need a savepoint round the call.</summary>
        private sealed class PoisoningSelector(PlatformDbContext db) : IAlertEscalationSelector
        {
            public async Task<string?> SelectAsync(AlertEscalationContext alert, CancellationToken ct)
            {
                await db.Database.ExecuteSqlRawAsync("SELECT * FROM escalation_policies_missing_during_upgrade", ct);
                return null;
            }
        }

        /// <summary>A selector that catches its own database error and answers: the transaction is aborted all the same, and releasing the savepoint fails with 25P02.</summary>
        private sealed class SwallowingSelector(PlatformDbContext db) : IAlertEscalationSelector
        {
            public async Task<string?> SelectAsync(AlertEscalationContext alert, CancellationToken ct)
            {
                try
                {
                    await db.Database.ExecuteSqlRawAsync("SELECT * FROM escalation_policies_missing_during_upgrade", ct);
                }
                catch (Npgsql.PostgresException)
                {
                }
                return "on-call";
            }
        }

        /// <summary>Needs the local stack (unrun until the stack is free).</summary>
        [Fact]
        public async Task Selector_swallowing_its_own_database_error_still_escalates_and_commits_the_notification()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = Factory(database, new LogCapture(), s => s.AddScoped<IAlertEscalationSelector>(sp => new SwallowingSelector(sp.GetRequiredService<PlatformDbContext>())));
            _ = factory.Server;
            await PipelinePolicyAsync(factory, "on-call");
            var (_, transition) = await FireAsync(database);

            await PlanAsync(factory, database, transition);

            Assert.Equal("on-call", Assert.Single(await RequestsAsync(database)).Labels[ObservabilityTypes.EscalationPolicyLabel]);
            await using var db = database.Context();
            Assert.NotNull((await db.AlertTransitions.SingleAsync(t => t.Id == transition, Ct)).NotificationsPlannedAt);
        }

        [Fact]
        public async Task Selector_failing_a_statement_in_the_transaction_does_not_roll_the_notification_back()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var logs = new LogCapture();
            await using var factory = Factory(database, logs, s => s.AddScoped<IAlertEscalationSelector>(sp => new PoisoningSelector(sp.GetRequiredService<PlatformDbContext>())));
            _ = factory.Server;
            var (_, transition) = await FireAsync(database);

            await PlanAsync(factory, database, transition);

            Assert.False(Assert.Single(await RequestsAsync(database)).Labels.ContainsKey(ObservabilityTypes.EscalationPolicyLabel));
            await using var db = database.Context();
            Assert.NotNull((await db.AlertTransitions.SingleAsync(t => t.Id == transition, Ct)).NotificationsPlannedAt);
            Assert.Contains(logs.At(LogLevel.Error), e => e.Message.Contains("selector failed", StringComparison.Ordinal));
        }

        [Fact]
        public async Task Selector_failing_or_absent_the_alert_still_goes_out_unescalated()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var logs = new LogCapture();
            await using var failing = Factory(database, logs, s => s.AddScoped<IAlertEscalationSelector, Throwing>());
            _ = failing.Server;
            var (_, transition) = await FireAsync(database);
            await PlanAsync(failing, database, transition);
            Assert.False(Assert.Single(await RequestsAsync(database)).Labels.ContainsKey(ObservabilityTypes.EscalationPolicyLabel));
            Assert.Contains(logs.At(LogLevel.Error), e => e.Message.Contains("selector failed", StringComparison.Ordinal));

            // With no module's selector (the core selects nothing itself): a policy in the pipeline, and rows in the platform's own (unread) table, select nothing.
            await using var database2 = await LocalStack.CreateDatabaseAsync();
            await using var core = Factory(database2, new LogCapture(), selector: null);
            _ = core.Server;
            await using (var seed = database2.Context())
            {
                await CoreOnly.MovedRows.AddEscalationPolicyAsync(seed, await TenantAsync(database2), "pager-a", Ct);
            }
            await PipelinePolicyAsync(core, "pager-a");
            var (_, second) = await FireAsync(database2);
            await PlanAsync(core, database2, second);
            Assert.False(Assert.Single(await RequestsAsync(database2)).Labels.ContainsKey(ObservabilityTypes.EscalationPolicyLabel));
            Assert.IsType<NoEscalationSelector>(core.Services.CreateScope().ServiceProvider.GetRequiredService<IAlertEscalationSelector>());
        }
    }
}
