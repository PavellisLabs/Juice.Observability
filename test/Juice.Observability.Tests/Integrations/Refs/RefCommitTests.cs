using Juice.Observability.Api.Integrations;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Integrations.Health;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Juice.Observability.Tests.Integrations.Refs.RefData;

namespace Juice.Observability.Tests.Integrations.Refs
{
    /// <summary>What a run saves of its sinks, with its outcome and only then, and what it can never touch (decisions 1 and 2, AC-44). Local stack.</summary>
    [Trait("Milestone", "INT-I2")]
    public sealed class RefCommitTests
    {
        private static readonly CoreEntityRef Checkout = CoreEntityRef.Service("shop", "checkout");
        private static readonly CoreEntityRef Pay = CoreEntityRef.Service("shop", "pay");
        private static readonly CoreEntityRef OrdersDb = CoreEntityRef.Resource(CoreResourceType.Database, "orders-db");

        private static void Report(ICollectionSinks sinks)
        {
            Assert.Equal(SinkWrite.Accepted, sinks.ExternalRefs.Upsert(new("sample.job", "j1", "Nightly <b>build</b>", new Dictionary<string, string> { ["team"] = "payments" })));
            Assert.Equal(SinkWrite.Accepted, sinks.Mappings.Map("sample.job", "j1", Checkout, MappingBasis.Identifier, "same name"));
            Assert.Equal(SinkWrite.Accepted, sinks.Mappings.Map("sample.job", "j1", OrdersDb, MappingBasis.Inferred, "named like it", 0.624));
            Assert.Equal(SinkWrite.Accepted, sinks.Relationships.Report(Checkout, IntegrationRelation.Calls, Pay, "job calls pay", "prod"));
            Assert.Equal(SinkWrite.Accepted, sinks.Relationships.Report(Checkout, IntegrationRelation.UsesDatabase, OrdersDb, "connection string"));
        }

        private static async Task<(Guid Instance, Guid Checkout, Guid Pay, Guid Db, Guid Env)> SeedAsync(IntegrationHealthHost host, IntegrationState state = IntegrationState.Enabled)
        {
            var instance = await host.AddAsync(state);
            return (instance, await host.ServiceAsync("shop", "checkout"), await host.ServiceAsync("shop", "pay"), await host.ResourceAsync(ResourceType.Database, "orders-db"), await host.EnvironmentAsync("prod"));
        }

        [Fact]
        public async Task Run_commits_refs_mappings_evidence_with_outcome()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var (instance, checkout, pay, db, env) = await SeedAsync(host);

            await host.RunAsync(instance, Report);

            var run = await host.GetAsync(instance);
            Assert.Equal("Succeeded", run.LastOutcome);
            var reference = Assert.Single(await host.RefsAsync(instance));
            Assert.Equal((host.Host.TenantId, "sample.job", "j1", "Nightly <b>build</b>"), (reference.TenantId, reference.Kind, reference.ExternalId, reference.DisplayName));
            Assert.Equal("payments", System.Text.Json.JsonDocument.Parse(reference.Attributes).RootElement.GetProperty("team").GetString());
            // Stale a week after the sighting (the interval is 5 minutes, so three of them are less).
            Assert.Equal(TimeSpan.FromDays(7), reference.StaleAt - reference.LastSeen);
            var mappings = await host.MappingsAsync();
            Assert.Equal(2, mappings.Count);
            var identifier = Assert.Single(mappings, m => m.Basis == StoredBasis.Identifier);
            Assert.Equal((MappingSubject.Service, checkout, 1f, host.Host.TenantId, "sample.jobs", null), (identifier.SubjectType, identifier.SubjectId, identifier.Confidence, identifier.TenantId, identifier.CreatedBy, identifier.SupersededAt));
            var inferred = Assert.Single(mappings, m => m.Basis == StoredBasis.Inferred);
            Assert.Equal((MappingSubject.Resource, db, 0.62f), (inferred.SubjectType, inferred.SubjectId, inferred.Confidence));
            var edges = await host.EdgesAsync();
            Assert.Equal(2, edges.Count);
            var calls = Assert.Single(edges, e => e.Relation == IntegrationRelation.Calls);
            Assert.Equal((checkout, pay, null, env, instance, host.Host.TenantId), (calls.SourceServiceId, calls.TargetServiceId, calls.TargetResourceId, calls.EnvironmentId, calls.InstanceId, calls.TenantId));
            var uses = Assert.Single(edges, e => e.Relation == IntegrationRelation.UsesDatabase);
            Assert.Equal((null, db, null), (uses.TargetServiceId, uses.TargetResourceId, uses.EnvironmentId));
        }

        [Fact]
        public async Task Failed_timeout_lease_lost_or_disabled_mid_run_commits_nothing()
        {
            await using var host = await IntegrationHealthHost.StartAsync(new Dictionary<string, string?> { ["Modules:integrations:RunTimeout"] = "00:00:01" });
            var (instance, _, _, _, _) = await SeedAsync(host);

            // A Failed outcome.
            host.Control.Result = CollectionResult.Failed;
            host.Control.Failure = IntegrationFailure.Remote;
            await host.RunAsync(instance, Report);
            Assert.Equal("Failed", (await host.GetAsync(instance)).LastOutcome);
            await AssertNothingAsync(host, instance);

            // A thrown exception.
            host.Control.Result = CollectionResult.Succeeded;
            host.Control.ThrowOnCollect = true;
            await host.RunAsync(instance, Report);
            await AssertNothingAsync(host, instance);
            host.Control.ThrowOnCollect = false;

            // A timeout: the plugin wrote, then waited past the run's time.
            host.Control.OnCollect = async (_, sinks, ct) =>
            {
                Report(sinks);
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            };
            await host.MakeDueAsync(instance);
            await host.PassAsync();
            Assert.Equal("Timeout", (await host.GetAsync(instance)).LastFailure);
            await AssertNothingAsync(host, instance);

            // A lost lease.
            using var lost = new CancellationTokenSource();
            host.Control.OnCollect = async (_, sinks, ct) =>
            {
                Report(sinks);
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            };
            await host.MakeDueAsync(instance);
            var pass = host.OnePassAsync(lost.Token);
            await WaitUntilAsync(async () => (await host.GetAsync(instance)).RunToken is not null);
            await Task.Delay(300, Ct);
            await lost.CancelAsync();
            await pass;
            await host.State.WhenRunsDoneAsync();
            await AssertNothingAsync(host, instance);

            // Disabled while it ran.
            host.Control.OnCollect = async (_, sinks, _) =>
            {
                Report(sinks);
                await host.UpdateAsync(instance, i => { i.State = IntegrationState.Disabled; i.Version++; });
            };
            await host.UpdateAsync(instance, i => i.State = IntegrationState.Enabled);
            await host.MakeDueAsync(instance);
            await host.PassAsync();
            Assert.Equal(IntegrationState.Disabled, (await host.GetAsync(instance)).State);
            await AssertNothingAsync(host, instance);
        }

        private static async Task AssertNothingAsync(IntegrationHealthHost host, Guid instance)
        {
            Assert.Empty(await host.RefsAsync(instance));
            Assert.Empty(await host.MappingsAsync());
            Assert.Empty(await host.EdgesAsync());
        }

        [Fact]
        public async Task Config_change_during_run_drops_buffer()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var (instance, _, _, _, _) = await SeedAsync(host);
            host.Control.OnCollect = async (_, sinks, _) =>
            {
                Report(sinks);
                // What an admin's PUT does: back to Configured, with a new version.
                await host.UpdateAsync(instance, i => { i.State = IntegrationState.Configured; i.Version++; i.Config = """{"baseUrl":"https://other.example"}"""; });
            };
            await host.PassAsync();

            Assert.Equal(IntegrationState.Configured, (await host.GetAsync(instance)).State);
            await AssertNothingAsync(host, instance);
        }

        [Fact]
        public async Task Same_run_twice_idempotent_upsert_last_seen_moves()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var (instance, _, _, _, _) = await SeedAsync(host);

            await host.RunAsync(instance, Report);
            var first = (Ref: Assert.Single(await host.RefsAsync(instance)), Mappings: await host.MappingsAsync(), Edges: await host.EdgesAsync());
            await Task.Delay(50, Ct);
            await host.RunAsync(instance, Report);
            var second = (Ref: Assert.Single(await host.RefsAsync(instance)), Mappings: await host.MappingsAsync(), Edges: await host.EdgesAsync());

            Assert.Equal(first.Ref.Id, second.Ref.Id);
            Assert.Equal(first.Ref.FirstSeen, second.Ref.FirstSeen);
            Assert.True(second.Ref.LastSeen > first.Ref.LastSeen);
            Assert.True(second.Ref.StaleAt > first.Ref.StaleAt);
            // Nothing changed in what the reference says, so its tag didn't move.
            Assert.Equal(first.Ref.RowVersion, second.Ref.RowVersion);
            Assert.Equal(first.Mappings.Select(m => m.Id).Order(), second.Mappings.Select(m => m.Id).Order());
            Assert.All(second.Mappings, m => Assert.True(m.LastSeen > m.FirstSeen));
            Assert.Equal(first.Edges.Select(e => e.Id).Order(), second.Edges.Select(e => e.Id).Order());
            Assert.All(second.Edges, e => Assert.True(e.LastSeen > e.FirstSeen));
        }

        [Fact]
        public async Task Refused_writes_make_the_run_partial_and_the_rest_still_commits()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var (instance, _, _, _, _) = await SeedAsync(host);

            await host.RunAsync(instance, sinks =>
            {
                Report(sinks);
                Assert.Equal(SinkWrite.Invalid, sinks.ExternalRefs.Upsert(new("sample.job", "bad", "line\nbreak")));
                Assert.Equal(SinkWrite.Invalid, sinks.Mappings.Map("sample.job", "j1", Checkout, MappingBasis.Declared, "no"));
            });

            var run = await host.GetAsync(instance);
            Assert.Equal(("Partial", IntegrationState.Degraded), (run.LastOutcome, run.State));
            Assert.Equal("Collection was partial: 2 writes refused: invalid 2", run.StateReason);
            Assert.Single(await host.RefsAsync(instance));
            Assert.Equal(2, (await host.MappingsAsync()).Count);
        }

        [Fact]
        public async Task Database_down_at_commit_no_partial_rows_outcome_not_written()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            // The purge looks at the tables once an hour: it has had its look, so only the commit meets the missing table.
            await host.OnePassAsync();
            var (instance, _, _, _, _) = await SeedAsync(host);
            await using (var db = host.Platform())
            {
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE integrations.relationship_evidence RENAME TO relationship_evidence_away", Ct);
            }

            // The commit fails; the pass that follows it (which looks at the missing table too) fails as a pass, which is not what is under test.
            host.Control.OnCollect = (_, sinks, _) =>
            {
                Report(sinks);
                return Task.CompletedTask;
            };
            await host.OnePassAsync();
            await host.State.WhenRunsDoneAsync();

            // No partial rows; the outcome that could not be stored is recorded as Failed (#129).
            var run = await host.GetAsync(instance);
            Assert.Equal(("Failed", "Internal", null), (run.LastOutcome, run.LastFailure, run.RunToken));
            Assert.Empty(await host.CheckpointsAsync(instance));
            Assert.Empty(await host.RefsAsync(instance));
            Assert.Empty(await host.MappingsAsync());

            // Back up: the next run saves it all.
            await using (var db = host.Platform())
            {
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE integrations.relationship_evidence_away RENAME TO relationship_evidence", Ct);
            }
            await host.RunAsync(instance, Report);
            Assert.Equal("Succeeded", (await host.GetAsync(instance)).LastOutcome);
            Assert.Single(await host.RefsAsync(instance));
            Assert.Equal(2, (await host.EdgesAsync()).Count);
        }

        // ─── AC-44: no core entity, no Observed, no other tenant ──────────────

        [Fact]
        public async Task Unresolved_key_creates_no_core_entity()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var instance = await host.AddAsync();
            var before = await host.CoreSignatureAsync();

            await host.RunAsync(instance, sinks =>
            {
                sinks.ExternalRefs.Upsert(new("sample.job", "j1", "Nightly"));
                sinks.Mappings.Map("sample.job", "j1", Checkout, MappingBasis.Identifier, "nobody has it");
                sinks.Mappings.Map("sample.job", "j1", CoreEntityRef.Application("shop"), MappingBasis.Rule, "x");
                sinks.Mappings.Map("sample.job", "j1", CoreEntityRef.ServiceInstance("shop", "checkout", "prod", "i-1"), MappingBasis.Rule, "x");
                sinks.Mappings.Map("sample.job", "never-reported", Checkout, MappingBasis.Rule, "x");
                sinks.Relationships.Report(Checkout, IntegrationRelation.Calls, Pay, "x");
            });

            Assert.Equal("Succeeded", (await host.GetAsync(instance)).LastOutcome);
            Assert.Single(await host.RefsAsync(instance));
            Assert.Empty(await host.MappingsAsync());
            Assert.Empty(await host.EdgesAsync());
            Assert.Equal(before, await host.CoreSignatureAsync());
        }

        [Fact]
        public async Task Core_tables_byte_identical_after_run()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var (instance, _, _, _, _) = await SeedAsync(host);
            var before = await host.CoreSignatureAsync();

            await host.RunAsync(instance, Report);
            await host.MakeDueAsync(instance);
            await host.PassAsync();

            Assert.Equal(2, (await host.EdgesAsync()).Count);
            Assert.Equal(before, await host.CoreSignatureAsync());
        }

        [Fact]
        public async Task Same_service_name_in_other_tenant_resolves_only_instance_tenant()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var instance = await host.AddAsync();
            var other = await host.OtherTenantAsync();
            var foreign = await host.ServiceAsync("shop", "checkout", other);
            var foreignPay = await host.ServiceAsync("shop", "pay", other);
            await host.ResourceAsync(ResourceType.Database, "orders-db", other);

            // Only the other tenant has them: nothing resolves.
            await host.RunAsync(instance, Report);
            Assert.Empty(await host.MappingsAsync());
            Assert.Empty(await host.EdgesAsync());

            // Both have a checkout: the instance's own is the one.
            var own = await host.ServiceAsync("shop", "checkout");
            await host.MakeDueAsync(instance);
            await host.PassAsync();
            var mapping = Assert.Single(await host.MappingsAsync());
            Assert.Equal(own, mapping.SubjectId);
            Assert.NotEqual(foreign, mapping.SubjectId);
            Assert.DoesNotContain(await host.EdgesAsync(), e => e.SourceServiceId == foreign || e.TargetServiceId == foreignPay);
        }

        [Fact]
        public async Task Retired_service_not_resolved()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var instance = await host.AddAsync();
            await host.ServiceAsync("shop", "checkout", retired: true);

            await host.RunAsync(instance, Report);

            Assert.Empty(await host.MappingsAsync());
            Assert.Single(await host.RefsAsync(instance));
        }

        [Fact]
        public async Task No_sink_path_yields_observed()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var (instance, _, _, _, _) = await SeedAsync(host);

            await host.RunAsync(instance, Report);

            // The relationship is the module's own row; the core's dependencies are untouched.
            Assert.Equal(2, (await host.EdgesAsync()).Count);
            await using var db = host.Platform();
            Assert.Empty(await db.Dependencies.ToListAsync(Ct));
            // And the module's context has no way to write one: no entity of it is a core table.
            await using var scope = host.Services.CreateAsyncScope();
            var module = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
            Assert.DoesNotContain(module.Model.GetEntityTypes(), e => e.ClrType == typeof(Dependency) || e.GetTableName() == "dependencies");
        }

        // ─── Limits ───────────────────────────────────────────────────────────

        [Fact]
        public async Task Instance_ref_cap_drops_new_updates_existing()
        {
            await using var host = await IntegrationHealthHost.StartAsync(new Dictionary<string, string?> { ["Modules:integrations:MaxRefsPerInstance"] = "3" });
            var instance = await host.AddAsync();
            var sizes = new List<(double Value, Dictionary<string, object?> Tags)>();
            using var listener = Listen("juice.integration.sink.writes", sizes);

            await host.RunAsync(instance, sinks =>
            {
                for (var i = 1; i <= 3; i++)
                {
                    sinks.ExternalRefs.Upsert(new("sample.job", $"j{i}", $"Job {i}"));
                }
            });
            Assert.Equal(3, (await host.RefsAsync(instance)).Count);

            await host.RunAsync(instance, sinks =>
            {
                sinks.ExternalRefs.Upsert(new("sample.job", "j1", "Renamed"));
                sinks.ExternalRefs.Upsert(new("sample.job", "j4", "New"));
                sinks.ExternalRefs.Upsert(new("sample.job", "j5", "New too"));
            });

            var refs = await host.RefsAsync(instance);
            Assert.Equal(["j1", "j2", "j3"], refs.Select(r => r.ExternalId));
            Assert.Equal("Renamed", refs[0].DisplayName);
            Assert.Equal("Succeeded", (await host.GetAsync(instance)).LastOutcome);
            lock (sizes)
            {
                Assert.Equal(2, sizes.Where(m => (string?)m.Tags["sink"] == "refs" && (string?)m.Tags["result"] == "over_limit").Sum(m => m.Value));
            }
        }

        // ─── Metrics ──────────────────────────────────────────────────────────

        [Fact]
        public async Task Sink_writes_counted_by_result_tagged_by_id()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var (instance, _, _, _, _) = await SeedAsync(host);
            var measurements = new List<(double Value, Dictionary<string, object?> Tags)>();
            using var listener = Listen("juice.integration.sink.writes", measurements);

            await host.RunAsync(instance, sinks =>
            {
                Report(sinks);
                sinks.ExternalRefs.Upsert(new("sample.job", "", "bad"));
                sinks.Mappings.Map("sample.job", "j1", CoreEntityRef.Service("shop", "ghost"), MappingBasis.Rule, "x");
            });

            var id = instance.ToString("N");
            long Count(string sink, string result)
            {
                lock (measurements)
                {
                    return (long)measurements.Where(m => (string?)m.Tags["instance"] == id && (string?)m.Tags["sink"] == sink && (string?)m.Tags["result"] == result
                        && (string?)m.Tags["plugin"] == "sample.jobs").Sum(m => m.Value);
                }
            }
            Assert.Equal(1, Count("refs", "accepted"));
            Assert.Equal(1, Count("refs", "invalid"));
            Assert.Equal(1, Count("refs", "committed"));
            Assert.Equal(3, Count("mappings", "accepted"));
            Assert.Equal(2, Count("mappings", "committed"));
            Assert.Equal(1, Count("mappings", "unresolved"));
            Assert.Equal(2, Count("relationships", "accepted"));
            Assert.Equal(2, Count("relationships", "committed"));
        }
    }
}
