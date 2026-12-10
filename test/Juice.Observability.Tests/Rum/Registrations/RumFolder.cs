using System.Net;
using System.Text.Json;
using Juice.Observability.Api.Rum.Gateway;
using Juice.Observability.Extensibility;
using Juice.Observability.Rum.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Juice.Observability.Tests.Rum.Registrations
{
    /// <summary>A folder for what the rum module writes (snapshot, the Gateway's token) and both receivers' token files, with a host's settings for them.</summary>
    internal sealed class RumFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("rum1c-").FullName;
        public string Snapshot => System.IO.Path.Combine(Path, "snapshot.json");
        public string GatewayToken => System.IO.Path.Combine(Path, "gateway-token");
        public string RumTokens => System.IO.Path.Combine(Path, "rum-gateway-tokens");
        public string OtlpTokens => System.IO.Path.Combine(Path, "otlp-tokens");
        public string Legacy => System.IO.Path.Combine(Path, "legacy");

        public RumFolder() => File.WriteAllText(Legacy, "sharedA juice-sample\n");

        /// <summary>The worker is off unless asked: the tests run its passes themselves.</summary>
        public Dictionary<string, string> Settings(bool rum = true, bool worker = false) => new()
        {
            ["Rum:Enabled"] = rum.ToString(), ["Rum:SnapshotPath"] = Snapshot, ["Rum:GatewayTokenFile"] = GatewayToken, ["Rum:GatewayTokensFile"] = RumTokens,
            ["Otlp:SourceTokens:File"] = OtlpTokens, ["Otlp:SourceTokens:LegacyFile"] = Legacy, ["Otlp:SourceTokens:Interval"] = "01:00:00",
            ["Modules:rum:Workers:rum-gateway:Enabled"] = worker.ToString(),
        };

        public static string[] Lines(string file) => File.Exists(file) ? File.ReadAllLines(file) : [];

        public RumSnapshot ReadSnapshot() => JsonSerializer.Deserialize<RumSnapshot>(File.ReadAllText(Snapshot), JsonSerializerOptions.Web)!;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    internal static class RumApi
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        public static string Registrations(Guid tenant) => $"/api/v1/tenants/{tenant}/rum/registrations";

        public static object Request(string name = "web", string environment = "production", string profile = "internal", string[]? origins = null) => new
        {
            serviceNamespace = "shop", serviceName = name, environment, profile, allowedOrigins = origins ?? ["https://shop.example"],
        };

        public static object Update(int sampleRate = 1, bool disabled = false, string[]? origins = null) => new
        {
            allowedOrigins = origins ?? ["https://shop.example"], propagationOrigins = Array.Empty<string>(), queryAllowlist = new[] { "page" }, profile = "internal",
            sampleRate, retentionDays = 14, ratePerKeyPerSecond = 50, ratePerClientPerMinute = 300, disabled,
        };

        public static async Task<JsonElement> CreateAsync(Caller admin, Guid tenant, object? body = null)
        {
            using var created = await admin.PostAsync(Registrations(tenant), body ?? Request());
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            return await Caller.JsonAsync(created);
        }

        /// <summary>One pass of the <c>rum-gateway</c> worker, as its lease holder runs it (the first after taking the lease), logging to <paramref name="logs"/> if given.</summary>
        public static async Task PassAsync(IServiceProvider services, LogCapture? logs = null)
        {
            await using var scope = services.CreateAsyncScope();
            object[] args = logs is null ? [] : [LoggerFactory.Create(b => b.AddProvider(logs)).CreateLogger<RumGatewayWorker>()];
            await ActivatorUtilities.CreateInstance<RumGatewayWorker>(scope.ServiceProvider, args).RunOnceAsync(new LeasedPass(RumGatewayWorker.Name, 1, true, CancellationToken.None), Ct);
        }
    }
}
