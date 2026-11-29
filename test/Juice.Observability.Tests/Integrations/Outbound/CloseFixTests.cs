using Juice.Observability.Api.Integrations;
using Juice.Observability.Api.Integrations.Outbound;
using Juice.Observability.Extensibility;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Tests.Integrations.Outbound
{
    /// <summary>Review fixes of the I3 close: the order a run's objects are closed in, and the ingest token never leaving as a credential.</summary>
    [Trait("Milestone", "INT-I3")]
    public sealed class CloseFixTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed class NoPlugins : IIntegrationPluginRegistry
        {
            public IReadOnlyList<IntegrationDescriptor> All => [];

            public bool TryGet(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IntegrationDescriptor? descriptor)
            {
                descriptor = null;
                return false;
            }

            public IIntegrationPlugin Resolve(IServiceProvider services, string key) => throw new NotSupportedException();
        }

        private sealed class Probe
        {
            public FakeClient? Client;
            public volatile bool ClientClosedWhenFlushStarted;
        }

        private sealed class FakeClient : IIntegrationHttpClient, IAsyncDisposable
        {
            private volatile bool _closed;

            public bool Closed => _closed;

            public Task<IntegrationHttpResponse> SendAsync(IntegrationHttpRequest request, CancellationToken ct)
                => _closed ? throw new IntegrationEgressException(IntegrationEgressRefusal.Closed, "x:1") : throw new NotSupportedException();

            public ValueTask DisposeAsync()
            {
                _closed = true;
                return ValueTask.CompletedTask;
            }
        }

        private sealed class FakeHttpFactory(Probe probe) : IIntegrationHttpFactory
        {
            public IIntegrationHttpClient Create(IntegrationInstance instance, IntegrationDescriptor descriptor, IIntegrationSecrets secrets) => probe.Client = new FakeClient();
        }

        private sealed class SlowTelemetry(Probe probe) : IIntegrationTelemetry, IAsyncDisposable
        {
            public bool Enabled => false;

            public System.Diagnostics.ActivitySource Executions { get; } = new("Juice.Tests.Slow." + Guid.NewGuid().ToString("N"));

            public async ValueTask DisposeAsync()
            {
                // A flush that takes seconds: what the plugin can still do meanwhile is the point.
                probe.ClientClosedWhenFlushStarted = probe.Client!.Closed;
                await Task.Delay(300);
                Executions.Dispose();
            }
        }

        private sealed class SlowTelemetryFactory(Probe probe) : IIntegrationTelemetryFactory
        {
            public IIntegrationTelemetry Create(IntegrationInstance instance, IIntegrationSecrets secrets) => new SlowTelemetry(probe);
        }

        [Fact]
        public async Task Slow_telemetry_flush_does_not_keep_the_outbound_client_open()
        {
            var probe = new Probe();
            var services = new ServiceCollection()
                .AddSingleton<IIntegrationPluginRegistry>(new NoPlugins())
                .AddSingleton<IOptions<IntegrationsOptions>>(Options.Create(new IntegrationsOptions()))
                .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
                .AddSingleton(TimeProvider.System)
                .AddSingleton<IIntegrationHttpFactory>(new FakeHttpFactory(probe))
                .AddSingleton<IIntegrationTelemetryFactory>(new SlowTelemetryFactory(probe))
                .AddScoped<RunResources>()
                .BuildServiceProvider();
            await using var scope = services.CreateAsyncScope();
            var instance = new IntegrationInstance { TenantId = Guid.NewGuid(), PluginKey = "sample.jobs" };

            var context = IntegrationContextFactory.Create(instance, scope.ServiceProvider, new RunCheckpoints((_, _) => ValueTask.FromResult<IntegrationCheckpoint?>(null)));
            await scope.ServiceProvider.GetRequiredService<RunResources>().DisposeAsync();

            Assert.True(probe.ClientClosedWhenFlushStarted, "the client is closed before the telemetry starts its flush");
            var later = await Assert.ThrowsAsync<IntegrationEgressException>(() => context.Http.SendAsync(new IntegrationHttpRequest(HttpMethod.Get, new Uri("https://example.com/")), Ct));
            Assert.Equal(IntegrationEgressRefusal.Closed, later.Reason);
        }

        [Theory]
        [InlineData("otlpToken")]
        [InlineData("OTLPTOKEN")]
        public async Task Ingest_token_is_never_a_credential_for_an_outbound_host(string secret)
        {
            var destination = new IntegrationDestination("example.com", 443, Internal: false, AllowHttp: false);
            using var rig = ClientRig.Create(list: [destination], declared: ["otlpToken"], secrets: new Dictionary<string, string> { ["otlpToken"] = "jit_canary" });
            foreach (var credential in new IntegrationCredential[] { new IntegrationCredential.Bearer(secret), new IntegrationCredential.Header("X-Key", secret),
                new IntegrationCredential.Basic(secret, secret) })
            {
                var refused = await Assert.ThrowsAsync<IntegrationEgressException>(() => rig.Client.SendAsync(
                    new IntegrationHttpRequest(HttpMethod.Get, new Uri("https://example.com/")) { Credential = credential }, Ct));
                Assert.Equal(IntegrationEgressRefusal.HeaderRefused, refused.Reason);
            }
            Assert.DoesNotContain("otlpToken", rig.SecretsAsked, StringComparer.OrdinalIgnoreCase);
        }
    }
}
