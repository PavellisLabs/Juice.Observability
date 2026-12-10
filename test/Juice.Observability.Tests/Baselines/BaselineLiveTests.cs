using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Juice.Observability.Api;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Rules;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using static Juice.Observability.Tests.Baselines.BaselineStoreTests;

namespace Juice.Observability.Tests.Baselines
{
    /// <summary>
    /// Phase 2a slice A, §7 acceptance against the stack (skipped without it): PP3 and PP4, the worker under lease loss, two replicas and an edit mid-pass,
    /// the time zone, non-canonical names through ClickHouse, the scheduler with a baseline rule, and the release image's time zones.
    /// </summary>
    [Trait("Milestone", "2a")]
    public sealed class BaselineLiveTests
    {
        private readonly string _run = Guid.NewGuid().ToString("N")[..8];

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly DateTimeOffset To = BaselineAcceptanceTests.To;

        /// <summary>The evaluator as the host wires it: thresholds through the registry whose baseline provider has the store.</summary>
        private static ServiceProvider Services(ScratchDatabase database, TimeProvider clock)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<PlatformDbContext>(o => PlatformDbContext.Configure(o, database.ConnectionString));
            services.AddSingleton(clock);
            services.AddSingleton(Options.Create(new PlatformOptions { TenantKey = LocalStack.TenantKey }));
            services.AddSingleton(Options.Create(new RulesOptions { Lag = TimeSpan.Zero }));
            services.AddSingleton(sp => new RuleTemplates(new ClickHouseTelemetrySource(Options.Create(new ClickHouseOptions { ConnectionString = LocalStack.ClickHouseReader, CaFile = LocalStack.CaFile })),
                scopes: sp.GetRequiredService<IServiceScopeFactory>()) { Started = DateTimeOffset.MinValue });
            services.AddSingleton(sp => new RuleThresholds(sp.GetRequiredService<RuleTemplates>().Registry));
            services.AddSingleton<RuleEvaluator>();
            services.AddPlatformMessaging();
            return services.BuildServiceProvider();
        }

        /// <summary>A cursor at <paramref name="sampledTo"/> on the rule's current definition, and the samples given.</summary>
        private static async Task SeedAsync(ScratchDatabase database, Rule rule, RuleDefinition definition, DateTimeOffset sampledTo,
            IEnumerable<(string Subject, DateOnly Day, double[] Values)> samples)
        {
            await using var db = database.Context();
            db.RuleBaselineCursors.Add(new RuleBaselineCursor
            {
                TenantId = rule.TenantId, RuleId = rule.Id, SourceHash = BaselineSettings.SourceHash(definition), LearningFrom = sampledTo.AddDays(-14), SampledTo = sampledTo,
            });
            db.RuleBaselineSamples.AddRange(samples.Select(s => new RuleBaselineSample { TenantId = rule.TenantId, RuleId = rule.Id, SubjectKey = s.Subject, Day = s.Day, Values = s.Values }));
            await db.SaveChangesAsync(Ct);
        }

        private static IEnumerable<(string, DateOnly, double[])> Of(string subject, int days)
            => BaselineAcceptanceTests.Days(days, BaselineAcceptanceTests.Latency).Select(d => (subject, d.Day, d.Values));

        private static async Task SendAsync(string service, int total, int failed, DateTimeOffset at, string environment = "production")
        {
            var before = int.Parse(await LocalStack.ClickHouseAsync($"SELECT count() FROM otel.otel_traces WHERE ServiceName = '{service}'"));
            await LocalStack.SendAsync("traces", Otlp.Traces([("service.name", service), ("service.instance.id", "i1"), ("deployment.environment.name", environment)],
                Otlp.Requests(total, failed, at)));
            await LocalStack.WaitForSpansAsync(service, before + total);
        }

        // ─── PP3 ───

        [Fact]
        public async Task PP3_weekly_peak_does_not_fire_an_anomaly_does_and_a_new_subject_stays_learning_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var definition = BaselineAcceptanceTests.WeeklyLatency();
            var (tenant, rule) = await AddRuleAsync(database, definition);
            // Monday 10:00. Learned to 09:55, so the worker samples nothing and only computes; "fresh" was first seen on day 13.
            var now = To.AddHours(10);
            await SeedAsync(database, rule, definition, now - BaselineSettings.Window, [.. Of(Subject, 14), .. Of("service:shop/fresh@production", 1)]);

            Assert.Equal(0, await Worker(database, new Clock(now)).PassAsync(Ct));

            await using var services = Services(database, new Clock(now));
            Assert.True(services.GetRequiredService<RuleTemplates>().Registry.TryGetProvider("baseline", out var provider));
            var thresholds = await provider.ResolveAsync(definition.ToSpec(), definition.ThresholdSource!.Settings, [Subject, "service:shop/fresh@production"], now, Ct);
            var threshold = Assert.Single(thresholds).Value;
            var peak = BaselineAcceptanceTests.Latency(now);
            Assert.NotEqual(Condition.Breach, AlertLifecycle.Classify(definition, threshold, peak, 100));
            Assert.Equal(Condition.Breach, AlertLifecycle.Classify(definition, RuleThresholds.Fixed(definition), peak, 100));
            Assert.Equal(Condition.Breach, AlertLifecycle.Classify(definition, threshold, peak * 10, 100));
            await using var scope = services.CreateAsyncScope();
            var reads = new BaselineReads(scope.ServiceProvider.GetRequiredService<PlatformDbContext>(), Options.Create(new PlatformOptions { TenantKey = LocalStack.TenantKey }),
                Options.Create(new BaselineOptions()));
            var fresh = Assert.Single(await reads.BandsAsync(tenant, "service:shop/fresh@production", null, now.AddHours(-1), now, now, Ct));
            Assert.Equal(("Learning", 1, 7), (fresh.State, fresh.LearnedDays, fresh.MinimumDays));
            Assert.Equal("Ready", Assert.Single(await reads.BandsAsync(tenant, Subject, null, now.AddHours(-1), now, now, Ct)).State);
        }

        [Fact]
        public async Task Firing_windows_left_out_by_the_worker_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var definition = BaselineMathTests.Rule("""{"floor":0.001}""");
            var (_, rule) = await AddRuleAsync(database, definition);
            // A day at 2 % with an outage at 90 % from 10:00 to 16:00 the day before To, which a fired alert covers.
            var outage = To.AddDays(-1).AddHours(10);
            var day = BaselineAcceptanceTests.Days(1, at => at >= outage && at < outage.AddHours(6) ? 0.9 : 0.02).Single();
            await SeedAsync(database, rule, definition, To, [(Subject, day.Day, day.Values)]);
            await using (var db = database.Context())
            {
                db.Alerts.Add(new Alert
                {
                    TenantId = rule.TenantId, RuleId = rule.Id, DedupKey = EvaluateRuleHandler.DedupKey(rule.Key, Subject), SubjectKey = Subject, SubjectType = HealthSubject.Service,
                    Severity = rule.Severity, State = AlertState.Resolved, BreachStartedAt = outage.AddMinutes(5), FiredAt = outage.AddMinutes(7), ResolvedAt = outage.AddHours(6),
                });
                await db.SaveChangesAsync(Ct);
            }
            await Worker(database, new Clock(To.AddSeconds(10))).PassAsync(Ct);
            await using var check = database.Context();
            var learned = await check.RuleBaselines.SingleAsync(b => b.RuleId == rule.Id, Ct);
            Assert.Equal((0.02, 288 - 72), (learned.Centre, learned.Count));
        }

        // ─── PP4 ───

        /// <summary>
        /// The evidence part of PP4. The silence holding its notification and the email and inbox sentence need slice B's explainer: they are checked in
        /// the live run after B merges.
        /// </summary>
        [Fact]
        public async Task PP4_a_firing_baseline_alert_carries_every_key_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var service = $"base-{_run}-orders";
            var now = DateTimeOffset.UtcNow;
            await SendAsync(service, total: 20, failed: 20, at: now.AddMinutes(-1));
            var definition = BaselineMathTests.Rule(configure: r => { r.Key = $"pp4-{_run}"; r.Service = service; r.ForDuration = TimeSpan.Zero; });
            var (_, rule) = await AddRuleAsync(database, definition);
            await using var services = Services(database, TimeProvider.System);
            var observed = await services.GetRequiredService<RuleTemplates>().ObserveAsync(definition,
                new TelemetryWindow(LocalStack.TenantKey, now.AddMinutes(-5), now.AddMinutes(1), 100), Ct);
            var subject = Assert.Single(observed).SubjectKey;
            await SeedAsync(database, rule, definition, now, []);
            await using (var db = database.Context())
            {
                db.RuleBaselines.Add(new RuleBaseline { TenantId = rule.TenantId, RuleId = rule.Id, SubjectKey = subject, Bucket = -1, Centre = 0.02, Mad = 0.005, Count = 4000, LearnedDays = 14, ComputedAt = now });
                await db.SaveChangesAsync(Ct);
            }

            Assert.Equal(1, (await services.GetRequiredService<RuleEvaluator>().EvaluateAsync(rule, Ct)).Fired);

            await using var check = database.Context();
            var alert = await check.Alerts.AsNoTracking().SingleAsync(Ct);
            Assert.Equal(AlertState.Firing, alert.State);
            string[] keys = ["value", "samples", "threshold", "recoveryThreshold", "thresholdSource", "centre", "spread", "k", "floor", "direction", "seasonality", "bucket",
                "timeZone", "history", "baselineSamples", "baselineComputedAt"];
            Assert.All(keys, k => Assert.Contains(k, alert.Evidence.Keys));
            Assert.Equal(("baseline", "0.02", "all", "20"), (alert.Evidence["thresholdSource"], alert.Evidence["centre"], alert.Evidence["bucket"], alert.Evidence["samples"]));
            // The notification is raised in the transaction that saved this evidence.
            Assert.True(await check.AlertTransitions.AnyAsync(t => t.AlertId == alert.Id && t.ToState == AlertState.Firing, Ct));
        }

        // ─── the worker under failure and concurrency ───

        [Fact]
        public async Task LeaseLost_mid_pass_resumes_from_cursor_without_gap_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (_, rule) = await AddRuleAsync(database, Baseline());
            var clock = new Clock(Start);
            await Worker(database, clock).PassAsync(Ct);
            var before = (await CursorAsync(database, rule.Id))!.SampledTo;

            // The lease is lost after the pass has sampled its windows and before it stores them: nothing of it is kept.
            using var lost = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Worker(database, clock, interceptor: new BeforeStore(lost.Cancel)).PassAsync(lost.Token));
            Assert.Equal(before, (await CursorAsync(database, rule.Id))!.SampledTo);

            Assert.Equal(100, await Worker(database, clock).PassAsync(Ct));
            Assert.Equal(before.AddMinutes(500), (await CursorAsync(database, rule.Id))!.SampledTo);
        }

        [Fact]
        public async Task Two_replicas_never_sample_a_window_twice_or_skip_one_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (_, rule) = await AddRuleAsync(database, Baseline());
            var clock = new Clock(Start);
            await Worker(database, clock).PassAsync(Ct);
            var before = (await CursorAsync(database, rule.Id))!.SampledTo;

            // Without the lease between them (as across a failover): both read the same cursor, only one moves it.
            var passes = await Task.WhenAll(Worker(database, clock).PassAsync(Ct), Worker(database, clock).PassAsync(Ct));

            var after = (await CursorAsync(database, rule.Id))!.SampledTo;
            Assert.Equal(passes.Sum(), (int)((after - before) / BaselineSettings.Window));
            Assert.Contains(100, passes);
        }

        /// <summary>Runs <paramref name="then"/> once, when a pass reads its rule again inside the transaction that stores its windows.</summary>
        private sealed class BeforeStore(Action then) : DbCommandInterceptor
        {
            private int _done;

            public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
                InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
            {
                if (command.CommandText.Contains("FROM rules", StringComparison.Ordinal) && command.CommandText.Contains(".id = @", StringComparison.Ordinal)
                    && Interlocked.Exchange(ref _done, 1) == 0)
                {
                    then();
                }
                return ValueTask.FromResult(result);
            }
        }

        [Fact]
        public async Task Concurrent_computes_replace_the_rows_without_a_duplicate_key_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var definition = BaselineAcceptanceTests.WeeklyLatency();
            var (_, rule) = await AddRuleAsync(database, definition);
            await SeedAsync(database, rule, definition, To, Of(Subject, 14));
            var clock = new Clock(To.AddSeconds(10));

            // Nothing to sample: both passes go straight to computing the same rule's rows.
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Worker(database, clock).PassAsync(Ct)));

            await using var db = database.Context();
            Assert.Equal(168, await db.RuleBaselines.CountAsync(b => b.RuleId == rule.Id, Ct));
        }

        [Fact]
        public async Task Two_saves_at_the_cap_never_make_more_than_the_cap_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            Guid tenant;
            await using (var db = database.Context())
            {
                tenant = (await db.Tenants.SingleAsync(Ct)).Id;
            }
            for (var i = 0; i < 9; i++) await AddRuleAsync(database, Baseline($"b-{i}"));

            // Two saves of a tenth rule with a cap of 10, as the API does them: the check and the insert in one transaction.
            async Task<bool> SaveAsync(string key)
            {
                await using var db = database.Context();
                await using var transaction = await db.Database.BeginTransactionAsync(Ct);
                var definition = Baseline(key);
                if (await BaselineCap.RefusalAsync(db, tenant, definition, 10, Ct) is not null) return false;
                db.Rules.Add(new Rule
                {
                    TenantId = tenant, Key = key, Name = definition.Name, Template = definition.Template, Severity = definition.Severity, Definition = definition.ToJson(),
                    DefinitionHash = definition.Hash(), LoadedAt = DateTimeOffset.UtcNow,
                });
                await db.SaveChangesAsync(Ct);
                await Task.Delay(200, Ct);   // widen the window between the count and the commit
                await transaction.CommitAsync(Ct);
                return true;
            }

            var saved = await Task.WhenAll(SaveAsync("b-x"), SaveAsync("b-y"));
            Assert.Equal(1, saved.Count(s => s));
            await using var check = database.Context();
            Assert.Equal(10, await check.Rules.CountAsync(Ct));
        }

        [Fact]
        public async Task Provisioner_counts_the_api_save_it_waited_for_at_the_cap_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            Guid tenant = default;
            for (var i = 0; i < 99; i++) tenant = (await AddRuleAsync(database, Baseline($"api-{i:00}"))).Tenant;
            await using var services = PlatformServices.Build(database);

            // The API's 100th save holds the cap lock, uncommitted, while the file loads one more.
            await using var api = database.Context();
            await using var transaction = await api.Database.BeginTransactionAsync(Ct);
            var definition = Baseline("api-99");
            Assert.Null(await BaselineCap.RefusalAsync(api, tenant, definition, 100, Ct));
            api.Rules.Add(new Rule
            {
                TenantId = tenant, Key = definition.Key, Name = definition.Name, Template = definition.Template, Severity = definition.Severity, Definition = definition.ToJson(),
                DefinitionHash = definition.Hash(), LoadedAt = DateTimeOffset.UtcNow,
            });
            await api.SaveChangesAsync(Ct);
            var provision = ProvisionAsync(services, Baseline("file-1"));
            await WaitingAsync(database);
            await transaction.CommitAsync(Ct);

            var e = await Assert.ThrowsAsync<InvalidOperationException>(() => provision);
            Assert.Contains("at most 100 enabled baseline rules", e.Message);
        }

        [Fact]
        public async Task Reset_waits_for_a_compute_holding_the_cursor_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (tenant, rule) = await AddRuleAsync(database, Baseline());
            await using (var db = database.Context())
            {
                db.RuleBaselineCursors.Add(new RuleBaselineCursor { TenantId = tenant, RuleId = rule.Id, SourceHash = "old", LearningFrom = Start, SampledTo = Start });
                db.RuleBaselines.Add(new RuleBaseline { TenantId = tenant, RuleId = rule.Id, SubjectKey = Subject, Bucket = -1, Centre = 0.05, Mad = 0.01, Count = 4000, LearnedDays = 14, ComputedAt = Start });
                await db.SaveChangesAsync(Ct);
            }

            // A compute on another replica holds the cursor while a pass resets it (the hash changed), then replaces the rows.
            await using var compute = new NpgsqlConnection(database.ConnectionString);
            await compute.OpenAsync(Ct);
            await using var transaction = await compute.BeginTransactionAsync(Ct);
            async Task ExecuteAsync(string sql)
            {
                await using var command = new NpgsqlCommand(sql, compute, transaction);
                command.Parameters.AddWithValue("id", rule.Id);
                await command.ExecuteNonQueryAsync(Ct);
            }
            await ExecuteAsync("SELECT 1 FROM rule_baseline_cursors WHERE rule_id = @id FOR UPDATE");
            var pass = Worker(database, new Clock(Start)).PassAsync(Ct);
            await WaitingAsync(database);
            await ExecuteAsync("DELETE FROM rule_baselines WHERE rule_id = @id");   // a deadlock if the reset took the rows first
            await transaction.CommitAsync(Ct);

            await pass;
            Assert.Equal(BaselineSettings.SourceHash(Baseline()), (await CursorAsync(database, rule.Id))!.SourceHash);
        }

        /// <summary>The source hash as 2.1 wrote it, before ErrorRate and LatencyP95 counted a message once (#383).</summary>
        private static string HashBefore383(RuleDefinition rule) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            Template = rule.Template.ToString(), rule.Service, rule.Environment, rule.Host, rule.Metric,
            Window = rule.Window.ToString("c", CultureInfo.InvariantCulture), rule.MinimumSamples,
        }))));

        [Fact]
        public void Only_the_templates_whose_query_changed_relearn()
        {
            Assert.NotEqual(HashBefore383(Baseline()), BaselineSettings.SourceHash(Baseline()));
            Assert.NotEqual(HashBefore383(Baseline(configure: r => r.Template = RuleTemplate.LatencyP95)),
                BaselineSettings.SourceHash(Baseline(configure: r => r.Template = RuleTemplate.LatencyP95)));
            var metric = Baseline(configure: r => (r.Template, r.Metric) = (RuleTemplate.MetricThreshold, new MetricSpec { Name = "queue.depth", Kind = MetricKind.Gauge, Aggregation = MetricAggregation.Last }));
            Assert.Equal(HashBefore383(metric), BaselineSettings.SourceHash(metric));
        }

        [Fact]
        public async Task An_error_rate_baseline_learned_before_383_is_reset_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (tenant, rule) = await AddRuleAsync(database, Baseline());
            await using (var db = database.Context())
            {
                db.RuleBaselineCursors.Add(new RuleBaselineCursor { TenantId = tenant, RuleId = rule.Id, SourceHash = HashBefore383(Baseline()), LearningFrom = Start, SampledTo = Start });
                db.RuleBaselines.Add(new RuleBaseline { TenantId = tenant, RuleId = rule.Id, SubjectKey = Subject, Bucket = -1, Centre = 0.01, Mad = 0.002, Count = 4000, LearnedDays = 14, ComputedAt = Start });
                await db.SaveChangesAsync(Ct);
            }

            await Worker(database, new Clock(Start)).PassAsync(Ct);

            Assert.Equal(BaselineSettings.SourceHash(Baseline()), (await CursorAsync(database, rule.Id))!.SourceHash);
            await using var check = database.Context();
            Assert.False(await check.RuleBaselines.AnyAsync(b => b.RuleId == rule.Id && b.Centre == 0.01));
        }

        [Fact]
        public async Task Two_resets_of_a_rule_without_a_cursor_never_collide_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (tenant, rule) = await AddRuleAsync(database, Baseline());

            // The other reset has inserted the cursor and not committed yet, so this pass's reset finds none either.
            await using var other = new NpgsqlConnection(database.ConnectionString);
            await other.OpenAsync(Ct);
            await using var transaction = await other.BeginTransactionAsync(Ct);
            await using (var insert = new NpgsqlCommand(
                "INSERT INTO rule_baseline_cursors (tenant_id, rule_id, source_hash, learning_from, sampled_to) VALUES (@tenant, @id, 'other', @at, @at)", other, transaction))
            {
                insert.Parameters.AddWithValue("tenant", tenant);
                insert.Parameters.AddWithValue("id", rule.Id);
                insert.Parameters.AddWithValue("at", Start);
                await insert.ExecuteNonQueryAsync(Ct);
            }
            var pass = Worker(database, new Clock(Start)).PassAsync(Ct);
            await WaitingAsync(database);
            await transaction.CommitAsync(Ct);

            await pass;
            Assert.Equal(BaselineSettings.SourceHash(Baseline()), (await CursorAsync(database, rule.Id))!.SourceHash);
        }

        /// <summary>Waits until a session in the database waits for a lock.</summary>
        private static async Task WaitingAsync(ScratchDatabase database)
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", connection);
            var waited = Stopwatch.StartNew();
            while ((long)(await command.ExecuteScalarAsync(Ct))! == 0)
            {
                Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30), "nothing waited for a lock");
                await Task.Delay(20, Ct);
            }
        }

        /// <summary>Edits the rule a pass is about to store, between its query and its commit.</summary>
        private sealed class EditBeforeCommit(ScratchDatabase database, Guid tenantId) : DbCommandInterceptor
        {
            public Guid? Edited { get; private set; }

            public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
                InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
            {
                // The guard read of one rule inside the store transaction (the pass's own list has no id filter).
                if (Edited is null && command.CommandText.Contains("FROM rules", StringComparison.Ordinal) && command.CommandText.Contains(".id = @", StringComparison.Ordinal))
                {
                    var id = command.Parameters.Cast<DbParameter>().Select(p => p.Value).OfType<Guid>().First(g => g != tenantId);
                    Edited = id;
                    await using var connection = new NpgsqlConnection(database.ConnectionString);
                    await connection.OpenAsync(cancellationToken);
                    await using var update = new NpgsqlCommand("UPDATE rules SET definition = jsonb_set(definition, '{MinimumSamples}', '50') WHERE id = @id", connection);
                    update.Parameters.AddWithValue("id", id);
                    await update.ExecuteNonQueryAsync(cancellationToken);
                }
                return result;
            }
        }

        [Fact]
        public async Task Edit_mid_pass_aborts_only_that_rule_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (tenant, first) = await AddRuleAsync(database, Baseline("first"));
            var (_, second) = await AddRuleAsync(database, Baseline("second"));
            var clock = new Clock(Start);
            var edit = new EditBeforeCommit(database, tenant);

            await Worker(database, clock, interceptor: edit).PassAsync(Ct);

            Assert.NotNull(edit.Edited);
            var other = edit.Edited == first.Id ? second.Id : first.Id;
            var aborted = (await CursorAsync(database, edit.Edited!.Value))!;
            Assert.Equal(aborted.LearningFrom, aborted.SampledTo);
            var kept = (await CursorAsync(database, other))!;
            Assert.True(kept.SampledTo > kept.LearningFrom);
            // The next pass learns the edited rule again, on its new definition.
            await Worker(database, clock).PassAsync(Ct);
            await using var db = database.Context();
            var rule = await db.Rules.AsNoTracking().SingleAsync(r => r.Id == edit.Edited, Ct);
            Assert.Equal(BaselineSettings.SourceHash(RuleDefinition.FromJson(rule.Definition)), (await CursorAsync(database, rule.Id))!.SourceHash);
        }

        [Fact]
        public async Task Timezone_change_rebuckets_without_relearning_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var definition = BaselineAcceptanceTests.WeeklyLatency();
            var (_, rule) = await AddRuleAsync(database, definition);
            await SeedAsync(database, rule, definition, To, Of(Subject, 14));
            var clock = new Clock(To.AddSeconds(10));

            async Task<Dictionary<short, double>> CentresAsync(string zone)
            {
                Assert.Equal(0, await Worker(database, clock, timeZone: zone).PassAsync(Ct));
                await using var db = database.Context();
                return await db.RuleBaselines.Where(b => b.RuleId == rule.Id).ToDictionaryAsync(b => b.Bucket, b => b.Centre, Ct);
            }

            var utc = await CentresAsync("UTC");
            var cursor = await CursorAsync(database, rule.Id);
            var berlin = await CentresAsync("Europe/Berlin");

            Assert.Equal(utc[9], berlin[10]);   // Monday 09:00 UTC is 10:00 in Berlin in December
            Assert.NotEqual(utc[9], berlin[9]);
            Assert.Equivalent(cursor, await CursorAsync(database, rule.Id));
            await using var check = database.Context();
            Assert.Equal(14, await check.RuleBaselineSamples.CountAsync(s => s.RuleId == rule.Id, Ct));
        }

        // ─── non-canonical names ───

        [Fact]
        public async Task Non_canonical_names_sample_under_the_evaluators_subject_key_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var service = $"Shop-Ordérs/日本-{_run}";
            var definition = BaselineMathTests.Rule(configure: r => { r.Key = $"names-{_run}"; r.Service = ""; });
            var (_, rule) = await AddRuleAsync(database, definition);
            var now = DateTimeOffset.UtcNow;
            var end = new DateTimeOffset((now - new RulesOptions().Lag).UtcTicks / BaselineSettings.Window.Ticks * BaselineSettings.Window.Ticks, TimeSpan.Zero);
            var from = end.AddMinutes(-10);
            await SendAsync(service, total: 20, failed: 2, at: from.AddMinutes(2), environment: "Production ");
            await SeedAsync(database, rule, definition, from, []);

            Assert.Equal(2, await Worker(database, new Clock(now)).PassAsync(Ct));

            await using var services = Services(database, TimeProvider.System);
            var observed = await services.GetRequiredService<RuleTemplates>().ObserveAsync(definition, new TelemetryWindow(LocalStack.TenantKey, from, from.AddMinutes(5), 1000), Ct);
            var key = Assert.Single(observed, o => o.ServiceName == service).SubjectKey;
            Assert.EndsWith("@production", key);
            await using var db = database.Context();
            var stored = await db.RuleBaselineSamples.AsNoTracking().SingleAsync(s => s.RuleId == rule.Id && s.SubjectKey == key, Ct);
            Assert.Equal(0.1, stored.Values[(int)((from - new DateTimeOffset(stored.Day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)) / BaselineSettings.Window)]);
        }

        [Fact]
        public async Task A_512_character_unicode_subject_key_is_stored_and_resolved_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var definition = BaselineMathTests.Rule();
            var (_, rule) = await AddRuleAsync(database, definition);
            var key = "service:ü/" + new string('日', 512 - "service:ü/@production".Length) + "@production";
            var now = DateTimeOffset.UtcNow;
            await SeedAsync(database, rule, definition, now, []);
            await using (var db = database.Context())
            {
                db.RuleBaselines.Add(new RuleBaseline { TenantId = rule.TenantId, RuleId = rule.Id, SubjectKey = key, Bucket = -1, Centre = 0.05, Mad = 0.01, Count = 4000, LearnedDays = 14, ComputedAt = now });
                await db.SaveChangesAsync(Ct);
            }
            await using var services = Services(database, TimeProvider.System);
            Assert.True(services.GetRequiredService<RuleTemplates>().Registry.TryGetProvider("baseline", out var provider));
            Assert.Equal([key], (await provider.ResolveAsync(definition.ToSpec(), definition.ThresholdSource!.Settings, [key, key.ToUpperInvariant()], now, Ct)).Keys);
        }

        // ─── the scheduler ───

        /// <summary>
        /// The runnable half of <c>Unregistered_baseline_provider_holds_rule_as_provider_missing</c>: on this binary the scheduler evaluates a baseline rule
        /// and never holds it. A 2.0 binary, which has no <c>baseline</c> provider, holding the rule as <c>provider_missing</c> is checked in the live run.
        /// </summary>
        [Fact]
        public async Task Scheduler_evaluates_a_baseline_rule_and_never_holds_it_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await AddRuleAsync(database, Baseline());
            var reasons = new List<string?>();
            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, l) =>
                {
                    if (instrument.Meter.Name == "Juice.Observability" && instrument.Name is "juice.observability.rules.skipped" or "juice.observability.rules.evaluations")
                        l.EnableMeasurementEvents(instrument);
                },
            };
            listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    if (tag.Key is "reason" or "outcome") lock (reasons) reasons.Add(tag.Value as string);
                }
            });
            listener.Start();
            await using var services = Services(database, TimeProvider.System);
            using var scheduler = new RuleScheduler(services.GetRequiredService<IServiceScopeFactory>(), services.GetRequiredService<RuleEvaluator>(),
                Options.Create(new RulesOptions()), Options.Create(new PlatformOptions { TenantKey = LocalStack.TenantKey }), TimeProvider.System,
                NullLogger<RuleScheduler>.Instance, services.GetRequiredService<RuleTemplates>().Registry);

            await scheduler.TickAsync(Ct);
            await scheduler.Running;

            Assert.Contains("success", reasons);
            Assert.DoesNotContain("provider_missing", reasons);
            Assert.DoesNotContain("failure", reasons);
        }

        // ─── the release image ───

        /// <summary>
        /// The Alpine release image has the IANA zones <c>Platform:TimeZone</c> names (risk: no tzdata). Runs where <c>JUICE_RELEASE_IMAGE</c> names a built
        /// image and docker is available (the live run); if it fails, the Dockerfile adds <c>tzdata</c>.
        /// </summary>
        [Fact]
        public async Task Release_image_has_the_Europe_Berlin_zone_Async()
        {
            var image = Environment.GetEnvironmentVariable("JUICE_RELEASE_IMAGE");
            Assert.SkipWhen(string.IsNullOrEmpty(image), "JUICE_RELEASE_IMAGE is not set: no release image to check");
            using var docker = Process.Start(new ProcessStartInfo("docker", ["run", "--rm", "--entrypoint", "sh", image!, "-c", "test -f /usr/share/zoneinfo/Europe/Berlin"])
            {
                RedirectStandardError = true,
            })!;
            await docker.WaitForExitAsync(Ct);
            Assert.True(docker.ExitCode == 0, $"Europe/Berlin is missing from {image}: {await docker.StandardError.ReadToEndAsync(Ct)}");
        }
    }
}
