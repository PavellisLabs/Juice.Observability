using System.Net;
using Juice.Observability.Api.Rum;
using Juice.Observability.Api.Rum.Registrations;
using Juice.Observability.Data;
using Juice.Observability.Rum.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Observability.Tests.Rum.Registrations
{
    /// <summary>
    /// Browser registrations and app keys (RUM-1c, W-79): admin only, the deployment's tenant only, one transaction with the snapshot written before the
    /// commit under one lock, at most two active keys, and only enabled registrations with an active key reach the Gateway.
    /// </summary>
    [Trait("Milestone", "RUM-1")]
    public sealed class RumRegistrationTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static string Keys(Guid tenant, Guid source) => $"{RumApi.Registrations(tenant)}/{source}/keys";

        [Fact]
        public void Origins_are_canonical_deduplicated_and_bounded()
        {
            var errors = new List<string>();
            Assert.Equal(["https://shop.example", "http://shop.example", "https://shop.example:8443"],
                RumRegistrationEndpoints.Origins(["HTTPS://Shop.Example:443/", "https://shop.example", "http://shop.example:80", "https://SHOP.example:8443"], "allowedOrigins", 1, errors));
            Assert.Empty(errors);

            foreach (var bad in new[] { "*", "https://*.shop.example", "https://shop.example/path", "null", "https://" + new string('a', 293) + ".example" })
            {
                errors.Clear();
                RumRegistrationEndpoints.Origins([bad], "allowedOrigins", 1, errors);
                Assert.Single(errors);
            }
            errors.Clear();
            RumRegistrationEndpoints.Origins([], "allowedOrigins", 1, errors);
            Assert.Single(errors);
            errors.Clear();
            RumRegistrationEndpoints.Origins(Enumerable.Range(1, 21).Select(i => $"https://s{i}.example").ToList(), "allowedOrigins", 1, errors);
            Assert.Single(errors);
            errors.Clear();
            Assert.Empty(RumRegistrationEndpoints.Origins(null, "propagationOrigins", 0, errors));
            Assert.Empty(errors);
        }

        [Fact]
        public async Task Create_makes_browser_service_source_registration_and_key_atomically()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);

            var created = await RumApi.CreateAsync(admin, tenant, RumApi.Request(profile: "public"));
            var source = created.GetProperty("sourceId").GetGuid();
            var key = created.GetProperty("keys")[0].GetProperty("key").GetString()!;
            Assert.Matches(RumAppKey.Format(), key);
            // O-1 defaults of a public site.
            Assert.Equal((0.1, 7, 500, 120, 1), (created.GetProperty("sampleRate").GetDouble(), created.GetProperty("retentionDays").GetInt32(),
                created.GetProperty("ratePerKeyPerSecond").GetInt32(), created.GetProperty("ratePerClientPerMinute").GetInt32(), created.GetProperty("version").GetInt32()));

            await using (var db = database.Context())
            {
                var service = await db.Services.SingleAsync(s => s.Name == "web", Ct);
                Assert.Equal((ServiceKind.Browser, "shop"), (service.Kind, service.Namespace));
                var row = await db.TelemetrySources.SingleAsync(s => s.Id == source, Ct);
                Assert.Equal((TelemetrySourceKind.Browser, "browser:shop/web/production"), (row.Kind, row.Name));
                var audit = await db.AuditRecords.Where(a => a.Outcome == AuditOutcome.Succeeded).OrderBy(a => a.Operation).ToListAsync(Ct);
                Assert.Equal(["rum-app-key.issue", "rum-registration.create"], audit.Select(a => a.Operation));
                Assert.Equal(key[^4..], audit[0].Metadata["last4"]);
                Assert.DoesNotContain(audit, a => a.Metadata.Values.Any(v => v.Contains(key, StringComparison.Ordinal)));
            }
            var snapshot = folder.ReadSnapshot();
            Assert.Equal(1, snapshot.Version);
            var entry = Assert.Single(snapshot.Registrations);
            Assert.Equal((source, "shop", "web", "production", "public"), (entry.SourceId, entry.ServiceNamespace, entry.ServiceName, entry.Environment, entry.Profile));
            Assert.Equal([key], entry.AppKeys);
            Assert.Equal(["https://shop.example"], entry.AllowedOrigins);

            // A failure mid-way (the snapshot can't be written) leaves no service, source, registration or key behind.
            Directory.CreateDirectory(folder.Snapshot + ".tmp");
            using (var failed = await admin.PostAsync(RumApi.Registrations(tenant), RumApi.Request(name: "web2")))
            {
                Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            }
            await using var check = database.Context();
            Assert.False(await check.Services.AnyAsync(s => s.Name == "web2", Ct));
            Assert.False(await check.TelemetrySources.AnyAsync(s => s.Name.Contains("web2"), Ct));
            using var scope = factory.Services.CreateScope();
            var rum = scope.ServiceProvider.GetRequiredService<RumDbContext>();
            Assert.Equal(1, await rum.Registrations.CountAsync(Ct));
            Assert.Equal(1, await rum.AppKeys.CountAsync(Ct));
        }

        [Fact]
        public async Task Same_name_as_backend_service_409()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            await using (var db = database.Context())
            {
                db.Services.Add(new Service { TenantId = tenant, Namespace = "shop", Name = "orders", FirstSeen = DateTimeOffset.UtcNow, LastSeen = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync(Ct);
            }
            using var refused = await admin.PostAsync(RumApi.Registrations(tenant), RumApi.Request(name: "orders"));
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            await using var check = database.Context();
            Assert.Equal(1, await check.Services.CountAsync(s => s.Name == "orders", Ct));
            Assert.False(await check.TelemetrySources.AnyAsync(Ct));
        }

        [Fact]
        public async Task Other_tenant_409_and_absent_from_snapshot()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            // The deployment moves to another tenant at start; alice's tenant is then a second one she administers.
            var settings = folder.Settings();
            settings["Platform:TenantKey"] = Guid.CreateVersion7().ToString();
            settings["Platform:PreviousTenantKey"] = LocalStack.TenantKey;
            await using var factory = new ApiTests.ApiFactory(database, settings: settings);
            using var client = factory.CreateClient();
            Guid second;
            await using (var db = database.Context())
            {
                var tenant = new PlatformTenant { Key = LocalStack.TenantKey, DisplayName = "second" };
                db.Tenants.Add(tenant);
                await db.SaveChangesAsync(Ct);
                second = tenant.Id;
            }
            var (_, _, admin, tenantId) = await Caller.AllAsync(client, database);
            Assert.Equal(second, tenantId);

            using var list = await admin.GetAsync(RumApi.Registrations(tenantId));
            using var create = await admin.PostAsync(RumApi.Registrations(tenantId), RumApi.Request());
            Assert.Equal([HttpStatusCode.Conflict, HttpStatusCode.Conflict], [list.StatusCode, create.StatusCode]);

            // A row of the other tenant, however it got there, never reaches the Gateway.
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
                var service = new Service { TenantId = second, Namespace = "shop", Name = "web", Kind = ServiceKind.Browser, FirstSeen = DateTimeOffset.UtcNow, LastSeen = DateTimeOffset.UtcNow };
                var source = new TelemetrySource { TenantId = second, Name = "browser:shop/web/production", Kind = TelemetrySourceKind.Browser, CreatedBy = "seed", CreatedAt = DateTimeOffset.UtcNow };
                db.AddRange(service, source);
                await db.SaveChangesAsync(Ct);
                var rum = scope.ServiceProvider.GetRequiredService<RumDbContext>();
                rum.Registrations.Add(new RumRegistration
                {
                    SourceId = source.Id, TenantId = second, ServiceId = service.Id, Environment = "production", Profile = "internal", AllowedOrigins = ["https://shop.example"],
                    SampleRate = 1, RetentionDays = 30, RatePerKeyPerSecond = 100, RatePerClientPerMinute = 600, CreatedBy = "seed", Version = 1,
                });
                rum.AppKeys.Add(new RumAppKeyRow { TenantId = second, SourceId = source.Id, Key = "jrk_" + Guid.NewGuid().ToString("N"), CreatedBy = "seed" });
                await rum.SaveChangesAsync(Ct);
            }
            await RumApi.PassAsync(factory.Services);
            Assert.Empty(folder.ReadSnapshot().Registrations);
        }

        [Fact]
        public async Task Non_admin_403()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (viewer, @operator, admin, tenant) = await Caller.AllAsync(client, database);
            var created = await RumApi.CreateAsync(admin, tenant);
            var source = created.GetProperty("sourceId").GetGuid();
            var key = created.GetProperty("keys")[0].GetProperty("id").GetGuid();

            foreach (var caller in new[] { viewer, @operator })
            {
                using var list = await caller.GetAsync(RumApi.Registrations(tenant));
                using var create = await caller.PostAsync(RumApi.Registrations(tenant), RumApi.Request(name: "other"));
                using var update = await caller.PutAsync($"{RumApi.Registrations(tenant)}/{source}", RumApi.Update(), ifMatch: "1");
                using var issue = await caller.PostAsync(Keys(tenant, source), new { });
                using var revoke = await caller.SendAsync(HttpMethod.Delete, $"{Keys(tenant, source)}/{key}");
                Assert.All([list, create, update, issue, revoke], r => Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode));
            }
            await using var db = database.Context();
            Assert.Equal(1, await db.TelemetrySources.CountAsync(Ct));
            Assert.Equal(8, await db.AuditRecords.CountAsync(a => a.Outcome == AuditOutcome.Denied && a.Operation.StartsWith("rum-"), Ct));
            Assert.Equal([created.GetProperty("keys")[0].GetProperty("key").GetString()!], folder.ReadSnapshot().Registrations.Single().AppKeys);
        }

        [Fact]
        public async Task Concurrent_key_issue_never_three_active()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            var source = (await RumApi.CreateAsync(admin, tenant)).GetProperty("sourceId").GetGuid();

            var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => admin.PostAsync(Keys(tenant, source), new { })));
            Assert.Equal(1, answers.Count(a => a.StatusCode == HttpStatusCode.Created));
            Assert.Equal(5, answers.Count(a => a.StatusCode == HttpStatusCode.Conflict));
            foreach (var answer in answers) answer.Dispose();
            using var scope = factory.Services.CreateScope();
            Assert.Equal(2, await scope.ServiceProvider.GetRequiredService<RumDbContext>().AppKeys.CountAsync(k => k.RevokedAt == null, Ct));
            Assert.Equal(2, folder.ReadSnapshot().Registrations.Single().AppKeys.Count);
        }

        [Fact]
        public async Task Concurrent_creates_same_service_env_one_wins()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);

            var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => admin.PostAsync(RumApi.Registrations(tenant), RumApi.Request())));
            Assert.Equal(1, answers.Count(a => a.StatusCode == HttpStatusCode.Created));
            Assert.Equal(4, answers.Count(a => a.StatusCode == HttpStatusCode.Conflict));
            foreach (var answer in answers) answer.Dispose();
            await using var db = database.Context();
            Assert.Equal(1, await db.Services.CountAsync(s => s.Name == "web", Ct));
            Assert.Equal(1, await db.TelemetrySources.CountAsync(Ct));

            // Another environment of the same application shares its browser service.
            var staging = await RumApi.CreateAsync(admin, tenant, RumApi.Request(environment: "staging"));
            Assert.Equal(1, await db.Services.CountAsync(s => s.Name == "web", Ct));
            Assert.Equal(2, folder.ReadSnapshot().Registrations.Count);
            Assert.Equal("staging", staging.GetProperty("environment").GetString());
        }

        [Fact]
        public async Task Put_without_if_match_428_stale_412()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            var source = (await RumApi.CreateAsync(admin, tenant)).GetProperty("sourceId").GetGuid();
            var path = $"{RumApi.Registrations(tenant)}/{source}";

            using (var missing = await admin.PutAsync(path, RumApi.Update()))
            {
                Assert.Equal(HttpStatusCode.PreconditionRequired, missing.StatusCode);
            }
            using (var updated = await admin.PutAsync(path, RumApi.Update(sampleRate: 0), ifMatch: "1"))
            {
                var body = await Caller.JsonAsync(updated);
                Assert.Equal((2, 0.0, 14), (body.GetProperty("version").GetInt32(), body.GetProperty("sampleRate").GetDouble(), body.GetProperty("retentionDays").GetInt32()));
                Assert.Equal(["page"], body.GetProperty("queryAllowlist").EnumerateArray().Select(q => q.GetString()));
            }
            using (var stale = await admin.PutAsync(path, RumApi.Update(), ifMatch: "1"))
            {
                Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
            }
            using (var invalid = await admin.PutAsync(path, RumApi.Update(sampleRate: 2), ifMatch: "2"))
            {
                Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            }
            Assert.Equal(0, folder.ReadSnapshot().Registrations.Single().SampleRate);
            await using var db = database.Context();
            var audit = await db.AuditRecords.SingleAsync(a => a.Operation == "rum-registration.update" && a.Outcome == AuditOutcome.Succeeded, Ct);
            Assert.Equal(("2", "https://shop.example", "false"), (audit.Metadata["version"], audit.Metadata["allowedOrigins"], audit.Metadata["disabled"]));
        }

        [Fact]
        public async Task Revoke_twice_204_and_snapshot_drops_key()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            var created = await RumApi.CreateAsync(admin, tenant);
            var source = created.GetProperty("sourceId").GetGuid();
            var first = created.GetProperty("keys")[0].GetProperty("id").GetGuid();
            using var issued = await admin.PostAsync(Keys(tenant, source), new { });
            var second = await Caller.JsonAsync(issued);
            Assert.Equal(HttpStatusCode.Created, issued.StatusCode);

            for (var i = 0; i < 2; i++)
            {
                using var revoked = await admin.SendAsync(HttpMethod.Delete, $"{Keys(tenant, source)}/{first}");
                Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
            }
            using (var unknown = await admin.SendAsync(HttpMethod.Delete, $"{Keys(tenant, source)}/{Guid.CreateVersion7()}"))
            {
                Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            }
            Assert.Equal([second.GetProperty("key").GetString()!],folder.ReadSnapshot().Registrations.Single().AppKeys);
            await using var db = database.Context();
            var audit = await db.AuditRecords.Where(a => a.Operation == "rum-app-key.revoke").ToListAsync(Ct);
            Assert.Equal(first.ToString(), Assert.Single(audit).TargetId);

            var listed = (await Caller.JsonAsync(await admin.GetAsync(RumApi.Registrations(tenant))))[0].GetProperty("keys").EnumerateArray().ToList();
            Assert.Equal(2, listed.Count);
            Assert.Single(listed, k => k.GetProperty("revokedAt").ValueKind != System.Text.Json.JsonValueKind.Null);
        }

        [Fact]
        public async Task Disabled_registration_absent_from_snapshot()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            var web = await RumApi.CreateAsync(admin, tenant);
            var shop = await RumApi.CreateAsync(admin, tenant, RumApi.Request(name: "shop-web"));
            var path = $"{RumApi.Registrations(tenant)}/{web.GetProperty("sourceId").GetGuid()}";

            using (var disabled = await admin.PutAsync(path, RumApi.Update(disabled: true), ifMatch: "1"))
            {
                Assert.True((await Caller.JsonAsync(disabled)).GetProperty("disabled").GetBoolean());
            }
            Assert.Equal([shop.GetProperty("sourceId").GetGuid()], folder.ReadSnapshot().Registrations.Select(r => r.SourceId));

            // No active key: absent too.
            using (var revoked = await admin.SendAsync(HttpMethod.Delete, $"{Keys(tenant, shop.GetProperty("sourceId").GetGuid())}/{shop.GetProperty("keys")[0].GetProperty("id").GetGuid()}"))
            {
                Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
            }
            Assert.Empty(folder.ReadSnapshot().Registrations);

            using (var enabled = await admin.PutAsync(path, RumApi.Update(), ifMatch: "2"))
            {
                Assert.False((await Caller.JsonAsync(enabled)).GetProperty("disabled").GetBoolean());
            }
            Assert.Single(folder.ReadSnapshot().Registrations);
            await using var db = database.Context();
            Assert.Equal(["rum-registration.disable", "rum-registration.update"],
                await db.AuditRecords.Where(a => a.Operation == "rum-registration.disable" || a.Operation == "rum-registration.update").OrderBy(a => a.OccurredAt).Select(a => a.Operation).ToListAsync(Ct));
        }

        [Fact]
        public async Task Origins_stored_canonical()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            var created = await RumApi.CreateAsync(admin, tenant, RumApi.Request(origins: ["HTTPS://Shop.Example:443/", "https://shop.example", "http://shop.example:80/"]));
            string[] expected = ["https://shop.example", "http://shop.example"];
            Assert.Equal(expected, created.GetProperty("allowedOrigins").EnumerateArray().Select(o => o.GetString()));
            Assert.Equal(expected, folder.ReadSnapshot().Registrations.Single().AllowedOrigins);
        }

        [Fact]
        public async Task Invalid_origins_400()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            foreach (var origin in new[] { "*", "https://shop.example/path", "null", "https://" + new string('a', 293) + ".example" })
            {
                using var refused = await admin.PostAsync(RumApi.Registrations(tenant), RumApi.Request(origins: [origin]));
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            }
            using (var none = await admin.PostAsync(RumApi.Registrations(tenant), RumApi.Request(origins: [])))
            {
                Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
            }
            await using var db = database.Context();
            Assert.False(await db.TelemetrySources.AnyAsync(Ct));
            Assert.False(File.Exists(folder.Snapshot));
        }

        [Fact]
        public async Task Invalid_environment_400()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            foreach (var environment in new[] { "", "prod uction", "prod/eu", "prodé", "<script>", new string('e', 65) })
            {
                using var refused = await admin.PostAsync(RumApi.Registrations(tenant), RumApi.Request(environment: environment));
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            }
            Assert.Equal("Prod_eu-1.a", (await RumApi.CreateAsync(admin, tenant, RumApi.Request(environment: "Prod_eu-1.a"))).GetProperty("environment").GetString());
        }

        [Fact]
        public async Task Snapshot_written_before_commit_rollback_leaves_old_file()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            var source = (await RumApi.CreateAsync(admin, tenant)).GetProperty("sourceId").GetGuid();
            var before = File.ReadAllText(folder.Snapshot);

            Directory.CreateDirectory(folder.Snapshot + ".tmp");
            using (var failed = await admin.PutAsync($"{RumApi.Registrations(tenant)}/{source}", RumApi.Update(sampleRate: 0), ifMatch: "1"))
            {
                Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            }
            using (var failed = await admin.PostAsync(Keys(tenant, source), new { }))
            {
                Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            }
            Assert.Equal(before, File.ReadAllText(folder.Snapshot));
            using var scope = factory.Services.CreateScope();
            var rum = scope.ServiceProvider.GetRequiredService<RumDbContext>();
            var registration = await rum.Registrations.AsNoTracking().SingleAsync(Ct);
            Assert.Equal((1, 1f), (registration.Version, registration.SampleRate));
            Assert.Equal(1, await rum.AppKeys.CountAsync(Ct));
            await using var db = database.Context();
            Assert.False(await db.AuditRecords.AnyAsync(a => a.Operation == "rum-registration.update", Ct));
        }
    }
}
