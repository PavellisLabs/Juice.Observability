using System.Net;
using Juice.Observability.Api.Integrations;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Integrations.Health;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Observability.Tests.Integrations.Changes
{
    /// <summary>A validation that timed out doesn't leave its run objects open while the plugin's call lingers (I3, review of B). Local stack, except the unit test.</summary>
    [Trait("Milestone", "INT-I3")]
    public sealed class ValidationTimeoutTests
    {
        private sealed class Tracking : IIntegrationHttpFactory
        {
            public readonly List<TrackedClient> Clients = [];

            public IIntegrationHttpClient Create(IntegrationInstance instance, IntegrationDescriptor descriptor, IIntegrationSecrets secrets)
            {
                var client = new TrackedClient();
                lock (Clients)
                {
                    Clients.Add(client);
                }
                return client;
            }
        }

        private sealed class TrackedClient : IIntegrationHttpClient, IAsyncDisposable
        {
            public volatile bool Disposed;

            public Task<IntegrationHttpResponse> SendAsync(IntegrationHttpRequest request, CancellationToken ct) => throw new NotSupportedException();

            public ValueTask DisposeAsync()
            {
                Disposed = true;
                return ValueTask.CompletedTask;
            }
        }

        [Fact]
        public async Task Abandoning_a_call_whose_cancel_callback_throws_still_closes_everything()
        {
            // The plugin registered a callback on its token that throws: Cancel() raises an AggregateException, which is no failure of the host's.
            using var token = new CancellationTokenSource();
            token.Token.Register(() => throw new InvalidOperationException("the plugin's callback threw"));
            var resources = new RunResources();
            var client = resources.Track(new TrackedClient());
            var released = false;

            await IntegrationRunServices.AbandonAsync(token, resources, () => released = true);

            Assert.True(token.IsCancellationRequested, "the token is cancelled");
            Assert.True(client.Disposed, "the run objects are closed");
            Assert.True(released, "the rest is handed to the end of the call");
            // Already cancelled and disposed sources are no failure either.
            await IntegrationRunServices.AbandonAsync(token, resources, () => { });
            token.Dispose();
            await IntegrationRunServices.AbandonAsync(token, resources, () => { });
        }

        [Fact]
        public async Task Timed_out_validation_context_is_disposed_and_its_token_cancelled()
        {
            var tracking = new Tracking();
            await using var host = await IntegrationHealthHost.StartAsync(new Dictionary<string, string?> { ["Modules:integrations:ValidateTimeout"] = "00:00:01" },
                compose: b => b.Services.AddSingleton<IIntegrationHttpFactory>(tracking));
            var instance = await host.AddAsync(IntegrationState.Configured);
            // The plugin ignores cancellation, so its call is still running when the endpoint answers.
            host.Control.ValidateDelay = TimeSpan.FromSeconds(8);
            host.Control.IgnoreCancellation = true;

            using var admin = host.Host.As("admin");
            var response = await admin.PostAsync($"/api/v1/tenants/{host.Host.TenantId}/integrations/instances/{instance}/validate", null, TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("timeout", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            var client = Assert.Single(tracking.Clients);
            // Closed and cancelled at the timeout, not when the plugin's call finally returns.
            Assert.True(client.Disposed, "the context's client is disposed");
            Assert.True(host.Control.ValidateToken.IsCancellationRequested, "the plugin's token is cancelled");
        }
    }
}
