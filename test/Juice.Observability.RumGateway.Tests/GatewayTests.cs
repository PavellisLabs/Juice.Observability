using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Juice.Observability.RumGateway.Tests
{
    /// <summary>The RUM-0 skeleton: alive, and refusing every ingest until RUM-1a.</summary>
    public class GatewayTests : IClassFixture<WebApplicationFactory<Program>>
    {
        private readonly HttpClient _client;

        public GatewayTests(WebApplicationFactory<Program> factory) => _client = factory.CreateClient();

        [Fact]
        public async Task Gateway_healthz_200_and_ingest_503()
        {
            var ct = TestContext.Current.CancellationToken;
            using var health = await _client.GetAsync("/healthz", ct);
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);

            foreach (var path in new[] { "/v1/rum/jrk_0123456789abcdef0123456789abcdef/traces", "/v1/rum/jrk_0123456789abcdef0123456789abcdef/logs", "/v1/rum/x" })
            {
                using var post = await _client.PostAsync(path, new StringContent("{}"), ct);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, post.StatusCode);
                Assert.Equal("", await post.Content.ReadAsStringAsync(ct));
                using var preflight = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Options, path), ct);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, preflight.StatusCode);
            }
        }
    }
}
