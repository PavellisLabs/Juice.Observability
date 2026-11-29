using System.Diagnostics;
using System.Diagnostics.Metrics;
using Juice.Observability.Api.Integrations;
using Juice.Observability.Api.Integrations.Ingest;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Integrations.Sample;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Tests.Integrations.Ingest
{
    /// <summary>A plugin's own telemetry (I3, decision 3): when it is on, why it is off, the span cap and the bounded flush.</summary>
    [Trait("Milestone", "INT-I3")]
    public sealed class IntegrationTelemetryTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly Guid Instance = Guid.Parse("0aaaaaaaaaaaaaaaaaaaaaaaaaaaaaa1");
        private static string Token(string plugin = "sample.jobs", Guid? instance = null) => $"jit_{plugin}_{(instance ?? Instance):N}_{new string('c', 64)}";

        private sealed class Secrets(Func<string> token) : IIntegrationSecrets
        {
            public ValueTask<string> GetAsync(string name, CancellationToken ct)
                => name == "otlpToken" ? ValueTask.FromResult(token()) : throw new IntegrationSecretException(name, "not a declared secret");
        }

        private static readonly Secrets NoToken = new(() => throw new IntegrationSecretException("otlpToken", "no reference is set"));

        private static IntegrationInstance Make(string plugin = "sample.jobs") => new() { Id = Instance, PluginKey = plugin, TenantId = Guid.NewGuid() };

        private static IntegrationTelemetryFactory Factory(string? endpoint, int max = 10000, TimeSpan? flush = null, string? ca = null)
            => new(Options.Create(new IntegrationsOtlpOptions { Endpoint = endpoint, MaxSpansPerRun = max, FlushTimeout = flush ?? TimeSpan.FromSeconds(2) }),
                new ConfigurationBuilder().AddInMemoryCollection(ca is null ? [] : new Dictionary<string, string?> { ["Telemetry:Otlp:CaFile"] = ca }).Build(),
                NullLogger<IntegrationTelemetryFactory>.Instance);

        /// <summary>The states counted on <c>juice.integration.telemetry.runs</c> for the test's instance while the scope lives.</summary>
        private sealed class StateListener : IDisposable
        {
            private readonly MeterListener _listener = new();
            public List<string> States { get; } = [];
            public List<string> AllTagValues { get; } = [];

            public StateListener()
            {
                _listener.InstrumentPublished = (instrument, l) =>
                {
                    if (instrument.Name == "juice.integration.telemetry.runs")
                    {
                        l.EnableMeasurementEvents(instrument);
                    }
                };
                _listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
                {
                    string? state = null, instance = null;
                    foreach (var tag in tags)
                    {
                        AllTagValues.Add(tag.Value?.ToString() ?? "");
                        if (tag.Key == "state") state = tag.Value?.ToString();
                        if (tag.Key == "instance") instance = tag.Value?.ToString();
                    }
                    if (instance == Instance.ToString("N") && state is not null)
                    {
                        lock (States) States.Add(state);
                    }
                });
                _listener.Start();
            }

            public void Dispose() => _listener.Dispose();
        }

        private static async Task Close(IIntegrationTelemetry telemetry)
        {
            if (telemetry is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync();
            }
        }

        [Fact]
        public async Task No_endpoint_or_no_token_disabled_run_succeeds()
        {
            using var states = new StateListener();

            // No endpoint: disabled before the secret is even read.
            var untouched = new Secrets(() => throw new InvalidOperationException("read"));
            var none = Factory(null).Create(Make(), untouched);
            Assert.False(none.Enabled);
            // The source is usable and records nothing, so a plugin never checks.
            using (var activity = none.Executions.StartActivity("work")) { Assert.Null(activity); }
            await Close(none);

            // An endpoint but no usable token: no reference, a value that isn't a token.
            var noRef = Factory("https://localhost:4320").Create(Make(), NoToken);
            Assert.False(noRef.Enabled);
            await Close(noRef);
            var garbage = Factory("https://localhost:4320").Create(Make(), new Secrets(() => "not-a-token"));
            Assert.False(garbage.Enabled);
            await Close(garbage);

            Assert.Equal(["no_endpoint", "no_token", "no_token"], states.States);
        }

        [Fact]
        public async Task Token_of_other_instance_telemetry_disabled_counted_no_token_text()
        {
            using var states = new StateListener();
            var other = Token(instance: Guid.Parse("0bbbbbbbbbbbbbbbbbbbbbbbbbbbbbb2"));
            var otherPlugin = Token(plugin: "sample.other");

            var a = Factory("https://localhost:4320").Create(Make(), new Secrets(() => other));
            var b = Factory("https://localhost:4320").Create(Make(), new Secrets(() => otherPlugin));
            Assert.False(a.Enabled);
            Assert.False(b.Enabled);
            await Close(a);
            await Close(b);

            Assert.Equal(["token_mismatch", "token_mismatch"], states.States);
            // Neither token, nor a piece of one, is in a metric tag.
            Assert.DoesNotContain(states.AllTagValues, v => v.Contains("jit_") || v.Contains(new string('c', 8)));
        }

        [Fact]
        public async Task Plugin_declaring_otlpToken_refused_at_composition()
        {
            var good = SampleJobsPlugin.Descriptor();
            Assert.Null(IntegrationPluginComposer.Check("sample", good, typeof(SampleJobsPlugin), []));

            var refused = IntegrationPluginComposer.Check("sample", good with { Secrets = [.. good.Secrets, new IntegrationSecretSpec("otlpToken", "Mine")] }, typeof(SampleJobsPlugin), []);

            Assert.NotNull(refused);
            Assert.Contains("otlpToken", refused);
            // The name is reserved whatever its case.
            foreach (var spelling in new[] { "OTLPTOKEN", "OtlpToken", "otlptoken" })
            {
                Assert.NotNull(IntegrationPluginComposer.Check("sample", good with { Secrets = [.. good.Secrets, new IntegrationSecretSpec(spelling, "Mine")] }, typeof(SampleJobsPlugin), []));
            }
            // The core adds it to what the registry serves, optional.
            var registry = new IntegrationPluginRegistry([new IntegrationPluginRegistration("sample", good, typeof(SampleJobsPlugin))]);
            Assert.True(registry.TryGet("sample.jobs", out var served));
            Assert.Contains(served!.Secrets, s => s.Name == "otlpToken" && !s.Required);
            await Task.CompletedTask;
        }

        [Fact]
        public async Task Span_cap_drops_counted()
        {
            using var states = new StateListener();
            // A closed port: the export fails, and that is not the point here.
            var telemetry = Factory("http://127.0.0.1:1", max: 3, flush: TimeSpan.FromSeconds(1)).Create(Make(), new Secrets(() => Token()));
            Assert.True(telemetry.Enabled);

            var recorded = 0;
            for (var i = 0; i < 10; i++)
            {
                using var activity = telemetry.Executions.StartActivity($"span-{i}");
                if (activity is { IsAllDataRequested: true }) recorded++;
            }
            await Close(telemetry);

            Assert.Equal(3, recorded);
            Assert.Equal(["enabled", "spans_dropped"], states.States);
        }

        [Fact]
        public async Task Collector_down_flush_bounded_run_not_failed()
        {
            using var telemetry = new StateListener();
            var run = Factory("http://127.0.0.1:1", flush: TimeSpan.FromSeconds(1)).Create(Make(), new Secrets(() => Token()));
            using (var activity = run.Executions.StartActivity("work")) { Assert.NotNull(activity); }

            var clock = Stopwatch.StartNew();
            await Close(run);
            var disposeTwice = Close(run);
            await disposeTwice;

            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(4), clock.Elapsed.ToString());
        }

        [Fact]
        public async Task Sample_jobs_span_lands_with_instance_attributes()
        {
            IngestStack.RequireAvailable();
            var token = IngestStack.EnsureToken("sample.jobs", Instance.ToString("N"));
            var factory = Factory($"https://localhost:{IngestStack.IngestPort}", ca: Path.Combine(IngestStack.Deploy!, "secrets", "tls", "ca.crt"), flush: TimeSpan.FromSeconds(5));
            var span = "run-" + Guid.NewGuid().ToString("N")[..10];

            var telemetry = factory.Create(Make(), new Secrets(() => token));
            Assert.True(telemetry.Enabled);
            using (var activity = telemetry.Executions.StartActivity(span))
            {
                Assert.NotNull(activity);
            }
            await Close(telemetry);

            var row = await IngestStack.WaitAsync(
                $"SELECT ServiceName, ResourceAttributes['service.namespace'], ResourceAttributes['juice.integration.instance'], ResourceAttributes['juice.integration.kind'], " +
                $"ResourceAttributes['juice.platform_tenant_id'] FROM otel.otel_traces WHERE SpanName = '{span}' FORMAT TSV", Ct);
            Assert.Equal($"sample.jobs\tjuice-integrations\t{Instance:N}\tsample.jobs\t{LocalStack.TenantKey}", row);
        }
    }
}
