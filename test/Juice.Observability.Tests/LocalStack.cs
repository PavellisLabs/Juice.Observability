using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// The running <c>deploy/local</c> stack: its generated secrets, and helpers to send OTLP through the Collector,
    /// query ClickHouse, create a scratch PostgreSQL database and get Keycloak tokens. Integration tests call
    /// <see cref="RequireAvailable"/> first and are skipped when the stack is not up. They send through the
    /// <c>otel-collector-test</c> Collector (<c>--profile test</c>), which stamps <see cref="TenantKey"/>, so what they
    /// write stays out of the tenant the running API works on.
    /// </summary>
    public static class LocalStack
    {
        /// <summary>The integration tests' tenant Id, which the test Collector stamps (it was local-test before the tenant pattern).</summary>
        public const string TenantKey = "0193f0aa-0000-7000-8000-0000000000f1";

        // ─── Where the stack is: JUICE_STACK_* (deploy/local/e2e/run-all.sh); the defaults below are the shared demo stack's, used only with JUICE_STACK_ALLOW_SHARED=1 ───

        /// <summary>The host the published ports are reached on (<c>JUICE_STACK_HOST</c>, default 127.0.0.1).</summary>
        public static string StackHost => Setting("JUICE_STACK_HOST", "127.0.0.1");

        /// <summary>PostgreSQL (<c>JUICE_STACK_POSTGRES_PORT</c>, default 5433).</summary>
        public static int PostgresPort => Port("JUICE_STACK_POSTGRES_PORT", 5433);

        /// <summary>ClickHouse HTTPS (<c>JUICE_STACK_CLICKHOUSE_PORT</c>, default 8443).</summary>
        public static int ClickHousePort => Port("JUICE_STACK_CLICKHOUSE_PORT", 8443);

        /// <summary>The test Collector's OTLP HTTP port (<c>JUICE_STACK_TEST_COLLECTOR_PORT</c>, default 14318).</summary>
        public static int TestCollectorPort => Port("JUICE_STACK_TEST_COLLECTOR_PORT", 14318);

        /// <summary>The deployment's own Collector, OTLP HTTP (<c>JUICE_STACK_COLLECTOR_PORT</c>, default 4318).</summary>
        public static int CollectorPort => Port("JUICE_STACK_COLLECTOR_PORT", 4318);

        /// <summary>The test Collector's integration receiver, OTLP HTTP (<c>JUICE_STACK_TEST_INTEGRATIONS_PORT</c>, default 14320).</summary>
        public static int TestIntegrationsPort => Port("JUICE_STACK_TEST_INTEGRATIONS_PORT", 14320);

        /// <summary>The deployment's own Collector, integration receiver (<c>JUICE_STACK_INTEGRATIONS_PORT</c>, default 4320).</summary>
        public static int IntegrationsPort => Port("JUICE_STACK_INTEGRATIONS_PORT", 4320);

        /// <summary>The platform API and Console (<c>JUICE_STACK_API_PORT</c>, default 5180).</summary>
        public static int ApiPort => Port("JUICE_STACK_API_PORT", 5180);

        /// <summary>Keycloak's public address (<c>JUICE_STACK_KEYCLOAK</c>, default http://localhost:8080), without a trailing slash.</summary>
        public static string KeycloakUrl => Setting("JUICE_STACK_KEYCLOAK", "http://localhost:8080").TrimEnd('/');

        private static int KeycloakPort => new Uri(KeycloakUrl).Port;

        /// <summary>The stack's ClickHouse reader, on a port nothing listens on: a ClickHouse that is down.</summary>
        public static string ClickHouseDown => ClickHouseReader.Replace($"Port={ClickHousePort}", "Port=9");

        private static string Setting(string name, string fallback) => Resolve(name, fallback, Environment.GetEnvironmentVariable);

        /// <summary>
        /// A setting from the environment. Unset, it is an error unless <c>JUICE_STACK_ALLOW_SHARED=1</c>: a partly set stack must never fill its gaps with the
        /// shared demo stack's ports (only the host keeps its default).
        /// </summary>
        public static string Resolve(string name, string fallback, Func<string, string?> environment)
        {
            if (environment(name) is { Length: > 0 } value)
            {
                return value;
            }
            if (name != "JUICE_STACK_HOST" && environment("JUICE_STACK_ALLOW_SHARED") != "1")
            {
                throw new InvalidOperationException($"{name} is not set: set every JUICE_STACK_* port and JUICE_STACK_KEYCLOAK for the stack (deploy/local/e2e/run-all.sh does), or JUICE_STACK_ALLOW_SHARED=1 to use the shared demo stack's ports.");
            }
            return fallback;
        }

        /// <summary>True when the run named a stack: any <c>JUICE_STACK_*</c> variable (<c>JUICE_STACK_ALLOW_SHARED=1</c> opts in to the shared demo stack).</summary>
        public static bool StackChosen(IEnumerable<string> variableNames) => variableNames.Any(n => n.StartsWith("JUICE_STACK_"));

        private static int Port(string name, int fallback) => int.Parse(Setting(name, fallback.ToString()));


        private static readonly Lazy<string?> Directory = new(() =>
            ResolveDeployDirectory(AppContext.BaseDirectory, Environment.GetEnvironmentVariable, MainCheckout));

        /// <summary>
        /// Where <c>deploy/local</c> (its <c>.env</c> and <c>secrets/</c>) is found, in this order: the folder named by <c>JUICE_STACK_DEPLOY</c>
        /// (an isolated stack, deploy/local/e2e/run-all.sh, which always wins so a run never reads the shared stack's secrets); the checkout's own
        /// <c>deploy/local</c> when it has a <c>.env</c>; the folder named by <c>JUICE_LOCAL_DEPLOY</c>; the main worktree's
        /// <c>deploy/local</c>. Null when none has a <c>.env</c>, so CI skips the stack-backed tests.
        /// </summary>
        public static string? ResolveDeployDirectory(string startDirectory, Func<string, string?> environment, Func<string, string?> mainCheckout)
        {
            var isolated = environment("JUICE_STACK_DEPLOY");
            if (!string.IsNullOrWhiteSpace(isolated))
            {
                // Set means set: a folder without .env is no stack (never a fall back to the shared one).
                return File.Exists(Path.Combine(isolated, ".env")) ? isolated : null;
            }
            for (var dir = new DirectoryInfo(startDirectory); dir is not null; dir = dir.Parent)
            {
                var own = Path.Combine(dir.FullName, "deploy", "local");
                if (File.Exists(Path.Combine(own, ".env")))
                {
                    return own;
                }
            }
            var configured = environment("JUICE_LOCAL_DEPLOY");
            if (!string.IsNullOrWhiteSpace(configured) && File.Exists(Path.Combine(configured, ".env")))
            {
                return configured;
            }
            for (var dir = new DirectoryInfo(startDirectory); dir is not null; dir = dir.Parent)
            {
                if (System.IO.Directory.Exists(Path.Combine(dir.FullName, ".git")) || File.Exists(Path.Combine(dir.FullName, ".git")))
                {
                    var main = mainCheckout(dir.FullName);
                    var candidate = main is null ? null : Path.Combine(main, "deploy", "local");
                    return candidate is not null && File.Exists(Path.Combine(candidate, ".env")) ? candidate : null;
                }
            }
            return null;
        }

        /// <summary>The main worktree of the checkout at <paramref name="checkout"/>: the parent of the repository's common git dir.</summary>
        private static string? MainCheckout(string checkout)
        {
            try
            {
                var info = new System.Diagnostics.ProcessStartInfo("git", "rev-parse --path-format=absolute --git-common-dir")
                {
                    WorkingDirectory = checkout,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var process = System.Diagnostics.Process.Start(info);
                var output = process?.StandardOutput.ReadToEnd().Trim();
                if (process is null || !process.WaitForExit(5000) || process.ExitCode != 0 || string.IsNullOrEmpty(output))
                {
                    return null;
                }
                return Path.GetDirectoryName(Path.GetFullPath(output, checkout).TrimEnd('/', '\\'));
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>The stack folder the tests use (see <see cref="ResolveDeployDirectory"/>), or null when there is none.</summary>
        public static string? DeployDirectory => Directory.Value;

        private static readonly Lazy<Dictionary<string, string>> Env = new(() => Directory.Value is null ? [] :
            File.ReadAllLines(Path.Combine(Directory.Value, ".env"))
                .Where(l => l.Contains('=') && !l.TrimStart().StartsWith('#'))
                .Select(l => l.Split('=', 2)).ToDictionary(p => p[0].Trim(), p => p[1].Trim()));

        private static readonly bool Chosen = StackChosen(Environment.GetEnvironmentVariables().Keys.Cast<string>());

        /// <summary>Why the stack the run named can't be used, or null when it can. Read once: every test asks it.</summary>
        private static readonly Lazy<string?> Unusable = new(() =>
            Directory.Value is null ? "no stack folder: set JUICE_STACK_DEPLOY to the stack's folder (the one holding its .env)"
            : new[] { PostgresPort, ClickHousePort, TestCollectorPort, KeycloakPort }.Where(port => !Listening(port)).ToList() is { Count: > 0 } closed
                ? $"nothing answers on {StackHost} port {string.Join(", ", closed)}"
            : null);

        /// <summary>
        /// Skips the test when the run names no stack. A stack the run named that can't be used fails it instead: 861 tests skipping, and so checking
        /// nothing, is what a passing run would otherwise look like (#246).
        /// </summary>
        public static void RequireAvailable()
        {
            if (Chosen && Unusable.Value is { } why)
            {
                Assert.Fail($"the test stack named by JUICE_STACK_* can't be used: {why}");
            }
            Assert.SkipUnless(Chosen, "no test stack: set the JUICE_STACK_* variables of an isolated stack (deploy/local/e2e/run-all.sh), or JUICE_STACK_ALLOW_SHARED=1 to use the shared demo stack (which must be running)");
        }

        public static string Secret(string key) => Env.Value[key];

        /// <summary>
        /// A database of the stack's PostgreSQL. Each pool is capped (<see cref="MaxPoolSize"/>): a host keeps one for the platform and one for its
        /// embedded notification pipeline, and the suite runs hosts in parallel on a server shared with other runs; past the cap a test waits for a
        /// connection rather than taking the server's last ones. Over TLS, as the stack accepts no other, the server checked against its CA.
        /// </summary>
        public static string PostgresConnection(string database)
            => $"Host={StackHost};Port={PostgresPort};Database={database};Username=juice;Password={Secret("POSTGRES_PASSWORD")};Maximum Pool Size={MaxPoolSize};" +
               $"SSL Mode=VerifyFull;Root Certificate={CaFile}";

        /// <summary>The stack's CA, which PostgreSQL's and ClickHouse's certificates chain to (G1).</summary>
        public static string CaFile => Path.Combine(DeployDirectory ?? "", "secrets", "tls", "ca.crt");

        public const int MaxPoolSize = 50;

        public static string ClickHouseReader
            => $"Host={StackHost};Port={ClickHousePort};Protocol=https;Username=platform_reader;Password={Secret("CLICKHOUSE_PLATFORM_PASSWORD")};Database=otel";

        /// <summary>The platform sampler's ClickHouse user (Phase 11): a few system tables only.</summary>
        public static string ClickHouseMonitor
            => $"Host={StackHost};Port={ClickHousePort};Protocol=https;Username=platform_monitor;Password={Secret("CLICKHOUSE_MONITOR_PASSWORD")}";

        public static string Authority => $"{KeycloakUrl}/realms/juice";

        /// <summary>
        /// Whether the stack's host takes a connection on the port. Synchronous: an asynchronous connect waited on for a second could time out while
        /// hundreds of tests start at once, and a port that answered would read as closed (#246).
        /// </summary>
        internal static bool Listening(int port)
        {
            try
            {
                using var client = new TcpClient();
                client.Connect(StackHost, port);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // ─── OTLP through the Collector ───────────────────────────────────────

        /// <summary>
        /// Sends a request again, for up to 30 s, while it can't connect: IngestStack restarts the test Collector to load the tokens it issues,
        /// and a test class sending beside it could meet the restart (#292). The request never reached the Collector, so nothing is sent twice.
        /// </summary>
        internal sealed class ReconnectHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                for (var deadline = DateTime.UtcNow.AddSeconds(30); ; await Task.Delay(500, cancellationToken))
                {
                    try
                    {
                        return await base.SendAsync(request, cancellationToken);
                    }
                    catch (HttpRequestException e) when (e.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError
                        && DateTime.UtcNow < deadline)
                    {
                    }
                }
            }
        }

        private static readonly Lazy<HttpClient> Otlp = new(() =>
            OtlpClient(TestCollectorPort, File.ReadAllText(Path.Combine(Directory.Value!, "secrets", "otlp-tokens")).Split(' ', '\n')[0].Trim()));

        /// <summary>An OTLP/HTTP client of a Collector port that trusts only the stack's CA and sends <paramref name="token"/>.</summary>
        public static HttpClient OtlpClient(int port, string token)
        {
            var ca = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(Directory.Value!, "secrets", "tls", "ca.crt"));
            var handler = new SocketsHttpHandler
            {
                // Below the Collector's idle timeout (60 s, as the client's default): at the same 60 s, a pooled connection the Collector is
                // closing could still be picked, and the POST ended prematurely (#278).
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
                SslOptions = new SslClientAuthenticationOptions
                {
                    // Trust only the stack's CA, as the hosts do with OTEL_EXPORTER_OTLP_CERTIFICATE.
                    RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                    {
                        if (certificate is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;
                        using var chain = new X509Chain();
                        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                        chain.ChainPolicy.CustomTrustStore.Add(ca);
                        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                        return chain.Build(new X509Certificate2(certificate));
                    },
                },
            };
            var client = new HttpClient(new ReconnectHandler(handler)) { BaseAddress = new Uri($"https://localhost:{port}") };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }

        /// <summary>Posts OTLP/JSON to the Collector (<c>traces</c>, <c>metrics</c> or <c>logs</c>).</summary>
        public static async Task SendAsync(string signal, JsonObject body)
        {
            using var response = await Otlp.Value.PostAsync($"/v1/{signal}",
                new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
            response.EnsureSuccessStatusCode();
        }

        // ─── ClickHouse (admin, for waiting and seeding only) ─────────────────

        /// <summary>ClickHouse's HTTPS interface as admin, trusting only the stack's CA.</summary>
        public static HttpClient ClickHouseAdmin => ClickHouse.Value;

        private static readonly Lazy<HttpClient> ClickHouse = new(() =>
        {
            var handler = new SocketsHttpHandler();
            handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
            handler.SslOptions.CertificateChainPolicy.CustomTrustStore.ImportFromPemFile(CaFile);
            var client = new HttpClient(handler) { BaseAddress = new Uri($"https://{StackHost}:{ClickHousePort}") };
            client.DefaultRequestHeaders.Add("X-ClickHouse-User", "admin");
            client.DefaultRequestHeaders.Add("X-ClickHouse-Key", Secret("CLICKHOUSE_ADMIN_PASSWORD"));
            return client;
        });

        public static async Task<string> ClickHouseAsync(string sql)
        {
            using var response = await ClickHouse.Value.PostAsync("/", new StringContent(sql));
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            return text.Trim();
        }

        /// <summary>Waits until ClickHouse holds <paramref name="expected"/> spans of a service (exporter batches flush every second).</summary>
        public static async Task WaitForSpansAsync(string serviceName, int expected)
        {
            for (var i = 0; i < 100; i++)
            {
                if (int.Parse(await ClickHouseAsync($"SELECT count() FROM otel.otel_traces WHERE ServiceName = '{serviceName}'")) >= expected)
                {
                    return;
                }
                await Task.Delay(200);
            }
            Assert.Fail($"{expected} spans of {serviceName} did not reach ClickHouse");
        }

        // ─── PostgreSQL scratch database ──────────────────────────────────────

        /// <summary>A new, migrated database with the local tenant provisioned; dropped on dispose.</summary>
        public static async Task<ScratchDatabase> CreateDatabaseAsync(bool provisionTenant = true)
        {
            var database = await CreateEmptyDatabaseAsync();
            await using var db = database.Context();
            await db.Database.MigrateAsync();
            if (provisionTenant)
            {
                db.Tenants.Add(new PlatformTenant { Key = TenantKey, DisplayName = TenantKey });
                await db.SaveChangesAsync();
            }
            return database;
        }

        internal static readonly ConcurrentDictionary<string, byte> Scratch = new();

        static LocalStack()
        {
            // A test that fails between create and dispose (or never disposes) must not leave its database behind.
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                foreach (var name in Scratch.Keys)
                {
                    // One failed drop must not skip the others or crash the exit.
                    try { new ScratchDatabase(name).DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                    catch (Exception) { }
                }
            };
        }

        /// <summary>A new, empty (not migrated) database; dropped on dispose, or when the test process exits.</summary>
        public static async Task<ScratchDatabase> CreateEmptyDatabaseAsync()
        {
            var name = $"juice_obs_test_{Guid.NewGuid():N}";
            Scratch[name] = 0;
            await using var admin = new NpgsqlConnection(PostgresConnection("juice_observability"));
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", admin);
            await create.ExecuteNonQueryAsync();
            return new ScratchDatabase(name);
        }

        // ─── Keycloak tokens ──────────────────────────────────────────────────

        private static readonly HttpClient Keycloak = new();
        private static readonly Dictionary<string, Task<string>> Tokens = [];

        /// <summary>
        /// An access token for a demo user from the <c>juice-platform-test</c> client, requested once per test run (tokens
        /// live 5 minutes) as a real client would. Many parallel password grants for one user trip Keycloak's
        /// brute-force detection and lock the user out.
        /// </summary>
        public static Task<string> TokenAsync(string user)
        {
            lock (Tokens)
            {
                if (!Tokens.TryGetValue(user, out var token) || token.IsFaulted)
                {
                    Tokens[user] = token = RequestTokenAsync(user);
                }
                return token;
            }
        }

        private static async Task<string> RequestTokenAsync(string user)
        {
            using var response = await Keycloak.PostAsync($"{Authority}/protocol/openid-connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = "juice-platform-test",
                ["username"] = user,
                ["password"] = Secret("KEYCLOAK_DEMO_PASSWORD"),
            }));
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(response.IsSuccessStatusCode, json.ToString());
            return json.GetProperty("access_token").GetString()!;
        }
    }

    public sealed class ScratchDatabase(string name) : IAsyncDisposable
    {
        public string Name { get; } = name;

        public string ConnectionString => LocalStack.PostgresConnection(Name);

        public PlatformDbContext Context()
        {
            var options = new DbContextOptionsBuilder<PlatformDbContext>();
            PlatformDbContext.Configure(options, ConnectionString);
            return new PlatformDbContext(options.Options);
        }

        public async ValueTask DisposeAsync()
        {
            // This database's pools only: ClearAllPools closed the idle connections of every test running beside it, and they reconnected,
            // about 4.7k loopback connections in TIME_WAIT per full run (Juice.Notifications #86).
            foreach (var connectionString in new[] { ConnectionString, PlatformDbContext.WithoutGssProbe(ConnectionString) })
            {
                NpgsqlConnection.ClearPool(new NpgsqlConnection(connectionString));
            }
            await using var admin = new NpgsqlConnection(LocalStack.PostgresConnection("juice_observability"));
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {Name} WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
            LocalStack.Scratch.TryRemove(Name, out _);
        }
    }
}
