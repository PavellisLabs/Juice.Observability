using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Juice.Observability.Api.Integrations;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Integrations.Sample;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Juice.Observability.Tests.Integrations.Health
{
    /// <summary>The milestone-close fixes of integration I1: cancelling a run when its instance changes, timed repeated passes, rename-only edits, validating a Disabled instance, and the canary. Local stack.</summary>
    [Trait("Milestone", "INT-I1")]
    public sealed class IntegrationCloseTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static Dictionary<string, string?> Poll(string interval) => new() { ["Modules:integrations:PollInterval"] = interval };

        private static async Task WaitUntilAsync(Func<Task<bool>> condition, int seconds = 20)
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (!await condition())
            {
                if (DateTime.UtcNow > until) throw new TimeoutException("Not seen in time");
                await Task.Delay(25, Ct);
            }
        }

        private static async Task<(string Etag, string Name)> ReadAsync(HttpClient admin, Guid tenant, Guid id)
        {
            using var response = await admin.GetAsync($"/api/v1/tenants/{tenant}/integrations/instances/{id}", Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var json = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct);
            return (response.Headers.ETag!.Tag, json.GetProperty("name").GetString()!);
        }

        private static Task<HttpResponseMessage> PutAsync(HttpClient admin, Guid tenant, Guid id, string etag, string name, string baseUrl)
        {
            var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/tenants/{tenant}/integrations/instances/{id}")
            {
                Content = JsonContent.Create(new Dictionary<string, object>
                {
                    ["name"] = name,
                    ["config"] = new Dictionary<string, object> { ["baseUrl"] = baseUrl },
                    ["secretRefs"] = new Dictionary<string, object> { ["token"] = "env:JUICE_INTEGRATION_B_TOKEN" },
                    ["intervalSeconds"] = 300,
                }),
            };
            request.Headers.TryAddWithoutValidation("If-Match", etag);
            return admin.SendAsync(request, Ct);
        }

        private static Task<HttpResponseMessage> PostAsync(HttpClient admin, Guid tenant, Guid id, string action)
            => admin.PostAsync($"/api/v1/tenants/{tenant}/integrations/instances/{id}/{action}", null, Ct);

        // ─── Fix 1: a run is cancelled when its instance changes ──────────────

        [Fact]
        public async Task Disable_during_slow_run_cancels_the_plugin_token_within_one_poll()
        {
            await using var host = await IntegrationHealthHost.StartAsync(Poll("00:00:00.3"));
            var id = await host.AddAsync();
            host.Control.CollectDelay = TimeSpan.FromSeconds(60);

            var pass = host.OnePassAsync();
            await WaitUntilAsync(async () => (await host.GetAsync(id)).RunToken is not null);
            await WaitUntilAsync(() => Task.FromResult(host.Control.CollectToken.CanBeCanceled));
            Assert.False(host.Control.CollectToken.IsCancellationRequested);
            // What another replica's admin disable does: only the row changes.
            await host.UpdateAsync(id, i => { i.State = IntegrationState.Disabled; i.Version++; i.RunToken = null; i.NextRunAt = null; });

            await WaitUntilAsync(() => Task.FromResult(host.Control.CollectToken.IsCancellationRequested), seconds: 3);
            await pass.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.Equal(IntegrationState.Disabled, (await host.GetAsync(id)).State);
            Assert.Null((await host.GetAsync(id)).LastOutcome);
        }

        [Fact]
        public async Task Deleted_instance_cancels_the_plugin_token_within_one_poll()
        {
            await using var host = await IntegrationHealthHost.StartAsync(Poll("00:00:00.3"));
            var id = await host.AddAsync();
            host.Control.CollectDelay = TimeSpan.FromSeconds(60);

            var pass = host.OnePassAsync();
            await WaitUntilAsync(() => Task.FromResult(host.Control.CollectToken.CanBeCanceled));
            await using (var scope = host.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>().Instances.Where(i => i.Id == id).ExecuteDeleteAsync(Ct);
            }

            await WaitUntilAsync(() => Task.FromResult(host.Control.CollectToken.IsCancellationRequested), seconds: 3);
            await pass.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }

        [Fact]
        public async Task Config_put_cancels_the_plugin_token_at_once_and_the_next_run_after_enable_is_not_delayed()
        {
            // A poll of 30 s: only the in-process notice can cancel in time.
            await using var host = await IntegrationHealthHost.StartAsync(Poll("00:00:30"));
            var id = await host.AddAsync(state: IntegrationState.Validated, nextRunAt: DateTimeOffset.UtcNow.AddHours(1));
            var admin = host.Host.As("admin");
            Assert.Equal(HttpStatusCode.OK, (await PostAsync(admin, host.Host.TenantId, id, "validate")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await PostAsync(admin, host.Host.TenantId, id, "enable")).StatusCode);
            host.Control.CollectDelay = TimeSpan.FromSeconds(60);

            var pass = host.OnePassAsync();
            await WaitUntilAsync(() => Task.FromResult(host.Control.CollectToken.CanBeCanceled));
            var (etag, name) = await ReadAsync(admin, host.Host.TenantId, id);
            using var put = await PutAsync(admin, host.Host.TenantId, id, etag, name, "https://other.example");
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);

            await WaitUntilAsync(() => Task.FromResult(host.Control.CollectToken.IsCancellationRequested), seconds: 3);
            await pass.WaitAsync(TimeSpan.FromSeconds(10), Ct);

            // Re-validate and enable: the next run is not held back by the cancelled one.
            host.Control.CollectDelay = TimeSpan.Zero;
            var collections = host.Control.Collections;
            Assert.Equal(HttpStatusCode.OK, (await PostAsync(admin, host.Host.TenantId, id, "validate")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await PostAsync(admin, host.Host.TenantId, id, "enable")).StatusCode);
            await host.PassAsync();
            Assert.Equal(collections + 1, host.Control.Collections);
            Assert.Equal("Succeeded", (await host.GetAsync(id)).LastOutcome);
        }

        // ─── Fix 2: a repeated pass times its own work ────────────────────────

        [Fact]
        public async Task Repeated_pass_times_its_own_work_and_a_failing_one_is_a_failure()
        {
            var logs = new LogCapture();
            await using var host = await IntegrationHealthHost.StartAsync(Poll("00:00:00.3"), logs: logs);
            var id = await host.AddAsync();
            host.Control.CollectDelay = TimeSpan.FromSeconds(60);
            var durations = new List<double>();
            var failures = 0;
            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, l) =>
                {
                    if (instrument.Name is "juice.observability.worker.pass.duration" or "juice.observability.worker.passes") l.EnableMeasurementEvents(instrument);
                },
            };
            static bool Mine(ReadOnlySpan<KeyValuePair<string, object?>> tags)
            {
                foreach (var t in tags) if (t.Key == "worker" && (string?)t.Value == "integrations") return true;
                return false;
            }
            listener.SetMeasurementEventCallback<double>((i, v, tags, _) => { if (Mine(tags)) lock (durations) durations.Add(v); });
            listener.SetMeasurementEventCallback<long>((i, v, tags, _) =>
            {
                if (Mine(tags)) foreach (var t in tags) if (t is { Key: "outcome", Value: "failure" }) Interlocked.Increment(ref failures);
            });
            listener.Start();

            var pass = host.OnePassAsync();
            await WaitUntilAsync(async () => (await host.GetAsync(id)).RunToken is not null);
            await Task.Delay(1000, Ct);
            // Hold the instances table for a second: a repetition waiting on it takes that long, and its duration must say so.
            await using (var connection = new NpgsqlConnection(host.Platform().Database.GetConnectionString()))
            {
                await connection.OpenAsync(Ct);
                await using var transaction = await connection.BeginTransactionAsync(Ct);
                await using (var lockTable = new NpgsqlCommand("LOCK TABLE integrations.integration_instances IN ACCESS EXCLUSIVE MODE", connection, transaction))
                {
                    await lockTable.ExecuteNonQueryAsync(Ct);
                }
                await Task.Delay(1500, Ct);
                await transaction.CommitAsync(Ct);
            }
            await WaitUntilAsync(() => { lock (durations) return Task.FromResult(durations.Any(d => d >= 0.5)); }, seconds: 5).ContinueWith(_ => { }, Ct);
            double[] seen; lock (durations) seen = [.. durations];
            Assert.True(seen.Any(d => d >= 0.5), "durations: " + string.Join(", ", seen));

            // And a repetition that fails is counted once.
            await using (var db = host.Platform())
            {
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE integrations.integration_instances RENAME TO integration_instances_away", Ct);
            }
            // The 0.3 s poll can fail more than one repetition inside the rename window, so count the failed repetitions (each logs an error).
            // The pass itself ends (Idle) and is not counted as a failure, so the failures are exactly those repetitions.
            await pass.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await using (var db = host.Platform())
            {
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE integrations.integration_instances_away RENAME TO integration_instances", Ct);
            }
            var failedRepetitions = logs.At(LogLevel.Error).Count(e => e.Message.StartsWith("A repeated pass of the integrations worker failed"));
            Assert.True(failedRepetitions >= 1);
            Assert.Equal(failedRepetitions, Volatile.Read(ref failures));
            await host.State.WhenRunsDoneAsync().WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.False(host.State.HasRuns);
        }

        [Fact]
        public async Task A_failing_first_iteration_is_left_to_the_pass_and_counted_by_no_pass_of_its_own()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            await host.AddAsync();
            var failures = 0;
            using var listener = new MeterListener
            {
                InstrumentPublished = (instrument, l) =>
                {
                    if (instrument.Name == "juice.observability.worker.passes") l.EnableMeasurementEvents(instrument);
                },
            };
            listener.SetMeasurementEventCallback<long>((i, v, tags, _) =>
            {
                var mine = false;
                var failed = false;
                foreach (var t in tags)
                {
                    mine |= t is { Key: "worker", Value: "integrations" };
                    failed |= t is { Key: "outcome", Value: "failure" };
                }
                if (mine && failed) Interlocked.Increment(ref failures);
            });
            listener.Start();
            await using (var db = host.Platform())
            {
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE integrations.integration_instances RENAME TO integration_instances_away", Ct);
            }
            // The error reaches the caller, which (the leased service) records the one failure of that pass.
            await Assert.ThrowsAnyAsync<Exception>(() => host.OnePassAsync());
            await using (var db = host.Platform())
            {
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE integrations.integration_instances_away RENAME TO integration_instances", Ct);
            }
            Assert.Equal(0, Volatile.Read(ref failures));
        }

        // ─── Concurrent renames ───────────────────────────────────────────────

        [Fact]
        public async Task Two_renames_holding_the_same_etag_give_one_200_and_one_412()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            var id = await host.AddAsync();
            var admin = host.Host.As("admin");
            var (etag, _) = await ReadAsync(admin, host.Host.TenantId, id);

            for (var round = 0; round < 5; round++)
            {
                var first = PutAsync(admin, host.Host.TenantId, id, etag, "rename-a-" + round, "https://jobs.example");
                var second = PutAsync(admin, host.Host.TenantId, id, etag, "rename-b-" + round, "https://jobs.example");
                var statuses = (await Task.WhenAll(first, second)).Select(r => r.StatusCode).Order().ToArray();
                Assert.Equal([HttpStatusCode.OK, HttpStatusCode.PreconditionFailed], statuses);
                (etag, _) = await ReadAsync(admin, host.Host.TenantId, id);
            }
            // A rename moves the tag but never the version a run depends on.
            Assert.Equal(1, (await host.GetAsync(id)).Version);
        }

        [Fact]
        public void Module_workers_appear_in_the_platform_overview()
        {
            WorkerPulse.Declare("sample-module-worker");
            try
            {
                Overview();
            }
            finally
            {
                // Process-wide: not left for the tests that run after this one.
                WorkerPulse.Undeclare("sample-module-worker");
            }
        }

        private static void Overview()
        {
            var now = DateTimeOffset.UtcNow;
            var rows = new List<WorkerHeartbeat>
            {
                PlatformStatusTests.Row("sampler", "r1", leased: false, interval: 15, endedAgo: TimeSpan.FromSeconds(3), now: now),
                PlatformStatusTests.Row("sample-module-worker", "r1", held: true, endedAgo: TimeSpan.FromSeconds(3), now: now),
                PlatformStatusTests.Row("not-declared-anywhere", "r1", held: true, endedAgo: TimeSpan.FromSeconds(3), now: now),
            };
            var report = Api.PlatformStatus.Evaluate(rows, now, null, now, new Juice.Observability.Discovery.DiscoveryOptions(), "r1");
            Assert.Contains(report.Workers, w => w.Name == "sample-module-worker");
            Assert.DoesNotContain(report.Workers, w => w.Name == "not-declared-anywhere");
        }

        // ─── Fix 4: rename only ───────────────────────────────────────────────

        [Fact]
        public async Task Rename_only_put_keeps_version_and_the_run_in_flight()
        {
            await using var host = await IntegrationHealthHost.StartAsync(Poll("00:00:00.3"));
            var id = await host.AddAsync();
            var admin = host.Host.As("admin");
            host.Control.CollectDelay = TimeSpan.FromSeconds(1.5);

            var pass = host.OnePassAsync();
            await WaitUntilAsync(async () => (await host.GetAsync(id)).RunToken is not null);
            var before = await host.GetAsync(id);
            var (etag, _) = await ReadAsync(admin, host.Host.TenantId, id);
            using var put = await PutAsync(admin, host.Host.TenantId, id, etag, "renamed-instance", "https://jobs.example");
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            await pass.WaitAsync(TimeSpan.FromSeconds(15), Ct);

            var after = await host.GetAsync(id);
            Assert.Equal("renamed-instance", after.Name);
            Assert.Equal(before.Version, after.Version);
            Assert.False(host.Control.CollectToken.IsCancellationRequested);
            Assert.Equal("Succeeded", after.LastOutcome);
            Assert.Equal(IntegrationState.Enabled, after.State);
        }

        // ─── Fix 5: validate on a Disabled instance after a config-version bump ─

        [Fact]
        public async Task Validate_of_a_disabled_instance_after_a_config_version_bump_stays_unscheduled_and_silent()
        {
            await using var host = await IntegrationHealthHost.StartAsync();
            // Saved under config version 0; the plugin expects 1.
            var id = await host.AddAsync(state: IntegrationState.Disabled, configVersion: 0, nextRunAt: DateTimeOffset.UtcNow.AddMinutes(-1));
            await host.UpdateAsync(id, i => i.NextRunAt = null);
            var admin = host.Host.As("admin");

            var response = await PostAsync(admin, host.Host.TenantId, id, "validate");
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var row = await host.GetAsync(id);
            Assert.Equal(IntegrationState.Disabled, row.State);
            Assert.Null(row.NextRunAt);
            Assert.Null(row.ValidatedHash);

            await host.PassAsync();
            await host.PassAsync();
            row = await host.GetAsync(id);
            Assert.Equal(IntegrationState.Disabled, row.State);
            Assert.Null(row.LastOutcome);
            Assert.Empty(await host.AlertsAsync());
        }

        // ─── Fix 7 (AC-47): a failed worker run, its alert and the plugin's logs ─

        [Fact]
        public async Task Secret_canary_absent_from_a_failed_run_its_alert_and_plugin_logs()
        {
            var logs = new LogCapture();
            await using var host = await IntegrationHealthHost.StartAsync(logs: logs);
            var id = await host.AddAsync();
            host.Control.Result = CollectionResult.Failed;
            host.Control.Failure = IntegrationFailure.Authentication;
            await host.PassAsync();
            await host.PassAsync();

            var row = await host.GetAsync(id);
            Assert.Equal(IntegrationState.Failed, row.State);
            Assert.Contains("***", row.LastFailureDetail);
            Assert.NotEmpty(await host.AlertsAsync());
            // The plugin did log with the secret in hand, so the scan means something.
            Assert.Contains(logs.Entries, e => e.Message.Contains("Collecting with ***", StringComparison.Ordinal));
            Assert.DoesNotContain(logs.Entries, e => e.Message.Contains(IntegrationHealthHost.Canary, StringComparison.Ordinal));

            var text = new StringBuilder();
            await using var db = host.Platform();
            await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
            await connection.OpenAsync(Ct);
            var tables = new List<(string Schema, string Name)>();
            await using (var list = new NpgsqlCommand("SELECT table_schema, table_name FROM information_schema.tables WHERE table_type = 'BASE TABLE' AND table_schema NOT IN ('pg_catalog', 'information_schema')", connection))
            await using (var reader = await list.ExecuteReaderAsync(Ct))
            {
                while (await reader.ReadAsync(Ct)) tables.Add((reader.GetString(0), reader.GetString(1)));
            }
            foreach (var (schema, name) in tables)
            {
                await using var command = new NpgsqlCommand($"SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM \"{schema}\".\"{name}\" t", connection);
                text.AppendLine((string?)await command.ExecuteScalarAsync(Ct));
            }
            Assert.DoesNotContain(IntegrationHealthHost.Canary, text.ToString());
        }
    }
}
