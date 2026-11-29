using System.Net;
using System.Net.Sockets;
using Juice.Observability.Api.Integrations;
using Juice.Observability.Api.Integrations.Ingest;
using Juice.Observability.Extensibility;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Tests.Integrations.Ingest
{
    /// <summary>Runs' exporters don't share fate: one run's shutdown must not cancel another run's export in flight (review of I3 C).</summary>
    [Trait("Milestone", "INT-I3")]
    public sealed class IntegrationExportIsolationTests
    {
        private sealed class Secrets(string token) : IIntegrationSecrets
        {
            public ValueTask<string> GetAsync(string name, CancellationToken ct) => ValueTask.FromResult(token);
        }

        /// <summary>A collector that takes its time: it answers each OTLP request after <c>delay</c>, and records whether the client had hung up by then.</summary>
        private sealed class SlowCollector : IDisposable
        {
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _stop = new();
            public List<bool> HungUp { get; } = [];
            public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

            public SlowCollector(TimeSpan delay)
            {
                _listener.Start();
                _ = Task.Run(async () =>
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        TcpClient client;
                        try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                        catch (Exception) { return; }
                        _ = Task.Run(() => Serve(client, delay));
                    }
                });
            }

            private async Task Serve(TcpClient client, TimeSpan delay)
            {
                using (client)
                {
                    try
                    {
                        var stream = client.GetStream();
                        var buffer = new byte[65536];
                        // The request: headers and a body (read what arrives; the exporter's body is small).
                        _ = await stream.ReadAsync(buffer, _stop.Token);
                        await Task.Delay(delay, _stop.Token);
                        // A client that cancelled its request has closed the connection: the socket is readable with nothing to read.
                        var hungUp = client.Client.Poll(0, SelectMode.SelectRead) && client.Client.Available == 0;
                        lock (HungUp) { HungUp.Add(hungUp); }
                        if (!hungUp)
                        {
                            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nContent-Type: application/x-protobuf\r\nConnection: close\r\n\r\n"u8.ToArray(), _stop.Token);
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }

            public void Dispose()
            {
                _stop.Cancel();
                _listener.Stop();
            }
        }

        private static IntegrationInstance Make(string n) => new() { Id = Guid.Parse($"0{n}aaaaaaaaaaaaaaaaaaaaaaaaaaaaa1"), PluginKey = "sample.jobs", TenantId = Guid.NewGuid() };

        private static string Token(IntegrationInstance i) => $"jit_sample.jobs_{i.Id:N}_{new string('c', 64)}";

        [Fact]
        public async Task One_runs_shutdown_does_not_cancel_another_runs_export()
        {
            using var collector = new SlowCollector(TimeSpan.FromSeconds(2));
            using var factory = new IntegrationTelemetryFactory(
                Options.Create(new IntegrationsOtlpOptions { Endpoint = $"http://127.0.0.1:{collector.Port}", FlushTimeout = TimeSpan.FromSeconds(8) }),
                new ConfigurationBuilder().Build(), NullLogger<IntegrationTelemetryFactory>.Instance);
            var a = Make("1");
            var b = Make("2");
            var runA = factory.Create(a, new Secrets(Token(a)));
            var runB = factory.Create(b, new Secrets(Token(b)));
            Assert.True(runA.Enabled && runB.Enabled);
            using (runA.Executions.StartActivity("a")) { }
            using (runB.Executions.StartActivity("b")) { }

            // A flushes first (its request takes 2 s), then shuts down; B's request is still in flight when A's shutdown happens.
            var closeA = ((IAsyncDisposable)runA).DisposeAsync().AsTask();
            await Task.Delay(TimeSpan.FromMilliseconds(800), TestContext.Current.CancellationToken);
            var closeB = ((IAsyncDisposable)runB).DisposeAsync().AsTask();
            await Task.WhenAll(closeA, closeB);
            await Task.Delay(500, TestContext.Current.CancellationToken);

            lock (collector.HungUp)
            {
                Assert.Equal(2, collector.HungUp.Count);
                Assert.DoesNotContain(true, collector.HungUp);
            }
        }
    }
}
