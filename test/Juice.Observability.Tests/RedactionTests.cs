using System.Text.Json.Nodes;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// The Collector's redaction (transform/redact, W-67): a credential-like key is deleted, but a flag about a credential is kept (#313), and a
    /// bearer token or a JWT is masked under any key.
    /// </summary>
    public class RedactionTests
    {
        [Fact]
        public async Task A_flag_about_a_credential_is_kept_and_the_credential_is_not_Async()
        {
            LocalStack.RequireAvailable();
            var service = $"redact-{Guid.NewGuid():N}"[..20];
            var body = Otlp.Logs([("service.name", service)], (DateTimeOffset.UtcNow, 9, "Authorization header present: True", null, null));
            body["resourceLogs"]![0]!["scopeLogs"]![0]!["logRecords"]![0]!["attributes"] = new JsonArray(
                Attr("hasAuthorization", new JsonObject { ["boolValue"] = true }), Attr("is_token_expired", Text("false")),
                Attr("authorization.present", new JsonObject { ["boolValue"] = true }), Attr("authorization", Text("Bearer abcdefghijklmnop")),
                Attr("api_key", Text("k-123456")), Attr("hashed_password", Text("x")), Attr("isSecretOf", Text("Bearer abcdefghijklmnop")));
            await LocalStack.SendAsync("logs", body);

            var stored = "";
            for (var i = 0; i < 50 && stored.Length == 0; i++)
            {
                stored = (await LocalStack.ClickHouseAsync(
                    $"SELECT toJSONString(LogAttributes) FROM otel.otel_logs WHERE ServiceName = '{service}' LIMIT 1")).Trim();
                if (stored.Length == 0) await Task.Delay(200, TestContext.Current.CancellationToken);
            }
            var attributes = JsonNode.Parse(stored)!.AsObject().ToDictionary(a => a.Key, a => a.Value!.GetValue<string>());
            Assert.Equal(new Dictionary<string, string>
            {
                ["hasAuthorization"] = "true", ["is_token_expired"] = "false", ["authorization.present"] = "true", ["isSecretOf"] = "Bearer ***",
            }, attributes);
        }

        private static JsonObject Attr(string key, JsonObject value) => new() { ["key"] = key, ["value"] = value };

        private static JsonObject Text(string value) => new() { ["stringValue"] = value };
    }
}
