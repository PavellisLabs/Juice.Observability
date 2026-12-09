using System.Net;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Health;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Tests.Rum
{
    /// <summary>
    /// The core's side of RUM-0 A: the <c>RumSeams</c> columns, and the rules that keep a browser application out of backend discovery, health and
    /// OTLP token issue (W-79). All on the local stack.
    /// </summary>
    [Trait("Milestone", "RUM-0")]
    public sealed class RumCoreSeamsTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private const string BeforeRumSeams = "20261208012119_TelemetrySourceTokens";

        [Fact]
        public async Task RumSeams_upgrades_existing_rows()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateEmptyDatabaseAsync();
            await using var db = database.Context();
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(BeforeRumSeams, Ct);
            var (tenant, service, source) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO platform_tenants (id, key, display_name, status, created_at) VALUES ({tenant}, 'upgrade', 'upgrade', 'Active', now());
                INSERT INTO services (id, tenant_id, namespace, name, first_seen, last_seen) VALUES ({service}, {tenant}, 'shop', 'orders', now(), now());
                INSERT INTO telemetry_sources (id, tenant_id, name, created_by, created_at) VALUES ({source}, {tenant}, 'shop', 'admin', now());
                """, Ct);

            await db.Database.MigrateAsync(Ct);
            Assert.Equal(ServiceKind.Backend, (await db.Services.AsNoTracking().SingleAsync(s => s.Id == service, Ct)).Kind);
            Assert.Equal(TelemetrySourceKind.Otlp, (await db.TelemetrySources.AsNoTracking().SingleAsync(s => s.Id == source, Ct)).Kind);

            // Down drops the two columns and nothing else.
            await migrator.MigrateAsync(BeforeRumSeams, Ct);
            Assert.Equal(0, await ScalarAsync(db, "SELECT count(*) FROM information_schema.columns WHERE column_name = 'kind' AND table_name IN ('services', 'telemetry_sources')"));
            Assert.Equal(2, await ScalarAsync(db, $"SELECT (SELECT count(*) FROM services WHERE id = '{service}') + (SELECT count(*) FROM telemetry_sources WHERE id = '{source}')"));
            await db.Database.MigrateAsync(Ct);
        }

        [Fact]
        public async Task Reconciler_never_adopts_browser_service()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var capture = new LogCapture();
            var options = new DbContextOptionsBuilder<PlatformDbContext>();
            PlatformDbContext.Configure(options, database.ConnectionString);
            options.UseLoggerFactory(LoggerFactory.Create(b => b.AddProvider(capture)));
            await using var db = new PlatformDbContext(options.Options);
            var tenant = (await db.Tenants.SingleAsync(Ct)).Id;
            var seen = DateTimeOffset.UtcNow.AddDays(-30);
            var browser = new Service { TenantId = tenant, Namespace = "shop", Name = "web", Kind = ServiceKind.Browser, FirstSeen = seen, LastSeen = seen };
            db.Services.Add(browser);
            await db.SaveChangesAsync(Ct);
            db.ChangeTracker.Clear();

            var now = DateTimeOffset.UtcNow;
            ResourceObservation Seen(string name) => new()
            {
                ServiceNamespace = "shop", ServiceName = name, InstanceId = "i1", Environment = "production", FirstSeen = now.AddYears(-1), LastSeen = now, Records = 1,
            };
            await new Reconciler(db, new Normalizer([]), new DiscoveryOptions { ServiceRetireAfter = TimeSpan.FromDays(1) }, TimeProvider.System).ApplyAsync(tenant,
                [Seen("web"), Seen("api")],
                [new ServiceLinkObservation { SourceNamespace = "shop", SourceName = "api", TargetNamespace = "shop", TargetName = "web", Environment = "production", SourceKind = "Client", FirstSeen = now, LastSeen = now, Spans = 1 }],
                [], Ct);

            db.ChangeTracker.Clear();
            var services = await db.Services.AsNoTracking().Where(s => s.TenantId == tenant).ToListAsync(Ct);
            Assert.Equal(2, services.Count);
            var after = services.Single(s => s.Id == browser.Id);
            // Not matched (first/last seen unchanged), not retired, and nothing hangs off it.
            Assert.Equal((ServiceKind.Browser, seen.UtcTicks / 10, seen.UtcTicks / 10, (DateTimeOffset?)null),
                (after.Kind, after.FirstSeen.UtcTicks / 10, after.LastSeen.UtcTicks / 10, after.RetiredAt));
            Assert.False(await db.Instances.AnyAsync(i => i.ServiceId == browser.Id, Ct));
            Assert.False(await db.ServiceEnvironments.AnyAsync(e => e.ServiceId == browser.Id, Ct));
            Assert.False(await db.Dependencies.AnyAsync(d => d.TargetServiceId == browser.Id || d.SourceServiceId == browser.Id, Ct));
            Assert.Equal(ServiceKind.Backend, services.Single(s => s.Name == "api").Kind);
            Assert.Contains(capture.At(LogLevel.Warning), e => e.Message.Contains("browser application") && e.Message.Contains("shop/web"));
        }

        [Fact]
        public async Task HealthRunner_skips_browser_services()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            Guid backend, browser;
            await using (var db = database.Context())
            {
                var tenant = (await db.Tenants.SingleAsync(Ct)).Id;
                var now = DateTimeOffset.UtcNow;
                var environment = new DeploymentEnvironment { TenantId = tenant, Key = "production", Type = EnvironmentType.Production, FirstSeen = now, LastSeen = now };
                var api = new Service { TenantId = tenant, Namespace = "shop", Name = $"rum-api-{Guid.NewGuid():N}", FirstSeen = now, LastSeen = now };
                var web = new Service { TenantId = tenant, Namespace = "shop", Name = $"rum-web-{Guid.NewGuid():N}", Kind = ServiceKind.Browser, FirstSeen = now, LastSeen = now };
                db.Environments.Add(environment);
                db.Services.AddRange(api, web);
                db.ServiceEnvironments.AddRange(
                    new ServiceEnvironment { TenantId = tenant, ServiceId = api.Id, EnvironmentId = environment.Id, FirstSeen = now, LastSeen = now },
                    new ServiceEnvironment { TenantId = tenant, ServiceId = web.Id, EnvironmentId = environment.Id, FirstSeen = now, LastSeen = now });
                await db.SaveChangesAsync(Ct);
                (backend, browser) = (api.Id, web.Id);
            }

            await using var services = new ServiceCollection().AddDbContext<PlatformDbContext>(o => PlatformDbContext.Configure(o, database.ConnectionString)).BuildServiceProvider();
            await new HealthRunner(services.GetRequiredService<IServiceScopeFactory>(),
                new ClickHouseTelemetrySource(Options.Create(new ClickHouseOptions { ConnectionString = LocalStack.ClickHouseReader, CaFile = LocalStack.CaFile })),
                Options.Create(new HealthPolicy()), Options.Create(new DiscoveryOptions()), Options.Create(new PlatformOptions { TenantKey = LocalStack.TenantKey }),
                TimeProvider.System, NullLogger<HealthRunner>.Instance).RunOnceAsync(Ct);

            await using var check = database.Context();
            Assert.True(await check.HealthSnapshots.AnyAsync(h => h.SubjectType == HealthSubject.Service && h.SubjectId == backend, Ct));
            Assert.False(await check.HealthSnapshots.AnyAsync(h => h.SubjectId == browser, Ct));
            Assert.False(await check.HealthTransitions.AnyAsync(t => t.SubjectId == browser, Ct));
        }

        [Fact]
        public async Task Issue_token_for_browser_or_gateway_source_is_409()
        {
            LocalStack.RequireAvailable();
            var folder = Directory.CreateTempSubdirectory("rum0-").FullName;
            try
            {
                await using var database = await LocalStack.CreateDatabaseAsync();
                await using var factory = new ApiTests.ApiFactory(database, settings: new Dictionary<string, string>
                {
                    ["Otlp:SourceTokens:File"] = Path.Combine(folder, "otlp-tokens"), ["Otlp:SourceTokens:Interval"] = "01:00:00",
                });
                using var client = factory.CreateClient();
                var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
                var ids = new Dictionary<TelemetrySourceKind, Guid>();
                await using (var db = database.Context())
                {
                    foreach (var kind in Enum.GetValues<TelemetrySourceKind>())
                    {
                        var source = new TelemetrySource { TenantId = tenant, Name = $"rum0-{kind}", Kind = kind, CreatedBy = "test", CreatedAt = DateTimeOffset.UtcNow };
                        db.TelemetrySources.Add(source);
                        ids[kind] = source.Id;
                    }
                    await db.SaveChangesAsync(Ct);
                }

                foreach (var kind in new[] { TelemetrySourceKind.Browser, TelemetrySourceKind.RumGateway })
                {
                    using var refused = await admin.PostAsync($"/api/v1/tenants/{tenant}/telemetry/sources/{ids[kind]}/tokens", new { });
                    Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
                }
                await using (var db = database.Context())
                {
                    Assert.False(await db.SourceTokens.AnyAsync(Ct));
                }
                using var issued = await admin.PostAsync($"/api/v1/tenants/{tenant}/telemetry/sources/{ids[TelemetrySourceKind.Otlp]}/tokens", new { });
                Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
            }
        }

        private static async Task<long> ScalarAsync(PlatformDbContext db, string sql)
        {
            var connection = db.Database.GetDbConnection();
            if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync(Ct);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(await command.ExecuteScalarAsync(Ct));
        }
    }
}
