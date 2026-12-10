using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Juice.Observability.Api.Endpoints;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Juice.Observability.Tests.ApiTests;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// The service Operations tab's groups (W-86): every entry span is a request, a message or background work; RabbitMQ.Client's
    /// <c>deliver</c> folds into the Juice process span with its message id, inside one tenant and service; <c>entry=true</c> traces.
    /// </summary>
    public class TelemetryOperationGroupsTests
    {
        private const string Juice = "Juice", Rabbit = "RabbitMQ.Client.Subscriber";
        private readonly string _run = Guid.NewGuid().ToString("N")[..8];
        private readonly DateTimeOffset _at = DateTimeOffset.UtcNow.AddMinutes(-2);

        [Fact]
        public async Task Operations_split_into_requests_messages_and_background()
        {
            LocalStack.RequireAvailable();
            var service = Name("groups");
            var (trace, process) = (Otlp.TraceId(), Otlp.SpanId());
            await SendAsync(service, null,
                Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "GET /orders", Otlp.Server, _at),
                Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "SELECT outbox", Otlp.Client, _at),
                Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "postgresql", Otlp.Client, _at),
                Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "Poll", Otlp.Internal, _at),
                Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "send x", Otlp.Producer, _at));
            await SendAsync(service, Juice,
                Otlp.Span(trace, process, null, "process q", Otlp.Consumer, _at, ("messaging.message.id", Name("m"))),
                Otlp.Span(trace, Otlp.SpanId(), process, "deliver rabbitmq", Otlp.Internal, _at, ("juice.component", "outbox")));
            await using var api = await StartAsync(service, 7);

            var groups = (await api.OperationsAsync(service)).ToDictionary(o => o.GetProperty("name").GetString()!, o => o.GetProperty("group").GetString());
            Assert.Equal(new Dictionary<string, string?>
            {
                ["GET /orders"] = "request", ["process q"] = "message", ["deliver rabbitmq"] = "message", ["SELECT outbox"] = "background",
                ["postgresql"] = "background", ["Poll"] = "background", ["send x"] = "background",
            }, groups);
        }

        [Fact]
        public async Task A_rabbitmq_deliver_is_folded_into_the_juice_process_span_with_its_message_id()
        {
            LocalStack.RequireAvailable();
            var (service, id) = (Name("fold"), Name("m"));
            await SendAsync(service, Rabbit, Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "deliver q", Otlp.Consumer, _at, ("messaging.message.id", id)));
            await SendAsync(service, Juice, Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "process q", Otlp.Consumer, _at, ("messaging.message.id", id)));
            await using var api = await StartAsync(service, 2);

            Assert.Equal([("process q", 1L)], Counts(await api.OperationsAsync(service)));
        }

        [Fact]
        public async Task A_rabbitmq_deliver_without_a_juice_process_still_counts()
        {
            LocalStack.RequireAvailable();
            var service = Name("alone");
            await SendAsync(service, Rabbit, Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "deliver q", Otlp.Consumer, _at, ("messaging.message.id", Name("m"))));
            await using var api = await StartAsync(service, 1);

            Assert.Equal([("deliver q", 1L)], Counts(await api.OperationsAsync(service)));
        }

        [Fact]
        public async Task A_failed_transport_span_is_never_folded()
        {
            LocalStack.RequireAvailable();
            var (service, id) = (Name("failed"), Name("m"));
            await SendAsync(service, Rabbit, Otlp.Failed(Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "deliver q", Otlp.Consumer, _at, ("messaging.message.id", id))));
            await SendAsync(service, Juice, Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "process q", Otlp.Consumer, _at, ("messaging.message.id", id)));
            await using var api = await StartAsync(service, 2);

            var operations = await api.OperationsAsync(service);
            Assert.Equal([("deliver q", 1L), ("process q", 1L)], Counts(operations).Order());
            Assert.Equal(1.0, operations.Single(o => o.GetProperty("name").GetString() == "deliver q").GetProperty("errorRate").GetDouble());
            var points = await api.StatsAsync(service, null);
            Assert.Equal(2d / 60, points.Sum(p => p.GetProperty("messagesPerSecond").GetDouble()), 6);
            Assert.Contains(points, p => p.GetProperty("errorRate").GetDouble() > 0);
        }

        [Fact]
        public async Task An_empty_message_id_never_folds()
        {
            LocalStack.RequireAvailable();
            var service = Name("empty-id");
            await SendAsync(service, Rabbit, Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "deliver q", Otlp.Consumer, _at, ("messaging.message.id", "")));
            await SendAsync(service, Juice, Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "process q", Otlp.Consumer, _at, ("messaging.message.id", "")));
            await using var api = await StartAsync(service, 2);

            Assert.Equal([("deliver q", 1L), ("process q", 1L)], Counts(await api.OperationsAsync(service)).Order());
        }

        [Fact]
        public async Task The_fold_stays_inside_the_service()
        {
            LocalStack.RequireAvailable();
            var (x, y, id) = (Name("svc-x"), Name("svc-y"), Name("m"));
            await SendAsync(x, Juice, Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "process q", Otlp.Consumer, _at, ("messaging.message.id", id)));
            await SendAsync(y, Rabbit, Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "deliver q", Otlp.Consumer, _at, ("messaging.message.id", id)));
            await LocalStack.WaitForSpansAsync(x, 1);
            await using var api = await StartAsync(y, 1);

            Assert.Equal([("deliver q", 1L)], Counts(await api.OperationsAsync(y)));
        }

        [Fact]
        public async Task The_fold_stays_inside_the_tenant()
        {
            LocalStack.RequireAvailable();
            var (service, id, secret) = (Name("tenant"), Name("m"), $"secret deliver {_run}");
            // Another tenant's rows under the same service name: a Juice process span with the same id, and a deliver of its own.
            await InsertSpanAsync("other-tenant", Otlp.TraceId(), service, "process q", "Consumer", Juice, id);
            await InsertSpanAsync("other-tenant", Otlp.TraceId(), service, secret, "Consumer", Rabbit, Name("other"));
            await SendAsync(service, Rabbit, Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "deliver q", Otlp.Consumer, _at, ("messaging.message.id", id)));
            await using var api = await StartAsync(service, 3);
            Guid foreign;
            await using (var db = api.Database.Context())
            {
                var other = db.Tenants.Add(new PlatformTenant { Key = Guid.NewGuid().ToString(), DisplayName = "other" }).Entity;
                foreign = db.Services.Add(new Service { TenantId = other.Id, Namespace = "", Name = service, FirstSeen = _at, LastSeen = _at }).Entity.Id;
                await db.SaveChangesAsync(Ct);
            }

            Assert.Equal([("deliver q", 1L)], Counts(await api.OperationsAsync(service)));
            Assert.Equal(HttpStatusCode.NotFound, (await api.Raw($"/telemetry/operations?serviceId={foreign}&{api.Window}")).StatusCode);
            Assert.Empty(await api.TracesAsync($"entry=true&operation={Uri.EscapeDataString(secret)}"));
        }

        [Fact]
        public async Task A_redelivered_message_counts_each_attempt()
        {
            LocalStack.RequireAvailable();
            var (service, id) = (Name("retry"), Name("m"));
            await SendAsync(service, Juice,
                Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "process q", Otlp.Consumer, _at, ("messaging.message.id", id)),
                Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "process q", Otlp.Consumer, _at, ("messaging.message.id", id)));
            await SendAsync(service, Rabbit, Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "deliver q", Otlp.Consumer, _at, ("messaging.message.id", id)));
            await using var api = await StartAsync(service, 3);

            Assert.Equal([("process q", 2L)], Counts(await api.OperationsAsync(service)));
        }

        [Fact]
        public async Task Background_never_pushes_requests_past_the_limit()
        {
            LocalStack.RequireAvailable();
            var service = Name("limit");
            // Each poll is busier than each request, so only the group order keeps the requests first.
            var requests = Enumerable.Range(0, 5).Select(i => Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, $"GET /r{i}", Otlp.Server, _at));
            var polls = Enumerable.Range(0, 600).Select(i => Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, $"SELECT {i % 300} FROM outbox", Otlp.Client, _at));
            await SendAsync(service, null, [.. requests, .. polls]);
            await using var api = await StartAsync(service, 605);

            var page = await api.Json($"/telemetry/operations?serviceId={api.Services[service]}&limit=5&{api.Window}");
            Assert.True(page.GetProperty("truncated").GetBoolean());
            Assert.Equal(Enumerable.Range(0, 5).Select(i => $"GET /r{i}"),
                page.GetProperty("items").EnumerateArray().Select(o => o.GetProperty("name").GetString()).Order(StringComparer.Ordinal));
        }

        [Fact]
        public async Task Service_stats_without_operation_exclude_background_and_count_folded_messages_once()
        {
            LocalStack.RequireAvailable();
            var (service, id) = (Name("stats"), Name("m"));
            await SendAsync(service, null,
                Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "GET /orders", Otlp.Server, _at),
                Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "SELECT outbox", Otlp.Client, _at),
                Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "Poll", Otlp.Internal, _at));
            await SendAsync(service, Juice, Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "process q", Otlp.Consumer, _at, ("messaging.message.id", id)));
            await SendAsync(service, Rabbit, Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "deliver q", Otlp.Consumer, _at, ("messaging.message.id", id)));
            await using var api = await StartAsync(service, 5);

            var points = await api.StatsAsync(service, null);
            Assert.Equal(1d / 60, points.Sum(p => p.GetProperty("requestsPerSecond").GetDouble()), 6);
            Assert.Equal(1d / 60, points.Sum(p => p.GetProperty("messagesPerSecond").GetDouble()), 6);
        }

        [Fact]
        public async Task Service_stats_for_a_background_operation_has_points()
        {
            LocalStack.RequireAvailable();
            var service = Name("bg-stats");
            await SendAsync(service, null,
                Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "GET /orders", Otlp.Server, _at),
                Otlp.Span(Otlp.TraceId(), Otlp.SpanId(), null, "SELECT outbox", Otlp.Client, _at));
            await using var api = await StartAsync(service, 2);

            var points = await api.StatsAsync(service, "SELECT outbox");
            Assert.NotEmpty(points);
            Assert.Equal(1d / 60, points.Sum(p => p.GetProperty("requestsPerSecond").GetDouble()), 6);
        }

        [Fact]
        public async Task A_juice_deliver_name_makes_a_message_only_in_its_own_service()
        {
            LocalStack.RequireAvailable();
            var (a, b, deliver) = (Name("deliver-a"), Name("deliver-b"), $"deliver x-{_run}");
            var (ta, tb, ra, rb) = (Otlp.TraceId(), Otlp.TraceId(), Otlp.SpanId(), Otlp.SpanId());
            // The same internal span name in two services: Juice's outbox in b, something else in a.
            await SendAsync(a, null, Otlp.Span(ta, ra, null, "GET /a", Otlp.Server, _at), Otlp.Span(ta, Otlp.SpanId(), ra, deliver, Otlp.Internal, _at));
            await SendAsync(b, null, Otlp.Span(tb, rb, null, "GET /b", Otlp.Server, _at));
            await SendAsync(b, Juice, Otlp.Span(tb, Otlp.SpanId(), rb, deliver, Otlp.Internal, _at));
            await LocalStack.WaitForSpansAsync(a, 2);
            await using var api = await StartAsync(b, 2);

            Assert.Equal([tb], await api.TracesAsync($"entry=true&operation={Uri.EscapeDataString(deliver)}"));
        }

        [Fact]
        public async Task Entry_traces_match_only_where_the_operation_is_the_entry_span()
        {
            LocalStack.RequireAvailable();
            var (service, operation) = (Name("entry"), $"SELECT x {_run}");
            var (t1, t2, root) = (Otlp.TraceId(), Otlp.TraceId(), Otlp.SpanId());
            await SendAsync(service, null,
                Otlp.Span(t1, Otlp.SpanId(), null, operation, Otlp.Client, _at),
                Otlp.Span(t2, root, null, "GET /orders", Otlp.Server, _at),
                Otlp.Span(t2, Otlp.SpanId(), root, operation, Otlp.Client, _at));
            await using var api = await StartAsync(service, 3);

            var query = $"serviceId={api.Services[service]}&operation={Uri.EscapeDataString(operation)}";
            Assert.Equal([t1], await api.TracesAsync($"{query}&entry=true"));
            Assert.Equal(new[] { t1, t2 }.Order(StringComparer.Ordinal), (await api.TracesAsync(query)).Order(StringComparer.Ordinal));
        }

        [Fact]
        public async Task Non_canonical_operation_names_round_trip()
        {
            LocalStack.RequireAvailable();
            var service = Name("names");
            string[] names = ["SELECT [a] FROM t WHERE b = 'x' AND c = '{y}' & #1 % 2 + 3\n\tLIMIT 1", "GET /Orders", "get /orders", new string('s', TelemetryEndpoints.MaxOperation)];
            var traces = names.Select(_ => Otlp.TraceId()).ToArray();
            var empty = Otlp.TraceId();
            await SendAsync(service, null, [.. names.Select((n, i) => Otlp.Span(traces[i], Otlp.SpanId(), null, n, Otlp.Client, _at)),
                Otlp.Span(empty, Otlp.SpanId(), null, "", Otlp.Client, _at)]);
            await using var api = await StartAsync(service, names.Length + 1);

            Assert.Equal(names.Append("").Order(StringComparer.Ordinal),
                (await api.OperationsAsync(service)).Select(o => o.GetProperty("name").GetString()!).Order(StringComparer.Ordinal));
            foreach (var (name, trace) in names.Zip(traces))
            {
                Assert.NotEmpty(await api.StatsAsync(service, name));
                Assert.Equal([trace], await api.TracesAsync($"serviceId={api.Services[service]}&entry=true&operation={Uri.EscapeDataString(name)}"));
            }
            // An empty operation is no filter: its trace is among the service's entry traces.
            Assert.Contains(empty, await api.TracesAsync($"serviceId={api.Services[service]}&entry=true&operation="));
            var tooLong = Uri.EscapeDataString(new string('s', TelemetryEndpoints.MaxOperation + 1));
            Assert.Equal(HttpStatusCode.BadRequest, (await api.Raw($"/telemetry/traces?operation={tooLong}&{api.Window}")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await api.Raw($"/telemetry/service-stats?serviceId={api.Services[service]}&operation={tooLong}&{api.Window}")).StatusCode);
        }

        [Fact]
        public async Task Entry_and_fold_work_without_a_trace_bounds_index_row()
        {
            LocalStack.RequireAvailable();
            var (service, id) = (Name("no-index"), Name("m"));
            var (process, deliver) = (Otlp.TraceId(), Otlp.TraceId());
            await InsertSpanAsync(LocalStack.TenantKey, process, service, "process q", "Consumer", Juice, id);
            await InsertSpanAsync(LocalStack.TenantKey, deliver, service, "deliver q", "Consumer", Rabbit, id);
            await LocalStack.ClickHouseAsync($"DELETE FROM otel.otel_traces_trace_id_ts WHERE TraceId IN ('{process}', '{deliver}')");
            Assert.Equal("0", await LocalStack.ClickHouseAsync($"SELECT count() FROM otel.otel_traces_trace_id_ts WHERE TraceId IN ('{process}', '{deliver}')"));
            await using var api = await StartAsync(service, 2);

            Assert.Equal([("process q", 1L)], Counts(await api.OperationsAsync(service)));
            Assert.Equal([process], await api.TracesAsync($"serviceId={api.Services[service]}&entry=true&operation=process%20q"));
        }

        // ─── helpers ───

        private string Name(string what) => $"opg-{_run}-{what}";

        private static List<(string?, long)> Counts(IEnumerable<JsonElement> operations)
            => operations.Select(o => (o.GetProperty("name").GetString(), o.GetProperty("count").GetInt64())).ToList();

        /// <summary>Spans of one service through the test Collector, under an instrumentation scope (the tests' own when null).</summary>
        private static Task SendAsync(string service, string? scope, params JsonObject[] spans)
        {
            var body = Otlp.Traces([("service.name", service)], spans);
            if (scope is not null) body["resourceSpans"]![0]!["scopeSpans"]![0]!["scope"]!["name"] = scope;
            return LocalStack.SendAsync("traces", body);
        }

        /// <summary>A consumer span written straight to ClickHouse: another tenant's, or one the exporter's trace index never saw.</summary>
        private Task InsertSpanAsync(string tenantKey, string trace, string service, string name, string kind, string scope, string messageId)
            => LocalStack.ClickHouseAsync($"""
                INSERT INTO otel.otel_traces (Timestamp, TraceId, SpanId, ServiceName, SpanName, SpanKind, StatusCode, ScopeName, SpanAttributes, ResourceAttributes)
                VALUES (now64(9) - INTERVAL 2 MINUTE, '{trace}', '{Otlp.SpanId()}', '{service}', '{name}', '{kind}', 'Ok', '{scope}',
                        map('messaging.message.id', '{messageId}'), map('juice.platform_tenant_id', '{tenantKey}'))
                """);

        /// <summary>Waits for the spans of <paramref name="service"/>, discovers them and starts the API.</summary>
        private async Task<Session> StartAsync(string service, int spans)
        {
            await LocalStack.WaitForSpansAsync(service, spans);
            var database = await LocalStack.CreateDatabaseAsync();
            await DiscoverAsync(database);
            var factory = new ApiFactory(database);
            var client = factory.CreateClient();
            var token = await LocalStack.TokenAsync("victor");
            var tenant = (await JsonAsync(await Get(client, "/api/v1/tenants", token))).GetProperty("items")[0].GetProperty("id").GetGuid();
            await using var db = database.Context();
            var services = await db.Services.Where(s => s.Name.StartsWith($"opg-{_run}-")).ToDictionaryAsync(s => s.Name, s => s.Id, Ct);
            var window = $"from={Uri.EscapeDataString(_at.AddMinutes(-5).ToString("O"))}&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.ToString("O"))}";
            return new Session(database, factory, client, token, tenant, services, window);
        }

        private sealed class Session(ScratchDatabase database, ApiFactory factory, HttpClient client, string token, Guid tenant,
            IReadOnlyDictionary<string, Guid> services, string window) : IAsyncDisposable
        {
            public ScratchDatabase Database => database;
            public IReadOnlyDictionary<string, Guid> Services => services;
            public string Window => window;

            public Task<HttpResponseMessage> Raw(string path) => Get(client, $"/api/v1/tenants/{tenant}{path}", token);

            public async Task<JsonElement> Json(string path) => await JsonAsync(await Raw(path));

            public async Task<List<JsonElement>> OperationsAsync(string service)
                => [.. (await Json($"/telemetry/operations?serviceId={services[service]}&{window}")).GetProperty("items").EnumerateArray()];

            public async Task<List<JsonElement>> StatsAsync(string service, string? operation)
                => [.. (await Json($"/telemetry/service-stats?serviceId={services[service]}&stepSeconds=60&{window}"
                    + (operation is null ? "" : $"&operation={Uri.EscapeDataString(operation)}"))).GetProperty("points").EnumerateArray()];

            public async Task<List<string>> TracesAsync(string query)
                => [.. (await Json($"/telemetry/traces?{query}&{window}")).GetProperty("items").EnumerateArray().Select(t => t.GetProperty("traceId").GetString()!)];

            public async ValueTask DisposeAsync()
            {
                client.Dispose();
                await factory.DisposeAsync();
                await database.DisposeAsync();
            }
        }

        private static Task DiscoverAsync(ScratchDatabase database)
        {
            var services = new ServiceCollection()
                .AddDbContext<PlatformDbContext>(o => PlatformDbContext.Configure(o, database.ConnectionString))
                .BuildServiceProvider();
            return new DiscoveryRunner(services.GetRequiredService<IServiceScopeFactory>(),
                new ClickHouseTelemetrySource(Options.Create(new ClickHouseOptions { ConnectionString = LocalStack.ClickHouseReader, CaFile = LocalStack.CaFile })),
                Options.Create(new DiscoveryOptions { Lag = TimeSpan.Zero, InitialLookback = TimeSpan.FromMinutes(30) }),
                Options.Create(new PlatformOptions { TenantKey = LocalStack.TenantKey }), TimeProvider.System,
                NullLogger<DiscoveryRunner>.Instance).RunOnceAsync(Ct);
        }
    }
}
