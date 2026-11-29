using System.Diagnostics.Metrics;
using Juice.Observability.Api.Retention;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Juice.Observability.Tests.Retention
{
    /// <summary>
    /// Hardening H1 slice A (W-30): retention deletes only finished rows past their age, per tenant, in audited batches. One class, so its
    /// tests run one after another: the metric test reads a process-wide meter.
    /// </summary>
    public class RetentionTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

        private sealed class FixedClock : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => Now;
        }

        /// <summary>Records what retention publishes, and runs a hook at the first publish.</summary>
        private sealed class RecordingPublisher(Action? onFirst = null) : IPlatformEventPublisher
        {
            public List<ObservabilityEvent> Events { get; } = [];
            public bool HasSubscribers<TEvent>() where TEvent : ObservabilityEvent => true;
            public Task PublishAsync(IReadOnlyCollection<ObservabilityEvent> events, CancellationToken ct)
            {
                if (Events.Count == 0)
                {
                    onFirst?.Invoke();
                }
                Events.AddRange(events);
                return Task.CompletedTask;
            }
        }

        private static RetentionOptions Enabled(int batch = 50, int maxBatches = 200) => new() { Enabled = true, Batch = batch, MaxBatchesPerPass = maxBatches };

        private static RetentionPurger Purger(PlatformDbContext db, RetentionOptions options, IPlatformEventPublisher? events = null)
            => new(db, Options.Create(options), new FixedClock(), NullLogger<RetentionPurger>.Instance, events);

        // ── Seeding ─────────────────────────────────────────────────────────────

        private static DateTimeOffset Ago(int days) => Now.AddDays(-days);

        private static Silence NewSilence(Guid tenant, DateTimeOffset starts, DateTimeOffset ends, bool weekly = false, DateTimeOffset? cancelled = null) => new()
        {
            TenantId = tenant, Kind = SilenceKind.Silence, Comment = "test", AllAlerts = true, StartsAt = starts, EndsAt = ends, RepeatWeekly = weekly,
            CreatedBy = "test", CreatedAt = starts, CancelledAt = cancelled, CancelledBy = cancelled is null ? null : "test",
        };

        private static Incident NewIncident(Guid tenant, IncidentState state, int? resolvedDaysAgo) => new()
        {
            TenantId = tenant, Title = "incident", Severity = AlertSeverity.Critical, State = state, CreatedBy = "test",
            CreatedAt = Ago(500), UpdatedAt = Ago(500), ResolvedAt = resolvedDaysAgo is { } d ? Ago(d) : null,
        };

        private static NotificationHold NewHold(Guid tenant, Guid alert, Guid silence, int? decidedDaysAgo) => new()
        {
            TenantId = tenant, AlertId = alert, TransitionId = Guid.NewGuid(), Event = "alert.firing", SilenceId = silence, Request = "{}",
            CreatedAt = Ago(200), DecidedAt = decidedDaysAgo is { } d ? Ago(d) : null, Reason = NotificationHoldReasons.Silence,
            Outcome = decidedDaysAgo is null ? null : NotificationHoldOutcomes.Sent,
        };

        private static NotificationParkedCall NewCall(Guid tenant, int? replayedDaysAgo) => new()
        {
            TenantId = tenant, Kind = NotificationParkedCalls.Send, Request = "{}", CreatedAt = Ago(200), ReplayedAt = replayedDaysAgo is { } d ? Ago(d) : null,
        };

        private static Alert NewAlert(PlatformDbContext db, Guid tenant)
        {
            var rule = new Rule
            {
                TenantId = tenant, Key = $"r-{Guid.NewGuid():N}"[..12], Name = "rule", Template = RuleTemplate.ErrorRate, Definition = "{}", DefinitionHash = "h",
                LoadedAt = Now, ManagedBy = ManagedBy.Api,
            };
            var alert = new Alert
            {
                TenantId = tenant, RuleId = rule.Id, DedupKey = $"{rule.Key}|s", SubjectKey = "service:a@production", SubjectType = HealthSubject.Service,
                Severity = AlertSeverity.Critical, State = AlertState.Firing, BreachStartedAt = Now, FiredAt = Now, LastEvaluatedAt = Now,
            };
            db.AddRange(rule, alert);
            return alert;
        }

        private static async Task<(Guid Tenant, Guid Other)> TenantsAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            var tenant = (await db.Tenants.SingleAsync(Ct)).Id;
            var other = new PlatformTenant { Key = "other-tenant", DisplayName = "Other" };
            db.Tenants.Add(other);
            await db.SaveChangesAsync(Ct);
            return (tenant, other.Id);
        }

        private sealed record Counts(int Silences, int Incidents, int Holds, int Calls);

        private static async Task<Counts> CountsAsync(ScratchDatabase database, Guid? tenant = null)
        {
            await using var db = database.Context();
            return new Counts(
                await db.Silences.CountAsync(x => tenant == null || x.TenantId == tenant, Ct),
                await db.Incidents.CountAsync(x => tenant == null || x.TenantId == tenant, Ct),
                await db.NotificationHolds.CountAsync(x => tenant == null || x.TenantId == tenant, Ct),
                await db.NotificationParkedCalls.CountAsync(x => tenant == null || x.TenantId == tenant, Ct));
        }

        private static async Task<List<AuditRecord>> AuditAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            return await db.AuditRecords.AsNoTracking().Where(a => a.Operation == RetentionPurger.Operation).OrderBy(a => a.Id).ToListAsync(Ct);
        }

        // ── Options and registration (no stack) ───────────────────────────────

        private static ServiceProvider Provider(Dictionary<string, string?> settings)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddRetention(configuration);
            return services.BuildServiceProvider();
        }

        [Theory]
        [InlineData("Batch", "49")]
        [InlineData("Batch", "5001")]
        [InlineData("MaxBatchesPerPass", "0")]
        [InlineData("SilencesDays", "6")]
        [InlineData("IncidentsDays", "29")]
        [InlineData("NotificationHoldsDays", "3651")]
        [InlineData("Interval", "00:04:59")]
        [InlineData("Interval", "1.00:00:01")]
        public void Options_out_of_range_refuse_start_naming_key(string key, string value)
        {
            using var provider = Provider(new() { [$"Retention:{key}"] = value });

            var e = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<RetentionOptions>>().Value);
            Assert.Contains($"Retention:{key}", e.Message);
        }

        [Fact]
        public void The_defaults_are_the_spec_ages_and_retention_is_off()
        {
            using var provider = Provider([]);

            var o = provider.GetRequiredService<IOptions<RetentionOptions>>().Value;
            Assert.False(o.Enabled);
            Assert.Equal((TimeSpan.FromHours(1), 500, 200, 90, 365, 30), (o.Interval, o.Batch, o.MaxBatchesPerPass, o.SilencesDays, o.IncidentsDays, o.NotificationHoldsDays));
        }

        [Fact]
        public void The_worker_is_registered_only_when_retention_is_enabled()
        {
            using var off = Provider([]);
            using var on = Provider(new() { ["Retention:Enabled"] = "true" });

            Assert.DoesNotContain(off.GetServices<IHostedService>(), s => s is RetentionWorker);
            Assert.Contains(on.GetServices<IHostedService>(), s => s is RetentionWorker);
            WorkerPulse.Undeclare(RetentionWorker.Name);
        }

        [Fact]
        public async Task Disabled_pass_deletes_nothing_Async()
        {
            // A database that is not there: a disabled pass must not even look.
            var options = new DbContextOptionsBuilder<PlatformDbContext>();
            PlatformDbContext.Configure(options, "Host=127.0.0.1;Port=1;Database=none;Username=u;Password=p;Timeout=1");
            await using var db = new PlatformDbContext(options.Options);

            var result = await Purger(db, new RetentionOptions { Enabled = false }).PurgeAsync(Ct);

            Assert.Equal(new RetentionResult(0, false), result);
        }

        // ── Stack: what is purged ─────────────────────────────────────────────

        [Fact]
        public async Task Disabled_pass_keeps_old_rows_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (tenant, _) = await TenantsAsync(database);
            await using (var seed = database.Context())
            {
                seed.AddRange(NewSilence(tenant, Ago(900), Ago(800), cancelled: Ago(800)), NewIncident(tenant, IncidentState.Resolved, 900), NewCall(tenant, 900));
                await seed.SaveChangesAsync(Ct);
            }

            await using var db = database.Context();
            await Purger(db, new RetentionOptions { Enabled = false }).PurgeAsync(Ct);

            Assert.Equal(new Counts(1, 1, 0, 1), await CountsAsync(database));
            Assert.Empty(await AuditAsync(database));
        }

        [Fact]
        public async Task Purges_only_finished_rows_past_cutoff_per_kind_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (tenant, _) = await TenantsAsync(database);
            Guid doneSilence, youngSilence, doneIncident, youngIncident, doneHold, youngHold, doneCall, youngCall;
            await using (var seed = database.Context())
            {
                var alert = NewAlert(seed, tenant);
                var (a, b) = (NewSilence(tenant, Ago(120), Ago(100), cancelled: Ago(100)), NewSilence(tenant, Ago(120), Ago(10), cancelled: Ago(10)));
                var (c, d) = (NewIncident(tenant, IncidentState.Resolved, 400), NewIncident(tenant, IncidentState.Resolved, 100));
                var (e, f) = (NewHold(tenant, alert.Id, Guid.NewGuid(), 40), NewHold(tenant, alert.Id, Guid.NewGuid(), 5));
                var (g, h) = (NewCall(tenant, 40), NewCall(tenant, 5));
                seed.AddRange(a, b, c, d, e, f, g, h);
                await seed.SaveChangesAsync(Ct);
                (doneSilence, youngSilence, doneIncident, youngIncident, doneHold, youngHold, doneCall, youngCall) = (a.Id, b.Id, c.Id, d.Id, e.Id, f.Id, g.Id, h.Id);
            }

            await using (var db = database.Context())
            {
                Assert.Equal(new RetentionResult(4, false), await Purger(db, Enabled()).PurgeAsync(Ct));
            }

            await using var check = database.Context();
            Assert.Equal([youngSilence], await check.Silences.Select(x => x.Id).ToListAsync(Ct));
            Assert.Equal([youngIncident], await check.Incidents.Select(x => x.Id).ToListAsync(Ct));
            Assert.Equal([youngHold], await check.NotificationHolds.Select(x => x.Id).ToListAsync(Ct));
            Assert.Equal([youngCall], await check.NotificationParkedCalls.Select(x => x.Id).ToListAsync(Ct));
            Assert.DoesNotContain(doneSilence, await check.Silences.Select(x => x.Id).ToListAsync(Ct));
            _ = (doneIncident, doneHold, doneCall);
        }

        [Fact]
        public async Task Never_purges_active_future_or_weekly_silence_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (tenant, _) = await TenantsAsync(database);
            await using (var seed = database.Context())
            {
                seed.AddRange(
                    NewSilence(tenant, Ago(1), Now.AddDays(1)),                                  // active
                    NewSilence(tenant, Now.AddDays(5), Now.AddDays(6)),                          // future
                    NewSilence(tenant, Ago(400), Ago(399), weekly: true),                        // repeats until cancelled
                    NewSilence(tenant, Ago(100), Ago(80)),                                       // ended 80 days ago: within 90
                    NewSilence(tenant, Ago(400), Ago(399), weekly: true, cancelled: Ago(100)),   // weekly, but cancelled long ago
                    NewSilence(tenant, Ago(400), Ago(399)));                                     // ended long ago
                await seed.SaveChangesAsync(Ct);
            }

            await using (var db = database.Context())
            {
                Assert.Equal(2, (await Purger(db, Enabled()).PurgeAsync(Ct)).Deleted);
            }

            Assert.Equal(4, (await CountsAsync(database)).Silences);
            await using var check = database.Context();
            Assert.Equal(1, await check.Silences.CountAsync(s => s.RepeatWeekly && s.CancelledAt == null, Ct));
        }

        [Fact]
        public async Task Silence_named_by_undecided_or_decided_hold_or_alert_hold_kept_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (tenant, _) = await TenantsAsync(database);
            Guid byUndecided, byDecided, byAlertHold, free;
            await using (var seed = database.Context())
            {
                var alert = NewAlert(seed, tenant);
                var silences = Enumerable.Range(0, 4).Select(_ => NewSilence(tenant, Ago(400), Ago(399), cancelled: Ago(399))).ToList();
                seed.AddRange(silences);
                seed.Add(NewHold(tenant, alert.Id, silences[0].Id, null));     // undecided
                seed.Add(NewHold(tenant, alert.Id, silences[1].Id, 3));        // decided, young: purged later than the silence would be
                seed.Add(new AlertHold { TenantId = tenant, AlertId = alert.Id, SilenceId = silences[2].Id, HeldAt = Ago(399) });
                await seed.SaveChangesAsync(Ct);
                (byUndecided, byDecided, byAlertHold, free) = (silences[0].Id, silences[1].Id, silences[2].Id, silences[3].Id);
            }

            await using (var db = database.Context())
            {
                Assert.Equal(1, (await Purger(db, Enabled()).PurgeAsync(Ct)).Deleted);
            }

            await using var check = database.Context();
            var left = await check.Silences.Select(s => s.Id).ToListAsync(Ct);
            Assert.Equal(new[] { byUndecided, byDecided, byAlertHold }.Order(), left.Order());
            Assert.DoesNotContain(free, left);
        }

        [Fact]
        public async Task Never_purges_unresolved_incident_or_undecided_hold_or_unreplayed_call_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (tenant, _) = await TenantsAsync(database);
            await using (var seed = database.Context())
            {
                var alert = NewAlert(seed, tenant);
                seed.AddRange(
                    NewIncident(tenant, IncidentState.Open, null), NewIncident(tenant, IncidentState.Investigating, null), NewIncident(tenant, IncidentState.Mitigated, null),
                    NewHold(tenant, alert.Id, Guid.NewGuid(), null), NewCall(tenant, null));
                // Open, but with an old resolved time left over from an earlier resolve: not Resolved, so not a candidate.
                seed.Add(NewIncident(tenant, IncidentState.Investigating, 900));
                await seed.SaveChangesAsync(Ct);
            }

            await using (var db = database.Context())
            {
                Assert.Equal(0, (await Purger(db, Enabled()).PurgeAsync(Ct)).Deleted);
            }

            Assert.Equal(new Counts(0, 4, 1, 1), await CountsAsync(database));
            Assert.Empty(await AuditAsync(database));
        }

        [Fact]
        public async Task Incident_purge_cascades_links_and_events_and_publishes_purged_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (tenant, _) = await TenantsAsync(database);
            Guid incidentId, alertId;
            await using (var seed = database.Context())
            {
                var alert = NewAlert(seed, tenant);
                var incident = NewIncident(tenant, IncidentState.Resolved, 400);
                seed.Add(incident);
                seed.Add(new IncidentAlert { TenantId = tenant, IncidentId = incident.Id, AlertId = alert.Id, AddedBy = "test", AddedAt = Ago(450) });
                seed.AddRange(Enumerable.Range(0, 3).Select(i => new IncidentEvent
                {
                    TenantId = tenant, IncidentId = incident.Id, At = Ago(450 - i), Actor = "test", Type = IncidentEventTypes.Note, Text = "n",
                }));
                await seed.SaveChangesAsync(Ct);
                (incidentId, alertId) = (incident.Id, alert.Id);
            }
            var events = new RecordingPublisher();

            await using (var db = database.Context())
            {
                Assert.Equal(1, (await Purger(db, Enabled(), events).PurgeAsync(Ct)).Deleted);
            }

            await using var check = database.Context();
            Assert.Equal(0, await check.IncidentAlerts.CountAsync(Ct));
            Assert.Equal(0, await check.IncidentEvents.CountAsync(Ct));
            Assert.Equal(1, await check.Alerts.CountAsync(a => a.Id == alertId, Ct));
            var purged = Assert.IsType<IncidentChangedEvent>(Assert.Single(events.Events));
            Assert.Equal((incidentId, "purged", "Resolved", tenant), (purged.IncidentId, purged.Change, purged.State, purged.TenantId));
        }

        [Fact]
        public async Task Other_tenant_rows_untouched_by_tenant_cutoff_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (tenant, other) = await TenantsAsync(database);
            await using (var seed = database.Context())
            {
                seed.AddRange(NewIncident(tenant, IncidentState.Resolved, 400), NewIncident(tenant, IncidentState.Resolved, 401), NewIncident(tenant, IncidentState.Resolved, 402));
                seed.AddRange(NewIncident(other, IncidentState.Resolved, 60), NewIncident(other, IncidentState.Resolved, 70));   // younger than the limit
                await seed.SaveChangesAsync(Ct);
            }

            await using (var db = database.Context())
            {
                await Purger(db, Enabled()).PurgeAsync(Ct);
            }

            Assert.Equal(0, (await CountsAsync(database, tenant)).Incidents);
            Assert.Equal(2, (await CountsAsync(database, other)).Incidents);
            var audit = Assert.Single(await AuditAsync(database));
            Assert.Equal(tenant, audit.TenantId);

            // Once the other tenant's are old too, its pass purges them and audits them under its own tenant.
            await using (var seed = database.Context())
            {
                seed.AddRange(NewIncident(other, IncidentState.Resolved, 500), NewIncident(tenant, IncidentState.Resolved, 500));
                await seed.SaveChangesAsync(Ct);
            }
            await using (var db = database.Context())
            {
                await Purger(db, Enabled()).PurgeAsync(Ct);
            }
            var byTenant = (await AuditAsync(database)).GroupBy(a => a.TenantId).ToDictionary(g => g.Key, g => g.Sum(a => int.Parse(a.Metadata["count"])));
            Assert.Equal(4, byTenant[tenant]);
            Assert.Equal(1, byTenant[other]);
            Assert.Equal(2, (await CountsAsync(database, other)).Incidents);
        }

        // ── Stack: batches, audit, metric, leases ──────────────────────────────

        [Fact]
        public async Task Each_batch_one_audit_row_with_count_and_metric_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (tenant, _) = await TenantsAsync(database);
            await using (var seed = database.Context())
            {
                seed.AddRange(Enumerable.Range(0, 120).Select(_ => NewIncident(tenant, IncidentState.Resolved, 400)));
                await seed.SaveChangesAsync(Ct);
            }
            long metric = 0;
            using var listener = new MeterListener();
            listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Name == "juice.retention.purged")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    if (tag is { Key: "kind", Value: "incidents" })
                    {
                        Interlocked.Add(ref metric, value);
                    }
                }
            });
            listener.Start();

            await using (var db = database.Context())
            {
                await Purger(db, Enabled(batch: 50)).PurgeAsync(Ct);
            }

            var audit = await AuditAsync(database);
            Assert.Equal([20, 50, 50], audit.Select(a => int.Parse(a.Metadata["count"])).Order());
            Assert.All(audit, a => Assert.Equal((RetentionPurger.Actor, "incidents", AuditOutcome.Succeeded, "incidents"), (a.Actor, a.TargetType, a.Outcome, a.Metadata["kind"])));
            Assert.Equal(120, Interlocked.Read(ref metric));
        }

        [Fact]
        public async Task Large_backlog_purged_in_batches_across_passes_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (tenant, _) = await TenantsAsync(database);
            await using (var seed = database.Context())
            {
                seed.AddRange(Enumerable.Range(0, 170).Select(_ => NewSilence(tenant, Ago(400), Ago(399), cancelled: Ago(399))));
                await seed.SaveChangesAsync(Ct);
            }
            var options = Enabled(batch: 50, maxBatches: 2);

            await using (var db = database.Context())
            {
                Assert.Equal(new RetentionResult(100, true), await Purger(db, options).PurgeAsync(Ct));
            }
            Assert.Equal(70, (await CountsAsync(database)).Silences);

            await using (var db = database.Context())
            {
                Assert.Equal(new RetentionResult(70, false), await Purger(db, options).PurgeAsync(Ct));
            }
            Assert.Equal(0, (await CountsAsync(database)).Silences);
            Assert.Equal(4, (await AuditAsync(database)).Count);
        }

        [Fact]
        public async Task Two_replicas_one_lease_no_double_audit_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (tenant, _) = await TenantsAsync(database);
            await using (var seed = database.Context())
            {
                seed.AddRange(Enumerable.Range(0, 120).Select(_ => NewIncident(tenant, IncidentState.Resolved, 400)));
                await seed.SaveChangesAsync(Ct);
            }
            var Capture = new LogCapture();
            ServiceProvider Replica(string name)
            {
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Retention:Enabled"] = "true", ["Retention:Batch"] = "50" }).Build();
                var services = new ServiceCollection();
                services.AddLogging(); services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(Capture);
                services.AddDbContext<PlatformDbContext>(o => PlatformDbContext.Configure(o,
                    new NpgsqlConnectionStringBuilder(database.ConnectionString) { ApplicationName = name }.ConnectionString));
                services.AddRetention(configuration);
                return services.BuildServiceProvider();
            }
            await using var first = Replica("replica-a");
            await using var second = Replica("replica-b");
            var workers = new[] { first, second }.Select(p => p.GetServices<IHostedService>().OfType<RetentionWorker>().Single()).ToList();
            try
            {
                foreach (var worker in workers)
                {
                    await worker.StartAsync(Ct);
                }
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while ((await CountsAsync(database)).Incidents > 0 && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(100, Ct);
                }
                await Task.Delay(500, Ct);   // a second replica that wrongly ran would audit its own pass now
            }
            finally
            {
                foreach (var worker in workers)
                {
                    await worker.StopAsync(CancellationToken.None);
                }
                WorkerPulse.Undeclare(RetentionWorker.Name);
            }

            var audit = await AuditAsync(database);
            Assert.True(audit.Count > 0, string.Join(" | ", Capture.Entries.Where(e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Warning).Select(e => e.Message)));
            Assert.Equal([20, 50, 50], audit.Select(a => int.Parse(a.Metadata["count"])).Order());
        }

        [Fact]
        public async Task Lease_lost_mid_pass_committed_batches_consistent_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (tenant, _) = await TenantsAsync(database);
            await using (var seed = database.Context())
            {
                seed.AddRange(Enumerable.Range(0, 150).Select(_ => NewIncident(tenant, IncidentState.Resolved, 400)));
                await seed.SaveChangesAsync(Ct);
            }
            using var lost = new CancellationTokenSource();
            // Another replica takes the lease while the first batch is being written: the batch commits, and the pass goes no further.
            var events = new RecordingPublisher(onFirst: lost.Cancel);

            await using (var db = database.Context())
            {
                Assert.Equal(new RetentionResult(50, false), await Purger(db, Enabled(), events).PurgeAsync(Ct, lost.Token));
            }

            Assert.Equal(100, (await CountsAsync(database)).Incidents);
            var audit = Assert.Single(await AuditAsync(database));
            Assert.Equal("50", audit.Metadata["count"]);
            Assert.Equal(50, events.Events.Count);
        }

        [Fact]
        public async Task Database_down_pass_fails_retries_next_interval_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (tenant, _) = await TenantsAsync(database);
            await using (var seed = database.Context())
            {
                seed.Add(NewIncident(tenant, IncidentState.Resolved, 400));
                await seed.SaveChangesAsync(Ct);
            }
            var down = new DbContextOptionsBuilder<PlatformDbContext>();
            PlatformDbContext.Configure(down, "Host=127.0.0.1;Port=1;Database=none;Username=u;Password=p;Timeout=1");
            await using (var broken = new PlatformDbContext(down.Options))
            {
                await Assert.ThrowsAnyAsync<Exception>(() => Purger(broken, Enabled()).PurgeAsync(Ct));
            }
            Assert.Equal(1, (await CountsAsync(database)).Incidents);

            // The next interval, the database is back: the same pass completes.
            await using (var db = database.Context())
            {
                Assert.Equal(1, (await Purger(db, Enabled()).PurgeAsync(Ct)).Deleted);
            }
            Assert.Equal(0, (await CountsAsync(database)).Incidents);
        }

        [Fact]
        public async Task Row_reopened_during_purge_is_kept_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (tenant, _) = await TenantsAsync(database);
            Guid reopened;
            await using (var seed = database.Context())
            {
                var (a, b, c) = (NewIncident(tenant, IncidentState.Resolved, 400), NewIncident(tenant, IncidentState.Resolved, 400), NewIncident(tenant, IncidentState.Resolved, 400));
                seed.AddRange(a, b, c);
                await seed.SaveChangesAsync(Ct);
                reopened = a.Id;
            }
            // Someone is reopening it: its row is locked.
            await using var other = new NpgsqlConnection(database.ConnectionString);
            await other.OpenAsync(Ct);
            await using var transaction = await other.BeginTransactionAsync(Ct);
            await using (var lockRow = new NpgsqlCommand("SELECT id FROM incidents WHERE id = @id FOR UPDATE", other, transaction))
            {
                lockRow.Parameters.AddWithValue("id", reopened);
                await lockRow.ExecuteScalarAsync(Ct);
            }

            await using (var db = database.Context())
            {
                Assert.Equal(2, (await Purger(db, Enabled()).PurgeAsync(Ct)).Deleted);   // the locked row is skipped, not waited for
            }

            await using (var reopen = new NpgsqlCommand("UPDATE incidents SET state = 'Investigating', resolved_at = NULL WHERE id = @id", other, transaction))
            {
                reopen.Parameters.AddWithValue("id", reopened);
                await reopen.ExecuteNonQueryAsync(Ct);
            }
            await transaction.CommitAsync(Ct);

            await using (var db = database.Context())
            {
                Assert.Equal(0, (await Purger(db, Enabled()).PurgeAsync(Ct)).Deleted);   // no longer Resolved: not a candidate
            }
            await using var check = database.Context();
            Assert.Equal(IncidentState.Investigating, (await check.Incidents.SingleAsync(Ct)).State);
        }
    }
}
