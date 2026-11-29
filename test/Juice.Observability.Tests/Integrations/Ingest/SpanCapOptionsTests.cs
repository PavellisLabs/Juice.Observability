using Juice.Observability.Api.Integrations.Ingest;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Tests.Integrations.Ingest
{
    /// <summary>The per-run span cap sizes the exporter's queue, which is allocated up front: so the cap has a ceiling, refused at startup.</summary>
    [Trait("Milestone", "INT-I3")]
    public sealed class SpanCapOptionsTests
    {
        private static IHost HostWith(int max)
        {
            var builder = Host.CreateApplicationBuilder();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [$"{IntegrationsOtlpOptions.Section}:MaxSpansPerRun"] = max.ToString() });
            IntegrationIngestComposition.AddOptions(builder.Services, builder.Configuration);
            return builder.Build();
        }

        [Theory]
        [InlineData(1, 2048)]
        [InlineData(2048, 2048)]
        [InlineData(10000, 10000)]
        [InlineData(IntegrationsOtlpOptions.MaxSpansPerRunLimit, IntegrationsOtlpOptions.MaxSpansPerRunLimit)]
        public void Queue_size_follows_the_option(int max, int expected) => Assert.Equal(expected, IntegrationTelemetryFactory.QueueSize(max));

        [Fact]
        public async Task Cap_at_the_limit_starts()
        {
            using var host = HostWith(IntegrationsOtlpOptions.MaxSpansPerRunLimit);
            await host.StartAsync(TestContext.Current.CancellationToken);
            Assert.Equal(IntegrationsOtlpOptions.MaxSpansPerRunLimit, host.Services.GetRequiredService<IOptions<IntegrationsOtlpOptions>>().Value.MaxSpansPerRun);
            await host.StopAsync(TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task Over_cap_value_is_refused_at_startup_naming_the_key_and_limit()
        {
            using var host = HostWith(IntegrationsOtlpOptions.MaxSpansPerRunLimit + 1);
            var e = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(TestContext.Current.CancellationToken));
            var message = string.Join(" ", e.Failures);
            Assert.Contains("MaxSpansPerRun", message);
            Assert.Contains(IntegrationsOtlpOptions.MaxSpansPerRunLimit.ToString(), message);
        }
    }
}
