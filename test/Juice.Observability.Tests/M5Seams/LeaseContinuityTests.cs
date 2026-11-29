using Juice.Observability.Api;
using Juice.Observability.Api.Modules.CoreServices;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Tests.Modules;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Juice.Observability.Tests.M5Seams
{
    /// <summary>The agents module's sweeper keeps the core-era sweeper's lease and lock key (core 2.0 M5), so a rolling upgrade runs one.</summary>
    [Trait("Milestone", "C2-M5")]
    public sealed class LeaseContinuityTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        [Fact]
        public async Task Agents_worker_and_core_era_sweeper_contend_for_one_lease()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await ModuleTestHost.StartAsync(b => b.AddObservabilityModule<AgentsWorkerStub>(), database, settings: M5.Off(CoreMovedFeatures.Agents));
            var lease = LeasedWorkerStatus.LeaseNameOf("agents", AgentsWorkerStub.Worker);
            Assert.Equal("action-requests", lease);
            Assert.Equal(WorkerLease.KeyOf("action-requests"), WorkerLease.KeyOf(lease));
            // Only the sweeper keeps the old name; the module's other workers are apart from every core lease.
            Assert.Equal("module:agents-other", LeasedWorkerStatus.LeaseNameOf("agents", "agents-other"));

            // The module's worker is on the loop exactly as the host makes it: its own name, the lock key of the core's.
            await using var coreEra = new WorkerLease(database.ConnectionString, "action-requests", NullLogger.Instance);
            await using var module = new WorkerLease(database.ConnectionString, AgentsWorkerStub.Worker, NullLogger.Instance, keyName: lease);
            Assert.True(await coreEra.TryHoldAsync(Ct));
            Assert.False(await module.TryHoldAsync(Ct), "one sweeper at a time, whichever build runs it");

            await using var scope = host.App.Services.CreateAsyncScope();
            Assert.True(await scope.ServiceProvider.GetRequiredKeyedService<ILeasedWorkerStatus>("agents").IsHeldAsync(AgentsWorkerStub.Worker, Ct));

            await coreEra.DisposeAsync();
            Assert.True(await module.TryHoldAsync(Ct), "the module's worker takes over when the core-era replica goes");
        }
    }
}
