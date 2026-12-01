using Juice.Observability.Data;

namespace Juice.Observability.Tests.Integrations.Health
{
    /// <summary>
    /// What the integrations worker reports in its pulse while a run is in flight (decision 7). Local stack. These read <see cref="WorkerPulse"/>, which is the
    /// process's: one set of states per worker name, whatever hosts run in it. Another test's host (any test class that starts the hosted services runs an
    /// <c>integrations</c> worker of its own, on a database of its own) takes and gives up the worker's lease in that shared state, and a lease taken back
    /// clears its pass times, so a host that stops in the middle of one of these tests empties the average they read (<c>Assert.NotNull</c> failed in a full run).
    /// So they run alone, as the sampler's do (<see cref="SamplerAlone"/>), after the tests that run in parallel.
    /// </summary>
    [Collection(typeof(SamplerAlone))]
    [Trait("Milestone", "INT-I1")]
    public sealed class IntegrationWorkerPulseTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        [Fact]
        public async Task Long_run_keeps_the_worker_pulse_fresh_not_stuck()
        {
            await using var host = await IntegrationHealthHost.StartAsync(new Dictionary<string, string?> { ["Modules:integrations:PollInterval"] = "00:00:00.3" }, hosted: true);
            var id = await host.AddAsync();
            host.Control.CollectDelay = TimeSpan.FromSeconds(60);
            await WaitUntilAsync(async () => (await host.GetAsync(id)).RunToken is not null);

            // The platform calls a pass stuck once it has run past max(3 x interval, 60 s) and shows its heartbeat's running_since: the pass of a long run
            // stays open, so what it reports (the pass in progress, and the last one's end) must keep moving instead.
            // Sampled until enough samples saw the worker report, within a bounded wait (a loaded machine delays passes, so a fixed number of samples in a fixed
            // time proves nothing). A stuck pass would show a pass running for the whole 60 s of the run, or a last end that no longer moves: the bound is
            // far under that, and over what a loaded machine delays a 0.3 s poll by.
            var bound = TimeSpan.FromSeconds(10);
            // Progress is what is asserted: the time since the last pass ended must reset (a new pass ended) at least 3 times, so a worker that hangs in a pass
            // is caught however fast the samples came, and the bound holds on every sample.
            var resets = 0;
            TimeSpan? previous = null;
            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (resets < 3)
            {
                Assert.True(DateTime.UtcNow < deadline, $"the last pass's end reset only {resets} of 3 times within 45 s");
                await Task.Delay(300, Ct);
                var pulse = WorkerPulse.Snapshot().Single(w => w.Worker == "integrations");
                Assert.True(pulse.RunningFor is null || pulse.RunningFor < bound, $"pass running for {pulse.RunningFor}");
                if (pulse.SinceLastEnd is { } since)
                {
                    Assert.True(since < bound, $"last pass ended {since} ago");
                    if (previous is { } before && since < before)
                    {
                        resets++;
                    }
                    previous = since;
                }
            }
            Assert.True(host.State.HasRuns);
        }

        [Fact]
        public async Task Long_run_does_not_put_its_length_into_the_average_pass_time()
        {
            await using var host = await IntegrationHealthHost.StartAsync(new Dictionary<string, string?> { ["Modules:integrations:PollInterval"] = "00:00:00.3" }, hosted: true);
            var id = await host.AddAsync();
            host.Control.CollectDelay = TimeSpan.FromSeconds(5);

            await WaitUntilAsync(async () => (await host.GetAsync(id)).LastOutcome is not null);
            // The pass that stayed open for the run has ended; let the worker report it.
            await WaitUntilAsync(() => Task.FromResult(!host.State.HasRuns));
            await Task.Delay(1000, Ct);

            // One repetition takes next to no time. The run's 5 s is in no pass: the average (each pass weighing 0.2) would be about 1 s if it were.
            var pulse = WorkerPulse.Snapshot().Single(w => w.Worker == "integrations");
            Assert.NotNull(pulse.PassSeconds);
            Assert.True(pulse.PassSeconds < 0.3, $"average pass {pulse.PassSeconds} s");
        }

        private static async Task WaitUntilAsync(Func<Task<bool>> condition)
        {
            var until = DateTime.UtcNow.AddSeconds(20);
            while (!await condition())
            {
                if (DateTime.UtcNow > until) throw new TimeoutException("Not seen in time");
                await Task.Delay(25, Ct);
            }
        }
    }
}
