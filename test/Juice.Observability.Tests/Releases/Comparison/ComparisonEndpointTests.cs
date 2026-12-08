using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Juice.Observability.Data;
using Juice.Observability.Tests.Modules;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Tests.Releases.Comparison
{
    /// <summary>Phase 2b B on the local stack (PostgreSQL, and ClickHouse for the reads that succeed): the route's tenancy, bounds and failures. To run when the stack is free.</summary>
    [Trait("Milestone", "P2b-B")]
    [Collection("comparison-route")]
    public sealed class ComparisonEndpointTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static ChangeEvent Deployment(Guid tenant, Guid service, string to, DateTimeOffset at)
            => new() { TenantId = tenant, Kind = ChangeKind.Deployment, Source = "pipeline", Summary = "Deployed", ServiceId = service, Environment = "production", FromVersion = "1.0", ToVersion = to, OccurredAt = at, RecordedAt = at };

        private sealed record Seed(Guid Tenant, string OtherKey, Guid OtherTenant, Guid Mine, Guid MineOtherChange, Guid Theirs);

        private static async Task<Seed> SeedAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            var tenant = (await db.Tenants.SingleAsync(Ct)).Id;
            var other = new PlatformTenant { Key = $"other-{Guid.NewGuid():N}", DisplayName = "Other" };
            db.Tenants.Add(other);
            var now = DateTimeOffset.UtcNow;
            var mine = new Service { TenantId = tenant, Namespace = "", Name = "cmp-orders", FirstSeen = now, LastSeen = now };
            var theirs = new Service { TenantId = other.Id, Namespace = "", Name = "cmp-orders", FirstSeen = now, LastSeen = now };
            // Two changes of one run. The release id is the smaller change id (docs/releases.md), not the earlier change: two v7 ids made in one millisecond sort either way.
            var first = Deployment(tenant, mine.Id, "2.0", now.AddMinutes(-50));
            var second = Deployment(tenant, mine.Id, "2.0", now.AddMinutes(-49));
            var foreign = Deployment(other.Id, theirs.Id, "2.0", now.AddMinutes(-50));
            db.AddRange(mine, theirs, first, second, foreign);
            await db.SaveChangesAsync(Ct);
            var (release, notRelease) = first.Id.CompareTo(second.Id) < 0 ? (first.Id, second.Id) : (second.Id, first.Id);
            return new Seed(tenant, other.Key, other.Id, release, notRelease, foreign.Id);
        }

        private static Task<ModuleTestHost> HostAsync(ScratchDatabase database, bool clickHouse = true)
            => ModuleTestHost.StartAsync(database: database, hostedServices: true,
                settings: clickHouse ? new Dictionary<string, string?> { ["ClickHouse:ConnectionString"] = LocalStack.ClickHouseReader, ["ClickHouse:CaFile"] = LocalStack.CaFile } : null);

        private static async Task<string> BodyWithoutTraceAsync(HttpResponseMessage response)
        {
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject();
            body.Remove("traceId");
            body.Remove("correlationId");
            return body.ToJsonString();
        }

        [Fact]
        public async Task Foreign_tenant_release_404_same_body_as_unknown_and_non_release_change_id_404()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);
            var seed = await SeedAsync(database);
            using var client = host.As("viewer");
            var url = $"/api/v1/tenants/{seed.Tenant}/releases";

            var foreign = await client.GetAsync($"{url}/{seed.Theirs}/comparison", Ct);
            var unknown = await client.GetAsync($"{url}/{Guid.NewGuid()}/comparison", Ct);
            var notFirst = await client.GetAsync($"{url}/{seed.MineOtherChange}/comparison", Ct);

            Assert.Equal([HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.NotFound], [foreign.StatusCode, unknown.StatusCode, notFirst.StatusCode]);
            Assert.Equal(await BodyWithoutTraceAsync(unknown), await BodyWithoutTraceAsync(foreign));
            Assert.Equal(await BodyWithoutTraceAsync(unknown), await BodyWithoutTraceAsync(notFirst));
        }

        [Fact]
        public async Task Ungranted_tenant_path_403_and_the_cache_never_serves_another_tenant()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);
            var seed = await SeedAsync(database);
            using var mine = host.As("viewer");
            using var theirs = host.As("viewer", seed.OtherKey);

            // This tenant's comparison is warm.
            Assert.Equal(HttpStatusCode.OK, (await mine.GetAsync($"/api/v1/tenants/{seed.Tenant}/releases/{seed.Mine}/comparison", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await mine.GetAsync($"/api/v1/tenants/{seed.Tenant}/releases/{seed.Mine}/comparison", Ct)).StatusCode);

            Assert.Equal(HttpStatusCode.Forbidden, (await theirs.GetAsync($"/api/v1/tenants/{seed.Tenant}/releases/{seed.Mine}/comparison", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await theirs.GetAsync($"/api/v1/tenants/{seed.OtherTenant}/releases/{seed.Mine}/comparison", Ct)).StatusCode);
        }

        [Theory]
        [InlineData("")]
        [InlineData("?window=")]
        [InlineData("?window=30M")]
        [InlineData("?window=%2030m")]
        [InlineData("?window=60m")]
        [InlineData("?window=1800s")]
        [InlineData("?window=15m&window=1h")]
        public async Task A_bad_window_is_400_and_a_good_one_is_read(string query)
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);
            var seed = await SeedAsync(database);
            using var client = host.As("viewer");

            using var response = await client.GetAsync($"/api/v1/tenants/{seed.Tenant}/releases/{seed.Mine}/comparison{query}", Ct);

            Assert.Equal(query.Length == 0 ? HttpStatusCode.OK : HttpStatusCode.BadRequest, response.StatusCode);
        }

        [Fact]
        public async Task Viewer_can_read_and_an_upper_case_id_gives_the_same_result()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);
            var seed = await SeedAsync(database);
            using var client = host.As("viewer");
            var url = $"/api/v1/tenants/{seed.Tenant}/releases";

            using var lower = await client.GetAsync($"{url}/{seed.Mine}/comparison?window=15m", Ct);
            using var upper = await client.GetAsync($"{url}/{seed.Mine.ToString().ToUpperInvariant()}/comparison?window=15m", Ct);

            Assert.Equal(HttpStatusCode.OK, lower.StatusCode);
            var body = await lower.Content.ReadAsStringAsync(Ct);
            Assert.Equal(body, await upper.Content.ReadAsStringAsync(Ct));
            using var json = JsonDocument.Parse(body);
            Assert.Equal(("release", seed.Mine.ToString("D"), "15m"), (json.RootElement.GetProperty("release").GetProperty("kind").GetString(),
                json.RootElement.GetProperty("release").GetProperty("id").GetString(), json.RootElement.GetProperty("window").GetString()));
        }

        [Fact]
        public async Task Dependency_ref_of_other_tenant_404()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);
            var seed = await SeedAsync(database);
            Guid dependency;
            await using (var db = database.Context())
            {
                var now = DateTimeOffset.UtcNow;
                var environment = new DeploymentEnvironment { TenantId = seed.OtherTenant, Key = "production", Type = EnvironmentType.Production, FirstSeen = now, LastSeen = now };
                var (source, target) = (new Service { TenantId = seed.OtherTenant, Namespace = "", Name = "a", FirstSeen = now, LastSeen = now }, new Service { TenantId = seed.OtherTenant, Namespace = "", Name = "b", FirstSeen = now, LastSeen = now });
                var edge = new Dependency { TenantId = seed.OtherTenant, EnvironmentId = environment.Id, SourceServiceId = source.Id, TargetServiceId = target.Id, Relation = DependencyRelation.Calls, FirstSeen = now, LastSeen = now };
                db.AddRange(environment, source, target, edge);
                await db.SaveChangesAsync(Ct);
                dependency = edge.Id;
            }
            var now2 = DateTimeOffset.UtcNow;
            var reference = Juice.Observability.Extensibility.EvidenceRef.MetricWindow("comparison.errorRate.all", dependency, now2.AddHours(-1), now2, 1800);
            using var mine = host.As("viewer");
            using var theirs = host.As("viewer", seed.OtherKey);

            Assert.Equal(HttpStatusCode.NotFound, (await mine.GetAsync($"/api/v1/tenants/{seed.Tenant}/evidence/metric-window/{reference.Id}", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await theirs.GetAsync($"/api/v1/tenants/{seed.OtherTenant}/evidence/metric-window/{reference.Id}", Ct)).StatusCode);
        }

        [Fact]
        public async Task Store_down_503_not_cached_next_call_recomputes()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database, clickHouse: false);
            var seed = await SeedAsync(database);
            using var client = host.As("viewer");
            var url = $"/api/v1/tenants/{seed.Tenant}/releases/{seed.Mine}/comparison";

            var first = await client.GetAsync(url, Ct);
            var second = await client.GetAsync(url, Ct);

            Assert.Equal([HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable], [first.StatusCode, second.StatusCode]);
        }
    }
}
