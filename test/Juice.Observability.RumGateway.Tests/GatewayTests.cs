using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Juice.Observability.Rum.Contracts;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using static Juice.Observability.RumGateway.Tests.TestGateway;

namespace Juice.Observability.RumGateway.Tests
{
    /// <summary>The Gateway's request path (spec rum-1 §3.3): who is admitted, how much, and what reaches the RUM Collector.</summary>
    public class GatewayTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly string OneSpan = Traces(Span());

        [Fact]
        public async Task Healthz_200_and_other_paths_404()
        {
            await using var gateway = new TestGateway();
            using var health = await gateway.Client.GetAsync("/healthz", Ct);
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            foreach (var path in new[] { $"/v1/rum/{gateway.Key}/metrics", $"/v1/rum/{gateway.Key}", "/v1/rum/x", "/v1/traces" })
            {
                using var post = await gateway.Client.PostAsync(path, new StringContent(OneSpan), Ct);
                Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
            }
            using var get = await gateway.Client.GetAsync($"/v1/rum/{gateway.Key}/traces", Ct);
            Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
            using var ok = await gateway.PostAsync(OneSpan);
            Assert.Equal(HttpStatusCode.Accepted, ok.StatusCode);
            Assert.Equal("", await ok.Content.ReadAsStringAsync(Ct));
        }

        [Fact]
        public async Task Unknown_revoked_and_malformed_key_all_403_same_body()
        {
            var revoked = NewKey();
            await using var gateway = new TestGateway(g => g.Registration(keys: [g.Key, revoked]));
            using (var before = await gateway.PostAsync(OneSpan, key: revoked)) Assert.Equal(HttpStatusCode.Accepted, before.StatusCode);
            gateway.WriteSnapshot(gateway.Registration());   // revoked: the API lists active keys only

            var answers = new List<(HttpStatusCode, string, string)>();
            foreach (var (key, origin) in new[] { (NewKey(), Origin), (revoked, Origin), ("jrk_" + Hex(16).ToUpperInvariant(), Origin), ("jrk_123", Origin),
                         ("not-a-key", Origin), (gateway.Key, "https://evil.example.com"), (gateway.Key, null) })
            {
                using var response = await gateway.PostAsync(OneSpan, key: key, origin: origin);
                answers.Add((response.StatusCode, await response.Content.ReadAsStringAsync(Ct),
                    string.Join(',', response.Headers.Concat(response.Content.Headers).Select(h => h.Key).Order())));
            }
            Assert.All(answers, a => Assert.Equal((HttpStatusCode.Forbidden, "", answers[0].Item3), a));
            Assert.DoesNotContain("Access-Control", answers[0].Item3);
            Assert.Single(gateway.Collector.Requests);
        }

        [Fact]
        public async Task Origin_vectors_refuse_and_accept()
        {
            await using var gateway = new TestGateway(g => g.Registration(origins: ["https://app.example.com", "https://xn--bcher-kva.example", "http://localhost:4200"]));
            foreach (var (origin, admitted) in new (string?, bool)[]
                     {
                         ("https://app.example.com", true), ("https://APP.Example.com", true), ("https://app.example.com:443", true), ("https://app.example.com/", true),
                         ("https://bücher.example", true), ("http://localhost:4200", true),
                         ("http://app.example.com", false), ("https://app.example.com:8443", false), ("null", false), (null, false), ("", false),
                         ("https://app.example.evil.com", false), ("https://evil.com#https://app.example.com", false), ("https://app.example.com\r\nX: y", false),
                         ("https://app.example.com\n", false), ("https://app.example.com, https://app.example.com", false), ("*", false),
                     })
            {
                var context = await gateway.RawAsync(OneSpan, origin: origin);
                Assert.True((context.Response.StatusCode == 202) == admitted, $"{origin}: {context.Response.StatusCode}");
            }

            // The shared vectors: an origin is admitted exactly when it normalizes to the registered one.
            foreach (var vector in JsonNode.Parse(File.ReadAllText(Repo.Path("src", "Juice.Observability.Rum.Contracts", "Vectors", "origins.json")))!.AsArray())
            {
                var input = (string)vector!["input"]!;
                var expected = (string?)vector["expected"];
                gateway.WriteSnapshot(gateway.Registration(origins: [expected ?? "https://shop.example.com"]));
                var context = await gateway.RawAsync(OneSpan, origin: input);
                Assert.True((context.Response.StatusCode == 202) == (expected is not null), $"{input}: {context.Response.StatusCode}");
            }
        }

        [Fact]
        public async Task Preflight_echoes_only_allowed_origin_no_credentials()
        {
            var otherKey = NewKey();
            await using var gateway = new TestGateway();
            gateway.WriteSnapshot(gateway.Registration(),
                gateway.Registration(keys: [otherKey], origins: ["https://other.example.com"], service: "other", sourceId: Guid.NewGuid()));

            using var ok = await gateway.SendAsync(HttpMethod.Options, null, origin: "https://APP.example.com",
                edit: r => r.Headers.Add("Access-Control-Request-Method", "POST"));
            Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
            Assert.Equal(Origin, Header(ok, "Access-Control-Allow-Origin"));
            Assert.Equal("POST", Header(ok, "Access-Control-Allow-Methods"));
            Assert.Equal("Content-Type", Header(ok, "Access-Control-Allow-Headers"));
            Assert.Equal("600", Header(ok, "Access-Control-Max-Age"));
            Assert.Null(Header(ok, "Access-Control-Allow-Credentials"));

            // Another registration's origin, a stranger, and an unknown key: 403 with no CORS header at all.
            foreach (var (origin, key) in new[] { ("https://other.example.com", gateway.Key), ("https://evil.example.com", gateway.Key), (Origin, NewKey()) })
            {
                using var refused = await gateway.SendAsync(HttpMethod.Options, null, key: key, origin: origin);
                Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
                Assert.DoesNotContain(refused.Headers, h => h.Key.StartsWith("Access-Control", StringComparison.Ordinal));
            }
            using var post = await gateway.PostAsync(OneSpan);
            Assert.Equal(Origin, Header(post, "Access-Control-Allow-Origin"));
        }

        [Fact]
        public async Task Missing_or_corrupt_or_v2_snapshot_refuses_all_503()
        {
            await using var gateway = new TestGateway();
            using var recorded = new Recorded();
            var valid = File.ReadAllText(gateway.SnapshotPath);
            var v2 = JsonNode.Parse(valid)!;
            v2["version"] = 2;
            var dup = JsonNode.Parse(valid)!;
            dup["registrations"]!.AsArray().Add(dup["registrations"]![0]!.DeepClone());
            string With(string field, double value)
            {
                var node = JsonNode.Parse(valid)!;
                node["registrations"]![0]![field] = value;
                return node.ToJsonString();
            }
            foreach (var bad in new[] { null, "", "{not json", "null", "[]", v2.ToJsonString(), dup.ToJsonString(), valid.Replace(gateway.Key, "jrk_short"),
                         With("sampleRate", -0.1), With("sampleRate", 1.01), With("retentionDays", 0), With("retentionDays", 91) })
            {
                if (bad is null)
                {
                    File.Delete(gateway.SnapshotPath);
                    gateway.Refresh();
                }
                else
                {
                    gateway.WriteSnapshotText(bad);
                }
                using var response = await gateway.PostAsync(OneSpan);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                using var preflight = await gateway.SendAsync(HttpMethod.Options, null);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, preflight.StatusCode);
            }
            Assert.Contains(recorded.Measurements, m => m.Tags.GetValueOrDefault("reason") == RumRefusal.NoSnapshot);
            gateway.WriteSnapshotText(valid);
            using var back = await gateway.PostAsync(OneSpan);
            Assert.Equal(HttpStatusCode.Accepted, back.StatusCode);
        }

        [Fact]
        public async Task Snapshot_swap_mid_request_uses_one_version()
        {
            await using var gateway = new TestGateway();
            // Admitted on the old version; while its body arrives, the new one drops the key and renames the service.
            var body = new MidwayStream(Encoding.UTF8.GetBytes(OneSpan), () => gateway.WriteSnapshot(gateway.Registration(keys: [NewKey()], service: "renamed")));
            var context = await gateway.RawAsync(OneSpan, stream: body);
            Assert.Equal(202, context.Response.StatusCode);
            Assert.Equal("web", Resource(gateway.LastTraces())[RumAttributes.ServiceName]);

            using var next = await gateway.PostAsync(OneSpan);
            Assert.Equal(HttpStatusCode.Forbidden, next.StatusCode);
        }

        [Fact]
        public async Task Key_revoked_in_new_snapshot_refused_within_poll()
        {
            await using var gateway = new TestGateway(poll: TimeSpan.FromMilliseconds(100));
            using (var before = await gateway.PostAsync(OneSpan)) Assert.Equal(HttpStatusCode.Accepted, before.StatusCode);
            // Written without telling the store: only its poll finds it.
            File.WriteAllText(gateway.SnapshotPath + ".tmp", File.ReadAllText(gateway.SnapshotPath).Replace(gateway.Key, NewKey()));
            File.Move(gateway.SnapshotPath + ".tmp", gateway.SnapshotPath, overwrite: true);
            var status = HttpStatusCode.Accepted;
            for (var i = 0; i < 50 && status != HttpStatusCode.Forbidden; i++)
            {
                await Task.Delay(100, Ct);
                using var response = await gateway.PostAsync(OneSpan);
                status = response.StatusCode;
            }
            Assert.Equal(HttpStatusCode.Forbidden, status);
        }

        [Fact]
        public async Task Rate_per_key_429_retry_after()
        {
            await using var gateway = new TestGateway(g => g.Registration(perKey: 2));
            using var recorded = new Recorded();
            // A burst of twice the rate, then nothing until a token is back.
            for (var i = 0; i < 4; i++)
            {
                using var ok = await gateway.PostAsync(OneSpan);
                Assert.Equal(HttpStatusCode.Accepted, ok.StatusCode);
            }
            using var limited = await gateway.PostAsync(OneSpan);
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(1), limited.Headers.RetryAfter?.Delta);
            Assert.Equal("", await limited.Content.ReadAsStringAsync(Ct));
            Assert.Equal(1, recorded.Refusals(RumRefusal.Rate, gateway.SourceId));

            gateway.Clock.Now += TimeSpan.FromSeconds(1);
            for (var i = 0; i < 2; i++)
            {
                using var ok = await gateway.PostAsync(OneSpan);
                Assert.Equal(HttpStatusCode.Accepted, ok.StatusCode);
            }
            using var again = await gateway.PostAsync(OneSpan);
            Assert.Equal(HttpStatusCode.TooManyRequests, again.StatusCode);
            Assert.Equal(4 + 2, gateway.Collector.Requests.Count);
        }

        [Fact]
        public async Task Rate_per_client_isolated_between_clients()
        {
            await using var gateway = new TestGateway(g => g.Registration(perClient: 3));
            var a = IPAddress.Parse("198.51.100.1");
            var b = IPAddress.Parse("198.51.100.2");
            for (var i = 0; i < 3; i++) Assert.Equal(202, (await gateway.RawAsync(OneSpan, a)).Response.StatusCode);
            var limited = await gateway.RawAsync(OneSpan, a);
            Assert.Equal(429, limited.Response.StatusCode);
            Assert.Equal("60", limited.Response.Headers.RetryAfter.ToString());   // the clock stands at a whole minute
            Assert.Equal(202, (await gateway.RawAsync(OneSpan, b)).Response.StatusCode);
            // The same address as IPv4-mapped IPv6 is the same client.
            Assert.Equal(429, (await gateway.RawAsync(OneSpan, a.MapToIPv6())).Response.StatusCode);

            gateway.Clock.Now += TimeSpan.FromMinutes(1);
            Assert.Equal(202, (await gateway.RawAsync(OneSpan, a)).Response.StatusCode);
        }

        [Fact]
        public async Task Xff_ignored_unless_known_proxy()
        {
            await using var gateway = new TestGateway(g => g.Registration(perClient: 2), knownProxies: "10.0.0.1, 172.16.0.0/12");
            var stranger = IPAddress.Parse("203.0.113.7");
            // From a peer that isn't a known proxy, X-Forwarded-For is the caller's own word: it can't pick a fresh bucket.
            for (var i = 0; i < 2; i++) Assert.Equal(202, (await gateway.RawAsync(OneSpan, stranger, forwardedFor: $"198.51.100.{i}")).Response.StatusCode);
            Assert.Equal(429, (await gateway.RawAsync(OneSpan, stranger, forwardedFor: "198.51.100.99")).Response.StatusCode);

            // Through known proxies, the nearest untrusted address counts; what the client put before it does not.
            var proxy = IPAddress.Parse("10.0.0.1");
            for (var i = 0; i < 2; i++) Assert.Equal(202, (await gateway.RawAsync(OneSpan, proxy, forwardedFor: $"1.1.1.{i}, 198.51.100.50, 172.16.0.9")).Response.StatusCode);
            Assert.Equal(429, (await gateway.RawAsync(OneSpan, proxy, forwardedFor: "9.9.9.9, 198.51.100.50")).Response.StatusCode);
            Assert.Equal(202, (await gateway.RawAsync(OneSpan, proxy, forwardedFor: "198.51.100.51")).Response.StatusCode);
            // An unparsable hop stops the walk at the proxy.
            Assert.Equal(202, (await gateway.RawAsync(OneSpan, proxy, forwardedFor: "junk")).Response.StatusCode);
        }

        // A client over its own limit spends none of the key's tokens, so it can't drain the key for everyone else.
        [Fact]
        public async Task One_client_flooding_does_not_starve_other_clients_of_the_key()
        {
            await using var gateway = new TestGateway(g => g.Registration(perKey: 5, perClient: 3));
            var flooder = IPAddress.Parse("198.51.100.1");
            for (var i = 0; i < 20; i++) await gateway.RawAsync(OneSpan, flooder);
            for (var i = 0; i < 3; i++) Assert.Equal(202, (await gateway.RawAsync(OneSpan, IPAddress.Parse("198.51.100.2"))).Response.StatusCode);
        }

        [Fact]
        public async Task Ipv6_addresses_in_one_64_share_a_client_bucket()
        {
            await using var gateway = new TestGateway(g => g.Registration(perClient: 2));
            Assert.Equal(202, (await gateway.RawAsync(OneSpan, IPAddress.Parse("2001:db8:1:2::1"))).Response.StatusCode);
            Assert.Equal(202, (await gateway.RawAsync(OneSpan, IPAddress.Parse("2001:db8:1:2:ffff:ffff:ffff:fffe"))).Response.StatusCode);
            Assert.Equal(429, (await gateway.RawAsync(OneSpan, IPAddress.Parse("2001:db8:1:2:abcd::9"))).Response.StatusCode);
            Assert.Equal(202, (await gateway.RawAsync(OneSpan, IPAddress.Parse("2001:db8:1:3::1"))).Response.StatusCode);
        }

        [Fact]
        public void Client_map_full_refuses_429()
        {
            var clock = new ManualClock();
            var limiter = new RateLimiter(clock);
            for (var i = 0; i < RateLimiter.MaxClients; i++) Assert.True(limiter.TryClient($"c{i}", "k", 10, out _));
            Assert.False(limiter.TryClient("new", "k", 10, out var retry));
            Assert.Equal(60, retry);
            Assert.False(limiter.TryClient("c0", "other-key", 10, out _));   // a new entry too
            Assert.True(limiter.TryClient("c0", "k", 10, out _));             // a known client still counts
            clock.Now += TimeSpan.FromMinutes(1);
            Assert.True(limiter.TryClient("new", "k", 10, out _));
        }

        [Fact]
        public async Task Body_65536_ok_65537_413_and_chunked_over_413()
        {
            await using var gateway = new TestGateway();
            string Padded(int size) => OneSpan + new string(' ', size - Encoding.UTF8.GetByteCount(OneSpan));
            using (var ok = await gateway.PostAsync(Padded(RumLimits.MaxBodyBytes))) Assert.Equal(HttpStatusCode.Accepted, ok.StatusCode);
            using (var over = await gateway.PostAsync(Padded(RumLimits.MaxBodyBytes + 1))) Assert.Equal(HttpStatusCode.RequestEntityTooLarge, over.StatusCode);

            // No Content-Length: counted while read.
            foreach (var (size, status) in new[] { (RumLimits.MaxBodyBytes, HttpStatusCode.Accepted), (RumLimits.MaxBodyBytes + 1, HttpStatusCode.RequestEntityTooLarge),
                         (10 * RumLimits.MaxBodyBytes, HttpStatusCode.RequestEntityTooLarge) })
            {
                using var response = await gateway.SendAsync(HttpMethod.Post, new ChunkedContent(Encoding.UTF8.GetBytes(Padded(size))));
                Assert.Equal(status, response.StatusCode);
            }
            Assert.Equal(2, gateway.Collector.Requests.Count);
        }

        // Kestrel ends a body past MaxRequestBodySize by throwing from the read: still a counted 413, not an unhandled error.
        [Fact]
        public async Task Body_ended_by_kestrel_limit_413_refusal_counted()
        {
            await using var gateway = new TestGateway();
            using var recorded = new Recorded();
            var context = await gateway.RawAsync(OneSpan, stream: new OverLimitStream());
            Assert.Equal(413, context.Response.StatusCode);
            Assert.Equal(1, recorded.Refusals(RumRefusal.Size, gateway.SourceId));
            Assert.Empty(gateway.Collector.Requests);
        }

        [Fact]
        public async Task Gzip_encoding_400()
        {
            await using var gateway = new TestGateway();
            foreach (var encoding in new[] { "gzip", "deflate", "br", "identity, gzip" })
            {
                using var response = await gateway.PostAsync(OneSpan, edit: r => r.Content!.Headers.TryAddWithoutValidation("Content-Encoding", encoding));
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            }
            using var identity = await gateway.PostAsync(OneSpan, edit: r => r.Content!.Headers.ContentEncoding.Add("identity"));
            Assert.Equal(HttpStatusCode.Accepted, identity.StatusCode);
            Assert.Single(gateway.Collector.Requests);
        }

        [Fact]
        public async Task Json_textplain_protobuf_equivalent()
        {
            await using var gateway = new TestGateway();
            var json = Traces(Span(Attr(RumAttributes.Route, "/orders/42")));
            var proto = new Google.Protobuf.JsonParser(Google.Protobuf.JsonParser.Settings.Default).Parse<ExportTraceServiceRequest>(
                JsonNode.Parse(json)!.ToJsonString().Replace(HexOf(json, "traceId"), B64(HexOf(json, "traceId"))).Replace(HexOf(json, "spanId"), B64(HexOf(json, "spanId"))));

            using (var a = await gateway.PostAsync(json)) Assert.Equal(HttpStatusCode.Accepted, a.StatusCode);
            using (var b = await gateway.PostAsync(json, contentType: "text/plain;charset=UTF-8")) Assert.Equal(HttpStatusCode.Accepted, b.StatusCode);
            using (var c = await gateway.SendAsync(HttpMethod.Post, new ByteArrayContent(proto.ToByteArray()), contentType: "application/x-protobuf"))
            {
                Assert.Equal(HttpStatusCode.Accepted, c.StatusCode);
            }
            var forwarded = gateway.Collector.Requests.ToArray();
            Assert.Equal(3, forwarded.Length);
            Assert.All(forwarded, f => Assert.Equal(forwarded[0].Body, f.Body));
            Assert.All(forwarded, f => Assert.Equal(("/v1/traces", "application/x-protobuf"), (f.Path, f.ContentType)));
            Assert.Equal("/orders/:id", ExportTraceServiceRequest.Parser.ParseFrom(forwarded[0].Body).ResourceSpans[0].ScopeSpans[0].Spans[0].Attributes.Single().Value.StringValue);

            foreach (var (body, type) in new[] { (json, "application/xml"), (json, "multipart/form-data"), ("{\"resourceSpans\":", "application/json"),
                         ("not protobuf at all", "application/x-protobuf"), (json.Replace(HexOf(json, "traceId"), "zz"), "application/json"),
                         (json.Replace(HexOf(json, "spanId"), "abcd"), "application/json") })
            {
                using var response = await gateway.PostAsync(body, contentType: type);
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            }
            Assert.Equal(3, gateway.Collector.Requests.Count);

            static string HexOf(string json, string field) => JsonNode.Parse(json)!["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]![0]![field]!.GetValue<string>();
            static string B64(string hex) => Convert.ToBase64String(Convert.FromHexString(hex));
        }

        [Fact]
        public async Task Items_501_400()
        {
            await using var gateway = new TestGateway();
            // Protobuf: 500 timed spans in JSON pass the body limit.
            var nanos = ulong.Parse(Nanos(null), System.Globalization.CultureInfo.InvariantCulture);
            Task<HttpResponseMessage> PostMany(int n)
            {
                var scope = new OpenTelemetry.Proto.Trace.V1.ScopeSpans();
                scope.Spans.Add(Enumerable.Range(0, n).Select(_ => new OpenTelemetry.Proto.Trace.V1.Span
                {
                    TraceId = ByteString.CopyFrom(Convert.FromHexString(Hex(16))), SpanId = ByteString.CopyFrom(Convert.FromHexString(Hex(8))),
                    Name = "s", StartTimeUnixNano = nanos, EndTimeUnixNano = nanos,
                }));
                var request = new ExportTraceServiceRequest { ResourceSpans = { new OpenTelemetry.Proto.Trace.V1.ResourceSpans { ScopeSpans = { scope } } } };
                return gateway.SendAsync(HttpMethod.Post, new ByteArrayContent(request.ToByteArray()), contentType: "application/x-protobuf");
            }
            using (var ok = await PostMany(RumLimits.MaxItemsPerRequest)) Assert.Equal(HttpStatusCode.Accepted, ok.StatusCode);
            Assert.Equal(RumLimits.MaxItemsPerRequest, gateway.LastTraces().ResourceSpans[0].ScopeSpans[0].Spans.Count);
            using (var over = await PostMany(RumLimits.MaxItemsPerRequest + 1)) Assert.Equal(HttpStatusCode.BadRequest, over.StatusCode);
            var logs = string.Join(',', Enumerable.Range(0, RumLimits.MaxItemsPerRequest + 1).Select(_ => """{"eventName":"juice.rum.error"}"""));
            using (var overLogs = await gateway.PostAsync($$"""{"resourceLogs":[{"scopeLogs":[{"logRecords":[{{logs}}]}]}]}""", signal: "logs"))
            {
                Assert.Equal(HttpStatusCode.BadRequest, overLogs.StatusCode);
            }

            string Attrs(int n) => Traces(Span(string.Join(',', Enumerable.Range(0, n).Select(i => Attr($"k{i}", "v")))));
            using (var ok = await gateway.PostAsync(Attrs(RumLimits.MaxAttributesPerItem))) Assert.Equal(HttpStatusCode.Accepted, ok.StatusCode);
            using (var over = await gateway.PostAsync(Attrs(RumLimits.MaxAttributesPerItem + 1))) Assert.Equal(HttpStatusCode.BadRequest, over.StatusCode);
            Assert.Equal(2, gateway.Collector.Requests.Count);
        }

        // Rows spread over many days break ClickHouse inserts and TTL: a day back to ten minutes ahead, edges kept.
        [Fact]
        public async Task Items_outside_the_time_window_dropped()
        {
            await using var gateway = new TestGateway();
            using var recorded = new Recorded();
            var now = ManualClock.Start;
            var kept = new[] { now.AddHours(-24), now, now.AddMinutes(10).AddSeconds(-1) };   // a span ends a second after it starts
            var outside = new[] { DateTimeOffset.UnixEpoch, now.AddHours(-24).AddTicks(-10), now.AddMinutes(10), new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero) };
            var spans = kept.Concat(outside).Select(at => Span(name: at.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), at: at));
            using (var response = await gateway.PostAsync(Traces(string.Join(',', spans)))) Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.Equal(kept.Select(at => at.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)),
                gateway.LastTraces().ResourceSpans[0].ScopeSpans[0].Spans.Select(s => s.Name));
            Assert.Equal(outside.Length, recorded.Dropped("time"));
            Assert.Equal(0, recorded.Dropped("filtered"));

            var forwarded = gateway.Collector.Requests.Count;
            foreach (var at in new[] { DateTimeOffset.UnixEpoch, now.AddDays(-2), now.AddHours(1) })
            {
                using var response = await gateway.PostAsync(Logs("", eventName: RumAttributes.ErrorEvent, at: at), signal: "logs");
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            }
            Assert.Equal(forwarded, gateway.Collector.Requests.Count);
            Assert.Equal(outside.Length + 3, recorded.Dropped("time"));
            using (var inside = await gateway.PostAsync(Logs("", at: now.AddMinutes(-5)), signal: "logs")) Assert.Equal(forwarded + 1, gateway.Collector.Requests.Count);
        }

        [Fact]
        public async Task Duplicate_json_property_400_schema()
        {
            await using var gateway = new TestGateway();
            using var recorded = new Recorded();
            using var response = await gateway.PostAsync("""{"resourceSpans":[],"resourceSpans":[]}""");
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(1, recorded.Refusals(RumRefusal.Schema, gateway.SourceId));
        }

        [Fact]
        public async Task Caller_tenant_service_source_env_replaced_by_stamps()
        {
            await using var gateway = new TestGateway();
            string[] forged = ["service.name", "service.namespace", "deployment.environment.name", "juice.source.id", "juice.platform_tenant_id", "platform.tenant.id",
                "tenant.id", "juice.rum.retention_days", "browser.family", "device.type", "os.family", "user_agent.original"];
            var attrs = string.Join(',', forged.Select(k => Attr(k, "f0f0f0f0f0f0f0f0f0f0f0f0f0f0f0f0")));
            var resource = attrs + "," + Attr(RumAttributes.Connection, "3g");
            using var response = await gateway.PostAsync(Traces(Span(attrs), resource, $$"""{"name":"evil","version":"1","attributes":[{{attrs}}]}"""));
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

            var sent = gateway.LastTraces();
            Assert.Equal(new Dictionary<string, string>
            {
                [RumAttributes.ServiceName] = "web", [RumAttributes.ServiceNamespace] = "shop", [RumAttributes.Environment] = "production",
                [RumAttributes.SourceId] = gateway.SourceId.ToString("N"), [RumAttributes.RetentionDays] = "30",
                [RumAttributes.BrowserFamily] = "chrome", [RumAttributes.BrowserMajor] = "120", [RumAttributes.OsFamily] = "windows",
                [RumAttributes.DeviceType] = "desktop", [RumAttributes.Connection] = "3g",
            }, Resource(sent));
            var scope = sent.ResourceSpans[0].ScopeSpans[0].Scope;
            Assert.Equal(("evil", "", 0), (scope.Name, scope.Version, scope.Attributes.Count));
            Assert.Empty(sent.ResourceSpans[0].ScopeSpans[0].Spans[0].Attributes);

            // A connection type outside its set is "unknown"; so is none.
            using var odd = await gateway.PostAsync(Traces(Span(), Attr(RumAttributes.Connection, "5g")));
            Assert.Equal("unknown", Resource(gateway.LastTraces())[RumAttributes.Connection]);
        }

        [Fact]
        public async Task Unknown_attributes_dropped_values_capped()
        {
            await using var gateway = new TestGateway();
            var session = Hex(16);
            var attrs = string.Join(',',
                Attr("http.url", "https://app.example.com/a?token=x"), Attr("user.email", "a@b.co"), Attr("custom", "x"),
                Attr(RumAttributes.Session, session), Attr(RumAttributes.PageView, "NOT-HEX"), Attr(RumAttributes.HttpMethod, "BREW"),
                Attr(RumAttributes.ServerAddress, "api.example.com"), Attr(RumAttributes.ExceptionType, string.Concat(Enumerable.Repeat("Type ", 60))),
                Attr(RumAttributes.VitalName, "LCP"), Attr(RumAttributes.VitalRating, "awful"), Attr(RumAttributes.ErrorKind, "error"),
                Attr(RumAttributes.UrlTemplate, "/" + string.Join('/', Enumerable.Repeat("segment", 60))),
                """{"key":"http.response.status_code","value":{"intValue":"404"}}""", """{"key":"juice.rum.vital.value","value":{"doubleValue":2500.5}}""",
                """{"key":"juice.rum.propagated","value":{"boolValue":true}}""", """{"key":"juice.rum.route","value":{"intValue":"1"}}""",
                Attr(RumAttributes.Session, Hex(16)));   // a key twice: the first counts
            using var response = await gateway.PostAsync(Traces(Span(attrs, name: "GET <script>")));
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

            var span = gateway.LastTraces().ResourceSpans[0].ScopeSpans[0].Spans[0];
            var kept = span.Attributes.ToDictionary(a => a.Key, a => a.Value);
            Assert.Equal("span", span.Name);
            Assert.Equal(
                [RumAttributes.Session, RumAttributes.HttpMethod, RumAttributes.ServerAddress, RumAttributes.ExceptionType, RumAttributes.VitalName, RumAttributes.ErrorKind,
                    RumAttributes.UrlTemplate, RumAttributes.Status, RumAttributes.VitalValue, RumAttributes.Propagated],
                span.Attributes.Select(a => a.Key));
            Assert.Equal(session, kept[RumAttributes.Session].StringValue);
            Assert.Equal("_OTHER", kept[RumAttributes.HttpMethod].StringValue);
            Assert.Equal("Error", kept[RumAttributes.ExceptionType].StringValue);   // not a type name: replaced, never kept as text
            Assert.True(kept[RumAttributes.UrlTemplate].StringValue.Length <= RumLimits.MaxRouteChars);
            Assert.EndsWith("/*", kept[RumAttributes.UrlTemplate].StringValue);
            Assert.Equal(404, kept[RumAttributes.Status].IntValue);
            Assert.Equal(2500.5, kept[RumAttributes.VitalValue].DoubleValue);

            foreach (var (type, expected) in new[] { ("TypeError", "TypeError"), ("app.errors.Http$Fail_2", "app.errors.Http$Fail_2"), (new string('E', 65), "Error"),
                         ("Error: user a@b.co", "Error"), ("<script>", "Error") })
            {
                using var r = await gateway.PostAsync(Traces(Span(Attr(RumAttributes.ExceptionType, type))));
                Assert.Equal(expected, gateway.LastTraces().ResourceSpans[0].ScopeSpans[0].Spans[0].Attributes.Single().Value.StringValue);
            }

            // The status keeps its code; its message is the caller's text and goes.
            using (var status = await gateway.PostAsync(Traces($$$"""{"traceId":"{{{Hex(16)}}}","spanId":"{{{Hex(8)}}}","name":"s","startTimeUnixNano":"{{{Nanos(null)}}}","endTimeUnixNano":"{{{Nanos(null)}}}","status":{"code":2,"message":"user a@b.co"}}""")))
            {
                var sent = gateway.LastTraces().ResourceSpans[0].ScopeSpans[0].Spans[0].Status;
                Assert.Equal((OpenTelemetry.Proto.Trace.V1.Status.Types.StatusCode.Error, ""), (sent.Code, sent.Message));
            }

            foreach (var bad in new[] { "-1", "10000001", "\"NaN\"", "\"Infinity\"" })
            {
                using var r = await gateway.PostAsync(Traces(Span($$$"""{"key":"juice.rum.vital.value","value":{"doubleValue":{{{bad}}}}}""")));
                Assert.Empty(gateway.LastTraces().ResourceSpans[0].ScopeSpans[0].Spans[0].Attributes);
            }
        }

        [Fact]
        public async Task Route_vectors_match_contracts()
        {
            await using var gateway = new TestGateway();
            var vectors = JsonNode.Parse(File.ReadAllText(Repo.Path("src", "Juice.Observability.Rum.Contracts", "Vectors", "routes.json")))!.AsArray();
            var spans = string.Join(',', vectors.Select(v => Span(Attr(RumAttributes.Route, (string)v!["input"]!) + "," + Attr(RumAttributes.UrlTemplate, (string)v["input"]!))));
            using var response = await gateway.PostAsync(Traces(spans));
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var sent = gateway.LastTraces().ResourceSpans[0].ScopeSpans[0].Spans;
            Assert.Equal(vectors.Count, sent.Count);
            for (var i = 0; i < vectors.Count; i++)
            {
                Assert.Equal((string)vectors[i]!["expected"]!, sent[i].Attributes[0].Value.StringValue);
                Assert.Equal((string)vectors[i]!["expected"]!, sent[i].Attributes[1].Value.StringValue);
            }
        }

        [Fact]
        public async Task Query_only_allowlisted_keys()
        {
            await using var gateway = new TestGateway();
            foreach (var (query, expected) in new[]
                     {
                         ("page=2&token=abc&lang=en&page=x@y.com&lang=", "page=:id&lang=en&page=:email&lang="),
                         ("?lang=a%2Fb&page=<script>&page=" + new string('z', 40),"lang=:x&page=:x&page=:token"),
                         ("token=abc&session=1", null),
                     })
            {
                using var response = await gateway.PostAsync(Traces(Span(Attr(RumAttributes.Query, query))));
                var attrs = gateway.LastTraces().ResourceSpans[0].ScopeSpans[0].Spans[0].Attributes;
                Assert.Equal(expected, attrs.SingleOrDefault()?.Value.StringValue);
            }
        }

        [Fact]
        public async Task Ua_reduced_raw_dropped()
        {
            await using var gateway = new TestGateway();
            foreach (var (ua, family, major, os, device) in new[]
                     {
                         (Chrome, "chrome", "120", "windows", "desktop"),
                         ("Mozilla/5.0 (iPhone; CPU iPhone OS 17_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.1 Mobile/15E148 Safari/604.1", "safari", "17", "ios", "mobile"),
                         ("Mozilla/5.0 (Macintosh; Intel Mac OS X 14_1) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.1 Safari/605.1.15", "safari", "17", "macos", "desktop"),
                         ("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36 Edg/120.0.2210.61", "edge", "120", "windows", "desktop"),
                         ("Mozilla/5.0 (X11; Linux x86_64; rv:121.0) Gecko/20100101 Firefox/121.0", "firefox", "121", "linux", "desktop"),
                         ("Mozilla/5.0 (Linux; Android 14; SM-S918B) AppleWebKit/537.36 (KHTML, like Gecko) SamsungBrowser/23.0 Chrome/115.0.0.0 Mobile Safari/537.36", "samsung", "23", "android", "mobile"),
                         ("Mozilla/5.0 (Linux; Android 13; SM-X700) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36", "chrome", "120", "android", "tablet"),
                         ("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36 OPR/106.0.0.0", "opera", "106", "windows", "desktop"),
                         ("curl/8.4.0", "other", "", "other", "other"),
                     })
            {
                using var response = await gateway.PostAsync(Traces(Span(Attr("user_agent.original", ua)), Attr("user_agent.original", ua)), userAgent: ua);
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
                var sent = gateway.LastTraces();
                var resource = Resource(sent);
                Assert.Equal((family, major, os, device),
                    (resource[RumAttributes.BrowserFamily], resource[RumAttributes.BrowserMajor], resource[RumAttributes.OsFamily], resource[RumAttributes.DeviceType]));
                Assert.DoesNotContain("Mozilla", sent.ToString());
                Assert.DoesNotContain(ua, Encoding.UTF8.GetString(gateway.Collector.Requests.Last().Body));
            }
        }

        [Fact]
        public async Task Bot_ua_202_not_forwarded()
        {
            await using var gateway = new TestGateway();
            using var recorded = new Recorded();
            foreach (var ua in new[] { "Googlebot/2.1 (+http://www.google.com/bot.html)", "Mozilla/5.0 (compatible; bingbot/2.0)", "AhrefsSiteCrawler", "Baiduspider",
                         "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) HeadlessChrome/120.0.0.0 Safari/537.36", "Chrome-Lighthouse" })
            {
                using var response = await gateway.PostAsync(OneSpan, userAgent: ua);
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            }
            Assert.Empty(gateway.Collector.Requests);
            Assert.DoesNotContain(recorded.Measurements, m => m.Instrument == "juice.security.refusals" && m.Tags["juice.source.id"] == gateway.SourceId.ToString("N"));
            Assert.Contains(recorded.Measurements, m => m.Instrument == "juice.rum.gateway.dropped" && m.Tags["reason"] == "bot");
            // A bot's malformed body is still a schema refusal: the bot check comes after parsing.
            using var bad = await gateway.PostAsync("{", userAgent: "Googlebot");
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        }

        [Fact]
        public async Task Message_and_stack_masks()
        {
            await using var gateway = new TestGateway();
            const string jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U";
            var message = "TypeError for jane.doe@example.com: Authorization Bearer abcdefgh12345678 token " + jwt + " from 10.1.2.3 <script>alert(1)</script>"
                          + " key AKIAIOSFODNN7EXAMPLEKEY12345 at /api/orders?card=1#x Password=hunter2 SECRET: s3 card 4111 1111 1111 1111 or 5500-0000-0000-0004";
            var stack = "Error\n    at load (https://app.example.com/main.js?token=s3cr3t&u=1#frag:10:5)\n    at https://cdn.example.com/x.js:1:2";
            var attrs = string.Join(',', Attr(RumAttributes.ExceptionMessage, message), Attr(RumAttributes.ExceptionStacktrace, stack),
                Attr(RumAttributes.ExceptionType, "TypeError"), Attr(RumAttributes.ErrorKind, "error"));
            using var response = await gateway.PostAsync(Logs(attrs, body: message), signal: "logs");
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

            var record = gateway.LastLogs().ResourceLogs[0].ScopeLogs[0].LogRecords[0];
            var kept = record.Attributes.ToDictionary(a => a.Key, a => a.Value.StringValue);
            const string masked = "TypeError for ***email***: Authorization Bearer *** token ***jwt*** from ***ip*** <script>alert(1)</script> key ***token***"
                                  + " at /api/orders Password=*** SECRET=*** card ***number*** or ***number***";
            Assert.Equal(masked, kept[RumAttributes.ExceptionMessage]);
            Assert.Equal(masked, record.Body.StringValue);
            Assert.Equal("Error\n    at load (https://app.example.com/main.js)\n    at https://cdn.example.com/x.js:1:2", kept[RumAttributes.ExceptionStacktrace]);
            Assert.Equal(RumAttributes.ErrorEvent, record.EventName);

            // Caps: exactly at the limit kept whole, one past cut.
            foreach (var (key, max) in new[] { (RumAttributes.ExceptionMessage, RumLimits.MaxMessageChars), (RumAttributes.ExceptionStacktrace, RumLimits.MaxStackChars) })
            {
                foreach (var length in new[] { max, max + 1 })
                {
                    var text = string.Concat(Enumerable.Repeat("ab cd ", length / 6 + 1))[..length];
                    using var r = await gateway.PostAsync(Logs(Attr(key, text)), signal: "logs");
                    Assert.Equal(text[..max], gateway.LastLogs().ResourceLogs[0].ScopeLogs[0].LogRecords[0].Attributes.Single().Value.StringValue);
                }
            }

            // Only the two RUM events pass; anything else is dropped (still 202, nothing forwarded).
            var forwarded = gateway.Collector.Requests.Count;
            using var other = await gateway.PostAsync(Logs("", body: "x", eventName: "app.custom"), signal: "logs");
            Assert.Equal(HttpStatusCode.Accepted, other.StatusCode);
            Assert.Equal(forwarded, gateway.Collector.Requests.Count);
        }

        // O-1: the registration's rate holds whatever the page sends; whole sessions are kept or dropped, errors always kept.
        [Fact]
        public async Task Sample_rate_enforced_per_session_errors_always_kept()
        {
            await using var gateway = new TestGateway();
            string[] sessions = ["00000000" + new string('a', 24), "19999999" + new string('a', 24), "1a000000" + new string('a', 24), "ffffffff" + new string('a', 24)];
            foreach (var (rate, kept) in new[] { (0.0, new bool[] { false, false, false, false }), (0.1, [true, true, false, false]), (1.0, [true, true, true, true]) })
            {
                gateway.WriteSnapshot(gateway.Registration() with { SampleRate = rate });
                for (var i = 0; i < sessions.Length; i++)
                {
                    var session = Attr(RumAttributes.Session, sessions[i]);
                    var before = gateway.Collector.Requests.Count;
                    using var spans = await gateway.PostAsync(Traces(Span(session)));
                    using var vital = await gateway.PostAsync(Logs(session, eventName: RumAttributes.WebVitalEvent), signal: "logs");
                    Assert.Equal((HttpStatusCode.Accepted, HttpStatusCode.Accepted), (spans.StatusCode, vital.StatusCode));
                    Assert.True(gateway.Collector.Requests.Count - before == (kept[i] ? 2 : 0), $"rate {rate}, session {i}");
                    using var error = await gateway.PostAsync(Logs(session), signal: "logs");
                    Assert.Equal(RumAttributes.ErrorEvent, gateway.LastLogs().ResourceLogs[0].ScopeLogs[0].LogRecords[0].EventName);
                    Assert.Equal(before + (kept[i] ? 3 : 1), gateway.Collector.Requests.Count);
                }
                // No session id: kept only at rate 1.
                var count = gateway.Collector.Requests.Count;
                using var none = await gateway.PostAsync(OneSpan);
                Assert.Equal(count + (rate >= 1 ? 1 : 0), gateway.Collector.Requests.Count);
            }
        }

        [Fact]
        public async Task Collector_down_503_unavailable_counted()
        {
            await using var gateway = new TestGateway();
            using var recorded = new Recorded();
            gateway.Collector.Down = true;
            using (var down = await gateway.PostAsync(OneSpan))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, down.StatusCode);
                Assert.NotNull(down.Headers.RetryAfter?.Delta);
            }
            gateway.Collector.Down = false;
            gateway.Collector.Status = HttpStatusCode.TooManyRequests;
            using (var refused = await gateway.PostAsync(OneSpan)) Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            File.Delete(Path.Combine(gateway.Dir, "gateway-token"));
            gateway.Collector.Status = HttpStatusCode.OK;
            using (var noToken = await gateway.PostAsync(OneSpan)) Assert.Equal(HttpStatusCode.ServiceUnavailable, noToken.StatusCode);
            Assert.Equal(3, recorded.Refusals(RumRefusal.Unavailable, gateway.SourceId));
        }

        [Fact]
        public async Task Forward_concurrency_is_bounded()
        {
            var services = new ServiceCollection();
            var gate = new TaskCompletionSource();
            var dir = Directory.CreateTempSubdirectory("rum-gateway-").FullName;
            try
            {
                var token = $"jot_{Hex(16)}_{Hex(32)}";
                File.WriteAllText(Path.Combine(dir, "t"), token);
                services.Configure<GatewayOptions>(o => o.TokenFile = Path.Combine(dir, "t"));
                services.AddSingleton<GatewayToken>().AddSingleton<Forwarder>();
                services.AddHttpClient(Forwarder.ClientName).ConfigurePrimaryHttpMessageHandler(() => new Blocking(gate.Task));
                using var sp = services.BuildServiceProvider();
                var forwarder = sp.GetRequiredService<Forwarder>();
                var held = Enumerable.Range(0, Forwarder.MaxConcurrent).Select(_ => forwarder.SendAsync("traces", new ExportTraceServiceRequest(), Ct)).ToArray();
                Assert.False(await forwarder.SendAsync("traces", new ExportTraceServiceRequest(), Ct));
                gate.SetResult();
                Assert.All(await Task.WhenAll(held), sent => Assert.True(sent));
                Assert.True(await forwarder.SendAsync("traces", new ExportTraceServiceRequest(), Ct));
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        // The OTLP exporter sends with the synchronous HttpClient.Send: the token must ride on that path too.
        [Fact]
        public async Task Metrics_export_sends_the_token_sync_and_async()
        {
            var dir = Directory.CreateTempSubdirectory("rum-gateway-").FullName;
            try
            {
                var token = $"jot_{Hex(16)}_{Hex(32)}";
                File.WriteAllText(Path.Combine(dir, "t"), token);
                var inner = new FakeCollector();
                var tokens = new GatewayToken(Microsoft.Extensions.Options.Options.Create(new GatewayOptions { TokenFile = Path.Combine(dir, "t") }));
                using var client = new HttpClient(new MetricsExport.Bearer(tokens) { InnerHandler = inner });
                using (client.Send(new HttpRequestMessage(HttpMethod.Post, "https://rum-collector.test/v1/metrics") { Content = new ByteArrayContent([]) }, Ct)) { }
                using (await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "https://rum-collector.test/v1/metrics") { Content = new ByteArrayContent([]) }, Ct)) { }
                Assert.Equal([$"Bearer {token}", $"Bearer {token}"], inner.Requests.Select(r => r.Authorization));
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public async Task Token_file_replaced_while_the_gateway_reads_it()
        {
            // On Windows the rename fails while the Gateway holds the file (File.ReadLines shares it for reading only): the write waits (#449).
            await using var gateway = new TestGateway();
            gateway.WriteToken(gateway.NewToken());
            var held = new FileStream(Path.Combine(gateway.Dir, "gateway-token"), FileMode.Open, FileAccess.Read, FileShare.Read);
            var release = Task.Run(async () => { await Task.Delay(100, TestContext.Current.CancellationToken); held.Dispose(); }, TestContext.Current.CancellationToken);
            var second = gateway.NewToken();
            gateway.WriteToken(second);
            await release;
            using (var a = await gateway.PostAsync(OneSpan)) Assert.Equal(HttpStatusCode.Accepted, a.StatusCode);
            Assert.Equal([$"Bearer {second}"], gateway.Collector.Requests.Select(r => r.Authorization));
        }

        [Fact]
        public async Task Token_file_rotated_next_forward_uses_new()
        {
            await using var gateway = new TestGateway();
            var first = gateway.NewToken();
            gateway.WriteToken(first);
            using (var a = await gateway.PostAsync(OneSpan)) Assert.Equal(HttpStatusCode.Accepted, a.StatusCode);
            var second = gateway.NewToken();
            gateway.WriteToken(second);
            using (var b = await gateway.PostAsync(OneSpan)) Assert.Equal(HttpStatusCode.Accepted, b.StatusCode);
            Assert.Equal([$"Bearer {first}", $"Bearer {second}"], gateway.Collector.Requests.Select(r => r.Authorization));
            gateway.WriteToken("not a token");
            using (var c = await gateway.PostAsync(OneSpan)) Assert.Equal(HttpStatusCode.ServiceUnavailable, c.StatusCode);
        }

        [Fact]
        public async Task Refusal_labels_never_hold_key_ip_or_origin()
        {
            await using var gateway = new TestGateway(g => g.Registration(perKey: 1, perClient: 1));
            using var recorded = new Recorded();
            var peer = IPAddress.Parse("198.51.100.77");
            var unknown = NewKey();
            await gateway.RawAsync(OneSpan, peer, key: unknown);
            await gateway.RawAsync(OneSpan, peer, origin: "https://evil.example.com");
            await gateway.RawAsync(OneSpan, peer);
            await gateway.RawAsync(OneSpan, peer);
            await gateway.RawAsync("{", IPAddress.Parse("198.51.100.78"));
            gateway.Clock.Now += TimeSpan.FromMinutes(5);
            gateway.Collector.Down = true;
            await gateway.RawAsync(OneSpan, IPAddress.Parse("198.51.100.79"));

            var values = recorded.Measurements.SelectMany(m => m.Tags.Keys.Concat(m.Tags.Values.OfType<string>())).ToHashSet();
            Assert.True(recorded.Measurements.Count(m => m.Instrument == "juice.security.refusals") >= 4);
            foreach (var secret in new[] { gateway.Key, unknown, "198.51.100", "evil.example.com", "app.example.com" })
            {
                Assert.DoesNotContain(values, v => v.Contains(secret, StringComparison.Ordinal));
            }
            Assert.All(recorded.Measurements.Where(m => m.Instrument == "juice.security.refusals"),
                m => Assert.Equal(["juice.source.id", "kind", "reason"], m.Tags.Keys.Order()));
        }

        private static string? Header(HttpResponseMessage response, string name)
            => response.Headers.TryGetValues(name, out var values) ? string.Join(',', values) : null;

        private static Dictionary<string, string> Resource(ExportTraceServiceRequest sent)
            => sent.ResourceSpans[0].Resource.Attributes.ToDictionary(a => a.Key, a => a.Value.StringValue);

        /// <summary>A body without a Content-Length (chunked on the wire).</summary>
        private sealed class ChunkedContent(byte[] body) : HttpContent
        {
            protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => stream.WriteAsync(body).AsTask();

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }
        }

        private sealed class OverLimitStream : MemoryStream
        {
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
                => throw new Microsoft.AspNetCore.Http.BadHttpRequestException("Request body too large.", 413);
        }

        private sealed class Blocking(Task gate) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                await gate;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
        }

        /// <summary>A request body that runs <paramref name="midway"/> once, after the first read: a snapshot swapped while the body arrives.</summary>
        private sealed class MidwayStream(byte[] body, Action midway) : MemoryStream(body)
        {
            private Action? _midway = midway;

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                var read = await base.ReadAsync(buffer[..Math.Min(buffer.Length, 16)], cancellationToken);
                Interlocked.Exchange(ref _midway, null)?.Invoke();
                return read;
            }
        }
    }

    internal static class Repo
    {
        public static string Path(params string[] parts)
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(System.IO.Path.Combine(dir.FullName, "Juice.Observability.slnx"))) return System.IO.Path.Combine([dir.FullName, .. parts]);
            }
            throw new InvalidOperationException("repository root not found");
        }
    }
}
