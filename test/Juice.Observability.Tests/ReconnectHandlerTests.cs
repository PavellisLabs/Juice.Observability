using System.Net;

namespace Juice.Observability.Tests
{
    public class ReconnectHandlerTests
    {
        private sealed class Failing(HttpRequestError error, int failures) : HttpMessageHandler
        {
            public int Calls { get; private set; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => ++Calls <= failures
                    ? throw new HttpRequestException(error, "failed")
                    : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }

        [Theory]
        [InlineData(HttpRequestError.ConnectionError)]
        [InlineData(HttpRequestError.SecureConnectionError)]
        public async Task A_request_that_could_not_connect_is_sent_again_Async(HttpRequestError error)
        {
            var inner = new Failing(error, failures: 2);
            using var client = new HttpClient(new LocalStack.ReconnectHandler(inner));

            using var response = await client.PostAsync("https://localhost/v1/traces", new StringContent("{}"), TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(3, inner.Calls);
        }

        [Fact]
        public async Task A_request_that_reached_the_Collector_is_not_sent_again_Async()
        {
            var inner = new Failing(HttpRequestError.ResponseEnded, failures: 1);
            using var client = new HttpClient(new LocalStack.ReconnectHandler(inner));

            await Assert.ThrowsAsync<HttpRequestException>(
                () => client.PostAsync("https://localhost/v1/traces", new StringContent("{}"), TestContext.Current.CancellationToken));
            Assert.Equal(1, inner.Calls);
        }
    }
}
