using Juice.Observability.Api.Integrations;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Integrations.Health;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Juice.Observability.Tests.Integrations.Refs.RefData;

namespace Juice.Observability.Tests.Integrations.Refs
{
    /// <summary>Stale rows are marked, kept, then purged (bounded, at most hourly); rows whose core entity went are removed; deleting the instance removes all (decision 5). Local stack.</summary>
    [Trait("Milestone", "INT-I2")]
    public sealed class RefLifecycleTests
    {
        private static readonly Dictionary<string, string?> EveryPass = new() { ["Modules:integrations:RefSweepInterval"] = "00:00:00" };

        private static async Task SqlAsync(IntegrationHealthHost host, string sql)
        {
            await using var db = host.Platform();
            await db.Database.ExecuteSqlRawAsync(sql, Ct);
        }

        private static async Task<long> CountAsync(IntegrationHealthHost host, string table)
        {
            await using var db = host.Platform();
            var sql = table switch
            {
                "external_refs" => "SELECT count(*) AS \"Value\" FROM integrations.external_refs",
                "entity_mappings" => "SELECT count(*) AS \"Value\" FROM integrations.entity_mappings",
                _ => "SELECT count(*) AS \"Value\" FROM integrations.relationship_evidence",
            };
            return await db.Database.SqlQueryRaw<long>(sql).SingleAsync(Ct);
        }

        private static async Task<(Guid Instance, Guid Service, Guid Resource)> ReportAsync(IntegrationHealthHost host)
        {
            var instance = await host.AddAsync();
            var service = await host.ServiceAsync("shop", "checkout");
            var resource = await host.ResourceAsync(ResourceType.Database, "orders-db");
            await host.RunAsync(instance, sinks =>
            {
                sinks.ExternalRefs.Upsert(new("sample.job", "j1", "Nightly"));
                sinks.Mappings.Map("sample.job", "j1", CoreEntityRef.Service("shop", "checkout"), MappingBasis.Identifier, "same name");
                sinks.Relationships.Report(CoreEntityRef.Service("shop", "checkout"), IntegrationRelation.UsesDatabase, CoreEntityRef.Resource(CoreResourceType.Database, "orders-db"), "conn");
            });
            return (instance, service, resource);
        }

        [Fact]
        public async Task Stale_marked_not_deleted_then_purged_after_retention()
        {
            await using var host = await IntegrationHealthHost.StartAsync(EveryPass);
            var (instance, _, _) = await ReportAsync(host);
            Assert.Equal((1L, 1L, 1L), (await CountAsync(host, "external_refs"), await CountAsync(host, "entity_mappings"), await CountAsync(host, "relationship_evidence")));

            // Stale (past its time, 10 days since it was seen) but inside the retention: kept.
            await SqlAsync(host, "UPDATE integrations.external_refs SET stale_at = now() - interval '10 days'; UPDATE integrations.relationship_evidence SET stale_at = now() - interval '10 days'");
            await host.OnePassAsync();
            Assert.Equal((1L, 1L, 1L), (await CountAsync(host, "external_refs"), await CountAsync(host, "entity_mappings"), await CountAsync(host, "relationship_evidence")));
            Assert.True((await host.RefsAsync(instance)).Single().StaleAt < DateTimeOffset.UtcNow);

            // Past the retention (30 days stale): purged, and the mapping goes with its reference.
            await SqlAsync(host, "UPDATE integrations.external_refs SET stale_at = now() - interval '31 days'; UPDATE integrations.relationship_evidence SET stale_at = now() - interval '31 days'");
            await host.OnePassAsync();
            Assert.Equal((0L, 0L, 0L), (await CountAsync(host, "external_refs"), await CountAsync(host, "entity_mappings"), await CountAsync(host, "relationship_evidence")));
        }

        [Fact]
        public async Task Superseded_mapping_purged_after_retention_active_kept()
        {
            await using var host = await IntegrationHealthHost.StartAsync(EveryPass);
            await ReportAsync(host);
            await SqlAsync(host, "UPDATE integrations.entity_mappings SET superseded_at = now() - interval '5 days'");
            await host.OnePassAsync();
            Assert.Equal(1L, await CountAsync(host, "entity_mappings"));
            await SqlAsync(host, "UPDATE integrations.entity_mappings SET superseded_at = now() - interval '31 days'");
            await host.OnePassAsync();
            Assert.Equal(0L, await CountAsync(host, "entity_mappings"));
            Assert.Equal(1L, await CountAsync(host, "external_refs"));
        }

        [Fact]
        public async Task Sweep_removes_mappings_of_deleted_subjects()
        {
            await using var host = await IntegrationHealthHost.StartAsync(EveryPass);
            var (_, service, resource) = await ReportAsync(host);
            await host.OnePassAsync();
            Assert.Equal((1L, 1L), (await CountAsync(host, "entity_mappings"), await CountAsync(host, "relationship_evidence")));

            // The resource the evidence points at goes: its evidence goes. The service the mapping points at goes: its mapping goes.
            await SqlAsync(host, $"DELETE FROM resources WHERE id = '{resource}'");
            await host.OnePassAsync();
            Assert.Equal((1L, 0L), (await CountAsync(host, "entity_mappings"), await CountAsync(host, "relationship_evidence")));
            await SqlAsync(host, $"DELETE FROM services WHERE id = '{service}'");
            await host.OnePassAsync();
            Assert.Equal(0L, await CountAsync(host, "entity_mappings"));
            Assert.Equal(1L, await CountAsync(host, "external_refs"));
        }

        [Fact]
        public async Task Sweep_bounded_per_pass()
        {
            await using var host = await IntegrationHealthHost.StartAsync(EveryPass);
            var instance = await host.AddAsync();
            await SqlAsync(host, $"""
                INSERT INTO integrations.external_refs (id, tenant_id, instance_id, kind, external_id, display_name, attributes, first_seen, last_seen, stale_at, row_version)
                SELECT gen_random_uuid(), '{host.Host.TenantId}', '{instance}', 'sample.job', 'j' || n, 'Job ' || n, jsonb_build_object(), now(), now(), now() - interval '40 days', 1
                FROM generate_series(1, 1500) n
                """);

            await host.OnePassAsync();
            Assert.Equal(500L, await CountAsync(host, "external_refs"));
            await host.OnePassAsync();
            Assert.Equal(0L, await CountAsync(host, "external_refs"));
        }

        [Fact]
        public async Task Sweep_runs_at_most_once_per_interval()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var instance = await host.AddAsync();
            await host.OnePassAsync();
            await SqlAsync(host, $"""
                INSERT INTO integrations.external_refs (id, tenant_id, instance_id, kind, external_id, display_name, attributes, first_seen, last_seen, stale_at, row_version)
                VALUES (gen_random_uuid(), '{host.Host.TenantId}', '{instance}', 'sample.job', 'j1', 'Job', jsonb_build_object(), now(), now(), now() - interval '40 days', 1)
                """);

            // The first pass swept (an hour ago is the default interval): the next ones leave it alone.
            await host.OnePassAsync();
            Assert.Equal(1L, await CountAsync(host, "external_refs"));
        }

        [Fact]
        public async Task No_refs_pass_idle_one_query()
        {
            await using var host = await IntegrationHealthHost.StartAsync();

            var outcome = await host.OnePassAsync();

            // One look at the tables, nothing purged, and the pass is Idle.
            Assert.Equal(LeasedPassOutcome.Idle, outcome);
            Assert.Equal((1, 0), (host.State.Sweep.Gates, host.State.Sweep.Purges));
            // Not due again within the interval: no query at all.
            Assert.Equal(LeasedPassOutcome.Idle, await host.OnePassAsync());
            Assert.Equal((1, 0), (host.State.Sweep.Gates, host.State.Sweep.Purges));
        }

        [Fact]
        public async Task Instance_delete_cascades_refs_mappings_evidence()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var (instance, service, _) = await ReportAsync(host);
            var other = await host.AddAsync(name: "other");
            await SqlAsync(host, $"""
                INSERT INTO integrations.external_refs (id, tenant_id, instance_id, kind, external_id, display_name, attributes, first_seen, last_seen, stale_at, row_version)
                SELECT gen_random_uuid(), '{host.Host.TenantId}', '{instance}', 'sample.job', 'bulk' || n, 'Job ' || n, jsonb_build_object(), now(), now(), now() + interval '7 days', 1
                FROM generate_series(1, 10000) n;
                INSERT INTO integrations.entity_mappings (id, tenant_id, external_ref_id, subject_type, subject_id, basis, confidence, evidence, created_by, first_seen, last_seen)
                SELECT gen_random_uuid(), '{host.Host.TenantId}', r.id, 'Service', '{service}', 'Rule', 1, 'e', 'sample.jobs', now(), now()
                FROM integrations.external_refs r WHERE r.external_id LIKE 'bulk%';
                INSERT INTO integrations.external_refs (id, tenant_id, instance_id, kind, external_id, display_name, attributes, first_seen, last_seen, stale_at, row_version)
                VALUES (gen_random_uuid(), '{host.Host.TenantId}', '{other}', 'sample.job', 'keep', 'Keep', jsonb_build_object(), now(), now(), now() + interval '7 days', 1)
                """);
            Assert.Equal(10002L, await CountAsync(host, "external_refs"));
            Assert.Equal(10001L, await CountAsync(host, "entity_mappings"));

            await using (var scope = host.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Instances.Where(i => i.Id == instance).ExecuteDeleteAsync(Ct);
            }

            Assert.Equal((1L, 0L, 0L), (await CountAsync(host, "external_refs"), await CountAsync(host, "entity_mappings"), await CountAsync(host, "relationship_evidence")));
        }
    }
}
