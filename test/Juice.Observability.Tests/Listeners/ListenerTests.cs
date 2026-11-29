using System.Net;
using Juice.Observability.Api;
using Juice.Observability.Api.Modules.Listeners;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.M5Seams;
using Juice.Observability.Tests.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Juice.Observability.Tests.Listeners
{
    /// <summary>
    /// A module's own listener (core 2.0 M5, W-29): one claim of a prefix, TLS required, its endpoints for its port only and nothing else on that port. No database.
    /// </summary>
    [Trait("Milestone", "C2-M5")]
    public sealed class ListenerTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private const int Port = 8443;

        private static Dictionary<string, string?> Settings(bool enabled = true) => new()
        {
            ["Agents:Enabled"] = enabled ? "true" : "false", ["Agents:Port"] = Port.ToString(),
        };

        /// <summary>A module named <c>agents</c> (with the core's off) that claims the moved prefix; <see cref="Tls"/> says whether its configuration makes TLS.</summary>
        public class ListenerModule : IObservabilityModule
        {
            public static bool Tls = true;

            public virtual ModuleInfo Info { get; } = new("agents", "Agents", "2.0.0", "[2.0.0,3.0.0)");

            public virtual string Prefix => "/agent/";

            public virtual string ListenerName => "agents";

            public void ConfigureServices(IModuleServicesBuilder module)
                => module.AddListener(new ModuleListenerSpec(ListenerName, "Agents", Prefix),
                    (listen, _) =>
                    {
                        if (Tls)
                        {
                            listen.UseHttps(M5.Certificate());
                        }
                    },
                    app =>
                    {
                        app.MapGet("/v1/ping", () => Results.Text("pong"));
                        app.MapGet("/v1/who", (HttpContext http) => Results.Text(http.User.Identity?.IsAuthenticated == true ? "known" : "anonymous"));
                    });
        }

        public sealed class OtherListener : ListenerModule
        {
            public override ModuleInfo Info { get; } = new("agents-two", "Agents two", "2.0.0", "[2.0.0,3.0.0)");

            public override string ListenerName => "agents-two";
        }

        public sealed class OwnPrefix : ListenerModule
        {
            public override ModuleInfo Info { get; } = new("pager", "Pager", "2.0.0", "[2.0.0,3.0.0)");

            public override string ListenerName => "pager";

            public override string Prefix => "/pager/";
        }

        private static WebApplicationBuilder Core(Dictionary<string, string?>? settings = null)
        {
            var builder = CoreHost.CreateBuilder(settings ?? Settings());
            builder.Services.AddJuiceObservability(builder.Configuration);
            return builder;
        }

        [Fact]
        public void Listener_prefix_claimed_once_second_refused()
        {
            ListenerModule.Tls = true;
            var builder = Core();
            builder.AddObservabilityModule<ListenerModule>();
            // A second module asking for the same moved prefix, named for the module: refused, naming who holds it, and nothing of it left behind.
            var before = builder.Services.Count;
            var refused = Assert.Throws<ModuleCompositionException>(() => builder.AddObservabilityModule<OtherListener>());
            Assert.Contains("already claimed by module 'agents'", refused.Message);
            Assert.Equal(before, builder.Services.Count);
            Assert.Single(builder.Services, d => d.ServiceType == typeof(ModuleListenerRegistration));
            // A prefix that is neither the module's own nor a moved one is refused too.
            var stray = Assert.Throws<ModuleCompositionException>(() => Core().AddObservabilityModule<Stray>());
            Assert.Contains("must be '/stray/'", stray.Message);
            // The module's own prefix is fine.
            Core().AddObservabilityModule<OwnPrefix>();
        }

        public sealed class Stray : ListenerModule
        {
            public override ModuleInfo Info { get; } = new("stray", "Stray", "2.0.0", "[2.0.0,3.0.0)");

            public override string ListenerName => "stray";

            public override string Prefix => "/other/";
        }

        [Fact]
        public void Listener_without_tls_refused_at_composition()
        {
            ListenerModule.Tls = false;
            try
            {
                var refused = Assert.Throws<ModuleCompositionException>(() => Core().AddObservabilityModule<ListenerModule>());
                Assert.Contains("must require TLS", refused.Message);
                // A disabled listener opens nothing and is not checked: a host that doesn't enable it has no port to protect.
                Core(Settings(enabled: false)).AddObservabilityModule<ListenerModule>();
                // An enabled one needs a port.
                var noPort = Settings();
                noPort.Remove("Agents:Port");
                Assert.Contains("Port", Assert.Throws<ModuleCompositionException>(() => Core(noPort).AddObservabilityModule<ListenerModule>()).Message);
            }
            finally
            {
                ListenerModule.Tls = true;
            }
        }

        [Fact]
        public void The_runtime_tells_whether_an_endpoint_is_tls()
        {
            // The check reads a Kestrel property by name; a runtime that renamed it would answer false for every listener, which this pins as a failing test.
            Assert.True(TlsCheck.Available);
            using var probe = TlsProbe.Create();
            probe.Options.Listen(IPAddress.Loopback, 0, listen =>
            {
                Assert.False(TlsCheck.IsTls(listen));
                listen.UseHttps(M5.Certificate());
                Assert.True(TlsCheck.IsTls(listen));
            });
        }

        private static async Task<WebApplication> StartAsync()
        {
            ListenerModule.Tls = true;
            var builder = Core();
            builder.WebHost.UseTestServer();
            builder.AddObservabilityModule<ListenerModule>();
            builder.Services.RemoveAll<IHostedService>();
            var app = builder.Build();
            // The connection's local port is what a real server gives: here a header says it.
            app.Use((context, next) =>
            {
                if (int.TryParse(context.Request.Headers["X-Local-Port"], out var port))
                {
                    context.Connection.LocalPort = port;
                }
                return next(context);
            });
            app.UseObservabilityModuleListeners();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapJuiceObservability();
            await app.StartAsync(Ct);
            return app;
        }

        private static HttpRequestMessage Request(string path, int localPort, string? host = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("X-Local-Port", localPort.ToString());
            request.Headers.Host = host ?? $"localhost:{localPort}";
            return request;
        }

        [Fact]
        public async Task Listener_routes_absent_on_main_port()
        {
            await using var app = await StartAsync();
            using var client = app.GetTestClient();

            // On its own port: the module's endpoint answers, with no core sign-in (the module authenticates), and nothing else of the host does.
            var ping = await client.SendAsync(Request("/agent/v1/ping", Port), Ct);
            Assert.Equal((HttpStatusCode.OK, "pong"), (ping.StatusCode, await ping.Content.ReadAsStringAsync(Ct)));
            Assert.Equal("anonymous", await (await client.SendAsync(Request("/agent/v1/who", Port), Ct)).Content.ReadAsStringAsync(Ct));
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Request("/health/live", Port), Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Request("/api/v1/tenants", Port), Ct)).StatusCode);
            Assert.Contains((await client.SendAsync(Request("/agent/v2/ping", Port), Ct)).StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.Unauthorized });

            // On the main port: the prefix is 404 whatever Host header the request carries, and the host's own routes are as they were.
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Request("/agent/v1/ping", 5180), Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Request("/agent/v1/ping", 5180, host: $"localhost:{Port}"), Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Request("/agent/", 5180), Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request("/health/live", 5180), Ct)).StatusCode);
        }

        [Fact]
        public async Task A_host_without_the_listener_middleware_still_serves_nothing_on_the_main_port()
        {
            ListenerModule.Tls = true;
            var builder = Core();
            builder.WebHost.UseTestServer();
            builder.AddObservabilityModule<ListenerModule>();
            builder.Services.RemoveAll<IHostedService>();
            await using var app = builder.Build();
            // The port the connection came in on, and no UseObservabilityModuleListeners: the endpoint's own check is all there is.
            app.Use((context, next) =>
            {
                context.Connection.LocalPort = int.Parse(context.Request.Headers["X-Local-Port"]!);
                return next(context);
            });
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapJuiceObservability();
            await app.StartAsync(Ct);
            using var client = app.GetTestClient();

            // The Host header is the caller's to write: on the main port, claiming the listener's, the endpoint is still not there.
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Request("/agent/v1/ping", 5180, host: $"localhost:{Port}"), Ct)).StatusCode);
            Assert.Contains((await client.SendAsync(Request("/agent/v1/ping", 5180), Ct)).StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.Unauthorized });
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request("/agent/v1/ping", Port), Ct)).StatusCode);
        }

        public sealed class ApiNamed : ListenerModule
        {
            public override ModuleInfo Info { get; } = new("api", "Api", "2.0.0", "[2.0.0,3.0.0)");

            public override string Prefix => "/api/";

            public override string ListenerName => "api";
        }

        public sealed class ServicesNamed : ListenerModule
        {
            public override ModuleInfo Info { get; } = new("services", "Services", "2.0.0", "[2.0.0,3.0.0)");

            public override string Prefix => "/services/";

            public override string ListenerName => "services";
        }

        public sealed class ApiPrefixOfAnother : ListenerModule
        {
            public override ModuleInfo Info { get; } = new("pager", "Pager", "2.0.0", "[2.0.0,3.0.0)");

            public override string Prefix => "/api/";

            public override string ListenerName => "pager";
        }

        [Fact]
        public void A_listener_prefix_is_never_a_segment_the_host_uses()
        {
            ListenerModule.Tls = true;
            // /api/ and /auth/: the name is reserved too, so a module can't be named for them.
            Assert.Contains("reserved", Assert.Throws<ModuleCompositionException>(() => Core().AddObservabilityModule<ApiNamed>()).Message);
            Assert.NotNull(ModuleValidation.Name("api"));
            Assert.NotNull(ModuleValidation.Name("auth"));
            Assert.NotNull(ModuleValidation.Name("agent"));
            // A Console page's segment, a prefix of another module's name, and the core's own routes.
            Assert.Contains("which the host uses", Assert.Throws<ModuleCompositionException>(() => Core().AddObservabilityModule<ServicesNamed>()).Message);
            Assert.Throws<ModuleCompositionException>(() => Core().AddObservabilityModule<ApiPrefixOfAnother>());
        }

        [Fact]
        public async Task Disabled_listener_leaves_the_prefix_unserved_everywhere()
        {
            ListenerModule.Tls = true;
            var builder = Core(Settings(enabled: false));
            builder.WebHost.UseTestServer();
            builder.AddObservabilityModule<ListenerModule>();
            builder.Services.RemoveAll<IHostedService>();
            await using var app = builder.Build();
            app.UseObservabilityModuleListeners();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapJuiceObservability();
            await app.StartAsync(Ct);
            using var client = app.GetTestClient();
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Request("/agent/v1/ping", Port), Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Request("/agent/v1/ping", 5180), Ct)).StatusCode);
            Assert.Empty(app.Services.GetServices<ModuleListenerRegistration>());
            Assert.Single(app.Services.GetServices<ModuleListenerClaim>());
        }

        // The host's own addresses, as Kestrel would have chosen them: what the core's agent listener did for itself until D2, now done once for every module listener.
        private static IReadOnlyList<string> Endpoints(params (string Key, string Value)[] settings)
            => [.. HostAddresses.Of(new ConfigurationBuilder().AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))).Build())
                .Select(e => $"{(e.Https ? "https" : "http")} {e.Host ?? "*"}:{e.Port}")];

        [Fact]
        public void The_host_keeps_its_URLS_as_it_would_without_a_listener()
        {
            Assert.Equal(["http *:5000", "https localhost:5001", "http 10.0.0.5:80", "http *:8081"],
                Endpoints(("URLS", "http://+:5000;https://localhost:5001;http://10.0.0.5;http://*:8081/")));
            // URLS wins over the port settings, as in ASP.NET Core.
            Assert.Equal(["http *:5000"], Endpoints(("URLS", "http://+:5000"), ("HTTP_PORTS", "9000")));
        }

        [Fact]
        public void A_host_name_in_URLS_listens_everywhere_as_Kestrel_would_instead_of_failing()
            => Assert.Equal(["http *:8080", "http *:5000"], Endpoints(("URLS", "http://api.internal:8080;http://[::]:5000")));

        [Fact]
        public void A_host_with_Kestrel_endpoints_keeps_them_and_gets_only_the_module_listener()
            => Assert.Empty(Endpoints(("Kestrel:Endpoints:Http:Url", "http://*:8080"), ("HTTP_PORTS", "8080")));

        [Fact]
        public void Without_URLS_the_host_keeps_its_HTTP_and_HTTPS_ports_or_8080()
        {
            Assert.Equal(["http *:8080", "http *:8081", "https *:8443"], Endpoints(("HTTP_PORTS", "8080;8081"), ("HTTPS_PORTS", "8443")));
            Assert.Equal(["http *:8080"], Endpoints());
        }

        [Fact]
        public void Kestrel_is_given_the_listener_with_the_hosts_own_addresses()
        {
            ListenerModule.Tls = true;
            var settings = Settings();
            settings["URLS"] = "http://*:5180";
            var builder = Core(settings);
            builder.AddObservabilityModule<ListenerModule>();
            using var app = builder.Build();
            using var probe = TlsProbe.Create();
            var options = probe.Options;
            foreach (var configure in app.Services.GetServices<Microsoft.Extensions.Options.IConfigureOptions<KestrelServerOptions>>())
            {
                configure.Configure(options);
            }
            // The host's own address and the listener's are both named: naming one alone would have switched the other off.
            Assert.Contains(options.CodeBackedListenOptions(), l => l.IPEndPoint?.Port == 5180);
            Assert.Contains(options.CodeBackedListenOptions(), l => l.IPEndPoint?.Port == Port && TlsCheck.IsTls(l));
        }

        [Fact]
        public void A_listener_on_the_hosts_own_port_is_refused()
        {
            ListenerModule.Tls = true;
            var settings = Settings();
            settings["URLS"] = $"http://*:{Port}";
            var builder = Core(settings);
            builder.AddObservabilityModule<ListenerModule>();
            // Kestrel is configured as the host is built: the clash stops the host before it listens.
            Assert.Contains("port of its own", Assert.Throws<InvalidOperationException>(() => builder.Build()).Message);
        }
    }

    internal static class KestrelTestExtensions
    {
        /// <summary>The endpoints code named, which Kestrel keeps in an internal list.</summary>
        public static IEnumerable<ListenOptions> CodeBackedListenOptions(this KestrelServerOptions options)
            => (IEnumerable<ListenOptions>)typeof(KestrelServerOptions).GetProperty("CodeBackedListenOptions", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(options)!;
    }
}
