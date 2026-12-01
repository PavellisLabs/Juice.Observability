using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Juice.Observability.Api.Integrations.Outbound;
using Juice.Observability.Extensibility;
using Juice.Observability.Health.Delivery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Juice.Observability.Tests.Integrations.Outbound
{
    /// <summary>
    /// The client against a Kestrel server on the machine's own private address (an internal destination; skips when the machine has none). No database:
    /// the connection, redirect, size, timeout and credential rules are the client's alone.
    /// </summary>
    [Trait("Milestone", "INT-I3")]
    public sealed class OutboundServerTests
    {
        private const string Canary = "canary-0b7e51d2-do-not-leak";

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static IPAddress? PrivateAddress() => NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses.Select(a => a.Address))
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && DestinationPolicy.Classify(a) == DestinationClass.Private);

        /// <summary>
        /// A port nothing listens on, held so nobody else can take it: a socket bound but never listening refuses connections, and the OS cannot hand
        /// the number out again (as a probe-then-release port could be, to another host or to an outgoing connection) while it is held.
        /// </summary>
        private static (Socket Holder, int Port) HoldClosedPort(IPAddress ip)
        {
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            socket.Bind(new IPEndPoint(ip, 0));
            return (socket, ((IPEndPoint)socket.LocalEndPoint!).Port);
        }

        private sealed class Server : IAsyncDisposable
        {
            public required WebApplication App { get; init; }
            public required IPAddress Ip { get; init; }

            /// <summary>Two listeners (two origins on one server), and a third port nothing listens on.</summary>
            public required int Port { get; init; }
            public required int Other { get; init; }
            public required int Closed { get; init; }
            public string Url(string path, int? port = null) => $"http://{Ip}:{port ?? Port}{path}";
            public IntegrationDestination Entry(int? port = null, bool allowHttp = true) => new(Ip.ToString(), port ?? Port, true, allowHttp);

            public required Socket ClosedHolder { get; init; }

            public async ValueTask DisposeAsync()
            {
                await App.DisposeAsync();
                ClosedHolder.Dispose();
            }
        }

        private static async Task<Server> StartAsync()
        {
            var ip = PrivateAddress();
            if (ip is null)
            {
                Assert.Skip("the machine has no private IPv4 address");
            }
            var (holder, closed) = HoldClosedPort(ip);
            var other = 0;
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls($"http://{ip}:0", $"http://{ip}:0");
            var app = builder.Build();
            app.MapGet("/ok", (HttpContext c) =>
            {
                c.Response.Headers["Set-Cookie"] = "session=abc";
                c.Response.Headers["X-Remote"] = "yes";
                return "hello";
            });
            app.MapGet("/missing", () => Results.NotFound("nope"));
            app.Map("/echo", (HttpContext c) => Results.Json(new
            {
                method = c.Request.Method,
                authorization = c.Request.Headers.Authorization.ToString(),
                custom = c.Request.Headers["X-Custom"].ToString(),
                accept = c.Request.Headers.Accept.ToString(),
                apiKey = c.Request.Headers["X-Api-Key"].ToString(),
                type = c.Request.ContentType,
                length = c.Request.ContentLength,
            }));
            app.MapGet("/redirect-same", () => Results.Redirect("/echo"));
            app.MapGet("/redirect-unlisted", () => Results.Redirect($"http://{ip}:{closed}/ok"));
            app.MapGet("/redirect-cross", () => Results.Redirect($"http://{ip}:{other}/echo"));
            app.MapGet("/redirect-loop", () => Results.Redirect("/redirect-loop"));
            app.MapPost("/redirect-303", () => Results.StatusCode(303)).AddEndpointFilter(async (ctx, next) =>
            {
                ctx.HttpContext.Response.Headers.Location = "/echo";
                return await next(ctx);
            });
            app.MapGet("/big", async (HttpContext c) =>
            {
                var chunk = new byte[4096];
                for (var i = 0; i < 512; i++)
                {
                    await c.Response.Body.WriteAsync(chunk, c.RequestAborted);
                }
            });
            app.MapGet("/sized", async (HttpContext c) =>
            {
                c.Response.ContentLength = 5000;
                await c.Response.Body.WriteAsync(new byte[5000], c.RequestAborted);
            });
            app.MapGet("/slow", async (HttpContext c) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(20), c.RequestAborted);
                return "late";
            });
            await app.StartAsync(Ct);
            // Kestrel bound both listeners itself (port 0), so these are the numbers it really holds.
            var bound = app.Urls.Select(u => new Uri(u).Port).ToArray();
            var port = bound[0];
            other = bound[1];
            return new Server { App = app, Ip = ip, Port = port, Other = other, Closed = closed, ClosedHolder = holder };
        }

        private static IntegrationHttpRequest Get(string url, Action<Dictionary<string, string>>? headers = null, IntegrationCredential? credential = null, TimeSpan? timeout = null)
        {
            var h = new Dictionary<string, string>();
            headers?.Invoke(h);
            return new IntegrationHttpRequest(HttpMethod.Get, new Uri(url)) { Headers = h, Credential = credential, Timeout = timeout };
        }

        private static JsonElement Json(IntegrationHttpResponse response) => JsonDocument.Parse(response.Body.ToArray()).RootElement.Clone();

        private static readonly Dictionary<string, string> Secrets = new() { ["token"] = Canary, ["user"] = "bob", ["key"] = Canary + "-key" };

        [Fact]
        public async Task Listed_internal_call_ok_and_counted()
        {
            await using var server = await StartAsync();
            using var rig = ClientRig.Create(list: [server.Entry()], declared: ["token", "user", "key"], secrets: Secrets);

            var ok = await rig.Client.SendAsync(Get(server.Url("/ok")), Ct);
            Assert.Equal(200, ok.StatusCode);
            Assert.Equal("hello", Encoding.UTF8.GetString(ok.Body.Span));
            // The remote's cookie never reaches the plugin; its other headers do.
            Assert.DoesNotContain(ok.Headers.Keys, k => k.StartsWith("Set-Cookie", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("yes", Assert.Single(ok.Headers["X-Remote"]));

            var missing = await rig.Client.SendAsync(Get(server.Url("/missing")), Ct);
            Assert.Equal(404, missing.StatusCode);

            // The plugin's own headers go; credentials become the Authorization header, or the named one.
            var echo = Json(await rig.Client.SendAsync(Get(server.Url("/echo"), h => { h["X-Custom"] = "c1"; h["Accept"] = "application/json"; }, new IntegrationCredential.Bearer("token")), Ct));
            Assert.Equal("Bearer " + Canary, echo.GetProperty("authorization").GetString());
            Assert.Equal("c1", echo.GetProperty("custom").GetString());
            var basic = Json(await rig.Client.SendAsync(Get(server.Url("/echo"), credential: new IntegrationCredential.Basic("user", "token")), Ct));
            Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("bob:" + Canary)), basic.GetProperty("authorization").GetString());
            var header = Json(await rig.Client.SendAsync(Get(server.Url("/echo"), credential: new IntegrationCredential.Header("X-Api-Key", "key")), Ct));
            Assert.Equal(Canary + "-key", header.GetProperty("apiKey").GetString());

            // A POST with a body and content type.
            var post = Json(await rig.Client.SendAsync(new IntegrationHttpRequest(HttpMethod.Post, new Uri(server.Url("/echo")))
            {
                Content = new StringContent("{\"a\":1}", Encoding.UTF8, "application/json"),
            }, Ct));
            Assert.Equal("POST", post.GetProperty("method").GetString());
            Assert.StartsWith("application/json", post.GetProperty("type").GetString());
            Assert.Equal(7, post.GetProperty("length").GetInt64());

            var seen = rig.Metrics.Seen(rig.Instance);
            var label = $"{server.Ip}:{server.Port}";
            Assert.Equal(1, seen.Count(s => s == (label, "http_error")));
            Assert.Equal(5, seen.Count(s => s == (label, "ok")));
            Assert.Equal(6, seen.Count);
            // The instance is the id, the plugin its key: nothing the plugin asked for.
            Assert.DoesNotContain(rig.Metrics.Labels(), l => l.Contains(Canary));
        }

        [Fact]
        public async Task Internal_entry_without_allow_http_refuses_plain_http()
        {
            await using var server = await StartAsync();
            using var rig = ClientRig.Create(list: [server.Entry(allowHttp: false)]);
            var e = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(Get(server.Url("/ok")), Ct));
            Assert.Equal(IntegrationEgressRefusal.SchemeRefused, e.Reason);
        }

        [Fact]
        public async Task Same_address_not_internal_is_refused_even_though_listed()
        {
            await using var server = await StartAsync();
            using var rig = ClientRig.Create(list: [new IntegrationDestination(server.Ip.ToString(), server.Port, false, false)]);
            var e = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(Get(server.Url("/ok")), Ct));
            // Not internal also means no plain http: the scheme is refused first. Over https the private address would be.
            Assert.Equal(IntegrationEgressRefusal.SchemeRefused, e.Reason);
        }

        [Fact]
        public async Task Redirect_within_the_list_followed_and_unlisted_refused()
        {
            await using var server = await StartAsync();
            using var rig = ClientRig.Create(list: [server.Entry()], declared: ["token"], secrets: Secrets);

            var same = Json(await rig.Client.SendAsync(Get(server.Url("/redirect-same"), credential: new IntegrationCredential.Bearer("token")), Ct));
            // Same origin: the credential travels on.
            Assert.Equal("Bearer " + Canary, same.GetProperty("authorization").GetString());

            var e = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(Get(server.Url("/redirect-unlisted")), Ct));
            Assert.Equal(IntegrationEgressRefusal.RedirectRefused, e.Reason);
            Assert.Contains(rig.Metrics.Seen(rig.Instance), s => s.Result == "refused_redirectrefused");

            var loop = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(Get(server.Url("/redirect-loop")), Ct));
            Assert.Equal(IntegrationEgressRefusal.RedirectRefused, loop.Reason);
        }

        [Fact]
        public async Task Redirect_to_unlisted_refused()
        {
            await using var server = await StartAsync();
            using var rig = ClientRig.Create(list: [server.Entry()]);
            var e = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(Get(server.Url("/redirect-unlisted")), Ct));
            Assert.Equal(IntegrationEgressRefusal.RedirectRefused, e.Reason);
            // Counted against the listed destination the call began at, never the one it was sent to.
            Assert.Equal(($"{server.Ip}:{server.Port}", "refused_redirectrefused"), Assert.Single(rig.Metrics.Seen(rig.Instance)));
        }

        [Fact]
        public async Task Redirect_cross_host_drops_credential()
        {
            await using var server = await StartAsync();
            using var rig = ClientRig.Create(list: [server.Entry(), server.Entry(server.Other)], declared: ["token"], secrets: Secrets);

            var echo = Json(await rig.Client.SendAsync(
                Get(server.Url("/redirect-cross"), h => { h["X-Custom"] = "mine"; h["Accept"] = "text/plain"; }, new IntegrationCredential.Bearer("token")), Ct));
            // Listed, so followed; but another origin carries neither the credential nor the plugin's own headers (the plain ones stay).
            Assert.Equal("", echo.GetProperty("authorization").GetString());
            Assert.Equal("", echo.GetProperty("custom").GetString());
            Assert.Equal("text/plain", echo.GetProperty("accept").GetString());
        }

        [Fact]
        public async Task Redirect_hops_are_counted_under_the_destination_each_hit()
        {
            await using var server = await StartAsync();
            using var rig = ClientRig.Create(list: [server.Entry(), server.Entry(server.Other)]);
            Assert.Equal(200, (await rig.Client.SendAsync(Get(server.Url("/redirect-cross")), Ct)).StatusCode);
            var seen = rig.Metrics.Seen(rig.Instance);
            Assert.Equal(2, seen.Count);
            Assert.Contains(($"{server.Ip}:{server.Port}", "ok"), seen);
            Assert.Contains(($"{server.Ip}:{server.Other}", "ok"), seen);
        }

        [Fact]
        public async Task A_destination_removed_while_the_client_is_open_is_refused_on_the_next_call()
        {
            await using var server = await StartAsync();
            IReadOnlyList<IntegrationDestination> current = [server.Entry(), server.Entry(server.Other)];
            using var rig = ClientRig.Create(provider: _ => ValueTask.FromResult(current));
            Assert.Equal(200, (await rig.Client.SendAsync(Get(server.Url("/ok")), Ct)).StatusCode);

            // What an admin's PUT does while a run or a validation (that outlived its timeout) still holds the client.
            current = [server.Entry(server.Other)];
            var removed = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(Get(server.Url("/ok")), Ct));
            Assert.Equal(IntegrationEgressRefusal.NotListed, removed.Reason);
            Assert.Equal(200, (await rig.Client.SendAsync(Get(server.Url("/echo", server.Other)), Ct)).StatusCode);

            // A redirect hop is checked against the list as it is then too, and a list that can't be read allows nothing.
            current = [server.Entry(), server.Entry(server.Other)];
            Assert.Equal(200, (await rig.Client.SendAsync(Get(server.Url("/redirect-cross")), Ct)).StatusCode);
            current = [server.Entry()];
            var hop = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(Get(server.Url("/redirect-cross")), Ct));
            Assert.Equal(IntegrationEgressRefusal.RedirectRefused, hop.Reason);
            using var broken = ClientRig.Create(provider: _ => throw new InvalidOperationException("db down"));
            var unreadable = await Assert.ThrowsAsync<IntegrationEgressException>(() => broken.Client.SendAsync(Get(server.Url("/ok")), Ct));
            Assert.Equal(IntegrationEgressRefusal.NotListed, unreadable.Reason);
        }

        [Fact]
        public async Task Redirect_303_turns_a_post_into_a_get_without_body()
        {
            await using var server = await StartAsync();
            using var rig = ClientRig.Create(list: [server.Entry()]);
            var echo = Json(await rig.Client.SendAsync(new IntegrationHttpRequest(HttpMethod.Post, new Uri(server.Url("/redirect-303"))) { Content = new StringContent("x") }, Ct));
            Assert.Equal("GET", echo.GetProperty("method").GetString());
        }

        [Fact]
        public async Task Response_over_cap_refused()
        {
            await using var server = await StartAsync();
            using var rig = ClientRig.Create(list: [server.Entry()], configure: o => o.MaxResponseBytes = 1024);
            // Streamed with no length, and with a length that is already too much.
            foreach (var path in new[] { "/big", "/sized" })
            {
                var e = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(Get(server.Url(path)), Ct));
                Assert.Equal(IntegrationEgressRefusal.ResponseTooLarge, e.Reason);
            }
            Assert.All(rig.Metrics.Seen(rig.Instance), s => Assert.Equal("refused_responsetoolarge", s.Result));
            // A response within the cap is fine.
            Assert.Equal(200, (await rig.Client.SendAsync(Get(server.Url("/ok")), Ct)).StatusCode);
        }

        [Fact]
        public async Task Timeout_counted()
        {
            await using var server = await StartAsync();
            using var rig = ClientRig.Create(list: [server.Entry()], configure: o => o.MaxTimeout = TimeSpan.FromSeconds(1));
            // The plugin asks for a minute; the cap is one second.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await Assert.ThrowsAsync<TimeoutException>(() => rig.Client.SendAsync(Get(server.Url("/slow"), timeout: TimeSpan.FromMinutes(1)), Ct));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());
            Assert.Equal(($"{server.Ip}:{server.Port}", "timeout"), Assert.Single(rig.Metrics.Seen(rig.Instance)));
            // A caller that gives up is cancelled, not timed out.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(200));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Client.SendAsync(Get(server.Url("/slow")), cts.Token));
        }

        [Fact]
        public async Task Closed_after_run_returns_closed_and_cancels_inflight()
        {
            await using var server = await StartAsync();
            var rig = ClientRig.Create(list: [server.Entry()]);
            var inflight = rig.Client.SendAsync(Get(server.Url("/slow")), Ct);
            await Task.Delay(500, Ct);
            Assert.False(inflight.IsCompleted);

            await rig.Client.DisposeAsync();

            var cancelled = await Assert.ThrowsAsync<IntegrationEgressException>(() => inflight);
            Assert.Equal(IntegrationEgressRefusal.Closed, cancelled.Reason);
            var later = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(Get(server.Url("/ok")), Ct));
            Assert.Equal(IntegrationEgressRefusal.Closed, later.Reason);
            Assert.Equal(2, rig.Metrics.Seen(rig.Instance).Count(s => s.Result == "refused_closed"));
            rig.Dispose();
        }

        [Fact]
        public async Task Credential_never_in_logs_or_exception_text()
        {
            await using var server = await StartAsync();
            using var rig = ClientRig.Create(list: [server.Entry(), server.Entry(server.Closed)], declared: ["token", "user", "key"], secrets: Secrets);
            var texts = new List<string>();

            async Task Run(IntegrationHttpRequest request)
            {
                try
                {
                    var response = await rig.Client.SendAsync(request, Ct);
                    texts.Add(Encoding.UTF8.GetString(response.Body.Span).Replace(Canary, "", StringComparison.Ordinal));
                }
                catch (Exception e)
                {
                    texts.Add(e.ToString());
                }
            }

            // An unlisted host, a refused redirect, a connection nobody answers, a bad header value, a timeout: each with the credential in the request.
            var bearer = new IntegrationCredential.Bearer("token");
            await Run(Get("https://unlisted.example.com/?q=1", credential: bearer));
            await Run(Get(server.Url("/redirect-unlisted"), credential: bearer));
            await Run(Get(server.Url("/ok", server.Closed), credential: bearer));
            await Run(Get(server.Url("/ok"), h => h["Cookie"] = "x", bearer));
            await Run(Get(server.Url("/slow"), credential: new IntegrationCredential.Basic("user", "token"), timeout: TimeSpan.FromMilliseconds(300)));
            await Run(Get(server.Url("/sized"), credential: new IntegrationCredential.Header("X-Api-Key", "key")));

            Assert.True(texts.Count == 6);
            foreach (var text in texts.Concat(rig.Logs.Entries.Select(l => l.Message)))
            {
                Assert.DoesNotContain(Canary, text);
                Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes("bob:" + Canary)), text);
            }
            // And the refused host is in the Warning, capped.
            Assert.Contains(rig.Logs.At(LogLevel.Warning), l => l.Message.Contains("unlisted.example.com:443"));
        }

        [Fact]
        public async Task A_very_long_refused_host_is_capped_in_the_log()
        {
            using var rig = ClientRig.Create();
            var host = string.Join('.', Enumerable.Repeat(new string('a', 50), 8)) + ".example.com";
            var e = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(new IntegrationHttpRequest(HttpMethod.Get, new Uri($"https://{host}/")), Ct));
            Assert.Equal(IntegrationEgressRefusal.NotListed, e.Reason);
            var warning = Assert.Single(rig.Logs.At(LogLevel.Warning));
            Assert.DoesNotContain(string.Join('.', Enumerable.Repeat(new string('a', 50), 6)), warning.Message);
            Assert.DoesNotContain(string.Join('.', Enumerable.Repeat(new string('a', 50), 6)), e.Message);
        }
    }
}
