using System.Text.Json.Nodes;

namespace Juice.Observability.Tests.Integrations.Ingest
{
    /// <summary>E12 on the local stack: the integration receiver stamps the instance, kind and tenant from the token, and only from it (W-27).</summary>
    public class IntegrationIngestTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private const string InstanceA = "0aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa1";
        private const string InstanceB = "0bbbbbbbbbbbbbbbbbbbbbbbbbbbbbb2";
        private const string ForgedInstance = "0fffffffffffffffffffffffffffffff";

        private static string Run() => "ing" + Guid.NewGuid().ToString("N")[..10];

        [Theory]
        [InlineData("traces")]
        [InlineData("metrics")]
        [InlineData("logs")]
        public async Task Integration_token_stamps_instance_kind_and_tenant(string signal)
        {
            IngestStack.RequireAvailable();
            var token = IngestStack.EnsureToken(IngestStack.Plugin, InstanceA);
            var service = Run();

            Assert.Equal(200, await IngestStack.PostAsync(IngestStack.IngestPort, signal, IngestStack.Forged(signal, service, "x", "x", "x"), token, Ct));

            Assert.Equal($"{InstanceA}\t{IngestStack.Plugin}\t{LocalStack.TenantKey}", await IngestStack.IdentityOfAsync(signal, service, Ct));
        }

        [Fact]
        public async Task Forged_instance_kind_tenant_attributes_overwritten_from_token()
        {
            IngestStack.RequireAvailable();
            var token = IngestStack.EnsureToken(IngestStack.Plugin, InstanceB);
            var service = Run();

            await IngestStack.PostAsync(IngestStack.IngestPort, "traces", IngestStack.Forged("traces", service, InstanceA, "evil.plugin", "another-tenant"), token, Ct);

            // Only the token's identity: never the forged instance of another instance, nor the forged kind or tenant.
            Assert.Equal($"{InstanceB}\t{IngestStack.Plugin}\t{LocalStack.TenantKey}", await IngestStack.IdentityOfAsync("traces", service, Ct));
        }

        [Fact]
        public async Task App_token_juice_integration_attributes_stripped()
        {
            IngestStack.RequireAvailable();
            var service = Run();

            Assert.Equal(200, await IngestStack.PostAsync(IngestStack.AppPort, "traces", IngestStack.Forged("traces", service, ForgedInstance, IngestStack.Plugin, "x"), IngestStack.AppToken, Ct));

            Assert.Equal($"\t\t{LocalStack.TenantKey}", await IngestStack.IdentityOfAsync("traces", service, Ct));
        }

        [Fact]
        public async Task App_token_on_4320_401()
        {
            IngestStack.RequireAvailable();
            Assert.Equal(401, await IngestStack.PostAsync(IngestStack.IngestPort, "traces", IngestStack.Forged("traces", Run(), "x", "x", "x"), IngestStack.AppToken, Ct));
        }

        [Fact]
        public async Task Integration_token_on_4318_401()
        {
            IngestStack.RequireAvailable();
            var token = IngestStack.EnsureToken(IngestStack.Plugin, InstanceA);
            Assert.Equal(401, await IngestStack.PostAsync(IngestStack.AppPort, "traces", IngestStack.Forged("traces", Run(), "x", "x", "x"), token, Ct));
        }

        [Fact]
        public async Task Unknown_token_401()
        {
            IngestStack.RequireAvailable();
            var body = IngestStack.Forged("traces", Run(), "x", "x", "x");
            Assert.Equal(401, await IngestStack.PostAsync(IngestStack.IngestPort, "traces", body, $"jit_{IngestStack.Plugin}_{InstanceA}_{new string('e', 64)}", Ct));
            Assert.Equal(401, await IngestStack.PostAsync(IngestStack.IngestPort, "traces", body, null, Ct));
        }

        [Fact]
        public async Task Placeholder_line_never_yields_identity()
        {
            IngestStack.RequireAvailable();
            var service = Run();

            // The Collector accepts the placeholder as a bearer, but no identity can be read from it: the record is dropped.
            var status = await IngestStack.PostAsync(IngestStack.IngestPort, "traces", IngestStack.Forged("traces", service, ForgedInstance, "evil.plugin", "x"), IngestStack.Placeholder, Ct);
            Assert.True(status is 200 or 401, status.ToString());
            await Task.Delay(3000, Ct);

            Assert.Equal("0", await IngestStack.QueryAsync($"SELECT count() FROM otel.otel_traces WHERE ServiceName = '{service}'", Ct));
        }

        [Fact]
        public async Task Token_text_never_stored()
        {
            IngestStack.RequireAvailable();
            var token = IngestStack.EnsureToken(IngestStack.Plugin, InstanceA);
            var secret = token.Split('_')[^1];
            foreach (var signal in new[] { "traces", "metrics", "logs" })
            {
                await IngestStack.PostAsync(IngestStack.IngestPort, signal, IngestStack.Forged(signal, Run(), "x", "x", "x"), token, Ct);
            }
            await Task.Delay(3000, Ct);

            foreach (var table in new[] { "otel_traces", "otel_metrics_gauge", "otel_logs" })
            {
                var count = await IngestStack.QueryAsync(
                    $"SELECT count() FROM otel.{table} WHERE position(toString(ResourceAttributes), '{secret}') > 0 OR position(toString(ResourceAttributes), 'jit_') > 0 " +
                    $"OR position(toString(ResourceAttributes), 'juice.integration.bearer') > 0", Ct);
                Assert.Equal("0", count);
            }
        }

        [Fact]
        public async Task Two_authorization_headers_never_bind_the_forged_identity()
        {
            IngestStack.RequireAvailable();
            var token = IngestStack.EnsureToken(IngestStack.Plugin, InstanceA);
            var service = Run();
            var forged = $"jit_{IngestStack.Plugin}_{InstanceB}_{new string('d', 64)}";
            // Whether the stack sends two headers or one joined value, no record may carry an identity: the forged one never binds.
            Assert.Contains(await IngestStack.PostRawAsync(IngestStack.IngestPort, "traces", IngestStack.Forged("traces", service, "x", "x", "x"), [forged, token], Ct), new[] { 200, 401 });
            Assert.Contains(await IngestStack.PostRawAsync(IngestStack.IngestPort, "traces", IngestStack.Forged("traces", service, "x", "x", "x"), [token, forged], Ct), new[] { 200, 401 });
            await Task.Delay(3000, Ct);

            Assert.Equal("0", await IngestStack.QueryAsync($"SELECT count() FROM otel.otel_traces WHERE ServiceName = '{service}'", Ct));
        }

        [Fact]
        public void Integration_token_issue_revoke_roundtrip()
        {
            IngestStack.RequireAvailable();
            var instance = "0c" + Guid.NewGuid().ToString("N")[..30];
            // The token file is shared with every other test of the stack: EnsureToken appends the instances A and B's tokens (and restarts the Collector)
            // whenever one of them asks first. So the file as a whole is not compared (an entry another test added between two reads is not this test's):
            // only this instance's lines are, and that every line that was there before is still there after (a revoke that took more than its own fails).
            // The reads here are outside IngestStack's writer lock. That is safe today: a read can only see a file another test's issue appended to (never
            // a half-written revoke, because every revoke, this one included, runs under the lock and no other test revokes), and the assertions below
            // hold whatever others append. A test that revokes someone else's instance would need these reads under the lock too.
            var before = ReadLines();

            var token = IngestStack.Script("issue", "sample.jobs", instance).Trim();

            Assert.Matches($"^jit_sample\\.jobs_{instance}_[0-9a-f]{{64}}$", token);
            Assert.Single(ReadLines(), l => l.StartsWith(token + " ", StringComparison.Ordinal));
            Assert.Contains($"sample.jobs {instance}", IngestStack.Script("list"));
            Assert.DoesNotContain(token.Split('_')[^1], IngestStack.Script("list"));

            IngestStack.Script("revoke", instance);

            var after = ReadLines();
            Assert.DoesNotContain(after, l => l.Contains(instance, StringComparison.Ordinal));
            Assert.Empty(before.Except(after));
        }

        private static string[] ReadLines() => File.ReadAllLines(IngestStack.TokenFile);
    }
}
