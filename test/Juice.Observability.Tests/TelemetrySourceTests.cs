using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Juice.Observability.Api.Sources;
using Juice.Observability.Data;
using Juice.Observability.Tests.Rum.Registrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// Per-source OTLP tokens (ZT-1 G2, W-71): admin only; bound to a source at issue; at most two active; the database keeps a hash, the Collector's
    /// file the token; issue, rotate, revoke and expire audited; revocation and expiry reach the Collector without a restart.
    /// </summary>
    public class TelemetrySourceTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static string Repo()
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Juice.Observability.slnx"))) return dir.FullName;
            }
            throw new InvalidOperationException("repository root not found");
        }

        /// <summary>A folder for the token file, with a shared-token file of two lines (a token and a name, as init.sh writes).</summary>
        private sealed class TokenFolder : IDisposable
        {
            public string Path { get; } = Directory.CreateTempSubdirectory("zt1-").FullName;
            public string File => System.IO.Path.Combine(Path, "otlp-tokens");
            public string Legacy => System.IO.Path.Combine(Path, "legacy");

            public TokenFolder() => System.IO.File.WriteAllText(Legacy, "sharedA juice-sample\nsharedB host-collector\n");

            public string[] Lines() => System.IO.File.ReadAllLines(File);

            public Dictionary<string, string> Settings(bool allowLegacy = true) => new()
            {
                ["Otlp:SourceTokens:File"] = File, ["Otlp:SourceTokens:LegacyFile"] = Legacy, ["Otlp:SourceTokens:AllowLegacy"] = allowLegacy.ToString(),
                ["Otlp:SourceTokens:Interval"] = "01:00:00",
            };

            public void Dispose() => Directory.Delete(Path, recursive: true);
        }

        private static async Task<Guid> SourceAsync(Caller admin, Guid tenant, string name = "shop")
        {
            using var created = await admin.PostAsync($"/api/v1/tenants/{tenant}/telemetry/sources", new { name });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            return (await Caller.JsonAsync(created)).GetProperty("id").GetGuid();
        }

        private static async Task<HttpResponseMessage> IssueAsync(Caller caller, Guid tenant, Guid source, object? body = null)
            => await caller.PostAsync($"/api/v1/tenants/{tenant}/telemetry/sources/{source}/tokens", body ?? new { });

        [Fact]
        public async Task Only_an_admin_manages_sources_Async()
        {
            LocalStack.RequireAvailable();
            using var folder = new TokenFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (viewer, @operator, admin, tenant) = await Caller.AllAsync(client, database);
            var source = await SourceAsync(admin, tenant);

            foreach (var caller in new[] { viewer, @operator })
            {
                using var list = await caller.GetAsync($"/api/v1/tenants/{tenant}/telemetry/sources");
                Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
                using var create = await caller.PostAsync($"/api/v1/tenants/{tenant}/telemetry/sources", new { name = "other" });
                Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
                using var issue = await IssueAsync(caller, tenant, source);
                Assert.Equal(HttpStatusCode.Forbidden, issue.StatusCode);
            }
            await using var db = database.Context();
            Assert.Empty(await db.SourceTokens.ToListAsync(Ct));
            Assert.Equal(4, await db.AuditRecords.CountAsync(a => a.Outcome == AuditOutcome.Denied && (a.Operation == "telemetry-source.create" || a.Operation == "source-token.issue"), Ct));
        }

        [Fact]
        public async Task An_admin_of_another_tenant_gets_no_source_or_token_Async()
        {
            LocalStack.RequireAvailable();
            using var folder = new TokenFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            // The deployment (and its Collector) moves to another tenant at start; alice's tenant is then a second one she administers.
            var settings = folder.Settings();
            settings["Platform:TenantKey"] = Guid.CreateVersion7().ToString();
            settings["Platform:PreviousTenantKey"] = LocalStack.TenantKey;
            await using var factory = new ApiTests.ApiFactory(database, settings: settings);
            using var client = factory.CreateClient();
            Guid source;
            await using (var db = database.Context())
            {
                var second = new PlatformTenant { Key = LocalStack.TenantKey, DisplayName = "second" };
                db.Tenants.Add(second);
                var own = new TelemetrySource { TenantId = second.Id, Name = "shop", CreatedBy = "seed", CreatedAt = DateTimeOffset.UtcNow };
                db.TelemetrySources.Add(own);
                await db.SaveChangesAsync(Ct);
                source = own.Id;
            }
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);

            using var list = await admin.GetAsync($"/api/v1/tenants/{tenant}/telemetry/sources");
            using var create = await admin.PostAsync($"/api/v1/tenants/{tenant}/telemetry/sources", new { name = "other" });
            using var issue = await IssueAsync(admin, tenant, source);
            Assert.Equal([HttpStatusCode.Conflict, HttpStatusCode.Conflict, HttpStatusCode.Conflict], [list.StatusCode, create.StatusCode, issue.StatusCode]);
            await using var check = database.Context();
            Assert.Empty(await check.SourceTokens.ToListAsync(Ct));
            Assert.Equal(1, await check.TelemetrySources.CountAsync(Ct));
            Assert.DoesNotContain(System.IO.File.Exists(folder.File) ? folder.Lines() : [], l => l.StartsWith("jot_", StringComparison.Ordinal));
        }

        [Fact]
        public async Task Issue_rotate_and_revoke_follow_in_the_Collectors_file_and_the_audit_Async()
        {
            LocalStack.RequireAvailable();
            using var folder = new TokenFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            var source = await SourceAsync(admin, tenant);
            using (var taken = await admin.PostAsync($"/api/v1/tenants/{tenant}/telemetry/sources", new { name = "shop" }))
            {
                Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
            }

            using var first = await IssueAsync(admin, tenant, source);
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
            var one = await Caller.JsonAsync(first);
            var oneText = one.GetProperty("token").GetString()!;
            Assert.Matches($"^jot_{source:N}_[0-9a-f]{{64}}$", oneText);
            Assert.Equal([oneText, "sharedA juice-sample", "sharedB host-collector"], folder.Lines().Order(StringComparer.Ordinal));   // jot_ sorts first

            var two = await Caller.JsonAsync(await IssueAsync(admin, tenant, source, new { expiresInDays = 30 }));
            var twoText = two.GetProperty("token").GetString()!;
            Assert.InRange(two.GetProperty("expiresAt").GetDateTimeOffset(), DateTimeOffset.UtcNow.AddDays(29), DateTimeOffset.UtcNow.AddDays(31));
            using (var third = await IssueAsync(admin, tenant, source))
            {
                Assert.Equal(HttpStatusCode.Conflict, third.StatusCode);   // two active: revoke one first
            }
            using (var tooLong = await IssueAsync(admin, tenant, source, new { expiresInDays = 366 }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
            }

            // Rewritten in place, so a file opened before sees the revocation: the Collector keeps watching the same file (#334).
            using var opened = new FileStream(folder.File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var revoked = await admin.SendAsync(HttpMethod.Delete, $"/api/v1/tenants/{tenant}/telemetry/sources/{source}/tokens/{one.GetProperty("id").GetGuid()}");
            Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
            Assert.DoesNotContain(oneText, folder.Lines());
            Assert.Contains(twoText, folder.Lines());
            Assert.Equal(System.IO.File.ReadAllText(folder.File), await new StreamReader(opened).ReadToEndAsync(Ct));
            // The copy holds the same tokens: the same content, beside the file, and on Linux the same mode (640).
            Assert.Equal(System.IO.File.ReadAllText(folder.File), System.IO.File.ReadAllText(folder.File + ".tmp"));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, System.IO.File.GetUnixFileMode(folder.File + ".tmp"));
            }

            // A crash between emptying the file and writing it loses no token: the copy written first still has them.
            System.IO.File.WriteAllText(folder.File, "");
            await SourceTokenWorker.PassAsync(factory.Services.GetRequiredService<IServiceScopeFactory>(), Ct);
            Assert.Contains(twoText, folder.Lines());
            Assert.DoesNotContain(oneText, folder.Lines());

            // The list shows last four only; the database a hash only.
            var listed = await Caller.JsonAsync(await admin.GetAsync($"/api/v1/tenants/{tenant}/telemetry/sources"));
            var json = listed.GetRawText();
            Assert.DoesNotContain(oneText, json);
            Assert.DoesNotContain(twoText, json);
            Assert.True(listed.GetProperty("enabled").GetBoolean());
            Assert.Equal(2, listed.GetProperty("legacy").GetProperty("tokens").GetInt32());
            var tokens = listed.GetProperty("items")[0].GetProperty("tokens").EnumerateArray().ToList();
            Assert.Equal([true, false], tokens.Select(t => t.GetProperty("active").GetBoolean()));
            await using var db = database.Context();
            Assert.Equal([SourceTokenText.Hash(oneText), SourceTokenText.Hash(twoText)], (await db.SourceTokens.OrderBy(t => t.CreatedAt).Select(t => t.Hash).ToListAsync(Ct)));

            var audit = await db.AuditRecords.Where(a => a.Outcome == AuditOutcome.Succeeded).OrderBy(a => a.OccurredAt).ToListAsync(Ct);
            Assert.Equal(["telemetry-source.create", "source-token.issue", "source-token.rotate", "source-token.revoke"], audit.Select(a => a.Operation));
            Assert.All(audit.Skip(1), a => Assert.Equal(source.ToString(), a.Metadata["source"]));
            Assert.Equal(oneText[^4..], audit[1].Metadata["last4"]);
            Assert.DoesNotContain(audit, a => a.Metadata.Values.Any(v => v.Length > 40));   // never the token
        }

        [Fact]
        public async Task An_expired_token_is_recorded_and_dropped_from_the_file_Async()
        {
            LocalStack.RequireAvailable();
            using var folder = new TokenFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings(allowLegacy: false));
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            var source = await SourceAsync(admin, tenant);
            var text = (await Caller.JsonAsync(await IssueAsync(admin, tenant, source))).GetProperty("token").GetString()!;
            Assert.Equal([text], folder.Lines());   // shared tokens off: not copied in

            await using (var db = database.Context())
            {
                await db.SourceTokens.ExecuteUpdateAsync(s => s.SetProperty(t => t.ExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1)), Ct);
            }
            await SourceTokenWorker.PassAsync(factory.Services.GetRequiredService<IServiceScopeFactory>(), Ct);

            var left = Assert.Single(folder.Lines());
            Assert.NotEqual(text, left);
            Assert.False(SourceTokenText.IsToken(left));   // the placeholder that keeps the file from being empty
            await using var after = database.Context();
            var token = await after.SourceTokens.SingleAsync(Ct);
            Assert.Equal(SourceTokenWorker.Actor, token.RevokedBy);
            Assert.Single(await after.AuditRecords.Where(a => a.Operation == "source-token.expire" && a.Actor == SourceTokenWorker.Actor).ToListAsync(Ct));
        }

        [Fact]
        public async Task Without_a_file_the_feature_is_off_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database);
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            var source = await SourceAsync(admin, tenant);
            using var issue = await IssueAsync(admin, tenant, source);
            Assert.Equal(HttpStatusCode.Conflict, issue.StatusCode);
            Assert.False((await Caller.JsonAsync(await admin.GetAsync($"/api/v1/tenants/{tenant}/telemetry/sources"))).GetProperty("enabled").GetBoolean());
        }

        // ─── token separation (W-83, rum-0 §11): each receiver's file holds its own kind's tokens only ─────────────

        /// <summary>An OTLP source with an active token, and the Gateway's token from one pass of the rum worker.</summary>
        private static async Task<(string Otlp, string Gateway)> BothKindsAsync(Caller admin, Guid tenant, IServiceProvider services, RumFolder folder)
        {
            var source = await SourceAsync(admin, tenant);
            await RumApi.PassAsync(services);
            var gateway = File.ReadAllText(folder.GatewayToken).Trim();
            var otlp = (await Caller.JsonAsync(await IssueAsync(admin, tenant, source))).GetProperty("token").GetString()!;
            return (otlp, gateway);
        }

        [Fact]
        public async Task Otlp_file_never_holds_rumgateway_token()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            var (otlp, gateway) = await BothKindsAsync(admin, tenant, factory.Services, folder);

            await SourceTokenWorker.PassAsync(factory.Services.GetRequiredService<IServiceScopeFactory>(), Ct);
            Assert.Equal([otlp, "sharedA juice-sample"], RumFolder.Lines(folder.OtlpTokens).Order(StringComparer.Ordinal));
            Assert.DoesNotContain(gateway, File.ReadAllText(folder.OtlpTokens));
        }

        [Fact]
        public async Task Rum_file_holds_only_rumgateway_tokens()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            var (otlp, gateway) = await BothKindsAsync(admin, tenant, factory.Services, folder);

            await SourceTokenWorker.PassAsync(factory.Services.GetRequiredService<IServiceScopeFactory>(), Ct);
            Assert.Equal([gateway], RumFolder.Lines(folder.RumTokens));
            Assert.DoesNotContain(otlp, File.ReadAllText(folder.RumTokens));

            // The Gateway's token revoked: the file keeps one line nobody knows, never an empty list or a shared token.
            await using (var db = database.Context())
            {
                await db.SourceTokens.Where(t => t.Hash == SourceTokenText.Hash(gateway)).ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, DateTimeOffset.UtcNow), Ct);
            }
            await SourceTokenWorker.PassAsync(factory.Services.GetRequiredService<IServiceScopeFactory>(), Ct);
            var left = Assert.Single(RumFolder.Lines(folder.RumTokens));
            Assert.False(SourceTokenText.IsToken(left));
            Assert.DoesNotContain("shared", left);
        }

        [Fact]
        public async Task Existing_otlp_tokens_survive_upgrade_rewrite()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            string otlp;
            await using (var before = new ApiTests.ApiFactory(database, settings: folder.Settings(rum: false)))
            {
                using var client = before.CreateClient();
                var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
                otlp = (await Caller.JsonAsync(await IssueAsync(admin, tenant, await SourceAsync(admin, tenant)))).GetProperty("token").GetString()!;
            }

            // The same deployment with RUM turned on: its first rewrite keeps every backend token and the shared ones.
            await using var after = new ApiTests.ApiFactory(database, settings: folder.Settings());
            await SourceTokenWorker.PassAsync(after.Services.GetRequiredService<IServiceScopeFactory>(), Ct);
            Assert.Equal([otlp, "sharedA juice-sample"], RumFolder.Lines(folder.OtlpTokens).Order(StringComparer.Ordinal));
            Assert.False(SourceTokenText.IsToken(Assert.Single(RumFolder.Lines(folder.RumTokens))));
        }

        [Fact]
        public async Task Issue_for_browser_source_still_409()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            var browser = (await RumApi.CreateAsync(admin, tenant)).GetProperty("sourceId").GetGuid();
            await RumApi.PassAsync(factory.Services);
            await using var db = database.Context();
            var gateway = (await db.TelemetrySources.SingleAsync(s => s.Kind == TelemetrySourceKind.RumGateway, Ct)).Id;

            foreach (var source in new[] { browser, gateway })
            {
                using var issue = await IssueAsync(admin, tenant, source);
                Assert.Equal(HttpStatusCode.Conflict, issue.StatusCode);
            }
            Assert.Equal(1, await db.SourceTokens.CountAsync(Ct));   // the worker's own
        }

        [Fact]
        public async Task Generic_source_cannot_take_rum_names()
        {
            LocalStack.RequireAvailable();
            using var folder = new RumFolder();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var factory = new ApiTests.ApiFactory(database, settings: folder.Settings());
            using var client = factory.CreateClient();
            var (_, _, admin, tenant) = await Caller.AllAsync(client, database);
            foreach (var name in new[] { "rum-gateway", "RUM-Gateway", "browser:shop/web/production", "Browser:x" })
            {
                using var refused = await admin.PostAsync($"/api/v1/tenants/{tenant}/telemetry/sources", new { name });
                Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
                Assert.Contains("Reserved for Browser RUM", await refused.Content.ReadAsStringAsync(Ct));
            }

            // A source of another kind that took the Gateway's name before the rule: the worker says so once and skips, every pass.
            await using (var db = database.Context())
            {
                db.TelemetrySources.Add(new TelemetrySource { TenantId = tenant, Name = "rum-gateway", CreatedBy = "seed", CreatedAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync(Ct);
            }
            var logs = new LogCapture();
            await RumApi.PassAsync(factory.Services, logs);
            await RumApi.PassAsync(factory.Services);
            Assert.Contains(logs.At(Microsoft.Extensions.Logging.LogLevel.Error), e => e.Message.Contains("rum-gateway"));
            Assert.False(File.Exists(folder.GatewayToken));
            Assert.True(File.Exists(folder.Snapshot));
            await using var check = database.Context();
            Assert.False(await check.SourceTokens.AnyAsync(Ct));
            Assert.False(await check.TelemetrySources.AnyAsync(s => s.Kind == TelemetrySourceKind.RumGateway, Ct));
        }

        [Fact]
        public void The_Collector_stamps_the_source_from_the_token_and_reads_the_shared_volume()
        {
            var config = File.ReadAllText(Path.Combine(Repo(), "deploy", "local", "collector", "config.yaml"));
            Assert.Contains("filename: /etc/otelcol/source-tokens/otlp-tokens", config);
            Assert.Contains("- delete_matching_keys(attributes, \"^juice\\\\.source\\\\..*\")", config);   // a sender can't set it
            // Every app pipeline: strip, then the source steps, then the tenant.
            const string order = "processors: [memory_limiter, transform/strip_untrusted_tenant, resource/source_bearer, transform/source_identity, resource/stamp_tenant, transform/redact]";
            Assert.Equal(3, config.Split(order).Length - 1);
            var receiver = config[config.IndexOf("\n  otlp:\n", StringComparison.Ordinal)..config.IndexOf("\n  otlp/platform:", StringComparison.Ordinal)];
            Assert.Equal(2, receiver.Split("include_metadata: true").Length - 1);

            var compose = File.ReadAllText(Path.Combine(Repo(), "deploy", "local", "docker-compose.yml"));
            Assert.Contains("- source-tokens:/etc/otelcol/source-tokens:ro", compose);
            Assert.DoesNotContain("otlp-tokens:/etc/otelcol/secrets/otlp-tokens", compose);   // not a bind mount: its changes wouldn't reach the watch
        }

        // ─── the stack: the running API and the deployment's Collector ─────────────

        private static readonly HttpClient Api = new() { BaseAddress = new Uri($"http://{LocalStack.StackHost}:{LocalStack.ApiPort}") };

        private static async Task<JsonElement> ApiAsync(string token, HttpMethod method, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(method, $"/api/v1{path}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var response = await Api.SendAsync(request, Ct);
            var text = await response.Content.ReadAsStringAsync(Ct);
            Assert.True(response.IsSuccessStatusCode, $"{method} {path}: {(int)response.StatusCode} {text}");
            return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
        }

        /// <summary>alice (admin) of the deployment's own tenant (the CLI client), as PrometheusSourceTests does: the running API serves that tenant.</summary>
        private static async Task<string> AliceAsync()
        {
            using var keycloak = new HttpClient();
            using var response = await keycloak.PostAsync($"{LocalStack.Authority}/protocol/openid-connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password", ["client_id"] = "juice-platform-cli", ["username"] = "alice", ["password"] = LocalStack.Secret("KEYCLOAK_DEMO_PASSWORD"),
            }), Ct);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.True(response.IsSuccessStatusCode, json.ToString());
            return json.GetProperty("access_token").GetString()!;
        }

        /// <summary>One log record of <paramref name="service"/>, claiming a source of its own (which the Collector must replace).</summary>
        private static StringContent Log(string service) => new(new JsonObject
        {
            ["resourceLogs"] = new JsonArray(new JsonObject
            {
                ["resource"] = new JsonObject
                {
                    ["attributes"] = new JsonArray(
                        new JsonObject { ["key"] = "service.name", ["value"] = new JsonObject { ["stringValue"] = service } },
                        new JsonObject { ["key"] = "juice.source.id", ["value"] = new JsonObject { ["stringValue"] = "spoofed" } }),
                },
                ["scopeLogs"] = new JsonArray(new JsonObject
                {
                    ["logRecords"] = new JsonArray(new JsonObject
                    {
                        ["timeUnixNano"] = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000).ToString(),
                        ["body"] = new JsonObject { ["stringValue"] = "zt1" },
                    }),
                }),
            }),
        }.ToJsonString(), Encoding.UTF8, "application/json");

        private static async Task<HttpStatusCode> SendAsync(HttpClient collector, string service)
        {
            using var response = await collector.PostAsync("/v1/logs", Log(service), Ct);
            return response.StatusCode;
        }

        /// <summary>Polls until the Collector answers <paramref name="expected"/>: its file watch picks a rewrite up within a second or two.</summary>
        private static async Task<TimeSpan> UntilAsync(HttpClient collector, string service, HttpStatusCode expected)
        {
            var started = DateTimeOffset.UtcNow;
            while (await SendAsync(collector, service) != expected)
            {
                Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(10), $"the Collector didn't answer {expected} within 10 s");
                await Task.Delay(200, Ct);
            }
            return DateTimeOffset.UtcNow - started;
        }

        private static async Task<string> SourceIdOfAsync(string service)
        {
            for (var i = 0; i < 50; i++)
            {
                var id = await LocalStack.ClickHouseAsync($"SELECT any(ResourceAttributes['juice.source.id']) FROM otel.otel_logs WHERE ServiceName = '{service}'");
                if (id.Length > 0) return id;
                await Task.Delay(200, Ct);
            }
            Assert.Fail($"no log of {service} reached ClickHouse");
            return "";
        }

        [Fact]
        public async Task The_Collector_stamps_the_source_rotates_without_a_refusal_and_revokes_without_a_restart_Async()
        {
            LocalStack.RequireAvailable();
            var alice = await AliceAsync();
            var tenant = (await ApiAsync(alice, HttpMethod.Get, "/tenants")).GetProperty("items")[0].GetProperty("id").GetGuid();
            var sources = $"/tenants/{tenant}/telemetry/sources";
            var run = Guid.NewGuid().ToString("N")[..8];
            var source = (await ApiAsync(alice, HttpMethod.Post, sources, new { name = $"zt1-{run}" })).GetProperty("id").GetGuid();
            var issued = await ApiAsync(alice, HttpMethod.Post, $"{sources}/{source}/tokens", new { });
            using var collector = LocalStack.OtlpClient(LocalStack.CollectorPort, issued.GetProperty("token").GetString()!);

            // Accepted once the file watch has it, and stamped with its source, not the one the sender claimed.
            await UntilAsync(collector, $"zt1-{run}", HttpStatusCode.OK);
            Assert.Equal(source.ToString("N"), await SourceIdOfAsync($"zt1-{run}"));
            // A shared token of init.sh's: still accepted, and marked legacy.
            using var shared = LocalStack.OtlpClient(LocalStack.CollectorPort, File.ReadAllText(Path.Combine(LocalStack.DeployDirectory!, "secrets", "otlp-tokens")).Split(' ', '\n')[0].Trim());
            Assert.Equal(HttpStatusCode.OK, await SendAsync(shared, $"zt1-{run}-shared"));
            Assert.Equal("legacy", await SourceIdOfAsync($"zt1-{run}-shared"));

            // Rotations rewrite the file while the active token sends: no request of it is refused.
            using var sending = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var refused = 0;
            var sent = 0;
            var sender = Task.Run(async () =>
            {
                while (!sending.IsCancellationRequested)
                {
                    if (await SendAsync(collector, $"zt1-{run}") != HttpStatusCode.OK) Interlocked.Increment(ref refused);
                    Interlocked.Increment(ref sent);
                }
            }, Ct);
            for (var i = 0; i < 5; i++)
            {
                var second = await ApiAsync(alice, HttpMethod.Post, $"{sources}/{source}/tokens", new { });
                await ApiAsync(alice, HttpMethod.Delete, $"{sources}/{source}/tokens/{second.GetProperty("id").GetGuid()}");
            }
            await Task.Delay(2000, Ct);
            await sending.CancelAsync();
            await sender;
            Assert.True(sent > 20, $"only {sent} sent");
            Assert.Equal(0, refused);

            // Revoked: refused within seconds, with no Collector restart (nothing here restarts it).
            await ApiAsync(alice, HttpMethod.Delete, $"{sources}/{source}/tokens/{issued.GetProperty("id").GetGuid()}");
            var took = await UntilAsync(collector, $"zt1-{run}", HttpStatusCode.Unauthorized);
            Assert.True(took < TimeSpan.FromSeconds(5), $"revocation took {took}");
        }

        [Fact]
        public async Task Back_to_back_rewrites_all_apply_without_a_restart_Async()
        {
            // #334: rewrites in quick succession (issues and revokes on several sources at once). Each round ends with a revocation that must
            // apply within seconds.
            LocalStack.RequireAvailable();
            var alice = await AliceAsync();
            var tenant = (await ApiAsync(alice, HttpMethod.Get, "/tenants")).GetProperty("items")[0].GetProperty("id").GetGuid();
            var sources = $"/tenants/{tenant}/telemetry/sources";
            var run = Guid.NewGuid().ToString("N")[..8];
            var ids = new List<Guid>();
            for (var i = 0; i < 4; i++) ids.Add((await ApiAsync(alice, HttpMethod.Post, sources, new { name = $"zt1-{run}-{i}" })).GetProperty("id").GetGuid());

            var watched = ids[0];
            var current = await ApiAsync(alice, HttpMethod.Post, $"{sources}/{watched}/tokens", new { });
            for (var round = 0; round < 15; round++)
            {
                await Task.WhenAll(ids.Skip(1).Select(async id =>
                {
                    var token = await ApiAsync(alice, HttpMethod.Post, $"{sources}/{id}/tokens", new { });
                    await ApiAsync(alice, HttpMethod.Delete, $"{sources}/{id}/tokens/{token.GetProperty("id").GetGuid()}");
                }));
                var next = await ApiAsync(alice, HttpMethod.Post, $"{sources}/{watched}/tokens", new { });
                await ApiAsync(alice, HttpMethod.Delete, $"{sources}/{watched}/tokens/{current.GetProperty("id").GetGuid()}");

                using var revoked = LocalStack.OtlpClient(LocalStack.CollectorPort, current.GetProperty("token").GetString()!);
                using var issued = LocalStack.OtlpClient(LocalStack.CollectorPort, next.GetProperty("token").GetString()!);
                Assert.True(await UntilAsync(revoked, $"zt1-{run}", HttpStatusCode.Unauthorized) < TimeSpan.FromSeconds(5), $"round {round}: revocation late");
                Assert.True(await UntilAsync(issued, $"zt1-{run}", HttpStatusCode.OK) < TimeSpan.FromSeconds(5), $"round {round}: issue late");
                current = next;
            }
            await ApiAsync(alice, HttpMethod.Delete, $"{sources}/{watched}/tokens/{current.GetProperty("id").GetGuid()}");
        }
    }
}
