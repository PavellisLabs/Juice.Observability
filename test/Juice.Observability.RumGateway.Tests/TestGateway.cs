using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using System.Text.Json;
using Juice.Observability.Rum.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;

namespace Juice.Observability.RumGateway.Tests
{
    /// <summary>A Gateway in memory over a snapshot and token file of its own, with a fake RUM Collector and a clock the test moves.</summary>
    internal sealed class TestGateway : IAsyncDisposable
    {
        public const string Origin = "https://app.example.com";
        public const string Chrome = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

        public readonly string Key = NewKey();
        public readonly Guid SourceId = Guid.NewGuid();
        public readonly string Dir = Directory.CreateTempSubdirectory("rum-gateway-").FullName;
        public readonly FakeCollector Collector = new();
        public readonly ManualClock Clock = new();
        public readonly WebApplicationFactory<Program> Factory;
        public readonly HttpClient Client;

        public TestGateway(Func<TestGateway, RumSnapshotRegistration>? registration = null, string knownProxies = "", TimeSpan? poll = null)
        {
            WriteSnapshot(registration?.Invoke(this) ?? Registration());
            WriteToken(NewToken());
            Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            {
                b.UseSetting("RumGateway:SnapshotPath", SnapshotPath);
                b.UseSetting("RumGateway:TokenFile", Path.Combine(Dir, "gateway-token"));
                b.UseSetting("RumGateway:CollectorEndpoint", "https://rum-collector.test:4321");
                b.UseSetting("RumGateway:KnownProxies", knownProxies);
                b.UseSetting("RumGateway:PollInterval", (poll ?? TimeSpan.FromHours(1)).ToString());
                b.ConfigureTestServices(s =>
                {
                    s.AddSingleton<TimeProvider>(Clock);
                    s.AddHttpClient(Forwarder.ClientName).ConfigurePrimaryHttpMessageHandler(() => Collector);
                });
            });
            Client = Factory.CreateClient();
        }

        public string SnapshotPath => Path.Combine(Dir, "snapshot.json");

        public RumSnapshotRegistration Registration(IReadOnlyList<string>? keys = null, IReadOnlyList<string>? origins = null, int perKey = 1000, int perClient = 6000,
            IReadOnlyList<string>? query = null, string service = "web", Guid? sourceId = null)
            => new(sourceId ?? SourceId, "shop", service, "production", "internal", keys ?? [Key], origins ?? [Origin], query ?? ["page", "lang"],
                1.0, 30, perKey, perClient, []);

        public void WriteSnapshot(params RumSnapshotRegistration[] registrations)
            => WriteSnapshotText(JsonSerializer.Serialize(new RumSnapshot(1, DateTimeOffset.UtcNow, registrations), JsonSerializerOptions.Web));

        /// <summary>Written as the API does (temp file, then rename), and read at once.</summary>
        public void WriteSnapshotText(string text)
        {
            File.WriteAllText(SnapshotPath + ".tmp", text);
            File.Move(SnapshotPath + ".tmp", SnapshotPath, overwrite: true);
            Refresh();
        }

        public void Refresh() => Factory?.Services.GetRequiredService<SnapshotStore>().Refresh();

        public string NewToken() => $"jot_{Guid.NewGuid():N}_{Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))}";

        public void WriteToken(string token)
        {
            var path = Path.Combine(Dir, "gateway-token");
            File.WriteAllText(path + ".tmp", token + "\n");
            // Windows refuses to replace a file the Gateway is reading (Linux, where the API writes it, does not): wait the read out (#449).
            for (var attempt = 1; ; attempt++)
            {
                try { File.Move(path + ".tmp", path, overwrite: true); return; }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException && attempt < 50) { Thread.Sleep(20); }
            }
        }

        public static string NewKey() => "jrk_" + Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

        public Task<HttpResponseMessage> PostAsync(string body, string signal = "traces", string? key = null, string? origin = Origin, string userAgent = Chrome,
            string contentType = "application/json", Action<HttpRequestMessage>? edit = null)
            => SendAsync(HttpMethod.Post, new ByteArrayContent(Encoding.UTF8.GetBytes(body)), signal, key, origin, userAgent, contentType, edit);

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, HttpContent? content, string signal = "traces", string? key = null, string? origin = Origin,
            string userAgent = Chrome, string contentType = "application/json", Action<HttpRequestMessage>? edit = null)
        {
            using var request = new HttpRequestMessage(method, $"/v1/rum/{key ?? Key}/{signal}") { Content = content };
            if (content is not null) content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
            if (origin is not null) request.Headers.TryAddWithoutValidation("Origin", origin);
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            edit?.Invoke(request);
            return await Client.SendAsync(request, TestContext.Current.CancellationToken);
        }

        /// <summary>A request with headers set raw and a peer address, as the socket would give them.</summary>
        public Task<HttpContext> RawAsync(string body, IPAddress? peer = null, string? origin = Origin, string? forwardedFor = null, string? key = null, Stream? stream = null)
            => Factory.Server.SendAsync(c =>
            {
                c.Request.Method = "POST";
                c.Request.Path = $"/v1/rum/{key ?? Key}/traces";
                c.Request.ContentType = "application/json";
                if (origin is not null) c.Request.Headers.Origin = origin;
                if (forwardedFor is not null) c.Request.Headers["X-Forwarded-For"] = forwardedFor;
                c.Request.Headers.UserAgent = Chrome;
                c.Request.Body = stream ?? new MemoryStream(Encoding.UTF8.GetBytes(body));
                c.Connection.RemoteIpAddress = peer ?? IPAddress.Parse("192.0.2.10");
            }, TestContext.Current.CancellationToken);

        public ExportTraceServiceRequest LastTraces() => ExportTraceServiceRequest.Parser.ParseFrom(Collector.Requests.Last().Body);

        public ExportLogsServiceRequest LastLogs() => ExportLogsServiceRequest.Parser.ParseFrom(Collector.Requests.Last().Body);

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Factory.DisposeAsync();
            Directory.Delete(Dir, recursive: true);
        }

        // ── payloads ──

        public static string Attr(string key, string value) => $$$"""{"key":"{{{key}}}","value":{"stringValue":{{{JsonSerializer.Serialize(value)}}}}}""";

        public static string Span(string attributes = "", string name = "documentLoad", DateTimeOffset? at = null)
            => $$"""{"traceId":"{{Hex(16)}}","spanId":"{{Hex(8)}}","name":{{JsonSerializer.Serialize(name)}},"kind":3,"startTimeUnixNano":"{{Nanos(at)}}","endTimeUnixNano":"{{Nanos((at ?? ManualClock.Start).AddSeconds(1))}}","attributes":[{{attributes}}]}""";

        public static string Traces(string spans, string resource = "", string scope = """{"name":"@opentelemetry/instrumentation-fetch"}""")
            => $$"""{"resourceSpans":[{"resource":{"attributes":[{{resource}}]},"scopeSpans":[{"scope":{{scope}},"spans":[{{spans}}]}]}]}""";

        public static string Logs(string attributes, string body = "", string eventName = RumAttributes.ErrorEvent, DateTimeOffset? at = null)
            => $$"""{"resourceLogs":[{"resource":{"attributes":[]},"scopeLogs":[{"scope":{"name":"rum"},"logRecords":[{"timeUnixNano":"{{Nanos(at)}}","eventName":"{{eventName}}","severityNumber":17,"body":{"stringValue":{{JsonSerializer.Serialize(body)}}},"attributes":[{{attributes}}]}]}]}]}""";

        /// <summary>Unix nanoseconds; by default the test clock's start, inside the Gateway's time window.</summary>
        public static string Nanos(DateTimeOffset? at) => ((ulong)((at ?? ManualClock.Start) - DateTimeOffset.UnixEpoch).Ticks * 100).ToString(System.Globalization.CultureInfo.InvariantCulture);

        public static string Hex(int bytes) => Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(bytes));
    }

    /// <summary>The RUM Collector: records what it gets and answers <see cref="Status"/>, or fails the connection when <see cref="Down"/>.</summary>
    internal sealed class FakeCollector : HttpMessageHandler
    {
        public readonly ConcurrentQueue<(string Path, string? Authorization, string? ContentType, byte[] Body)> Requests = new();
        public HttpStatusCode Status = HttpStatusCode.OK;
        public bool Down;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Down) throw new HttpRequestException("connection refused");
            Requests.Enqueue((request.RequestUri!.AbsolutePath, request.Headers.Authorization?.ToString(), request.Content?.Headers.ContentType?.MediaType,
                await request.Content!.ReadAsByteArrayAsync(cancellationToken)));
            return new HttpResponseMessage(Status);
        }

        // HttpMessageHandler's own Send throws: a real socket handler serves both paths.
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            => SendAsync(request, cancellationToken).GetAwaiter().GetResult();
    }

    internal sealed class ManualClock : TimeProvider
    {
        public static readonly DateTimeOffset Start = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);
        public DateTimeOffset Now = Start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>What the Gateway's counters record while it is alive (every test's: filter by the source id).</summary>
    internal sealed class Recorded : IDisposable
    {
        private readonly MeterListener _listener = new();
        public readonly ConcurrentQueue<(string Instrument, long Value, Dictionary<string, string?> Tags)> Measurements = new();

        public Recorded()
        {
            _listener.InstrumentPublished = (i, l) => { if (i.Meter.Name == GatewayMetrics.MeterName) l.EnableMeasurementEvents(i); };
            _listener.SetMeasurementEventCallback<long>((i, value, tags, _) =>
                Measurements.Enqueue((i.Name, value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value?.ToString()))));
            _listener.Start();
        }

        public long Dropped(string reason) => Measurements.Where(m => m.Instrument == "juice.rum.gateway.dropped" && m.Tags["reason"] == reason).Sum(m => m.Value);

        public long Refusals(string reason, Guid source) => Measurements
            .Where(m => m.Instrument == "juice.security.refusals" && m.Tags["reason"] == reason && m.Tags["juice.source.id"] == source.ToString("N")).Sum(m => m.Value);

        public void Dispose() => _listener.Dispose();
    }
}
