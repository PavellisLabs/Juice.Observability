using System.Net;
using Juice.Observability.Api;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Juice.Observability.PlatformSampler;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// Phase 11 R8: the Overview's platform panel, from the status and the last sample. The capacity view of R9 and its calibration moved to the <c>capacity</c> module
    /// (core 2.0 M5, W-29); its tests are in the Pro repository's <c>parity-capacity.txt</c>.
    /// </summary>
    public class PlatformOverviewTests
    {
        private static readonly DateTimeOffset Now = new(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);

        /// <summary>The reference host's memory, as ClickHouse saw it in the final rerun (the Docker VM's).</summary>
        private const double ReferenceMemory = 33427488768;

        private static PlatformStatus.Report Status(params PlatformStatus.WorkerStatus[] workers)
            => new(PlatformStatus.Ok, Now, workers, [], [new("discovery", "ok", 80, 150)], []);

        private static PlatformStatus.WorkerStatus Worker(string name, double interval, double? pass, string state = "ok")
            => new(name, state, true, interval, 90, "a", Now, null, "success", [], pass);

        private static Sample SampleOf(double cores = 1, double available = 24, double memory = ReferenceMemory, double? inFlight = 0.5,
            double pointsPerSecond = 10000, double dropped = 0, double queue = 5000, double insertP95 = 0.05,
            IReadOnlyList<TableGrowth>? growth = null, double diskFree = 900e9, double diskTotal = 1000e9)
            => new(Now - TimeSpan.FromSeconds(5),
                new PostgresSample(true, 0.01, 1e6, 70, 0, 0, null, Rules: 50, Services: 10),
                new ClickHouseSample(true, cores, 2e9, new Dictionary<string, long> { ["platform_reader"] = 2 },
                    [new FinishedQueries("otel_writer", "Insert", 100, 0, insertP95)], [("default", diskFree, diskTotal)], [("otel_traces", 40e9, 1e9)],
                    available, inFlight, [new CallerQueries("juice:api:/telemetry/logs", 20, 0.8), new CallerQueries("juice:slos", 30, 3)],
                    growth ?? [new TableGrowth("otel_traces", 4e9, false, 30)], memory),
                new CollectorSample(true, 0.01,
                    [new SignalFlow("spans", 1e6, 0, 0, 1000, 0, 0), new SignalFlow("points", 1e7, 0, dropped, pointsPerSecond, 0, dropped),
                        new SignalFlow("logs", 1e6, 0, 0, 1000, 0, 0)],
                    [new ExportQueue("clickhouse/metrics", queue, 200000), new ExportQueue("clickhouse/traces", 0, 200000)]));

        [Fact]
        public void The_collector_page_counts_the_tenants_receivers_and_every_exporters_failed_sends_and_queues()
        {
            var (signals, queues) = CollectorMetrics.Parse("""
                # HELP otelcol_receiver_accepted_spans Number of spans successfully pushed into the pipeline.
                otelcol_receiver_accepted_spans_total{receiver="otlp",transport="http"} 1500
                otelcol_receiver_accepted_spans_total{receiver="otlp",transport="grpc"} 500
                otelcol_receiver_accepted_metric_points{receiver="otlp/platform",transport="http"} 9999
                otelcol_receiver_accepted_metric_points{receiver="prometheus/self",transport="http"} 7777
                otelcol_receiver_accepted_metric_points{receiver="host_metrics",transport=""} 300
                otelcol_receiver_refused_log_records{receiver="otlp",transport="http"} 4
                otelcol_receiver_refused_metric_points{receiver="otlp/platform",transport="http"} 8
                otelcol_exporter_enqueue_failed_metric_points{exporter="clickhouse/metrics"} 12948
                otelcol_exporter_send_failed_metric_points{exporter="clickhouse/metrics"} 52
                otelcol_exporter_queue_size{data_type="metrics",exporter="clickhouse/metrics"} 196052
                otelcol_exporter_queue_capacity{data_type="metrics",exporter="clickhouse/metrics"} 200000
                otelcol_exporter_queue_capacity{data_type="logs",exporter="clickhouse/logs"} 200000
                """);

            var by = signals.ToDictionary(s => s.Signal);
            Assert.Equal(2000, by["spans"].Accepted);
            Assert.Equal(300, by["points"].Accepted);   // the platform's own pipeline isn't the tenant's load
            // The enqueue failures are the receivers' refusals, not counted twice; the platform's own refused points are lost, not the tenant's.
            Assert.Equal(60, by["points"].Dropped);
            Assert.Equal(0, by["points"].Refused);
            Assert.Equal(4, by["logs"].Refused);
            Assert.Equal([new ExportQueue("clickhouse/logs", 0, 200000), new ExportQueue("clickhouse/metrics", 196052, 200000)], queues);
        }

        /// <summary>#296: the token check's refusals are the 401s and UNAUTHENTICATEDs in the receivers' server metrics, whatever else they count.</summary>
        [Fact]
        public void The_collector_page_counts_the_refused_tokens()
        {
            Assert.Equal(12, CollectorMetrics.AuthRefusals("""
                http_server_request_duration_bucket{http_response_status_code="401",le="+Inf"} 10
                http_server_request_duration_count{http_response_status_code="200"} 900
                http_server_request_duration_count{http_response_status_code="401"} 10
                http_server_request_duration_count{http_response_status_code="413"} 3
                rpc_server_call_duration_count{rpc_response_status_code="OK"} 40
                rpc_server_call_duration_count{rpc_response_status_code="UNAUTHENTICATED"} 2
                otelcol_receiver_refused_log_records{receiver="otlp",transport="http"} 4
                """));
            Assert.Equal(0, CollectorMetrics.AuthRefusals("otelcol_receiver_accepted_spans_total{receiver=\"otlp\"} 5"));
        }

        /// <summary>#296: the sampler counts the refusals since its previous sample; the first sample is the base, a lower count a Collector restart.</summary>
        [Fact]
        public void Refused_tokens_are_counted_once_each_across_samples_and_restarts()
        {
            var counted = 0L;
            using var listener = new System.Diagnostics.Metrics.MeterListener();
            listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == WorkerPulse.MeterName && instrument.Name == "juice.security.refusals") l.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                var t = tags.ToArray();
                if (t.Contains(new("kind", "otlp.authenticate")) && t.Contains(new("reason", "invalid"))) Interlocked.Add(ref counted, value);
            });
            listener.Start();
            var sampler = new PlatformSampler(new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new ClickHouseOptions()), Options.Create(new PlatformOptions()), TimeProvider.System, NullLogger<PlatformSampler>.Instance);

            foreach (var total in new[] { 5d, 12, 12, 3 }) sampler.CountAuthRefusals(total);

            Assert.Equal(7 + 3, Interlocked.Read(ref counted));
        }

        [Fact]
        public void Rates_are_since_the_previous_sample_and_none_across_a_collector_restart()
        {
            IReadOnlyList<SignalFlow> before = [new SignalFlow("points", 1000, 0, 10)];
            var rated = Assert.Single(CollectorMetrics.WithRates([new SignalFlow("points", 4000, 0, 40)], before, 15));
            Assert.Equal((200d, 0d, 2d), (rated.AcceptedPerSecond!.Value, rated.RefusedPerSecond!.Value, rated.DroppedPerSecond!.Value));

            var restarted = Assert.Single(CollectorMetrics.WithRates([new SignalFlow("points", 50, 0, 0)], before, 15));
            Assert.Null(restarted.AcceptedPerSecond);
            Assert.Null(Assert.Single(CollectorMetrics.WithRates([new SignalFlow("points", 50, 0, 0)], null, null)).AcceptedPerSecond);
        }

        [Fact]
        public void Each_figure_has_its_level()
        {
            var overview = PlatformOverview.Build(
                Status(Worker("discovery", 30, 27), Worker("health", 30, 31), Worker("rules", 60, 1, state: "stale")),
                SampleOf(cores: 20, dropped: 5, queue: 190000, insertP95: 0.4), Now);

            Assert.Equal([PlatformOverview.Warn, PlatformOverview.Bad, PlatformOverview.Bad], overview.Workers.Select(w => w.Level));
            Assert.Equal(0.9, overview.Workers[0].Utilisation!.Value, 3);
            Assert.Equal(PlatformOverview.Bad, overview.Ingestion!.Signals.Single(s => s.Name == "points").Level);
            Assert.Equal(PlatformOverview.Ok, overview.Ingestion.Signals.Single(s => s.Name == "spans").Level);
            Assert.Equal(PlatformOverview.Bad, overview.Ingestion.Queues.Single(q => q.Exporter == "clickhouse/metrics").Level);
            Assert.Equal(PlatformOverview.Bad, overview.ClickHouse!.CpuLevel);        // 20 of 24 cores
            Assert.Equal(PlatformOverview.Bad, overview.ClickHouse.InsertLevel);      // past the 10× p95
            Assert.Equal(PlatformOverview.Warn, overview.ClickHouse.Reads.Single(r => r.Name == "juice:api:/telemetry/logs").Level);
            Assert.Equal(PlatformOverview.Ok, overview.ClickHouse.Reads.Single(r => r.Name == "juice:slos").Level);   // a worker: no search line
        }

        [Fact]
        public void The_disk_says_what_the_tables_need_at_their_retention_and_when_it_is_full()
        {
            var disk = PlatformOverview.Build(Status(), SampleOf(growth: [new TableGrowth("otel_traces", 4e9, false, 30), new TableGrowth("otel_metrics_sum", 8e9, true, 90)],
                diskFree: 120e9), Now).Disk!;
            Assert.Equal(12e9, disk.BytesPerDay);
            Assert.Equal(4e9 * 30 + 8e9 * 90, disk.NeedAtRetention);
            Assert.Equal(10, disk.DaysUntilFull);
            Assert.True(disk.Estimated);
            Assert.Equal(PlatformOverview.Warn, disk.Level);   // under a month
            Assert.Equal(PlatformOverview.Bad, PlatformOverview.Build(Status(), SampleOf(diskFree: 20e9), Now).Disk!.Level);

            Assert.Equal(new TableGrowth("t", 5, false, 30), PlatformSampler.TableGrowthOf("t", 5, 86000, 9, 7200, 30));
            // Yesterday's rows span two hours (ingestion started at 22:00): scaled to a day, and an estimate.
            Assert.Equal(new TableGrowth("t", 43200, true, 30), PlatformSampler.TableGrowthOf("t", 3600, 7200, 9, 7200, 30));
            Assert.Equal(new TableGrowth("t", 86400, true, 30), PlatformSampler.TableGrowthOf("t", 0, 0, 7200, 7200, 30));
            Assert.Null(PlatformSampler.TableGrowthOf("t", 0, 0, 100, 600, 30).BytesPerDay);   // under an hour of today: no estimate yet
        }

        [Fact]
        public void A_full_queue_is_red_even_where_the_calibrations_queues_sum_went_past_one()
        {
            // Review of milestone 6: the calibration's queue was the three queues' sum (1.05 of one bound at 10×), so one queue against it never reached red. The panel
            // judges each queue against its own bound.
            var overview = PlatformOverview.Build(Status(), SampleOf(queue: 200000), Now);
            Assert.Equal(PlatformOverview.Bad, overview.Ingestion!.Queues.Single(q => q.Exporter == "clickhouse/metrics").Level);
        }

        [Fact]
        public void A_queue_without_a_bound_on_the_page_is_unknown_not_a_failed_answer()
        {
            var sample = SampleOf();
            sample = sample with { Collector = sample.Collector! with { Queues = [new ExportQueue("clickhouse/metrics", 50, 0)] } };
            var overview = PlatformOverview.Build(Status(), sample, Now);

            Assert.Equal(PlatformOverview.Unknown, overview.Ingestion!.Queues.Single().Level);
            System.Text.Json.JsonSerializer.Serialize(overview);   // no NaN or infinity to refuse
        }

        [Fact]
        public void Tables_that_reach_their_retention_before_the_disk_is_full_dont_count_down_to_full()
        {
            // 40 GB of traces on disk, 4 GB a day, 30 days: 80 GB still to grow, and 100 GB free. The disk never fills.
            var disk = PlatformOverview.Build(Status(), SampleOf(diskFree: 100e9), Now).Disk!;
            Assert.Null(disk.DaysUntilFull);
            Assert.Equal(PlatformOverview.Ok, disk.Level);
        }

        [Fact]
        public void An_old_sample_shows_no_figures_but_the_workers()
        {
            var overview = PlatformOverview.Build(Status(Worker("slos", 30, 3)), SampleOf(), Now + TimeSpan.FromMinutes(5));
            Assert.Null(overview.ClickHouse);
            Assert.Null(overview.Ingestion);
            Assert.Null(overview.Disk);
            Assert.Single(overview.Workers);
        }

        [Fact]
        public void A_workers_pass_time_is_a_moving_mean_of_its_recent_passes()
        {
            var worker = $"pulse-{Guid.NewGuid():N}";
            using var stopping = new CancellationTokenSource();
            WorkerPulse.Register(worker, TimeSpan.FromSeconds(30), stopping: stopping.Token);
            using (var pass = WorkerPulse.Begin(worker)) { pass.Succeeded(); }
            var first = WorkerPulse.Snapshot().Single(w => w.Worker == worker).PassSeconds;
            Assert.NotNull(first);
            using (var pass = WorkerPulse.Begin(worker)) { Thread.Sleep(200); pass.Succeeded(); }
            var second = WorkerPulse.Snapshot().Single(w => w.Worker == worker).PassSeconds!.Value;
            // One 0.2 s pass after a near-zero one: a fifth of the way there.
            Assert.InRange(second, first!.Value + 0.03, first.Value + 0.1);
            stopping.Cancel();
            Assert.Null(WorkerPulse.Snapshot().SingleOrDefault(w => w.Worker == worker)?.PassSeconds);
        }

        /// <summary>The sampler reads the Collector's metrics page and ClickHouse's figures for the panel, on the running stack.</summary>
        [Fact]
        public async Task The_sampler_reads_the_collectors_flow_and_clickhouses_growth_Async()
        {
            LocalStack.RequireAvailable();
            var ct = TestContext.Current.CancellationToken;
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var services = PlatformServices.Build(database);
            var sampler = new PlatformSampler(services.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new ClickHouseOptions { MonitorConnectionString = LocalStack.ClickHouseMonitor, CaFile = LocalStack.CaFile }),
                Options.Create(new PlatformOptions { TenantKey = LocalStack.TenantKey }), TimeProvider.System, NullLogger<PlatformSampler>.Instance,
                Options.Create(new TelemetryOptions { CollectorHealthUrl = "http://127.0.0.1:13133/", CollectorMetricsUrl = "http://127.0.0.1:8888/metrics" }));

            var first = await sampler.SampleOnceAsync(ct);
            await Task.Delay(1000, ct);
            var second = await sampler.SampleOnceAsync(ct);

            var collector = Assert.IsType<CollectorSample>(second.Collector);
            Assert.True(collector.Up);
            Assert.Equal(["logs", "points", "spans"], collector.Signals!.Select(s => s.Signal).Order());
            Assert.All(collector.Signals!, s => Assert.NotNull(s.AcceptedPerSecond));
            Assert.Contains(collector.Queues!, q => q.Exporter == "clickhouse/metrics" && q.Capacity == 200000);
            Assert.Null(first.Collector!.Signals!.First().AcceptedPerSecond);

            var clickHouse = Assert.IsType<ClickHouseSample>(second.ClickHouse);
            Assert.True(clickHouse.CoresAvailable > 0);
            Assert.True(clickHouse.MemoryTotal > 0);
            Assert.True(clickHouse.InsertsInFlight >= 0);
            Assert.NotNull(clickHouse.Callers);
            Assert.Contains(clickHouse.Growth!, g => g.Name == "otel_traces" && g.RetentionDays is > 0);
            // The exporter's DateTime64 time columns give its parts a time range, so a day's span is known (not 0) once a day has data.
            Assert.True(await LocalStack.ClickHouseAsync(
                "SELECT count() FROM system.parts WHERE active AND database = 'otel' AND table = 'otel_traces' AND toUnixTimestamp(max_time) > 0") != "0");
            Assert.True(second.Postgres.Services >= 0);
        }

        /// <summary>
        /// Gate 2: the Overview keeps working while ClickHouse is slow or down. It reads the heartbeats (PostgreSQL) and the last sample,
        /// never ClickHouse itself: with ClickHouse hanging, it answers at once, with the workers, and without ClickHouse's figures.
        /// </summary>
        [Fact]
        public async Task The_overview_answers_at_once_with_the_workers_while_clickhouse_hangs_Async()
        {
            LocalStack.RequireAvailable();
            var ct = TestContext.Current.CancellationToken;
            using var hang = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            hang.Start();
            var port = ((IPEndPoint)hang.LocalEndpoint).Port;
            // The API's sampler and workers keep connecting while the test runs: accepted from another thread, held until the end.
            var accepted = new System.Collections.Concurrent.ConcurrentBag<System.Net.Sockets.TcpClient>();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var accepting = Task.Run(async () =>
            {
                try { while (true) accepted.Add(await hang.AcceptTcpClientAsync(stop.Token)); }
                catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or System.Net.Sockets.SocketException) { }
            }, CancellationToken.None);
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: new Dictionary<string, string>
            {
                ["ClickHouse:MonitorConnectionString"] = $"Host=127.0.0.1;Port={port};Username=nobody;Password=x",
                ["ClickHouse:ConnectionString"] = $"Host=127.0.0.1;Port={port};Username=nobody;Password=x",
            });
            using var client = factory.CreateClient();
            var token = await LocalStack.TokenAsync("erin");
            await new HeartbeatWriter(factory.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<HeartbeatWriter>.Instance).WriteOnceAsync(ct);

            // The host's first authenticated request fetches the IdP's keys and warms up: not what this times.
            (await ApiTests.Get(client, "/api/v1/tenants", token)).Dispose();

            // While the first sample is still waiting on ClickHouse, and after it gave up: an answer each time, in well under the sample's timeout.
            for (var i = 0; i < 2; i++)
            {
                var started = System.Diagnostics.Stopwatch.StartNew();
                var overview = await ApiTests.JsonAsync(await ApiTests.Get(client, "/api/v1/platform/overview", token));
                Assert.True(started.Elapsed < TimeSpan.FromSeconds(3), $"took {started.Elapsed}");
                Assert.NotEmpty(overview.GetProperty("workers").EnumerateArray());
                Assert.Equal(System.Text.Json.JsonValueKind.Null, overview.GetProperty("clickHouse").ValueKind);
                if (i == 0) await Task.Delay(PlatformSampler.Timeout + TimeSpan.FromSeconds(2), ct);
            }
            await stop.CancelAsync();
            hang.Stop();
            await accepting;
            foreach (var c in accepted) c.Dispose();
        }

        [Fact]
        public async Task The_overview_is_for_operators_of_this_deployment_Async()
        {
            LocalStack.RequireAvailable();
            var ct = TestContext.Current.CancellationToken;
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: new Dictionary<string, string>
            {
                ["ClickHouse:MonitorConnectionString"] = LocalStack.ClickHouseMonitor,
                ["ClickHouse:CaFile"] = LocalStack.CaFile,
            });
            using var client = factory.CreateClient();
            for (var i = 0; i < 100 && factory.Services.GetRequiredService<PlatformSampler>().Latest is null; i++) await Task.Delay(100, ct);

            using (var viewer = await ApiTests.Get(client, "/api/v1/platform/overview", await LocalStack.TokenAsync("victor")))
            {
                Assert.Equal(HttpStatusCode.Forbidden, viewer.StatusCode);
            }
            // The tenant tells the Console whether to ask at all, so a viewer's Overview never gets the 403.
            static bool CanOperate(System.Text.Json.JsonElement tenants) => tenants.GetProperty("items")[0].GetProperty("canOperate").GetBoolean();
            Assert.False(CanOperate(await ApiTests.JsonAsync(await ApiTests.Get(client, "/api/v1/tenants", await LocalStack.TokenAsync("victor")))));
            Assert.True(CanOperate(await ApiTests.JsonAsync(await ApiTests.Get(client, "/api/v1/tenants", await LocalStack.TokenAsync("erin")))));
            var overview = await ApiTests.JsonAsync(await ApiTests.Get(client, "/api/v1/platform/overview", await LocalStack.TokenAsync("erin")));
            // The capacity view is the capacity module's (/capacity/platform): the core's overview carries none.
            Assert.False(overview.TryGetProperty("capacity", out _));
            Assert.True(overview.GetProperty("clickHouse").GetProperty("coresAvailable").GetDouble() > 0);
            Assert.True(overview.GetProperty("disk").GetProperty("total").GetDouble() > 0);
        }
    }
}
