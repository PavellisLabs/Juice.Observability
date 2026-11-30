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
    /// ClickHouse, and the integration token file. Where they are comes from <see cref="LocalStack"/> (<c>JUICE_STACK_*</c>), the one mechanism the e2e
    /// harness uses too; the test Collector is restarted with <c>docker compose</c> in the stack folder, under the caller's <c>COMPOSE_PROJECT_NAME</c>.
    /// Tests call <see cref="RequireAvailable"/> first, so CI (no <c>.env</c>) skips them.
    /// </summary>
    internal static class IngestStack
    {
        public const string Plugin = "sample.jobs";

        // Ports and the stack folder follow LocalStack (JUICE_STACK_*, deploy/local/e2e/run-all.sh): one mechanism for the e2e harness and the tests.

        public static int IngestPort => LocalStack.TestIntegrationsPort;
        public static int AppPort => LocalStack.TestCollectorPort;
        public static int ClickHousePort => LocalStack.ClickHousePort;

        public static readonly string? Deploy = LocalStack.DeployDirectory;

        public static string TokenFile => Path.Combine(Deploy!, "secrets", "integration-otlp-tokens");

        private static readonly Lazy<bool> Up = new(() => Deploy is not null
            && File.Exists(Path.Combine(Deploy, "secrets", "integration-otlp-tokens"))
            && new[] { IngestPort, AppPort, ClickHousePort }.All(Listening));

        public static void RequireAvailable()
            => Assert.SkipUnless(Up.Value, "the integration receiver of the local stack is not running (scripts/init.sh; docker compose --profile test up -d --wait)");

        /// <summary>The compose project of the shared stack (the demo on 5180), which tests that change state must never touch.</summary>
        public const string SharedProject = "juice-observability";

        /// <summary>
        /// Why a test that changes the stack (issues or revokes a token, restarts a Collector) must not run, or null when it may: only on a stack set apart
        /// for the tests, which is <c>JUICE_STACK_DEPLOY</c> set and a compose project (<c>COMPOSE_PROJECT_NAME</c>) that is not the shared one. Without
        /// them the tests fall back to the main checkout's stack, and that is somebody's demo.
        /// </summary>
        public static string? IsolationProblem(Func<string, string?> environment)
        {
            if (string.IsNullOrWhiteSpace(environment("JUICE_STACK_DEPLOY")))
            {
                return "JUICE_STACK_DEPLOY is not set: this test changes the stack, so it runs only against an isolated stack (deploy/local/e2e/run-all.sh)";
            }
            var project = environment("COMPOSE_PROJECT_NAME");
            if (string.IsNullOrWhiteSpace(project))
            {
                return "COMPOSE_PROJECT_NAME is not set: the stack's compose project must be named for this test to change it";
            }
            return string.Equals(project.Trim(), SharedProject, StringComparison.OrdinalIgnoreCase)
                ? $"the compose project is the shared '{SharedProject}': this test changes the stack, so it runs only against an isolated stack"
                : null;
        }

        /// <summary>Skips the calling test unless <see cref="IsolationProblem"/> allows it.</summary>
        public static void RequireIsolated()
        {
            if (IsolationProblem(Environment.GetEnvironmentVariable) is { } problem)
            {
                Assert.Skip(problem);
            }
        }

        private static bool Listening(int port)
        {
            try
            {
                using var client = new TcpClient();
                return client.ConnectAsync(LocalStack.StackHost, port).Wait(TimeSpan.FromSeconds(1)) && client.Connected;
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
            // Issuing writes the stack's token file and restarts its Collector: only on a stack set apart for the tests (see RequireIsolated).
            if (Find(plugin, instance) is null)
            {
                RequireIsolated();
            }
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
            if (args.Length > 0 && args[0] is "issue" or "revoke")
            {
                RequireIsolated();
                // The script's revoke reads the file and writes it back (grep, then cat), so an issue that lands between the two is lost: one
                // writer at a time, the lock EnsureToken holds (re-entrant) when it issues.
                lock (Http)
                {
                    return RunScript(args);
                }
            }
            return RunScript(args);
        }

        private static string RunScript(string[] args)
        {
            var (code, output, error) = Run("bash", ["scripts/integration-token.sh", .. args]);
            Assert.True(code == 0, error);
            return output;
        }

        private static void RestartCollector()
        {
            string[] compose = ["--profile", "test"];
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
            using var client = new HttpClient { BaseAddress = new Uri($"http://{LocalStack.StackHost}:{ClickHousePort}") };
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
