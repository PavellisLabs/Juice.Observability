using System.Net;
using Juice.Observability.Api.Rum.Gateway;
using Juice.Observability.Api.Sources;
using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Observability.Tests.Rum.Registrations
{
    /// <summary>
    /// The leased <c>rum-gateway</c> worker (RUM-1c, W-84): it rewrites the snapshot, and keeps the Gateway's own <c>RumGateway</c> token with at least
    /// 30 days left, written to the Gateway's file and the RUM receiver's file only.
    /// </summary>
    [Trait("Milestone", "RUM-1")]
    public sealed class RumGatewayWorkerTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        [Fact]
        public async Task Snapshot_worker_heals_deleted_file()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            var source = (await RumApi.CreateAsync(admin, tenant)).GetProperty("sourceId").GetGuid();

            File.Delete(folder.Snapshot);
            await RumApi.PassAsync(factory.Services);
            Assert.Equal([source], folder.ReadSnapshot().Registrations.Select(r => r.SourceId));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(folder.Snapshot));
            }
        }

        [Fact]
        public async Task Two_hosts_one_worker_lease()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var a = new ApiTests.ApiFactory(database, settings: folder.Settings(worker: true));
            await using var b = new ApiTests.ApiFactory(database, settings: folder.Settings(worker: true));
            _ = a.Services;
            _ = b.Services;
            for (var i = 0; i < 300 && !File.Exists(folder.GatewayToken); i++) await Task.Delay(100, Ct);
            Assert.True(File.Exists(folder.Snapshot) && File.Exists(folder.GatewayToken), "the worker never ran");

            // Both hosts ran passes (or tried): one source and one token, issued once.
            await RumApi.PassAsync(b.Services);
            await using var db = database.Context();
            var source = await db.TelemetrySources.SingleAsync(s => s.Kind == TelemetrySourceKind.RumGateway, Ct);
            Assert.Equal(RumGatewayWorker.SourceName, source.Name);
            Assert.Equal(1, await db.SourceTokens.CountAsync(Ct));
            Assert.Equal(1, await db.AuditRecords.CountAsync(r => r.Operation == "rum-gateway-token.issue", Ct));
        }

        [Fact]
        public async Task Gateway_token_issued_once_rotated_at_30_days_replaced_after_revoke()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);

            await RumApi.PassAsync(factory.Services);
            var first = File.ReadAllText(folder.GatewayToken).Trim();
            Guid source;
            await using (var db = database.Context())
            {
                source = (await db.TelemetrySources.SingleAsync(s => s.Kind == TelemetrySourceKind.RumGateway, Ct)).Id;
            }
            Assert.Matches($"^jot_{source:N}_[0-9a-f]{{64}}$", first);
            Assert.Contains(first, RumFolder.Lines(folder.RumTokens));
            Assert.DoesNotContain(first, RumFolder.Lines(folder.OtlpTokens));

            // Issued once: a second pass keeps it.
            await RumApi.PassAsync(factory.Services);
            Assert.Equal(first, File.ReadAllText(folder.GatewayToken).Trim());

            // Under 30 days left: a new one; the old stays accepted until it expires.
            await using (var db = database.Context())
            {
                await db.SourceTokens.ExecuteUpdateAsync(s => s.SetProperty(t => t.ExpiresAt, DateTimeOffset.UtcNow.AddDays(29)), Ct);
            }
            await RumApi.PassAsync(factory.Services);
            var second = File.ReadAllText(folder.GatewayToken).Trim();
            Assert.NotEqual(first, second);
            Assert.Equal(new[] { first, second }.Order(StringComparer.Ordinal), RumFolder.Lines(folder.RumTokens).Order(StringComparer.Ordinal));

            // Revoked through the generic endpoint: gone from the receiver's file at once, replaced on the next pass.
            Guid secondId;
            await using (var db = database.Context())
            {
                secondId = (await db.SourceTokens.SingleAsync(t => t.Hash == SourceTokenText.Hash(second), Ct)).Id;
            }
            using (var revoked = await admin.SendAsync(HttpMethod.Delete, $"/api/v1/tenants/{tenant}/telemetry/sources/{source}/tokens/{secondId}"))
            {
                Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
            }
            Assert.DoesNotContain(second, RumFolder.Lines(folder.RumTokens));
            await RumApi.PassAsync(factory.Services);
            var third = File.ReadAllText(folder.GatewayToken).Trim();
            Assert.NotEqual(second, third);
            Assert.Contains(third, RumFolder.Lines(folder.RumTokens));

            await using var check = database.Context();
            var audit = await check.AuditRecords.Where(r => r.Operation == "rum-gateway-token.issue").ToListAsync(Ct);
            Assert.Equal(3, audit.Count);
            Assert.All(audit, r => Assert.Equal(RumGatewayWorker.Actor, r.Actor));
            Assert.DoesNotContain(audit, r => r.Metadata.Values.Any(v => v.Length > 40));
        }

        [Fact]
        public async Task Rum_off_writes_no_rum_file_no_snapshot_no_gateway_source()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings(rum: false, worker: true));
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            using (var created = await admin.PostAsync($"/api/v1/tenants/{tenant}/telemetry/sources", new { name = "shop" }))
            {
                var source = (await Caller.JsonAsync(created)).GetProperty("id").GetGuid();
                using var issued = await admin.PostAsync($"/api/v1/tenants/{tenant}/telemetry/sources/{source}/tokens", new { });
                Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
            }
            await SourceTokenWorker.PassAsync(factory.Services.GetRequiredService<IServiceScopeFactory>(), Ct);
            using (var registrations = await admin.GetAsync(RumApi.Registrations(tenant)))
            {
                Assert.Equal(HttpStatusCode.NotFound, registrations.StatusCode);
            }

            Assert.False(File.Exists(folder.RumTokens));
            Assert.False(File.Exists(folder.Snapshot));
            Assert.False(File.Exists(folder.GatewayToken));
            await using var db = database.Context();
            Assert.False(await db.TelemetrySources.AnyAsync(s => s.Kind != TelemetrySourceKind.Otlp, Ct));
        }
    }
}
