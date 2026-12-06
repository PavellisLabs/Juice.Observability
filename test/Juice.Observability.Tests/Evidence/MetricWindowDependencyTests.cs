using Juice.Observability.Api.Evidence;
using Juice.Observability.Api.Releases;
using Juice.Observability.Api.Retention;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Tests.EvidenceContributors
{
    /// <summary>Phase 2b B (W-57 amended): a metric-window may name a dependency, resolved within the tenant. On the local stack (PostgreSQL).</summary>
    [Trait("Milestone", "P2b-B")]
    public sealed class MetricWindowDependencyTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed class NoRetention : IMetricRetention
        {
            public Task<int?> GaugeDaysAsync(CancellationToken ct) => Task.FromResult<int?>(null);
        }

        [Fact]
        public async Task A_dependency_subject_is_found_in_its_tenant_and_unknown_in_another()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            Guid tenant, other, dependency;
            await using (var db = database.Context())
            {
                var now = DateTimeOffset.UtcNow;
                tenant = db.Tenants.Single().Id;
                var otherTenant = new PlatformTenant { Key = $"other-{Guid.NewGuid():N}", DisplayName = "Other" };
                db.Tenants.Add(otherTenant);
                other = otherTenant.Id;
                var environment = new DeploymentEnvironment { TenantId = tenant, Key = "production", Type = EnvironmentType.Production, FirstSeen = now, LastSeen = now };
                var (source, target) = (new Service { TenantId = tenant, Namespace = "", Name = "orders", FirstSeen = now, LastSeen = now }, new Service { TenantId = tenant, Namespace = "", Name = "payments", FirstSeen = now, LastSeen = now });
                var edge = new Dependency { TenantId = tenant, EnvironmentId = environment.Id, SourceServiceId = source.Id, TargetServiceId = target.Id, Relation = DependencyRelation.Calls, FirstSeen = now, LastSeen = now };
                db.AddRange(environment, source, target, edge);
                await db.SaveChangesAsync(Ct);
                dependency = edge.Id;
            }
            var now2 = DateTimeOffset.UtcNow;
            var reference = EvidenceRef.MetricWindow("comparison.errorRate.all", dependency, now2.AddHours(-1), now2, 1800);
            await using var read = database.Context();
            var resolver = new EvidenceResolver(read, new ReleaseReader(read, TimeProvider.System), new NoRetention(), Options.Create(new RetentionOptions()), TimeProvider.System);

            Assert.Equal(EvidenceResolution.Found, (await resolver.ResolveAsync(tenant, [reference], Ct))[reference].State);
            Assert.Equal(EvidenceResolution.NotFound, (await resolver.ResolveAsync(other, [reference], Ct))[reference].State);
        }
    }
}
