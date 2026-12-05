using System.Net;
using System.Net.Http.Json;
using Juice.Observability.Api;
using Juice.Observability.Api.Integrations;
using Juice.Observability.Api.Integrations.Outbound;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Integrations.Health;
using Juice.Observability.Tests.Integrations.Refs;
using Juice.Observability.Tests.Integrations.Sample;
using Juice.Observability.Tests.Modules;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static Juice.Observability.Tests.Integrations.Refs.RefData;

namespace Juice.Observability.Tests.Integrations.Outbound
{
    /// <summary>The destination list in the database and in a run (W-27): what an in-flight run does when it changes, and what an upgrade leaves. Local stack.</summary>
    [Trait("Milestone", "INT-I3")]
    public sealed class OutboundDataTests
    {
        private const string I2 = "20261129001216_IntegrationsRefSweepIndexes";

        private static async Task<string?> TextAsync(ScratchDatabase database, string sql)
        {
            await using var connection = new NpgsqlConnection(database.ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(sql, connection);
            return (await command.ExecuteScalarAsync(Ct))?.ToString();
        }

        private static async Task<long> CountAsync(ScratchDatabase database, string sql) => Convert.ToInt64(await TextAsync(database, sql));

        [Fact]
        public async Task Run_in_flight_when_list_changes_outcome_dropped()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var id = await host.AddAsync();
            host.Control.CollectDelay = TimeSpan.FromSeconds(2);

            var pass = host.OnePassAsync();
            await WaitUntilAsync(async () => (await host.GetAsync(id)).RunToken is not null);
            // The row as the admin's PUT leaves it (a new list, a new version, the claim cleared), changed while the run holds the old, empty list. The plugin is not told.
            await host.UpdateAsync(id, i => { i.Destinations = """[{"host":"api.example.com","port":443,"internal":false,"allowHttp":false}]"""; i.Version++; i.RunToken = null; });
            await pass;

            // The run finished, and its outcome and checkpoints were not written: it ran against a list that is gone.
            var dropped = await host.GetAsync(id);
            Assert.Equal(1, host.Control.Collections);
            Assert.Null(dropped.LastOutcome);
            Assert.Empty(await host.CheckpointsAsync(id));
            Assert.Equal(2, dropped.Version);

            // The next pass runs on the new list and keeps its outcome.
            host.Control.CollectDelay = TimeSpan.Zero;
            await host.MakeDueAsync(id);
            await host.PassAsync();
            Assert.NotNull((await host.GetAsync(id)).LastOutcome);
            Assert.Single(await host.CheckpointsAsync(id));
        }

        [Fact]
        public async Task Put_during_run_stops_it_and_the_instance_runs_again_on_the_new_list()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var id = await host.AddAsync();
            using var admin = host.Host.As("admin");
            var url = $"/api/v1/tenants/{host.Host.TenantId}/integrations/instances/{id}/destinations";
            using var read = await admin.GetAsync(url, Ct);
            host.Control.CollectDelay = TimeSpan.FromSeconds(4);

            var pass = host.OnePassAsync();
            await WaitUntilAsync(async () => (await host.GetAsync(id)).RunToken is not null);
            using var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = JsonContent.Create(new { destinations = new[] { new { host = "api.example.com" } } }) };
            request.Headers.TryAddWithoutValidation("If-Match", read.Headers.ETag!.Tag);
            using var put = await admin.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            await pass;
            await host.State.WhenRunsDoneAsync();

            // The run holding the old list was stopped, and the instance (due at once) ran again with the new one: its outcome is the one kept.
            var after = await host.GetAsync(id);
            Assert.Equal(2, host.Control.Collections);
            Assert.Equal(2, after.Version);
            Assert.Contains("api.example.com", after.Destinations);
            Assert.Equal("Succeeded", after.LastOutcome);
        }

        /// <summary>
        /// The run that a PUT stops can end, and leave the set of runs in flight, before the iteration that started it has returned (or before the pass looks
        /// again). The pass must still make one more iteration, or the rerun waits for the next pass. Here the first iteration is held at the purge's lock
        /// (a plain monitor on the sweep state) until the run is gone, so the order is the same on every run, loaded or not.
        /// </summary>
        [Fact]
        public async Task Put_that_stops_a_run_which_ends_before_the_iteration_returns_still_runs_the_instance_again()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var id = await host.AddAsync();
            using var admin = host.Host.As("admin");
            var url = $"/api/v1/tenants/{host.Host.TenantId}/integrations/instances/{id}/destinations";
            using var read = await admin.GetAsync(url, Ct);
            host.Control.CollectDelay = TimeSpan.FromSeconds(60);

            var sweep = host.State.Sweep;
            var held = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                lock (sweep)
                {
                    held.Set();
                    release.Wait();
                }
            }) { IsBackground = true };
            holder.Start();
            Assert.True(held.Wait(TimeSpan.FromSeconds(10), Ct));
            try
            {
                var pass = Task.Run(() => host.OnePassAsync(), Ct);
                await WaitUntilAsync(async () => host.Control.Collections == 1 && (await host.GetAsync(id)).RunToken is not null);

                using var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = JsonContent.Create(new { destinations = new[] { new { host = "api.example.com" } } }) };
                request.Headers.TryAddWithoutValidation("If-Match", read.Headers.ETag!.Tag);
                using var put = await admin.SendAsync(request, Ct);
                Assert.Equal(HttpStatusCode.OK, put.StatusCode);

                // The stopped run is over and gone, and the first iteration is still held.
                await WaitUntilAsync(() => Task.FromResult(!host.State.HasRuns && host.State.InFlight().Count == 0));
                Assert.False(pass.IsCompleted);
                host.Control.CollectDelay = TimeSpan.Zero;
                release.Set();
                await pass.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            }
            finally
            {
                release.Set();
            }
            await host.State.WhenRunsDoneAsync();

            // No other pass was made: the one that was held made the iteration that ran the instance again, on the new list.
            var after = await host.GetAsync(id);
            Assert.Equal(2, host.Control.Collections);
            Assert.Contains("api.example.com", after.Destinations);
            Assert.Equal("Succeeded", after.LastOutcome);
        }

        /// <summary>
        /// An instance with a zero interval (the API refuses one, a row can hold one) is due again the moment its run ends: the pass must not iterate back
        /// to back. The bound is the gap between iterations, so the runs in a window are a few, not thousands. (The order of the two reads that decide whether
        /// the pass goes on is a window of a few instructions and has no gate; the reasoning is in the worker.)
        /// </summary>
        [Fact]
        public async Task Instance_due_again_at_once_does_not_make_the_pass_iterate_back_to_back()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var id = await host.AddAsync();
            await using (var scope = host.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Instances.Where(i => i.Id == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.IntervalSeconds, 0), Ct);
            }

            var pass = Task.Run(() => host.OnePassAsync(), Ct);
            await Task.Delay(TimeSpan.FromSeconds(3), Ct);
            host.State.CancelRuns();
            await pass.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            await host.State.WhenRunsDoneAsync();

            // 3 s at a gap of 300 ms is about ten iterations; unbounded, a run of no delay would be started thousands of times.
            Assert.InRange(host.Control.Collections, 1, 25);
        }

        [Fact]
        public async Task Client_made_before_a_list_change_refuses_the_removed_host_on_its_next_call()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var id = await host.AddAsync();
            await host.UpdateAsync(id, i => i.Destinations = """[{"host":"api.example.com","port":443,"internal":false,"allowHttp":false}]""");
            var row = await host.GetAsync(id);
            var factory = host.Services.GetRequiredService<IIntegrationHttpFactory>();
            Assert.True(host.Services.GetRequiredService<IIntegrationPluginRegistry>().TryGet(row.PluginKey, out var descriptor));
            // The client of a run or validation that is still going (a validation that timed out is never cancelled).
            var client = (IIntegrationHttpClient)factory.Create(row, descriptor!, new NoSecrets());
            try
            {
                // Listed: the call is not refused as unlisted (it fails somewhere else, or not at all, without a network).
                var listed = await Record.ExceptionAsync(() => client.SendAsync(new IntegrationHttpRequest(HttpMethod.Get, new Uri("https://api.example.com/")) { Timeout = TimeSpan.FromSeconds(2) }, Ct));
                Assert.False(listed is IntegrationEgressException { Reason: IntegrationEgressRefusal.NotListed });

                await host.UpdateAsync(id, i => { i.Destinations = "[]"; i.Version++; });

                var e = await Assert.ThrowsAsync<IntegrationEgressException>(() => client.SendAsync(new IntegrationHttpRequest(HttpMethod.Get, new Uri("https://api.example.com/")), Ct));
                Assert.Equal(IntegrationEgressRefusal.NotListed, e.Reason);
            }
            finally
            {
                await ((IAsyncDisposable)client).DisposeAsync();
            }
        }

        [Fact]
        public async Task Upgrade_existing_instances_get_empty_list_and_refuse()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = await SeedCoreAsync(database);
            var instance = await MigrateToI2Async(database, tenant);

            await using var host = await ModuleTestHost.StartAsync(b => b.AddObservabilityModule<SampleModule>(), database, hostedServices: true);

            Assert.Equal("[]", await TextAsync(database, $"SELECT destinations::text FROM integrations.integration_instances WHERE id = '{instance}'"));
            await using var scope = host.App.Services.CreateAsyncScope();
            var row = await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Instances.AsNoTracking().SingleAsync(i => i.Id == instance, Ct);
            Assert.Equal("[]", row.Destinations);
            // The host's factory is the real one, and what it builds refuses every call until an admin lists a destination.
            var factory = host.App.Services.GetRequiredService<IIntegrationHttpFactory>();
            Assert.IsType<IntegrationHttpFactory>(factory);
            var registry = host.App.Services.GetRequiredService<IIntegrationPluginRegistry>();
            Assert.True(registry.TryGet(row.PluginKey, out var descriptor));
            await using var client = (IAsyncDisposable)factory.Create(row, descriptor!, new NoSecrets());
            var e = await Assert.ThrowsAsync<IntegrationEgressException>(() => ((IIntegrationHttpClient)client).SendAsync(new IntegrationHttpRequest(HttpMethod.Get, new Uri("https://api.example.com/")), Ct));
            Assert.Equal(IntegrationEgressRefusal.NotListed, e.Reason);
            // The API shows the empty list.
            using var admin = host.As("admin");
            var body = await admin.GetFromJsonAsync<DestinationsDto>($"/api/v1/tenants/{host.TenantId}/integrations/instances/{instance}/destinations", Ct);
            Assert.Empty(body!.Destinations);
        }

        [Fact]
        public async Task Migration_on_i2_database_keeps_refs()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = await SeedCoreAsync(database);
            var instance = await MigrateToI2Async(database, tenant);
            await using (var connection = new NpgsqlConnection(database.ConnectionString))
            {
                await connection.OpenAsync(Ct);
                await using var command = new NpgsqlCommand($$"""
                    INSERT INTO integrations.external_refs (id, tenant_id, instance_id, kind, external_id, display_name, attributes, first_seen, last_seen, stale_at, row_version)
                    VALUES ('{{Guid.NewGuid()}}', '{{tenant}}', '{{instance}}', 'sample.job', 'nightly', 'Nightly', '{}'::jsonb, now(), now(), now() + interval '7 days', 1)
                    """, connection);
                await command.ExecuteNonQueryAsync(Ct);
            }
            Assert.Equal(0, await CountAsync(database, "SELECT count(*) FROM information_schema.columns WHERE table_schema = 'integrations' AND column_name = 'destinations'"));

            await using var host = await ModuleTestHost.StartAsync(database: database, hostedServices: true);

            Assert.Equal(1, await CountAsync(database, "SELECT count(*) FROM information_schema.columns WHERE table_schema = 'integrations' AND table_name = 'integration_instances' AND column_name = 'destinations'"));
            Assert.Equal(1, await CountAsync(database, "SELECT count(*) FROM integrations.__ef_migrations_history WHERE \"MigrationId\" LIKE '%IntegrationsDestinations'"));
            Assert.Equal(1, await CountAsync(database, $"SELECT count(*) FROM integrations.external_refs WHERE instance_id = '{instance}' AND external_id = 'nightly'"));
            Assert.Equal(1, await CountAsync(database, $"SELECT count(*) FROM integrations.integration_checkpoints WHERE instance_id = '{instance}' AND stream = 'jobs' AND cursor = 'c1'"));
            Assert.Equal(1, await CountAsync(database, $"SELECT count(*) FROM integrations.integration_instances WHERE id = '{instance}' AND name = 'jobs' AND destinations = '[]'::jsonb"));
        }

        [Fact]
        public async Task Migrate_false_without_the_new_column_stops_host_naming_the_script()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var tenant = await SeedCoreAsync(database);
            await MigrateToI2Async(database, tenant);

            var e = await Assert.ThrowsAnyAsync<Exception>(() => ModuleTestHost.StartAsync(database: database, hostedServices: true,
                settings: new Dictionary<string, string?> { ["Database:Migrate"] = "false" }));

            Assert.Contains("IntegrationsDestinations", e.ToString());
            Assert.Equal(0, await CountAsync(database, "SELECT count(*) FROM information_schema.columns WHERE table_schema = 'integrations' AND column_name = 'destinations'"));
        }

        private sealed class NoSecrets : IIntegrationSecrets
        {
            public ValueTask<string> GetAsync(string name, CancellationToken ct) => throw new IntegrationSecretException(name, "none");
        }

        private static async Task<Guid> SeedCoreAsync(ScratchDatabase database)
        {
            await using (var core = database.Context())
            {
                await core.Database.MigrateAsync(Ct);
                if (!await core.Tenants.AnyAsync(Ct))
                {
                    core.Tenants.Add(new PlatformTenant { Key = LocalStack.TenantKey, DisplayName = "tests" });
                    await core.SaveChangesAsync(Ct);
                }
            }
            await using var read = database.Context();
            return await read.Tenants.Select(t => t.Id).FirstAsync(Ct);
        }

        /// <summary>A database as I2 left it: the integrations schema at its last I2 migration, one instance with a checkpoint (written by SQL: the model has columns this schema lacks).</summary>
        private static async Task<Guid> MigrateToI2Async(ScratchDatabase database, Guid tenant)
        {
            var options = new DbContextOptionsBuilder<IntegrationsDbContext>()
                .UseNpgsql(database.ConnectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", "integrations"));
            await using var db = new IntegrationsDbContext(options.Options);
            await db.GetService<IMigrator>().MigrateAsync(I2, Ct);
            var id = Guid.CreateVersion7();
            var empty = "{}";
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO integrations.integration_instances (id, tenant_id, plugin_key, name, config, config_version, secret_refs, scope, interval_seconds, state,
                    consecutive_failures, version, row_version, created_by, created_at, updated_by, updated_at)
                VALUES ({id}, {tenant}, 'sample.jobs', 'jobs', {empty}::jsonb, 1, {empty}::jsonb, {empty}::jsonb, 300, 'Configured', 0, 1, 1, 't', now(), 't', now())
                """, Ct);
            db.Checkpoints.Add(new IntegrationCheckpointRow { InstanceId = id, Stream = "jobs", Watermark = DateTimeOffset.UtcNow, Cursor = "c1", UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
            return id;
        }
    }
}
