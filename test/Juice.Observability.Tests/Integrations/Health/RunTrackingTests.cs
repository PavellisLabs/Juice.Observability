using Juice.Observability.Api.Integrations.Health;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Integrations.Sample;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Observability.Tests.Integrations.Health
{
    /// <summary>A registered run leaves the set exactly when "all runs done" is reported: no registration outlives WhenRunsDoneAsync, on any path of a run.</summary>
    [Trait("Milestone", "INT-I1")]
    public sealed class RunTrackingTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        [Fact]
        public async Task A_run_is_out_of_the_set_when_waiting_for_the_runs_returns()
        {
            var state = new IntegrationHealthState(TimeProvider.System);
            for (var i = 0; i < 5000; i++)
            {
                state.Track(Task.Run(() => { }, Ct));
                await state.WhenRunsDoneAsync();
                Assert.False(state.HasRuns, $"a finished run was still registered (round {i})");
            }
            // A run that faults (nothing observes it) leaves the set too.
            state.Track(Task.Run(() => throw new InvalidOperationException("boom"), Ct));
            await state.WhenRunsDoneAsync();
            Assert.False(state.HasRuns);
        }

        [Fact]
        public async Task No_registration_is_left_after_a_success_a_plugin_failure_a_fallback_outcome_or_a_stopped_run()
        {
            await using var host = await IntegrationHealthHost.StartAsync();

            // Success.
            var ok = await host.AddAsync();
            await host.PassAsync();
            await host.State.WhenRunsDoneAsync();
            Assert.False(host.State.HasRuns);

            // A plugin failure, and one whose outcome cannot be stored (the fallback write).
            host.Control.Result = CollectionResult.Failed;
            host.Control.Failure = IntegrationFailure.Remote;
            await host.MakeDueAsync(ok);
            await host.PassAsync();
            Assert.False(host.State.HasRuns);
            host.Control.Detail = "bad \0 text";
            await host.MakeDueAsync(ok);
            await host.PassAsync();
            await host.State.WhenRunsDoneAsync();
            Assert.False(host.State.HasRuns);

            // A run stopped with the lease (its claim is released), and one cancelled by an edit of its instance.
            host.Control.Result = CollectionResult.Succeeded;
            host.Control.Failure = IntegrationFailure.None;
            host.Control.Detail = null;
            host.Control.CollectDelay = TimeSpan.FromSeconds(30);
            await host.MakeDueAsync(ok);
            using (var lost = new CancellationTokenSource())
            {
                var pass = host.OnePassAsync(lost.Token);
                await WaitAsync(async () => (await host.GetAsync(ok)).RunToken is not null);
                await lost.CancelAsync();
                await pass;
                await host.State.WhenRunsDoneAsync();
                Assert.False(host.State.HasRuns);
                Assert.Null((await host.GetAsync(ok)).RunToken);
            }
            var pass2 = host.OnePassAsync();
            await WaitAsync(async () => (await host.GetAsync(ok)).RunToken is not null);
            await host.UpdateAsync(ok, i => { i.Version++; i.Config = """{"baseUrl":"https://other.example"}"""; });
            host.State.Cancel(ok);
            await pass2;
            await host.State.WhenRunsDoneAsync();
            Assert.False(host.State.HasRuns);
        }

        private static async Task WaitAsync(Func<Task<bool>> condition)
        {
            for (var i = 0; i < 150 && !await condition(); i++) await Task.Delay(100, Ct);
            Assert.True(await condition(), "the condition was not met in 15 s");
        }
    }
}
