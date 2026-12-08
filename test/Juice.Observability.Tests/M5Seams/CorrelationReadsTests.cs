using Juice.Observability.Api;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Modules;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Observability.Tests.M5Seams
{
    /// <summary>What a module that took correlation over reads beyond <see cref="ICoreDirectory"/> (W-29): every read is the platform tenant's; another tenant's ids answer as unknown ones.</summary>
    [Trait("Milestone", "C2-M5")]
    public sealed class CorrelationReadsTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        [Fact]
        public async Task Placements_changes_names_and_host_health_only_platform_tenant()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await ModuleTestHost.StartAsync(b => { b.AddObservabilityModule<CapacityStub>(); }, database, hostedServices: false,
                new Dictionary<string, string?> { ["ClickHouse:ConnectionString"] = LocalStack.ClickHouseReader, ["ClickHouse:CaFile"] = LocalStack.CaFile });

            var now = DateTimeOffset.UtcNow;
            Guid orders, ordersOther, hostMine, hostTheirs, db1, envMine, envTheirs, change;
            await using (var db = database.Context())
            {
                var tenant = (await db.Tenants.SingleAsync(t => t.Key == LocalStack.TenantKey, Ct)).Id;
                var other = new PlatformTenant { Key = "second-tenant", DisplayName = "Second" };
                db.Add(other);
                DeploymentEnvironment Env(Guid owner) => new() { TenantId = owner, Key = "production", Type = EnvironmentType.Production, FirstSeen = now, LastSeen = now };
                var (eMine, eTheirs) = (Env(tenant), Env(other.Id));
                Service Svc(Guid owner) => new() { TenantId = owner, Namespace = "shop", Name = "orders", FirstSeen = now, LastSeen = now };
                var (sMine, sTheirs) = (Svc(tenant), Svc(other.Id));
                Resource Host(Guid owner, string key) => new() { TenantId = owner, Type = ResourceType.Host, Key = key, DisplayName = key.ToUpperInvariant(), FirstSeen = now, LastSeen = now };
                var (hMine, hTheirs) = (Host(tenant, "web-1"), Host(other.Id, "web-9"));
                var db2 = Host(tenant, "db-1");
                db.AddRange(eMine, eTheirs, sMine, sTheirs, hMine, hTheirs, db2);
                ServiceInstance Instance(Guid owner, Service s, DeploymentEnvironment e, Resource h, string key, InstanceState state = InstanceState.Active)
                    => new() { TenantId = owner, ServiceId = s.Id, EnvironmentId = e.Id, InstanceKey = key, HostResourceId = h?.Id, State = state, FirstSeen = now, LastSeen = now };
                db.AddRange(Instance(tenant, sMine, eMine, hMine, "a"), Instance(tenant, sMine, eMine, hMine, "a2"), Instance(tenant, sMine, eMine, db2, "retired", InstanceState.Inactive),
                    Instance(tenant, sMine, eMine, null!, "nohost"), Instance(other.Id, sTheirs, eTheirs, hTheirs, "t"));
                db.HealthSnapshots.AddRange(
                    new HealthSnapshot { TenantId = tenant, SubjectType = HealthSubject.Host, SubjectId = hMine.Id, State = HealthState.Degraded, PolicyVersion = "p", EvaluatedAt = now, Since = now },
                    new HealthSnapshot { TenantId = other.Id, SubjectType = HealthSubject.Host, SubjectId = hTheirs.Id, State = HealthState.Critical, PolicyVersion = "p", EvaluatedAt = now, Since = now });
                ChangeEvent Change(Guid owner, Service s, string summary, DateTimeOffset at) => new() { TenantId = owner, Kind = ChangeKind.Deployment, Source = "pipeline", Summary = summary, ServiceId = s.Id, Environment = "production", OccurredAt = at, RecordedAt = at };
                var mine = Change(tenant, sMine, "deploy 1.2", now.AddMinutes(-5));
                db.AddRange(mine, Change(tenant, sMine, "older", now.AddMinutes(-20)), Change(tenant, sMine, "outside window", now.AddDays(-2)), Change(other.Id, sTheirs, "theirs", now.AddMinutes(-5)),
                    new ChangeEvent { TenantId = tenant, Kind = ChangeKind.Configuration, Source = "platform", Summary = "host config", ResourceId = hMine.Id, OccurredAt = now.AddMinutes(-3), RecordedAt = now });
                await db.SaveChangesAsync(Ct);
                (orders, ordersOther, hostMine, hostTheirs, db1, envMine, envTheirs, change) = (sMine.Id, sTheirs.Id, hMine.Id, hTheirs.Id, db2.Id, eMine.Id, eTheirs.Id, mine.Id);
            }

            await using var scope = host.App.Services.CreateAsyncScope();
            var reads = scope.ServiceProvider.GetRequiredService<ICoreCorrelationReads>();

            // Placements: active instances with a host, distinct, for the pairs asked; the retired one, the hostless one and another tenant's are not there.
            var placement = Assert.Single(await reads.PlacementsAsync([new(orders, envMine), new(ordersOther, envTheirs)], Ct));
            Assert.Equal(new CorePlacement(orders, envMine, hostMine), placement);
            Assert.Empty(await reads.PlacementsAsync([new(orders, Guid.NewGuid())], Ct));
            Assert.Empty(await reads.PlacementsAsync([], Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => reads.PlacementsAsync([.. Enumerable.Range(0, 501).Select(_ => new CoreServiceEnvironment(Guid.NewGuid(), Guid.NewGuid()))], Ct));

            // Changes: the platform's on the service or the resource inside the window, newest first; another tenant's service answers as unknown.
            var (from, to) = (now.AddHours(-1), now);
            var changes = await reads.RecentChangesAsync([orders, ordersOther], [hostMine, hostTheirs], from, to, 10, Ct);
            Assert.Equal(["host config", "deploy 1.2", "older"], changes.Select(c => c.Summary));
            Assert.Equal(new CoreChange(change, "Deployment", "deploy 1.2", changes[1].At, "pipeline", orders, null, "production"), changes[1]);
            Assert.Equal(("Configuration", "platform", hostMine), (changes[0].Kind, changes[0].Source, changes[0].ResourceId));
            Assert.Equal(2, (await reads.RecentChangesAsync([orders], [hostMine], from, to, 2, Ct)).Count);
            Assert.Empty(await reads.RecentChangesAsync([ordersOther], [hostTheirs], from, to, 10, Ct));
            // A window given in another offset is the same instants.
            var offset = TimeSpan.FromHours(7);
            Assert.Equal(changes.Select(c => c.Id), (await reads.RecentChangesAsync([orders], [hostMine], from.ToOffset(offset), to.ToOffset(offset), 10, Ct)).Select(c => c.Id));
            Assert.Empty(await reads.RecentChangesAsync([], [], from, to, 10, Ct));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reads.RecentChangesAsync([orders], [], from, to, 0, Ct));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => reads.RecentChangesAsync([orders], [], from, to, 501, Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => reads.RecentChangesAsync([orders], [], to.AddDays(-32), to, 10, Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => reads.RecentChangesAsync([orders], [], to, from, 10, Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => reads.RecentChangesAsync([.. Enumerable.Range(0, 501).Select(_ => Guid.NewGuid())], [], from, to, 10, Ct));

            // Names: the platform's only.
            Assert.Equal(new Dictionary<Guid, string> { [orders] = "orders" }, await reads.ServiceNamesAsync([orders, ordersOther, Guid.NewGuid()], Ct));
            Assert.Equal(new Dictionary<Guid, string> { [hostMine] = "WEB-1", [db1] = "DB-1" }, await reads.ResourceNamesAsync([hostMine, hostTheirs, db1], Ct));
            Assert.Empty(await reads.ServiceNamesAsync([], Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => reads.ResourceNamesAsync([.. Enumerable.Range(0, 501).Select(_ => Guid.NewGuid())], Ct));

            // Host health: a snapshot of the platform's host only; a host with none, another tenant's and an unknown id have none.
            var hostHealth = Assert.Single(await reads.ResourceHealthAsync([hostMine, hostTheirs, db1, Guid.NewGuid()], Ct));
            Assert.Equal(new CoreResourceHealth(hostMine, "Degraded") { EvaluatedAt = hostHealth.EvaluatedAt }, hostHealth);
            Assert.NotNull(hostHealth.EvaluatedAt);
            Assert.Empty(await reads.ResourceHealthAsync([hostTheirs], Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => reads.ResourceHealthAsync([.. Enumerable.Range(0, 501).Select(_ => Guid.NewGuid())], Ct));
        }
    }
}
