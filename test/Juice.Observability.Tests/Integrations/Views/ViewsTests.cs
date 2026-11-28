using System.Net;
using System.Text.Json;
using Juice.Observability.Api.Integrations;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Integrations.Health;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Observability.Tests.Integrations.Views
{
    /// <summary>Integration core I2, slice B: the evidence sections and the topology edges plugins' references and relationships give (on the local stack).</summary>
    public sealed class ViewsTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed record Seed(Guid Tenant, Guid Production, Guid Staging, Guid Orders, Guid Billing, Guid Retired, Guid Database, Guid Host, Guid OrdersInstance, Guid Instance);

        private static async Task<Seed> SeedAsync(IntegrationHealthHost host)
        {
            await using var db = host.Platform();
            var now = DateTimeOffset.UtcNow;
            var tenant = host.Host.TenantId;
            var production = new DeploymentEnvironment { TenantId = tenant, Key = "production", Type = EnvironmentType.Production, FirstSeen = now, LastSeen = now };
            var staging = new DeploymentEnvironment { TenantId = tenant, Key = "staging", Type = EnvironmentType.Staging, FirstSeen = now, LastSeen = now };
            var orders = new Service { TenantId = tenant, Namespace = "shop", Name = "orders", FirstSeen = now, LastSeen = now };
            var billing = new Service { TenantId = tenant, Namespace = "shop", Name = "billing", FirstSeen = now, LastSeen = now };
            var retired = new Service { TenantId = tenant, Namespace = "shop", Name = "old", FirstSeen = now, LastSeen = now, RetiredAt = now };
            var database = new Resource { TenantId = tenant, Type = ResourceType.Database, Key = "orders-db", DisplayName = "orders-db", FirstSeen = now, LastSeen = now };
            var machine = new Resource { TenantId = tenant, Type = ResourceType.Host, Key = "web-1", DisplayName = "web-1", FirstSeen = now, LastSeen = now };
            var instance = new ServiceInstance { TenantId = tenant, ServiceId = orders.Id, EnvironmentId = production.Id, InstanceKey = "i-1", FirstSeen = now, LastSeen = now };
            db.AddRange(production, staging, orders, billing, retired, database, machine, instance);
            await db.SaveChangesAsync(Ct);
            var integration = await host.AddAsync();
            return new Seed(tenant, production.Id, staging.Id, orders.Id, billing.Id, retired.Id, database.Id, machine.Id, instance.Id, integration);
        }

        private static async Task<ExternalRef> RefAsync(IntegrationHealthHost host, Seed s, string kind = "sample.job", string name = "nightly", DateTimeOffset? stale = null, Guid? tenant = null,
            Guid? instance = null)
        {
            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
            var now = DateTimeOffset.UtcNow;
            var reference = new ExternalRef
            {
                TenantId = tenant ?? s.Tenant, InstanceId = instance ?? s.Instance, Kind = kind, ExternalId = Guid.NewGuid().ToString("N"), DisplayName = name, FirstSeen = now, LastSeen = now,
                StaleAt = stale ?? now.AddDays(7),
            };
            db.ExternalRefs.Add(reference);
            await db.SaveChangesAsync(Ct);
            return reference;
        }

        private static async Task MapAsync(IntegrationHealthHost host, ExternalRef reference, MappingSubject type, Guid subject, StoredBasis basis = StoredBasis.Identifier, float confidence = 1f,
            string evidence = "name match", DateTimeOffset? superseded = null, Guid? tenant = null)
        {
            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
            var now = DateTimeOffset.UtcNow;
            db.Mappings.Add(new EntityMapping
            {
                TenantId = tenant ?? reference.TenantId, ExternalRefId = reference.Id, SubjectType = type, SubjectId = subject, Basis = basis, Confidence = confidence, Evidence = evidence,
                CreatedBy = "sample.jobs", FirstSeen = now, LastSeen = now, SupersededAt = superseded,
            });
            await db.SaveChangesAsync(Ct);
        }

        private static async Task EdgeAsync(IntegrationHealthHost host, Seed s, Guid source, Guid? targetService, Guid? targetResource, Guid? environment = null, DateTimeOffset? stale = null,
            Guid? instance = null, Guid? tenant = null, IntegrationRelation relation = IntegrationRelation.Calls, string evidence = "queue consumer")
        {
            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
            var now = DateTimeOffset.UtcNow;
            db.Relationships.Add(new RelationshipEvidence
            {
                TenantId = tenant ?? s.Tenant, InstanceId = instance ?? s.Instance, SourceServiceId = source, Relation = relation, TargetServiceId = targetService, TargetResourceId = targetResource,
                EnvironmentId = environment, Evidence = evidence, FirstSeen = now, LastSeen = now, StaleAt = stale ?? now.AddDays(7),
            });
            await db.SaveChangesAsync(Ct);
        }

        private static async Task<JsonElement> GetAsync(IntegrationHealthHost host, string path)
        {
            using var client = host.Host.As("viewer");
            var response = await client.GetAsync($"/api/v1/tenants/{host.Host.TenantId}/{path}", Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
            return document.RootElement.Clone();
        }

        private static async Task<string> RawAsync(IntegrationHealthHost host, string path)
        {
            using var client = host.Host.As("viewer");
            return await client.GetStringAsync($"/api/v1/tenants/{host.Host.TenantId}/{path}", Ct);
        }

        private static JsonElement Section(JsonElement body, string key) => body.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("key").GetString() == key);

        // -- Topology

        [Fact]
        public async Task Topology_json_identical_with_no_plugin_and_with_idle_instance()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);
            await using (var db = host.Platform())
            {
                db.Dependencies.Add(new Dependency { TenantId = seed.Tenant, EnvironmentId = seed.Production, SourceServiceId = seed.Orders, Relation = DependencyRelation.UsesDatabase,
                    TargetResourceId = seed.Database, Confidence = DependencyConfidence.Observed, SpanCount = 3, FirstSeen = DateTimeOffset.UtcNow, LastSeen = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync(Ct);
            }
            var plain = await RawAsync(host, "topology?environment=production");

            // The instance exists (from the seed) and has reported nothing; the response is the same text, and no member says "integration".
            Assert.Equal(plain, await RawAsync(host, "topology?environment=production"));
            using var document = JsonDocument.Parse(plain);
            Assert.Equal(["environment", "nodes", "edges", "truncated"], document.RootElement.EnumerateObject().Select(p => p.Name));
            Assert.Equal(["environment", "nodes", "edges", "truncated"], JsonDocument.Parse(await RawAsync(host, "topology")).RootElement.EnumerateObject().Select(p => p.Name));
        }

        [Fact]
        public async Task Integration_edges_separate_declared_never_in_edges()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);
            await EdgeAsync(host, seed, seed.Orders, seed.Billing, null, relation: IntegrationRelation.PublishesTo);
            await EdgeAsync(host, seed, seed.Orders, null, seed.Database, relation: IntegrationRelation.UsesDatabase);

            var topology = await GetAsync(host, "topology?environment=production");

            Assert.Equal(0, topology.GetProperty("edges").GetArrayLength());
            var integration = topology.GetProperty("integration");
            Assert.False(integration.GetProperty("truncated").GetBoolean());
            var edges = integration.GetProperty("edges").EnumerateArray().ToList();
            Assert.Equal(2, edges.Count);
            Assert.All(edges, e =>
            {
                Assert.Equal("declared", e.GetProperty("confidence").GetString());
                Assert.Equal("integration:" + seed.Instance.ToString("N"), e.GetProperty("evidenceSource").GetString());
                Assert.Equal(seed.Instance, e.GetProperty("instanceId").GetGuid());
            });
            Assert.Contains(edges, e => e.GetProperty("relation").GetString() == "publishesTo" && e.GetProperty("target").GetGuid() == seed.Billing);
            // The endpoints are nodes, once each.
            var nodes = topology.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("id").GetGuid()).ToList();
            Assert.Equal(nodes.Distinct().Count(), nodes.Count);
            Assert.Contains(seed.Orders, nodes);
            Assert.Contains(seed.Database, nodes);
            await using var db = host.Platform();
            Assert.Equal(0, await db.Dependencies.CountAsync(Ct));
        }

        [Fact]
        public async Task Same_pair_as_observed_trace_edge_both_shown_trace_unchanged()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);
            await using (var db = host.Platform())
            {
                db.Dependencies.Add(new Dependency { TenantId = seed.Tenant, EnvironmentId = seed.Production, SourceServiceId = seed.Orders, Relation = DependencyRelation.Calls,
                    TargetServiceId = seed.Billing, Confidence = DependencyConfidence.Observed, SpanCount = 9, FirstSeen = DateTimeOffset.UtcNow, LastSeen = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync(Ct);
            }
            var before = (await GetAsync(host, "topology?environment=production")).GetProperty("edges").GetRawText();
            await EdgeAsync(host, seed, seed.Orders, seed.Billing, null);

            var topology = await GetAsync(host, "topology?environment=production");

            Assert.Equal(before, topology.GetProperty("edges").GetRawText());
            Assert.Equal("observed", topology.GetProperty("edges")[0].GetProperty("confidence").GetString());
            Assert.Equal(1, topology.GetProperty("integration").GetProperty("edges").GetArrayLength());
            Assert.Equal(2, topology.GetProperty("nodes").GetArrayLength());
        }

        [Fact]
        public async Task Environment_filter_includes_null_env_evidence()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);
            await EdgeAsync(host, seed, seed.Orders, seed.Billing, null, environment: seed.Production, evidence: "in production");
            await EdgeAsync(host, seed, seed.Orders, null, seed.Database, environment: null, evidence: "everywhere");
            await EdgeAsync(host, seed, seed.Billing, seed.Orders, null, environment: seed.Staging, evidence: "in staging");

            async Task<List<string>> Evidence(string query) => (await GetAsync(host, query)).GetProperty("integration").GetProperty("edges").EnumerateArray()
                .Select(e => e.GetProperty("evidence").GetString()!).Order().ToList();

            Assert.Equal(["everywhere", "in production"], await Evidence("topology?environment=production"));
            Assert.Equal(["everywhere", "in staging"], await Evidence("topology?environment=staging"));
            Assert.Equal(3, (await Evidence("topology")).Count);
        }

        [Fact]
        public async Task Stale_and_retired_endpoint_edges_hidden()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);
            await EdgeAsync(host, seed, seed.Orders, seed.Billing, null, stale: DateTimeOffset.UtcNow.AddMinutes(-1), evidence: "stale");
            await EdgeAsync(host, seed, seed.Orders, seed.Retired, null, evidence: "retired target");
            await EdgeAsync(host, seed, seed.Retired, seed.Billing, null, evidence: "retired source");
            await EdgeAsync(host, seed, seed.Orders, Guid.NewGuid(), null, evidence: "missing target");
            await EdgeAsync(host, seed, seed.Orders, null, seed.Database, evidence: "good");

            var topology = await GetAsync(host, "topology");

            Assert.Equal(["good"], topology.GetProperty("integration").GetProperty("edges").EnumerateArray().Select(e => e.GetProperty("evidence").GetString()));
            Assert.DoesNotContain(topology.GetProperty("nodes").EnumerateArray(), n => n.GetProperty("id").GetGuid() == seed.Retired);
        }

        [Fact]
        public async Task Integration_edges_capped_truncated()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);
            await using (var scope = host.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
                var now = DateTimeOffset.UtcNow;
                // Distinct targets: the unique index is over the pair, the relation and the environment.
                for (var i = 0; i < 2001; i++)
                {
                    var relation = (IntegrationRelation)(i % 4);
                    var env = i / 4 == 0 ? null : (Guid?)Guid.CreateVersion7();
                    db.Relationships.Add(new RelationshipEvidence
                    {
                        TenantId = seed.Tenant, InstanceId = seed.Instance, SourceServiceId = seed.Orders, Relation = relation, TargetServiceId = seed.Billing, EnvironmentId = env,
                        Evidence = "e", FirstSeen = now, LastSeen = now.AddSeconds(-i), StaleAt = now.AddDays(7),
                    });
                }
                await db.SaveChangesAsync(Ct);
            }

            var topology = await GetAsync(host, "topology");

            Assert.Equal(2000, topology.GetProperty("integration").GetProperty("edges").GetArrayLength());
            Assert.True(topology.GetProperty("integration").GetProperty("truncated").GetBoolean());
        }

        [Fact]
        public async Task Other_tenant_evidence_never_in_topology()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);
            await EdgeAsync(host, seed, seed.Orders, seed.Billing, null, tenant: Guid.NewGuid(), evidence: "foreign");

            var topology = await GetAsync(host, "topology");

            Assert.False(topology.TryGetProperty("integration", out _));
        }

        [Fact]
        public async Task Two_instances_same_pair_two_edges()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);
            var second = await host.AddAsync(name: "other");
            await EdgeAsync(host, seed, seed.Orders, seed.Billing, null);
            await EdgeAsync(host, seed, seed.Orders, seed.Billing, null, instance: second);

            var edges = (await GetAsync(host, "topology")).GetProperty("integration").GetProperty("edges").EnumerateArray().ToList();

            Assert.Equal(2, edges.Count);
            Assert.Equal(2, edges.Select(e => e.GetProperty("evidenceSource").GetString()).Distinct().Count());
        }

        // -- Evidence

        [Fact]
        public async Task Service_section_lists_service_and_instance_mappings()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);
            var job = await RefAsync(host, seed, name: "nightly");
            var pod = await RefAsync(host, seed, name: "runner");
            await MapAsync(host, job, MappingSubject.Service, seed.Orders);
            await MapAsync(host, pod, MappingSubject.ServiceInstance, seed.OrdersInstance);
            await MapAsync(host, job, MappingSubject.Service, seed.Billing);

            var section = Section(await GetAsync(host, $"resources/{seed.Orders}/evidence-sections"), "integrations.service-refs");

            Assert.Equal("ok", section.GetProperty("state").GetString());
            var items = section.GetProperty("items").EnumerateArray().ToList();
            Assert.Equal(["sample.job · nightly", "sample.job · runner"], items.Select(i => i.GetProperty("label").GetString()).Order());
            Assert.All(items, i => Assert.Equal("identifier", i.GetProperty("value").GetString()));
            Assert.Equal($"integrations/{seed.Instance}/refs/{job.Id}", items.Single(i => i.GetProperty("label").GetString()!.EndsWith("nightly")).GetProperty("link").GetProperty("route").GetString());
            Assert.Equal("Reported by integrations; external text, not verified.", section.GetProperty("note").GetString());
        }

        [Fact]
        public async Task Resource_target_runs_for_non_service_resource()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);
            await MapAsync(host, await RefAsync(host, seed, name: "web fleet"), MappingSubject.Resource, seed.Host);

            var body = await GetAsync(host, $"resources/{seed.Host}/evidence-sections");

            Assert.Equal(["integrations.resource-refs"], body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("key").GetString()));
            Assert.Equal(1, Section(body, "integrations.resource-refs").GetProperty("items").GetArrayLength());
            // A service doesn't get the resource section.
            Assert.DoesNotContain((await GetAsync(host, $"resources/{seed.Orders}/evidence-sections")).GetProperty("items").EnumerateArray(),
                i => i.GetProperty("key").GetString() == "integrations.resource-refs");
        }

        [Fact]
        public async Task Inferred_item_value_carries_confidence_and_evidence()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);
            await MapAsync(host, await RefAsync(host, seed), MappingSubject.Service, seed.Orders, StoredBasis.Inferred, 0.62f, "same name in logs");

            var item = Section(await GetAsync(host, $"resources/{seed.Orders}/evidence-sections"), "integrations.service-refs").GetProperty("items")[0];

            Assert.Equal("inferred, confidence 62 %: same name in logs", item.GetProperty("value").GetString());
        }

        [Fact]
        public async Task Stale_item_warning()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);
            var stale = DateTimeOffset.UtcNow.AddDays(-2);
            await MapAsync(host, await RefAsync(host, seed, stale: stale), MappingSubject.Service, seed.Orders);

            var item = Section(await GetAsync(host, $"resources/{seed.Orders}/evidence-sections"), "integrations.service-refs").GetProperty("items")[0];

            Assert.Equal("warning", item.GetProperty("severity").GetString());
            Assert.Contains($"stale since {stale:yyyy-MM-dd}", item.GetProperty("value").GetString());
        }

        [Fact]
        public async Task Superseded_not_shown()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);
            var job = await RefAsync(host, seed);
            await MapAsync(host, job, MappingSubject.Service, seed.Orders, superseded: DateTimeOffset.UtcNow);

            var body = await GetAsync(host, $"resources/{seed.Orders}/evidence-sections");

            Assert.DoesNotContain(body.GetProperty("items").EnumerateArray(), i => i.GetProperty("key").GetString() == "integrations.service-refs");
        }

        [Fact]
        public async Task Markup_in_display_name_returned_as_text_capped()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);
            var markup = "<img src=x onerror=alert(1)>" + new string('x', 100);
            await MapAsync(host, await RefAsync(host, seed, name: markup), MappingSubject.Service, seed.Orders);
            // A control character that got into the table anyway is cleaned, not a dropped section.
            await MapAsync(host, await RefAsync(host, seed, name: "bad\u0007‮name"), MappingSubject.Service, seed.Orders);

            var section = Section(await GetAsync(host, $"resources/{seed.Orders}/evidence-sections"), "integrations.service-refs");

            Assert.Equal("ok", section.GetProperty("state").GetString());
            Assert.True(section.GetProperty("truncated").GetBoolean());
            var labels = section.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("label").GetString()!).ToList();
            Assert.Contains(labels, l => l.StartsWith("sample.job · <img src=x onerror=alert(1)>") && l.Length == 64);
            Assert.Contains("sample.job · bad name", labels);
        }

        [Fact]
        public async Task Resource_with_no_contributor_still_items_empty()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);
            // A host with nothing mapped: the contributor has nothing to show, and the response is the empty list, as before the Resource target existed.
            Assert.Equal(0, (await GetAsync(host, $"resources/{seed.Host}/evidence-sections")).GetProperty("items").GetArrayLength());
        }

        [Fact]
        public async Task Unknown_environment_on_non_service_resource_still_200_empty()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);

            var body = await GetAsync(host, $"resources/{seed.Host}/evidence-sections?environmentId={Guid.NewGuid()}");

            Assert.Equal(0, body.GetProperty("items").GetArrayLength());
        }

        [Fact]
        public async Task Other_tenant_resource_404_no_contributor_runs()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);
            Guid foreign;
            await using (var db = host.Platform())
            {
                var other = new PlatformTenant { Key = $"other-{Guid.NewGuid():N}", DisplayName = "Other" };
                var resource = new Resource { TenantId = other.Id, Type = ResourceType.Host, Key = "x", DisplayName = "x", FirstSeen = DateTimeOffset.UtcNow, LastSeen = DateTimeOffset.UtcNow };
                db.AddRange(other, resource);
                await db.SaveChangesAsync(Ct);
                foreign = resource.Id;
            }
            await MapAsync(host, await RefAsync(host, seed), MappingSubject.Resource, foreign);

            using var client = host.Host.As("viewer");
            var response = await client.GetAsync($"/api/v1/tenants/{seed.Tenant}/resources/{foreign}/evidence-sections", Ct);

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.DoesNotContain("orders", await response.Content.ReadAsStringAsync(Ct));
        }

        [Fact]
        public async Task Other_tenant_mappings_not_shown()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);
            var foreign = await RefAsync(host, seed, tenant: Guid.NewGuid());
            await MapAsync(host, foreign, MappingSubject.Service, seed.Orders);

            var body = await GetAsync(host, $"resources/{seed.Orders}/evidence-sections");

            Assert.DoesNotContain(body.GetProperty("items").EnumerateArray(), i => i.GetProperty("key").GetString() == "integrations.service-refs");
        }

        [Fact]
        public async Task Link_to_ref_route_kept_by_sanitizer()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);
            var job = await RefAsync(host, seed);
            await MapAsync(host, job, MappingSubject.Service, seed.Orders);

            var item = Section(await GetAsync(host, $"resources/{seed.Orders}/evidence-sections"), "integrations.service-refs").GetProperty("items")[0];

            Assert.Equal($"integrations/{seed.Instance}/refs/{job.Id}", item.GetProperty("link").GetProperty("route").GetString());
        }

        [Fact]
        public async Task More_than_fifty_mappings_capped_newest_first()
        {
            await using var host = await IntegrationHealthHost.StartAsync(sample: false);
            var seed = await SeedAsync(host);
            for (var i = 0; i < 52; i++)
            {
                await MapAsync(host, await RefAsync(host, seed, name: $"job-{i:00}"), MappingSubject.Service, seed.Orders);
            }

            var section = Section(await GetAsync(host, $"resources/{seed.Orders}/evidence-sections"), "integrations.service-refs");

            Assert.Equal(50, section.GetProperty("items").GetArrayLength());
            Assert.Equal("sample.job · job-51", section.GetProperty("items")[0].GetProperty("label").GetString());
        }
    }
}
