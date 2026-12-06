using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Juice.Observability.Api.Releases;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Tests.Modules;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Tests.Releases
{
    /// <summary>Phase 3a A on the local stack (PostgreSQL): the release read against real rows, and its two endpoints. To run when the stack is free.</summary>
    [Trait("Milestone", "P3a-A")]
    public sealed class ReleaseLiveTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static ReleaseReader Reader(PlatformDbContext db) => new(db, TimeProvider.System);

        private static async Task<Guid> TenantAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            return (await db.Tenants.SingleAsync(Ct)).Id;
        }

        private static ChangeEvent Deployment(Guid tenant, Guid service, string? environment, string? from, string? to, DateTimeOffset at)
            => new() { TenantId = tenant, Kind = ChangeKind.Deployment, Source = "pipeline", Summary = "Deployed", ServiceId = service, Environment = environment, FromVersion = from, ToVersion = to, OccurredAt = at, RecordedAt = at };

        private static async Task<Service> ServiceAsync(PlatformDbContext db, Guid tenant, string name)
        {
            var service = new Service { TenantId = tenant, Namespace = "shop", Name = name, FirstSeen = DateTimeOffset.UtcNow, LastSeen = DateTimeOffset.UtcNow };
            db.Services.Add(service);
            await db.SaveChangesAsync(Ct);
            return service;
        }

        [Fact]
        public async Task Mixed_version_rollout_makes_one_release_not_flip_flops()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = await TenantAsync(database);
            var start = DateTimeOffset.UtcNow.AddMinutes(-20);
            async Task ApplyAsync(string instance, string version, int minute)
            {
                await using var db = database.Context();
                var at = start.AddMinutes(minute);
                await new Reconciler(db, new Normalizer([]), new DiscoveryOptions(), TimeProvider.System).ApplyAsync(tenant,
                    [new ResourceObservation { ServiceName = "orders", InstanceId = instance, Environment = "production", ServiceVersion = version, FirstSeen = at, LastSeen = at, Records = 1 }],
                    [], [], Ct);
            }
            await ApplyAsync("a", "1.0", 0);
            await ApplyAsync("b", "1.0", 0);
            await ApplyAsync("a", "1.1", 5);
            // The two now report alternately: only the one that changed version announced it.
            await ApplyAsync("b", "1.0", 6);
            await ApplyAsync("a", "1.1", 7);
            await ApplyAsync("b", "1.0", 8);
            await ApplyAsync("a", "1.1", 9);

            await using var read = database.Context();
            var releases = await Reader(read).ListAsync(tenant, null, null, start, DateTimeOffset.UtcNow, Ct);

            var release = Assert.Single(releases);
            Assert.Equal(("1.0", "1.1", "production", 1, 2), (release.FromVersion, release.ToVersion, release.Environment, release.InstancesOnNew, release.InstancesTotal));
        }

        [Fact]
        public async Task A_historical_release_is_judged_by_its_next_run_and_the_read_is_capped_oldest_first()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = await TenantAsync(database);
            await using var seed = database.Context();
            var service = await ServiceAsync(seed, tenant, "orders");
            var now = DateTimeOffset.UtcNow;
            var production = new DeploymentEnvironment { TenantId = tenant, Key = "production", Type = EnvironmentType.Production, FirstSeen = now, LastSeen = now };
            seed.Environments.Add(production);
            seed.Instances.Add(new ServiceInstance { TenantId = tenant, ServiceId = service.Id, EnvironmentId = production.Id, InstanceKey = "i-0", ServiceVersion = "1.0", FirstSeen = now.AddDays(-100), LastSeen = now });
            var (first, last) = (now.AddDays(-100), now.AddDays(-10));
            // 1.0 -> 2.0 long ago, then a rollback to 1.0 far past the window. The old run is judged by that next run, not by today's instances.
            seed.ChangeEvents.AddRange(Deployment(tenant, service.Id, "production", "1.0", "2.0", first), Deployment(tenant, service.Id, "production", "2.0", "1.0", last));
            await seed.SaveChangesAsync(Ct);

            await using var db = database.Context();
            var reader = Reader(db);
            var window = Assert.Single(await reader.ListAsync(tenant, null, null, first.AddHours(-1), first.AddHours(1), Ct));
            Assert.Equal("rolled-back", window.State);
            Assert.False(reader.Truncated);
            Assert.Equal(window, await reader.GetAsync(tenant, window.Id, Ct));

            // Oldest first: a cap of one keeps the old run and says the rest was left out.
            var capped = new ReleaseReader(db, TimeProvider.System, maxChanges: 1);
            Assert.Equal("2.0", Assert.Single(await capped.ListAsync(tenant, null, null, first.AddHours(-1), now, Ct)).ToVersion);
            Assert.True(capped.Truncated);
        }

        [Fact]
        public async Task Upgrade_from_2_0_rows_without_env_ignored()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = await TenantAsync(database);
            await using var db = database.Context();
            var service = await ServiceAsync(db, tenant, "orders");
            var now = DateTimeOffset.UtcNow;
            db.ChangeEvents.AddRange(
                Deployment(tenant, service.Id, null, "1.0", "2.0", now.AddMinutes(-5)),
                Deployment(tenant, service.Id, "production", "1.0", null, now.AddMinutes(-4)),
                Deployment(tenant, service.Id, "production", "1.0", "2.0", now.AddMinutes(-3)),
                new ChangeEvent { TenantId = tenant, Kind = ChangeKind.Configuration, Source = "pipeline", Summary = "Config", ServiceId = service.Id, Environment = "production", ToVersion = "9", OccurredAt = now.AddMinutes(-2), RecordedAt = now });
            await db.SaveChangesAsync(Ct);

            var releases = await Reader(db).ListAsync(tenant, null, null, now.AddHours(-1), now, Ct);

            Assert.Equal("2.0", Assert.Single(releases).ToVersion);
        }

        [Fact]
        public async Task List_20_rolling_releases_x_50_instances_under_500ms()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = await TenantAsync(database);
            await using var seed = database.Context();
            var now = DateTimeOffset.UtcNow;
            var production = new DeploymentEnvironment { TenantId = tenant, Key = "production", Type = EnvironmentType.Production, FirstSeen = now, LastSeen = now };
            seed.Environments.Add(production);
            for (var s = 0; s < 20; s++)
            {
                var service = new Service { TenantId = tenant, Namespace = "shop", Name = $"svc-{s}", FirstSeen = now, LastSeen = now };
                seed.Services.Add(service);
                seed.ChangeEvents.Add(Deployment(tenant, service.Id, "production", "1.0", "2.0", now.AddMinutes(-10)));
                seed.Instances.AddRange(Enumerable.Range(0, 50).Select(i => new ServiceInstance
                {
                    TenantId = tenant, ServiceId = service.Id, EnvironmentId = production.Id, InstanceKey = $"i-{i}", ServiceVersion = i < 25 ? "2.0" : "1.0", FirstSeen = now.AddMinutes(-9), LastSeen = now,
                }));
            }
            await seed.SaveChangesAsync(Ct);

            await using var db = database.Context();
            await Reader(db).ListAsync(tenant, null, null, now.AddHours(-1), now, Ct);
            var watch = Stopwatch.StartNew();
            var releases = await Reader(db).ListAsync(tenant, null, null, now.AddHours(-1), now, Ct);
            watch.Stop();

            Assert.All(releases, r => Assert.Equal(("rolling", 25, 50), (r.State, r.InstancesOnNew, r.InstancesTotal)));
            Assert.Equal(20, releases.Count);
            Assert.InRange(watch.ElapsedMilliseconds, 0, 500);
        }

        [Fact]
        public async Task Releases_isolation_and_bounds_over_http()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await ModuleTestHost.StartAsync(database: database, hostedServices: true);
            var tenant = host.TenantId;
            Guid mine, theirs, foreignService;
            await using (var db = database.Context())
            {
                var other = new PlatformTenant { Key = $"other-{Guid.NewGuid():N}", DisplayName = "Other" };
                db.Tenants.Add(other);
                var service = await ServiceAsync(db, tenant, "orders");
                var foreign = await ServiceAsync(db, other.Id, "orders");
                var now = DateTimeOffset.UtcNow;
                var own = Deployment(tenant, service.Id, "production", "1.0", "2.0", now.AddMinutes(-5));
                var their = Deployment(other.Id, foreign.Id, "production", "1.0", "2.0", now.AddMinutes(-5));
                db.ChangeEvents.AddRange(own, their);
                await db.SaveChangesAsync(Ct);
                (mine, theirs, foreignService) = (own.Id, their.Id, foreign.Id);
            }
            using var client = host.As("viewer");
            var url = $"/api/v1/tenants/{tenant}/releases";

            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{url}/{mine}", Ct)).StatusCode);
            var foreignRelease = await client.GetAsync($"{url}/{theirs}", Ct);
            var unknownRelease = await client.GetAsync($"{url}/{Guid.NewGuid()}", Ct);
            Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.NotFound), (foreignRelease.StatusCode, unknownRelease.StatusCode));

            var listed = await client.GetAsync($"{url}?serviceId={foreignService}", Ct);
            using var body = JsonDocument.Parse(await listed.Content.ReadAsStringAsync(Ct));
            Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
            Assert.Empty(body.RootElement.GetProperty("items").EnumerateArray());

            var from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(-31).ToString("O"));
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"{url}?from={from}", Ct)).StatusCode);
        }
    }
}
