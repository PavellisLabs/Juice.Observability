using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace Juice.Observability.Tests.Integrations.Ingest
{
    /// <summary>
    /// The local stack's test Collector, seen from the integration ingest tests: its integration receiver (4320), its application receiver (4318),
    /// ClickHouse, and the integration token file. Ports default to the stack's (14320, 14318, 8123) and can be moved with
    /// <c>JUICE_I3_INGEST_PORT</c>, <c>JUICE_I3_APP_PORT</c> and <c>JUICE_I3_CLICKHOUSE_PORT</c> for a stack run under another compose project
    /// (<c>JUICE_I3_COMPOSE</c> holds the compose arguments used to restart the test Collector, default <c>--profile test</c>).
    /// Tests call <see cref="RequireAvailable"/> first, so CI (no <c>.env</c>) skips them.
    /// </summary>
    internal static class IngestStack
    {
        public const string Plugin = "sample.jobs";

        private static int Port(string variable, int fallback)
            => int.TryParse(Environment.GetEnvironmentVariable(variable), out var port) ? port : fallback;

        public static int IngestPort => Port("JUICE_I3_INGEST_PORT", 14320);
        public static int AppPort => Port("JUICE_I3_APP_PORT", 14318);
        public static int ClickHousePort => Port("JUICE_I3_CLICKHOUSE_PORT", 8123);

        public static readonly string? Deploy = LocalStack.ResolveDeployDirectory(AppContext.BaseDirectory, Environment.GetEnvironmentVariable, _ => null);

        public static string TokenFile => Path.Combine(Deploy!, "secrets", "integration-otlp-tokens");

        private static readonly Lazy<bool> Up = new(() => Deploy is not null
            && File.Exists(Path.Combine(Deploy, "secrets", "integration-otlp-tokens"))
            && new[] { IngestPort, AppPort, ClickHousePort }.All(Listening));

        public static void RequireAvailable()
            => Assert.SkipUnless(Up.Value, "the integration receiver of the local stack is not running (scripts/init.sh; docker compose --profile test up -d --wait)");

        private static bool Listening(int port)
        {
            try
            {
                using var client = new TcpClient();
                return client.ConnectAsync("127.0.0.1", port).Wait(TimeSpan.FromSeconds(1)) && client.Connected;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static readonly Lazy<HttpClient> Http = new(() =>
        {
            var ca = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(Deploy!, "secrets", "tls", "ca.crt"));
            return new HttpClient(new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions
                {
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
            });
        });

        /// <summary>Posts OTLP/JSON with the given bearer (none when null); returns the HTTP status.</summary>
        public static async Task<int> PostAsync(int port, string signal, JsonObject body, string? bearer, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://localhost:{port}/v1/{signal}")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            if (bearer is not null)
            {
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
            }
            using var response = await Http.Value.SendAsync(request, ct);
            return (int)response.StatusCode;
        }

        /// <summary>Posts with several <c>Authorization: Bearer</c> headers, in the order given.</summary>
        public static async Task<int> PostRawAsync(int port, string signal, JsonObject body, string[] bearers, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://localhost:{port}/v1/{signal}")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            foreach (var bearer in bearers)
            {
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
            }
            using var response = await Http.Value.SendAsync(request, ct);
            return (int)response.StatusCode;
        }

        public static string AppToken => File.ReadAllText(Path.Combine(Deploy!, "secrets", "otlp-tokens")).Split(' ', '\n')[0].Trim();

        public static string Placeholder => File.ReadLines(TokenFile).First().Split(' ')[0].Trim();

        /// <summary>The token a test uses for an instance: found in the file when issued earlier, else issued (and the test Collector restarted, once for all asked).</summary>
        public static string EnsureToken(string plugin, string instance)
        {
            var existing = Find(plugin, instance);
            if (existing is not null)
            {
                return existing;
            }
            lock (Http)
            {
                existing = Find(plugin, instance);
                if (existing is not null)
                {
                    return existing;
                }
                var token = Script("issue", plugin, instance).Trim();
                RestartCollector();
                return token;
            }
        }

        private static string? Find(string plugin, string instance)
            => File.ReadAllLines(TokenFile).Select(l => l.Split(' ')[0]).FirstOrDefault(t => t.StartsWith($"jit_{plugin}_{instance}_", StringComparison.Ordinal));

        /// <summary>Runs <c>scripts/integration-token.sh</c> (bash) in the deploy directory; returns its stdout.</summary>
        public static string Script(params string[] args)
        {
            var (code, output, error) = Run("bash", ["scripts/integration-token.sh", .. args]);
            Assert.True(code == 0, error);
            return output;
        }

        private static void RestartCollector()
        {
            var compose = (Environment.GetEnvironmentVariable("JUICE_I3_COMPOSE") ?? "--profile test").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var (code, _, error) = Run("docker", ["compose", .. compose, "restart", "otel-collector-test"]);
            Assert.True(code == 0, error);
            for (var i = 0; i < 100 && !Listening(IngestPort); i++)
            {
                Thread.Sleep(200);
            }
            Thread.Sleep(1500);
        }

        private static (int Code, string Output, string Error) Run(string file, IEnumerable<string> args)
        {
            var info = new ProcessStartInfo(file) { WorkingDirectory = Deploy!, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in args)
            {
                info.ArgumentList.Add(arg);
            }
            info.Environment["MSYS_NO_PATHCONV"] = "1";
            using var process = Process.Start(info)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            Assert.True(process.WaitForExit(120_000), "command timed out");
            return (process.ExitCode, output.Result, error.Result);
        }

        public static async Task<string> QueryAsync(string sql, CancellationToken ct)
        {
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{ClickHousePort}") };
            client.DefaultRequestHeaders.Add("X-ClickHouse-User", "admin");
            client.DefaultRequestHeaders.Add("X-ClickHouse-Key", LocalStack.Secret("CLICKHOUSE_ADMIN_PASSWORD"));
            using var response = await client.PostAsync("/?query=" + Uri.EscapeDataString(sql), new StringContent(""), ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            Assert.True(response.IsSuccessStatusCode, text);
            return text.TrimEnd((char)10, (char)13);
        }

        /// <summary>Polls until the query's first line is not empty (or <paramref name="expected"/>), up to 20 s.</summary>
        public static async Task<string> WaitAsync(string sql, CancellationToken ct, string? expected = null)
        {
            var last = "";
            for (var i = 0; i < 100; i++)
            {
                last = await QueryAsync(sql, ct);
                if (expected is null ? last.Length > 0 : last == expected)
                {
                    return last;
                }
                await Task.Delay(200, ct);
            }
            return last;
        }

        public static string Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "000000";

        /// <summary>An OTLP/JSON body of one signal whose resource carries the forged attributes a hostile sender would set.</summary>
        public static JsonObject Forged(string signal, string service, string forgedInstance, string forgedKind, string forgedTenant)
        {
            JsonArray attributes =
            [
                Attr("service.name", service), Attr("juice.integration.instance", forgedInstance),
                Attr("juice.integration.kind", forgedKind), Attr("juice.platform_tenant_id", forgedTenant),
            ];
            var resource = new JsonObject { ["attributes"] = attributes };
            var now = Now;
            return signal switch
            {
                "traces" => new JsonObject
                {
                    ["resourceSpans"] = new JsonArray(new JsonObject
                    {
                        ["resource"] = resource,
                        ["scopeSpans"] = new JsonArray(new JsonObject
                        {
                            ["spans"] = new JsonArray(new JsonObject
                            {
                                ["traceId"] = Guid.NewGuid().ToString("N"), ["spanId"] = Guid.NewGuid().ToString("N")[..16], ["name"] = "ingest-test", ["kind"] = 1,
                                ["startTimeUnixNano"] = now, ["endTimeUnixNano"] = now,
                            }),
                        }),
                    }),
                },
                "metrics" => new JsonObject
                {
                    ["resourceMetrics"] = new JsonArray(new JsonObject
                    {
                        ["resource"] = resource,
                        ["scopeMetrics"] = new JsonArray(new JsonObject
                        {
                            ["metrics"] = new JsonArray(new JsonObject
                            {
                                ["name"] = "ingest.test",
                                ["gauge"] = new JsonObject { ["dataPoints"] = new JsonArray(new JsonObject { ["timeUnixNano"] = now, ["asDouble"] = 1 }) },
                            }),
                        }),
                    }),
                },
                _ => new JsonObject
                {
                    ["resourceLogs"] = new JsonArray(new JsonObject
                    {
                        ["resource"] = resource,
                        ["scopeLogs"] = new JsonArray(new JsonObject
                        {
                            ["logRecords"] = new JsonArray(new JsonObject { ["timeUnixNano"] = now, ["body"] = new JsonObject { ["stringValue"] = "ingest-test" } }),
                        }),
                    }),
                },
            };
        }

        private static JsonObject Attr(string key, string value) => new() { ["key"] = key, ["value"] = new JsonObject { ["stringValue"] = value } };

        public static string Table(string signal) => signal switch { "traces" => "otel_traces", "metrics" => "otel_metrics_gauge", _ => "otel_logs" };

        /// <summary>Instance, kind and tenant of the records of one service, tab separated, one line per distinct combination.</summary>
        public static Task<string> IdentityOfAsync(string signal, string service, CancellationToken ct)
            => WaitAsync($"SELECT DISTINCT ResourceAttributes['juice.integration.instance'], ResourceAttributes['juice.integration.kind'], ResourceAttributes['juice.platform_tenant_id'] " +
                         $"FROM otel.{Table(signal)} WHERE ServiceName = '{service}' FORMAT TSV", ct);
    }
}
