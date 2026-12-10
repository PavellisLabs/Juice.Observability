using System.Diagnostics;
using System.Text.Json.Nodes;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Health;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// Roadmap Phase 2 gate, end to end: telemetry through the Collector, discovery, then health evaluation from
    /// ClickHouse evidence into PostgreSQL states and transitions.
    /// </summary>
    public class HealthRunnerTests
    {
        private readonly string _run = Guid.NewGuid().ToString("N")[..8];

        [Fact]
        public async Task Partial_instance_failure_degrades_the_service_and_its_application_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var service = $"health-{_run}-orders";
            var at = DateTimeOffset.UtcNow.AddMinutes(-1);
            foreach (var (instance, failed) in new[] { ("a", 0), ("b", 0), ("c", 1) })
            {
                await LocalStack.SendAsync("traces", Otlp.Traces(
                    [("service.name", service), ("service.namespace", $"shop-{_run}"), ("service.instance.id", instance), ("deployment.environment.name", "production")],
                    Otlp.Requests(10, failed, at)));
            }
            await LocalStack.WaitForSpansAsync(service, 30);

            await Discover(database);
            await Health(database).RunOnceAsync(Ct);

            await using var db = database.Context();
            var svc = await db.Services.SingleAsync(s => s.Name == service);
            var instances = await db.Instances.Where(i => i.ServiceId == svc.Id).ToDictionaryAsync(i => i.InstanceKey, i => i.Id);
            var states = await db.HealthSnapshots.ToListAsync();
            Assert.Equal(HealthState.Healthy, states.Single(h => h.SubjectId == instances["a"]).State);
            var failing = states.Single(h => h.SubjectId == instances["c"]);
            Assert.Equal((HealthState.Unhealthy, "error_rate_high"), (failing.State, failing.ReasonCodes[0])); // 1 of 10

            var serviceState = states.Single(h => h.SubjectType == HealthSubject.Service && h.SubjectId == svc.Id);
            Assert.Equal(HealthState.Degraded, serviceState.State); // 1 of 3 instances, 1 error in 30
            Assert.Contains("partial_instance_failure", serviceState.ReasonCodes);
            Assert.Contains("error_rate_elevated", serviceState.ReasonCodes);
            Assert.Equal(new HealthPolicy().Version, serviceState.PolicyVersion);
            Assert.NotNull(serviceState.LastEvidenceAt);
            Assert.Equal(HealthState.Degraded, states.Single(h => h.SubjectType == HealthSubject.Application && h.SubjectId == svc.ApplicationId).State);

            var transition = await db.HealthTransitions.SingleAsync(t => t.SubjectId == svc.Id);
            Assert.Equal((null, HealthState.Degraded), (transition.FromState, transition.ToState));
        }

        [Fact]
        public async Task A_message_counts_once_when_rabbitmq_also_reports_its_delivery_Async()
        {
            LocalStack.RequireAvailable();
            var service = $"health-{_run}-fold";
            // One failed processing: counted twice, it would be one error in two requests (Degraded), not one in one.
            Assert.Equal((HealthState.Unhealthy, "error_rate_high"),
                await MessageHealthAsync(service, Otlp.Delivered(Instance(service), $"health-{_run}-m", DateTimeOffset.UtcNow.AddMinutes(-1), failedProcess: true)));
        }

        [Fact]
        public async Task A_failed_delivery_still_counts_as_an_error_Async()
        {
            LocalStack.RequireAvailable();
            var service = $"health-{_run}-failed-delivery";
            // Folded, the failed transport span would leave one healthy request.
            Assert.Equal((HealthState.Degraded, "error_rate_elevated"),
                await MessageHealthAsync(service, Otlp.Delivered(Instance(service), $"health-{_run}-m", DateTimeOffset.UtcNow.AddMinutes(-1), failedDelivery: true)));
        }

        [Fact]
        public async Task A_delivery_is_not_folded_by_another_services_process_span_Async()
        {
            LocalStack.RequireAvailable();
            var (other, service, id, at) = ($"health-{_run}-other", $"health-{_run}-deliver-only", $"health-{_run}-m", DateTimeOffset.UtcNow.AddMinutes(-1));
            await LocalStack.SendAsync("traces", Otlp.Delivered(Instance(other), id, at)[0]);
            await LocalStack.WaitForSpansAsync(other, 1);
            // Folded, the delivery would leave the failed request alone: one error in one.
            Assert.Equal((HealthState.Degraded, "error_rate_elevated"), await MessageHealthAsync(service, Otlp.Delivered(Instance(service), id, at)[1],
                Otlp.Traces(Instance(service), Otlp.Failed(Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "GET /orders", Otlp.Server, at)))));
        }

        private static (string, string)[] Instance(string service) => [("service.name", service), ("service.instance.id", "a")];

        /// <summary>Sends the bodies (two spans), runs health with one sample enough and 0.75 unhealthy, and returns the state of the service's one instance.</summary>
        private static async Task<(HealthState, string)> MessageHealthAsync(string service, params JsonObject[] bodies)
        {
            await using var database = await LocalStack.CreateDatabaseAsync();
            foreach (var body in bodies)
            {
                await LocalStack.SendAsync("traces", body);
            }
            await LocalStack.WaitForSpansAsync(service, 2);
            await Discover(database);
            await Health(database, p => (p.MinimumSamples, p.ErrorRateUnhealthy) = (1, 0.75)).RunOnceAsync(Ct);

            await using var db = database.Context();
            var svc = await db.Services.SingleAsync(s => s.Name == service);
            var instance = await db.Instances.SingleAsync(i => i.ServiceId == svc.Id);
            var state = await db.HealthSnapshots.SingleAsync(h => h.SubjectId == instance.Id);
            return (state.State, state.ReasonCodes[0]);
        }

        [Fact]
        public async Task Failing_critical_dependency_makes_the_caller_critical_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (orders, billing) = ($"health-{_run}-orders", $"health-{_run}-billing");
            var at = DateTimeOffset.UtcNow.AddMinutes(-1);
            await LocalStack.SendAsync("traces", Otlp.Traces([("service.name", orders), ("service.instance.id", "o1")], Otlp.Requests(10, 0, at)));
            await LocalStack.SendAsync("traces", Otlp.Traces([("service.name", billing), ("service.instance.id", "b1")], Otlp.Requests(10, 10, at)));
            await LocalStack.WaitForSpansAsync(billing, 10);
            await LocalStack.WaitForSpansAsync(orders, 10);

            await Discover(database);
            await Health(database, p => p.CriticalDependencies.Add(new CriticalDependency { Service = orders, DependsOn = billing })).RunOnceAsync(Ct);

            await using var db = database.Context();
            var ordersState = await ServiceStateAsync(db, orders);
            Assert.Equal(HealthState.Critical, ordersState.State);
            Assert.Equal($"critical_dependency_failed:{billing}", ordersState.ReasonCodes[0]);
            Assert.Equal(HealthState.Unhealthy, (await ServiceStateAsync(db, billing)).State);
        }

        [Fact]
        public async Task Failing_called_service_is_named_on_the_caller_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (orders, billing) = ($"health-{_run}-calls-orders", $"health-{_run}-calls-billing");
            var at = DateTimeOffset.UtcNow.AddMinutes(-1);
            var (trace, call) = (Otlp.TraceId(), Otlp.SpanId());
            await LocalStack.SendAsync("traces", Otlp.Traces([("service.name", orders), ("service.instance.id", "o1")],
                [.. Otlp.Requests(10, 0, at), Otlp.Span(trace, call, null, "GET /billing", Otlp.Client, at)]));
            await LocalStack.SendAsync("traces", Otlp.Traces([("service.name", billing), ("service.instance.id", "b1")],
                [.. Otlp.Requests(10, 10, at), Otlp.Failed(Otlp.Span(trace, Otlp.SpanId(), call, "GET /billing", Otlp.Server, at))]));
            await LocalStack.WaitForSpansAsync(billing, 11);
            await LocalStack.WaitForSpansAsync(orders, 11);

            await Discover(database);
            await Health(database).RunOnceAsync(Ct);

            await using var db = database.Context();
            var ordersState = await ServiceStateAsync(db, orders);
            Assert.Equal(HealthState.Healthy, ordersState.State); // only a configured critical dependency changes the state
            Assert.Contains($"dependency_failed:{billing}", ordersState.ReasonCodes);
            Assert.Equal(HealthState.Unhealthy, (await ServiceStateAsync(db, billing)).State);
        }

        [Fact]
        public async Task A_scrape_linked_to_its_process_is_not_a_second_member_of_the_quorum_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var service = $"health-{_run}-scraped";
            await LocalStack.SendAsync("traces", Otlp.Traces(
                [("service.name", service), ("service.instance.id", "p1"), ("host.name", "web-1"), ("deployment.environment.name", "production")],
                Otlp.Requests(10, 10, DateTimeOffset.UtcNow.AddMinutes(-1))));
            await LocalStack.WaitForSpansAsync(service, 10);
            await Discover(database);
            // Two exporters on the process's host, scraped (#253, W-66): fresh, and Healthy, since a scrape has no requests.
            await using (var db = database.Context())
            {
                var seen = DateTimeOffset.UtcNow.AddSeconds(-30);
                await new Reconciler(db, new Normalizer([]), new DiscoveryOptions(), TimeProvider.System).ApplyAsync((await db.Tenants.SingleAsync(Ct)).Id,
                    [.. new[] { "web-1:7290", "web-1:9100" }.Select(target => new ResourceObservation
                        { ServiceName = service, InstanceId = target, Environment = "production", Scraped = true, FirstSeen = seen, LastSeen = seen, Records = 1 })],
                    [], [], Ct);
                Assert.Equal(2, await db.Instances.CountAsync(i => i.ProcessInstanceId != null, Ct));
            }

            await Health(database).RunOnceAsync(Ct);

            // The one process fails: the quorum is 1 of 1. Counted with its scrapes it would be 1 of 3, a partial failure.
            await using var check = database.Context();
            var state = await ServiceStateAsync(check, service);
            Assert.Contains("instance_quorum_unhealthy", state.ReasonCodes);
            Assert.DoesNotContain("partial_instance_failure", state.ReasonCodes);
        }

        [Fact]
        public async Task Silent_subjects_are_offline_and_never_seen_ones_unknown_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var silent = $"health-{_run}-silent";
            await LocalStack.SendAsync("traces", Otlp.Traces([("service.name", silent), ("service.instance.id", "s1")],
                Otlp.Requests(5, 0, DateTimeOffset.UtcNow.AddMinutes(-10))));
            await LocalStack.WaitForSpansAsync(silent, 5);
            await Discover(database);
            var never = $"health-{_run}-never";
            await using (var seed = database.Context())
            {
                var tenant = await seed.Tenants.SingleAsync();
                seed.Services.Add(new Service { TenantId = tenant.Id, Namespace = "", Name = never, FirstSeen = DateTimeOffset.UtcNow, LastSeen = DateTimeOffset.UtcNow });
                await seed.SaveChangesAsync();
            }

            await Health(database).RunOnceAsync(Ct);

            await using var db = database.Context();
            var offline = await ServiceStateAsync(db, silent);
            Assert.Equal((HealthState.Offline, "no_active_instances"), (offline.State, offline.ReasonCodes[0]));
            var unknown = await ServiceStateAsync(db, never);
            Assert.Equal((HealthState.Unknown, "never_seen", (Guid?)null), (unknown.State, unknown.ReasonCodes[0], unknown.EnvironmentId));
        }

        [Fact]
        public async Task An_instance_turned_inactive_while_healthy_turns_offline_outside_the_quorum_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var service = $"health-{_run}-inactive";
            foreach (var instance in new[] { "a", "b" })
            {
                await LocalStack.SendAsync("traces", Otlp.Traces([("service.name", service), ("service.instance.id", instance)],
                    Otlp.Requests(5, 0, DateTimeOffset.UtcNow.AddMinutes(-1))));
            }
            await LocalStack.WaitForSpansAsync(service, 10);
            await Discover(database);
            await Health(database).RunOnceAsync(Ct);

            // Discovery turned b Inactive while no pass ran (#357), leaving its snapshot Healthy.
            Guid b;
            await using (var db = database.Context())
            {
                var svc = await db.Services.SingleAsync(s => s.Name == service, Ct);
                b = (await db.Instances.SingleAsync(i => i.ServiceId == svc.Id && i.InstanceKey == "b", Ct)).Id;
                Assert.Equal(HealthState.Healthy, (await db.HealthSnapshots.SingleAsync(h => h.SubjectId == b, Ct)).State);
                await db.Instances.Where(i => i.Id == b).ExecuteUpdateAsync(s => s
                    .SetProperty(i => i.State, InstanceState.Inactive).SetProperty(i => i.LastSeen, DateTimeOffset.UtcNow.AddMinutes(-20)), Ct);
            }

            // The next pass, a minute on: one in the same second has the same evidence window, whose transitions are already recorded.
            await Health(database, clock: new FixedClock(DateTimeOffset.UtcNow.AddMinutes(1))).RunOnceAsync(Ct);

            await using var check = database.Context();
            Assert.Equal(HealthState.Offline, (await check.HealthSnapshots.SingleAsync(h => h.SubjectId == b, Ct)).State);
            Assert.Equal([HealthState.Healthy, HealthState.Offline], await check.HealthTransitions.Where(t => t.SubjectId == b)
                .OrderBy(t => t.EvaluatedAt).Select(t => t.ToState).ToListAsync(Ct));
            var state = await ServiceStateAsync(check, service);
            Assert.Equal(HealthState.Healthy, state.State); // a alone: b is out of the quorum, not an offline member
            Assert.DoesNotContain("partial_instance_failure", state.ReasonCodes);
        }

        [Fact]
        public async Task Same_evidence_and_policy_never_writes_a_second_transition_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var service = $"health-{_run}-replay";
            await LocalStack.SendAsync("traces", Otlp.Traces([("service.name", service), ("service.instance.id", "r1")],
                Otlp.Requests(10, 0, DateTimeOffset.UtcNow.AddMinutes(-1))));
            await LocalStack.WaitForSpansAsync(service, 10);
            await Discover(database);
            var clock = new FixedClock(DateTimeOffset.UtcNow);
            var runner = Health(database, clock: clock);

            var first = await runner.RunOnceAsync(Ct);
            Assert.True(first.Transitions > 0);
            var transitions = await CountAsync(database);

            Assert.Equal(0, (await runner.RunOnceAsync(Ct)).Transitions);          // unchanged state
            await using (var db = database.Context())
            {
                await db.HealthSnapshots.ExecuteDeleteAsync(Ct);                     // lost snapshots: every state "changes"
            }
            Assert.Equal(0, (await runner.RunOnceAsync(Ct)).Transitions);          // same window and policy: already recorded
            Assert.Equal(transitions, await CountAsync(database));

            // A new window with this service's state unchanged writes it no transition. (Other services the tenant
            // holds may legitimately change as the window moves.)
            clock.Now += TimeSpan.FromMinutes(1);
            await runner.RunOnceAsync(Ct);
            await using var check = database.Context();
            var id = (await check.Services.SingleAsync(s => s.Name == service)).Id;
            Assert.Equal(1, await check.HealthTransitions.CountAsync(t => t.SubjectId == id));
        }

        [Fact]
        public async Task ClickHouse_outage_keeps_the_last_states_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var service = $"health-{_run}-outage";
            await LocalStack.SendAsync("traces", Otlp.Traces([("service.name", service), ("service.instance.id", "x1")],
                Otlp.Requests(10, 0, DateTimeOffset.UtcNow.AddMinutes(-1))));
            await LocalStack.WaitForSpansAsync(service, 10);
            await Discover(database);
            await Health(database).RunOnceAsync(Ct);
            await using var before = database.Context();
            var evaluated = await before.HealthSnapshots.AsNoTracking().ToDictionaryAsync(h => h.Id, h => (h.State, h.EvaluatedAt));

            var unreachable = Health(database, clickHouse: LocalStack.ClickHouseReader.Replace("Password=", "Password=wrong"));
            await Assert.ThrowsAnyAsync<Exception>(() => unreachable.RunOnceAsync(Ct));

            await using var after = database.Context();
            Assert.Equal(evaluated, await after.HealthSnapshots.AsNoTracking().ToDictionaryAsync(h => h.Id, h => (h.State, h.EvaluatedAt)));
        }

        /// <summary>
        /// Health freshness (requirements §9): p95 evidence-to-visible ≤ 60 s. A known healthy service starts failing;
        /// the evaluator runs on a short loop, so the measured time is the evidence lag plus ingestion. With the default
        /// 30 s interval the bound is lag (10 s) + interval (30 s) + ingestion (p95 1.4 s), about 42 s.
        /// </summary>
        [Fact]
        public async Task A_new_failure_is_visible_within_the_freshness_target_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var service = $"health-{_run}-fresh";
            var resource = new (string, string)[] { ("service.name", service), ("service.instance.id", "f1") };
            await LocalStack.SendAsync("traces", Otlp.Traces(resource, Otlp.Requests(10, 0, DateTimeOffset.UtcNow.AddMinutes(-1))));
            await LocalStack.WaitForSpansAsync(service, 10);
            await Discover(database);
            var runner = Health(database);
            await runner.RunOnceAsync(Ct);
            await using (var db = database.Context())
            {
                Assert.Equal(HealthState.Healthy, (await ServiceStateAsync(db, service)).State);
            }

            var failure = Stopwatch.StartNew();
            await LocalStack.SendAsync("traces", Otlp.Traces(resource, Otlp.Requests(20, 20, DateTimeOffset.UtcNow)));
            HealthState state;
            do
            {
                await Task.Delay(TimeSpan.FromSeconds(1), Ct);
                await runner.RunOnceAsync(Ct);
                await using var db = database.Context();
                state = (await ServiceStateAsync(db, service)).State;
            }
            while (state == HealthState.Healthy && failure.Elapsed < TimeSpan.FromSeconds(60));

            TestContext.Current.SendDiagnosticMessage($"evidence-to-visible with a 1 s evaluation loop: {failure.Elapsed.TotalSeconds:F1} s");
            Assert.Equal(HealthState.Unhealthy, state);
            Assert.True(failure.Elapsed < new HealthPolicy().Lag + TimeSpan.FromSeconds(10),
                $"took {failure.Elapsed}, expected about the evidence lag ({new HealthPolicy().Lag}) plus ingestion");
        }

        // ─── helpers ──────────────────────────────────────────────────────────

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static async Task<HealthSnapshot> ServiceStateAsync(PlatformDbContext db, string name)
        {
            var id = (await db.Services.SingleAsync(s => s.Name == name)).Id;
            return await db.HealthSnapshots.SingleAsync(h => h.SubjectType == HealthSubject.Service && h.SubjectId == id);
        }

        private static async Task<int> CountAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            return await db.HealthTransitions.CountAsync();
        }

        private static ServiceProvider Services(ScratchDatabase database)
            => new ServiceCollection().AddDbContext<PlatformDbContext>(o => PlatformDbContext.Configure(o, database.ConnectionString)).BuildServiceProvider();

        [Fact]
        public async Task A_following_pass_remembers_liveness_and_reads_only_the_new_part_Async()
        {
            // Phase 11 R12: liveness is kept across passes; a following pass reads from the previous end less LivenessOverlap.
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var service = $"health-{_run}-remembered";
            async Task SendAsync(string instance, DateTimeOffset at)
                => await LocalStack.SendAsync("traces", Otlp.Traces([("service.name", service), ("service.instance.id", instance)],
                    Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "work", Otlp.Internal, at)));
            var start = DateTimeOffset.UtcNow;
            await SendAsync("a", start.AddMinutes(-3));
            await SendAsync("b", start.AddMinutes(-4));
            await SendAsync("c", start.AddSeconds(-15));   // ingestion is current: the newest row remembered is near the previous end
            await LocalStack.WaitForSpansAsync(service, 3);
            await Discover(database);
            async Task<Dictionary<string, DateTimeOffset?>> EvidenceAsync()
            {
                await using var db = database.Context();
                var serviceId = (await db.Services.SingleAsync(s => s.Name == service, Ct)).Id;
                var instances = await db.Instances.Where(i => i.ServiceId == serviceId).ToDictionaryAsync(i => i.Id, i => i.InstanceKey, Ct);
                return await db.HealthSnapshots.Where(h => instances.Keys.Contains(h.SubjectId))
                    .ToDictionaryAsync(h => instances[h.SubjectId], h => h.LastEvidenceAt, Ct);
            }
            static void Near(DateTimeOffset expected, DateTimeOffset? actual)
                => Assert.InRange(actual!.Value, expected.AddSeconds(-1), expected.AddSeconds(1));

            var runner = Health(database);
            await runner.RunOnceAsync(Ct);
            Near(start.AddMinutes(-3), (await EvidenceAsync())["a"]);
            Near(start.AddMinutes(-4), (await EvidenceAsync())["b"]);

            // Stored now, but timed 2 minutes back: before the previous pass's end less the overlap.
            await SendAsync("b", start.AddMinutes(-2));
            await LocalStack.WaitForSpansAsync(service, 4);
            await runner.RunOnceAsync(Ct);
            var following = await EvidenceAsync();
            Near(start.AddMinutes(-3), following["a"]);   // remembered: not read again
            Near(start.AddMinutes(-4), following["b"]);   // the late row isn't read

            // A runner with nothing remembered reads the whole window.
            await Health(database).RunOnceAsync(Ct);
            Near(start.AddMinutes(-2), (await EvidenceAsync())["b"]);
        }

        [Fact]
        public async Task A_following_pass_reads_further_back_while_ingestion_runs_late_Async()
        {
            // Review of milestone 5: with rows stored minutes after their own time, reading only from the previous end less the
            // overlap missed every row, and live instances went Offline. The read reaches back as far as the newest row trails.
            LocalStack.RequireAvailable();
            // The newest row of the tenant sets how far back the read reaches, and the shared test tenant also gets every other class's rows
            // (and a metrics feed from a running stack). So this test has its own tenant: its rows are written straight to ClickHouse,
            // stamped with a tenant key of its own, and the runners and the scratch database are set to that tenant.
            var tenantKey = $"health-late-{_run}";
            await using var database = await LocalStack.CreateDatabaseAsync(provisionTenant: false);
            await using (var seed = database.Context())
            {
                seed.Tenants.Add(new PlatformTenant { Key = tenantKey, DisplayName = tenantKey });
                await seed.SaveChangesAsync(Ct);
            }
            var service = $"health-{_run}-late";
            async Task SendAsync(DateTimeOffset at)
                => await LocalStack.ClickHouseAsync(
                    "INSERT INTO otel.otel_traces (Timestamp, TraceId, SpanId, ParentSpanId, SpanName, SpanKind, ServiceName, ResourceAttributes, Duration, StatusCode) VALUES " +
                    $"(fromUnixTimestamp64Milli(toInt64({at.ToUnixTimeMilliseconds()}), 'UTC'), '{Guid.NewGuid():N}', '{Guid.NewGuid():N}', '', 'work', 'Internal', '{service}', " +
                    $"map('juice.platform_tenant_id', '{tenantKey}', 'service.name', '{service}', 'service.instance.id', 'a'), 1000, 'Unset')");
            var start = DateTimeOffset.UtcNow;
            await SendAsync(start.AddMinutes(-3));
            await LocalStack.WaitForSpansAsync(service, 1);
            await Discover(database, tenantKey: tenantKey);
            async Task<DateTimeOffset?> EvidenceAsync()
            {
                await using var db = database.Context();
                var serviceId = (await db.Services.SingleAsync(s => s.Name == service, Ct)).Id;
                var instance = await db.Instances.SingleAsync(i => i.ServiceId == serviceId, Ct);
                return (await db.HealthSnapshots.SingleAsync(h => h.SubjectId == instance.Id, Ct)).LastEvidenceAt;
            }

            // The clock runs 2 minutes ahead of the telemetry, as when ingestion is 2 minutes behind: the newest row anywhere in the
            // tenant trails the pass's end by about that much.
            var runner = Health(database, clock: new FixedClock(start.AddMinutes(2)), tenantKey: tenantKey);
            await runner.RunOnceAsync(Ct);
            Assert.InRange((await EvidenceAsync())!.Value, start.AddMinutes(-3).AddSeconds(-1), start.AddMinutes(-3).AddSeconds(1));

            // Stored now, 30 s before the telemetry's present: 2 min 20 s before the previous end, past the overlap (1 min).
            await SendAsync(start.AddSeconds(-30));
            await LocalStack.WaitForSpansAsync(service, 2);
            await runner.RunOnceAsync(Ct);
            Assert.InRange((await EvidenceAsync())!.Value, start.AddSeconds(-31), start.AddSeconds(-29));
        }

        [Fact]
        public async Task A_row_stored_late_by_one_service_alone_is_read_by_the_next_whole_read_Async()
        {
            // Review of milestone 5: a service whose rows are all stored late (long spans) while the others are current isn't seen by
            // the narrowed reads; at least every LivenessFullRead a pass reads the whole window again.
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var service = $"health-{_run}-laggard";
            async Task SendAsync(string instance, DateTimeOffset at)
                => await LocalStack.SendAsync("traces", Otlp.Traces([("service.name", service), ("service.instance.id", instance)],
                    Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "work", Otlp.Internal, at)));
            var start = DateTimeOffset.UtcNow;
            await SendAsync("late", start.AddMinutes(-3));
            await SendAsync("current", start.AddSeconds(-15));   // inside the first pass's window, which ends Lag (10 s) before start
            await LocalStack.WaitForSpansAsync(service, 2);
            await Discover(database);
            async Task<DateTimeOffset?> LateAsync()
            {
                await using var db = database.Context();
                var serviceId = (await db.Services.SingleAsync(s => s.Name == service, Ct)).Id;
                var instance = await db.Instances.SingleAsync(i => i.ServiceId == serviceId && i.InstanceKey == "late", Ct);
                return (await db.HealthSnapshots.SingleAsync(h => h.SubjectId == instance.Id, Ct)).LastEvidenceAt;
            }
            static void Near(DateTimeOffset expected, DateTimeOffset? actual)
                => Assert.InRange(actual!.Value, expected.AddSeconds(-1), expected.AddSeconds(1));

            var clock = new FixedClock(start);
            var runner = Health(database, clock: clock);
            await runner.RunOnceAsync(Ct);
            Near(start.AddMinutes(-3), await LateAsync());

            // Stored now, timed 2 minutes back: the next pass, 30 s on, reads from about a minute before its predecessor's end.
            await SendAsync("late", start.AddMinutes(-2));
            await LocalStack.WaitForSpansAsync(service, 3);
            clock.Now = start.AddSeconds(30);
            await runner.RunOnceAsync(Ct);
            Near(start.AddMinutes(-3), await LateAsync());

            // LivenessFullRead (2 min) after the first pass, the whole window is read again.
            clock.Now = start.AddMinutes(2);
            await runner.RunOnceAsync(Ct);
            Near(start.AddMinutes(-2), await LateAsync());
        }

        private static async Task Discover(ScratchDatabase database, string? tenantKey = null)
            => await new DiscoveryRunner(Services(database).GetRequiredService<IServiceScopeFactory>(),
                new ClickHouseTelemetrySource(Options.Create(new ClickHouseOptions { ConnectionString = LocalStack.ClickHouseReader, CaFile = LocalStack.CaFile })),
                Options.Create(new DiscoveryOptions { Lag = TimeSpan.Zero, InitialLookback = TimeSpan.FromMinutes(30) }),
                Options.Create(new PlatformOptions { TenantKey = tenantKey ?? LocalStack.TenantKey }), TimeProvider.System,
                NullLogger<DiscoveryRunner>.Instance).RunOnceAsync(Ct);

        private static HealthRunner Health(ScratchDatabase database, Action<HealthPolicy>? configure = null, TimeProvider? clock = null,
            string? clickHouse = null, string? tenantKey = null)
        {
            // The evidence window must cover telemetry sent "a minute ago"; the default lag (10 s) is kept.
            var policy = new HealthPolicy();
            configure?.Invoke(policy);
            return new HealthRunner(Services(database).GetRequiredService<IServiceScopeFactory>(),
                new ClickHouseTelemetrySource(Options.Create(new ClickHouseOptions { ConnectionString = clickHouse ?? LocalStack.ClickHouseReader, CaFile = LocalStack.CaFile })),
                Options.Create(policy), Options.Create(new DiscoveryOptions()), Options.Create(new PlatformOptions { TenantKey = tenantKey ?? LocalStack.TenantKey }),
                clock ?? TimeProvider.System, NullLogger<HealthRunner>.Instance);
        }

        private sealed class FixedClock(DateTimeOffset now) : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = now;

            public override DateTimeOffset GetUtcNow() => Now;
        }
    }
}
