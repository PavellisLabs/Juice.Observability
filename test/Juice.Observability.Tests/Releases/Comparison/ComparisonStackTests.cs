using System.Net;
using System.Text.Json;
using Juice.Observability.Data;
using Juice.Observability.Tests.Modules;

namespace Juice.Observability.Tests.Releases.Comparison
{
    /// <summary>
    /// Phase 2b B on the local stack (PostgreSQL, ClickHouse and the test Collector): the measurements of a release rollout sent as real spans, and what the read costs.
    /// To run when the stack is free, one suite at a time.
    /// </summary>
    [Trait("Milestone", "P2b-B")]
    [Collection("comparison-route")]
    public sealed class ComparisonStackTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly string _run = Guid.NewGuid().ToString("N")[..8];

        private sealed record Rollout(Guid Tenant, Guid Release, DateTimeOffset Start, string Service);

        /// <summary>A release of "2.0" that started 50 minutes ago, with the service's row; its telemetry is the test's.</summary>
        private async Task<Rollout> SeedAsync(ScratchDatabase database, string toVersion = "2.0")
        {
            await using var db = database.Context();
            var tenant = db.Tenants.Single().Id;
            var now = DateTimeOffset.UtcNow;
            var start = DateTimeOffset.FromUnixTimeSeconds(now.AddMinutes(-50).ToUnixTimeSeconds());
            var service = new Service { TenantId = tenant, Namespace = "", Name = $"cmp-{_run}-orders", FirstSeen = now, LastSeen = now };
            var change = new ChangeEvent
            {
                TenantId = tenant, Kind = ChangeKind.Deployment, Source = "pipeline", Summary = "Deployed", ServiceId = service.Id, Environment = "production",
                FromVersion = "1.0", ToVersion = toVersion, OccurredAt = start, RecordedAt = start,
            };
            db.AddRange(service, change, new DeploymentEnvironment { TenantId = tenant, Key = "production", Type = EnvironmentType.Production, FirstSeen = now, LastSeen = now });
            await db.SaveChangesAsync(Ct);
            return new Rollout(tenant, change.Id, start, service.Name);
        }

        private static Task SendAsync(string service, string instance, string? version, int requests, int failed, DateTimeOffset at)
        {
            var resource = new List<(string, string)> { ("service.name", service), ("service.instance.id", instance), ("deployment.environment.name", "production") };
            if (version is not null)
            {
                resource.Add(("service.version", version));
            }
            return LocalStack.SendAsync("traces", Otlp.Traces([.. resource], Otlp.Requests(requests, failed, at)));
        }

        private static async Task<JsonElement> ReadAsync(HttpClient client, Rollout rollout, string query = "")
        {
            using var response = await client.GetAsync($"/api/v1/tenants/{rollout.Tenant}/releases/{rollout.Release}/comparison{query}", Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();
        }

        private static JsonElement Row(JsonElement comparison, string signal, string kind = "service")
            => comparison.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("signal").GetString() == signal && r.GetProperty("subject").GetProperty("kind").GetString() == kind);

        private static Task<ModuleTestHost> HostAsync(ScratchDatabase database)
            => ModuleTestHost.StartAsync(database: database, hostedServices: true, settings: new Dictionary<string, string?> { ["ClickHouse:ConnectionString"] = LocalStack.ClickHouseReader, ["ClickHouse:CaFile"] = LocalStack.CaFile });

        [Fact]
        public async Task New_version_scope_excludes_old_instances_and_the_refs_resolve()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var rollout = await SeedAsync(database);
            // Before: ten instances on 1.0, clean. At half: 6 on 2.0 failing 10 of 100 and 4 on 1.0 failing none.
            var half = rollout.Start.AddMinutes(1);
            for (var i = 0; i < 10; i++)
            {
                await SendAsync(rollout.Service, $"i-{i}", "1.0", 60, 0, rollout.Start.AddMinutes(-10));
                await SendAsync(rollout.Service, $"i-{i}", i < 6 ? "2.0" : "1.0", 100, i < 6 ? 10 : 0, half);
            }
            await LocalStack.WaitForSpansAsync(rollout.Service, 10 * (60 + 100));
            await using var host = await HostAsync(database);
            using var client = host.As("viewer");

            var comparison = await ReadAsync(client, rollout);

            Assert.Equal("new-version", comparison.GetProperty("afterScope").GetString());
            var errors = Row(comparison, "errorRate");
            Assert.Equal(0.1, errors.GetProperty("after").GetProperty("value").GetDouble(), 6);
            Assert.Equal(600, errors.GetProperty("after").GetProperty("samples").GetInt64());
            Assert.Equal(0, errors.GetProperty("before").GetProperty("value").GetDouble());
            var reference = errors.GetProperty("after").GetProperty("ref");
            using var resolved = await client.GetAsync($"/api/v1/tenants/{rollout.Tenant}/evidence/{reference.GetProperty("kind").GetString()}/{reference.GetProperty("id").GetString()}", Ct);
            Assert.Equal(HttpStatusCode.OK, resolved.StatusCode);
        }

        [Fact]
        public async Task Edge_spans_before_from_counts_start_is_after_only_and_after_to_is_excluded()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var rollout = await SeedAsync(database);
            var window = TimeSpan.FromMinutes(15);
            // No version is reported: all instances count from the start.
            await SendAsync(rollout.Service, "i-0", null, 1, 0, rollout.Start - window);
            await SendAsync(rollout.Service, "i-0", null, 1, 0, rollout.Start - TimeSpan.FromSeconds(1));
            await SendAsync(rollout.Service, "i-0", null, 1, 0, rollout.Start);
            await SendAsync(rollout.Service, "i-0", null, 1, 0, rollout.Start + window);
            await LocalStack.WaitForSpansAsync(rollout.Service, 4);
            await using var host = await HostAsync(database);
            using var client = host.As("viewer");

            var comparison = await ReadAsync(client, rollout, "?window=15m");

            var errors = Row(comparison, "errorRate");
            Assert.Equal((2, 1), (errors.GetProperty("before").GetProperty("samples").GetInt32(), errors.GetProperty("after").GetProperty("samples").GetInt32()));
        }

        [Fact]
        public async Task A_message_counts_once_when_rabbitmq_also_reports_its_delivery()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var rollout = await SeedAsync(database);
            foreach (var body in Otlp.Delivered([("service.name", rollout.Service), ("service.instance.id", "i-0"), ("deployment.environment.name", "production")],
                $"cmp-{_run}-m", rollout.Start.AddMinutes(1)))
            {
                await LocalStack.SendAsync("traces", body);
            }
            await LocalStack.WaitForSpansAsync(rollout.Service, 2);
            await using var host = await HostAsync(database);
            using var client = host.As("viewer");

            var comparison = await ReadAsync(client, rollout, "?window=15m");

            Assert.Equal(1, Row(comparison, "errorRate").GetProperty("after").GetProperty("samples").GetInt32());
        }

        [Fact]
        public async Task Twenty_concurrent_reads_run_one_query_set_of_three_at_most()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var rollout = await SeedAsync(database);
            await SendAsync(rollout.Service, "i-0", null, 10, 0, rollout.Start.AddMinutes(1));
            await LocalStack.WaitForSpansAsync(rollout.Service, 10);
            await using var host = await HostAsync(database);
            using var client = host.As("viewer");

            // The platform's own query metric, one measurement per query, tagged with the route: no wait for ClickHouse's log.
            var one = await CountQueriesAsync(() => ReadAsync(client, rollout, "?window=30m"));
            JsonElement[] reads = [];
            var many = await CountQueriesAsync(async () => reads = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => ReadAsync(client, rollout, "?window=15m"))));
            var again = await CountQueriesAsync(() => ReadAsync(client, rollout, "?window=15m"));

            Assert.Equal(3, one);
            Assert.Equal(3, many);
            Assert.Equal(0, again);
            Assert.Single(reads.Select(r => r.GetRawText()).Distinct());
        }

        private const string Caller = "api:/releases/{releaseId:guid}/comparison";

        private static async Task<int> CountQueriesAsync(Func<Task> read)
        {
            var count = 0;
            using var listener = new System.Diagnostics.Metrics.MeterListener();
            listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Name == "juice.observability.clickhouse.query.duration") l.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    if (tag.Key == "caller" && Equals(tag.Value, Caller)) Interlocked.Increment(ref count);
                }
            });
            listener.Start();
            await read();
            return count;
        }

        [Fact]
        public async Task A_raw_version_with_quote_backslash_and_padding_scopes_the_after_window()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            // The release names the trimmed version; telemetry reports it padded with a tab and a no-break space.
            var rollout = await SeedAsync(database, "2.0'\\");
            const string raw = "\t2.0'\\ ";
            for (var i = 0; i < 8; i++)
            {
                await SendAsync(rollout.Service, $"i-{i}", "1.0", 60, 0, rollout.Start.AddMinutes(-10));
                await SendAsync(rollout.Service, $"i-{i}", i < 4 ? raw : "1.0", 100, i < 4 ? 10 : 0, rollout.Start.AddMinutes(1));
            }
            await LocalStack.WaitForSpansAsync(rollout.Service, 8 * 160);
            await using var host = await HostAsync(database);
            using var client = host.As("viewer");

            var comparison = await ReadAsync(client, rollout);

            Assert.Equal("new-version", comparison.GetProperty("afterScope").GetString());
            var after = Row(comparison, "errorRate").GetProperty("after");
            Assert.Equal((0.1, 400), (Math.Round(after.GetProperty("value").GetDouble(), 6), after.GetProperty("samples").GetInt64()));
        }

        [Fact]
        public async Task Over_25_dependencies_truncated_flag()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var rollout = await SeedAsync(database);
            await using (var db = database.Context())
            {
                var now = DateTimeOffset.UtcNow;
                var source = db.Services.Single(s => s.Name == rollout.Service);
                var environment = db.Environments.Single(e => e.Key == "production");
                for (var i = 0; i < 26; i++)
                {
                    var target = new Service { TenantId = rollout.Tenant, Namespace = "", Name = $"cmp-{_run}-dep-{i}", FirstSeen = now, LastSeen = now };
                    db.AddRange(target, new Dependency
                    {
                        TenantId = rollout.Tenant, EnvironmentId = environment.Id, SourceServiceId = source.Id, TargetServiceId = target.Id, Relation = DependencyRelation.Calls, FirstSeen = now, LastSeen = now,
                    });
                }
                await db.SaveChangesAsync(Ct);
            }
            await using var host = await HostAsync(database);
            using var client = host.As("viewer");

            var comparison = await ReadAsync(client, rollout);

            Assert.True(comparison.GetProperty("dependenciesTruncated").GetBoolean());
            Assert.Equal(3 * 26, comparison.GetProperty("rows").GetArrayLength());
            Assert.All(comparison.GetProperty("rows").EnumerateArray().Where(r => r.GetProperty("subject").GetProperty("kind").GetString() == "dependency"),
                r => Assert.Equal("no-data", r.GetProperty("state").GetString()));
        }
    }
}
