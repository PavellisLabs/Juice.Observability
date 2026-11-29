using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Juice.Observability.Api.Integrations;
using Juice.Observability.Api.Integrations.Outbound;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Tests.Integrations.Outbound
{
    /// <summary>The <c>juice.integration.http.requests</c> measurements, by instance.</summary>
    internal sealed class MetricCapture : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<(string Instance, string Plugin, string Destination, string Result)> _seen = new();

        /// <summary>
        /// The tests count on a meter of their own, not the platform's: an instrument of the platform's meter that lives while the platform-wide metrics test
        /// enumerates them would be found there, and gone by the time it is exported.
        /// </summary>
        public MetricCapture(string meterName)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == meterName && instrument.Name == "juice.integration.http.requests")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                var all = tags.ToArray();
                string Tag(string name) => all.First(t => t.Key == name).Value?.ToString() ?? "";
                _seen.Enqueue((Tag("instance"), Tag("plugin"), Tag("destination"), Tag("result")));
            });
            _listener.Start();
        }

        public List<(string Destination, string Result)> Seen(Guid instance)
            => [.. _seen.Where(s => s.Instance == instance.ToString("N")).Select(s => (s.Destination, s.Result))];

        public List<string> Labels() => [.. _seen.SelectMany(s => new[] { s.Instance, s.Plugin, s.Destination, s.Result })];

        public void Dispose() => _listener.Dispose();
    }

    /// <summary>The secrets of a test run: every name asked is recorded.</summary>
    internal sealed class FakeSecrets(IReadOnlyDictionary<string, string> values, List<string> asked) : IIntegrationSecrets
    {
        public ValueTask<string> GetAsync(string name, CancellationToken ct)
        {
            asked.Add(name);
            return values.TryGetValue(name, out var value) ? ValueTask.FromResult(value) : throw new IntegrationSecretException(name, "no reference is set");
        }
    }

    /// <summary>A client over a list, with its metrics, logs and secrets captured.</summary>
    internal sealed class ClientRig : IDisposable
    {
        public required IntegrationHttpClient Client { get; init; }
        public required Guid Instance { get; init; }
        public required MetricCapture Metrics { get; init; }
        public required LogCapture Logs { get; init; }
        public required List<string> SecretsAsked { get; init; }
        public required IntegrationHttpMetrics Meter { get; init; }

        public static ClientRig Create(IReadOnlyList<IntegrationDestination>? list = null, IEnumerable<string>? declared = null, IReadOnlyDictionary<string, string>? secrets = null,
            Action<IntegrationsHttpOptions>? configure = null, Func<CancellationToken, ValueTask<IReadOnlyList<IntegrationDestination>>>? provider = null)
        {
            var options = new IntegrationsHttpOptions();
            configure?.Invoke(options);
            var instance = Guid.NewGuid();
            var logs = new LogCapture();
            var asked = new List<string>();
            var meterName = $"Juice.Tests.Outbound.{Guid.NewGuid():N}";
            var meter = new IntegrationHttpMetrics(meterName);
            var metrics = new MetricCapture(meterName);
            var client = new IntegrationHttpClient(instance, "sample.jobs", provider ?? (_ => ValueTask.FromResult(list ?? [])), new HashSet<string>(declared ?? [], StringComparer.Ordinal),
                new FakeSecrets(secrets ?? new Dictionary<string, string>(), asked), options, meter, logs.CreateLogger("Juice.Integration.sample.jobs"));
            return new ClientRig { Client = client, Instance = instance, Metrics = metrics, Logs = logs, SecretsAsked = asked, Meter = meter };
        }

        public void Dispose()
        {
            Client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Metrics.Dispose();
            Meter.Dispose();
        }
    }
}
