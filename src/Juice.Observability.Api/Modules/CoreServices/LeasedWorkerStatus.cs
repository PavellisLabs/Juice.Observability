using Juice.Observability.Data;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Modules.CoreServices
{
    /// <summary>
    /// <see cref="ILeasedWorkerStatus"/>: whether the lease of one of a module's own leased workers is held by some replica. Only a worker the module
    /// registered: a core worker's lease, another module's and a name nobody registered are refused (W-28; the key guards against mistakes, W-15).
    /// </summary>
    internal sealed class LeasedWorkerStatus(PlatformDbContext db, IEnumerable<LeasedWorkerRegistration> workers, string module) : ILeasedWorkerStatus
    {
        /// <summary>
        /// A module worker's lease is named apart from every core lease (<c>module:&lt;name&gt;</c>), except the slos module's counter: it keeps the lease the
        /// core's counter held (<c>slos</c>), so replicas of either build contend for one counter during a rolling upgrade and no burn alert is judged twice.
        /// </summary>
        internal static string LeaseNameOf(string module, string worker) => (module, worker) switch
        {
            ("slos", "slos") => "slos",
            // The agents module's sweeper keeps the lease and lock key of the core's (core 2.0 M5), so a rolling upgrade runs one sweeper, not two.
            ("agents", "agents-action-requests") => "action-requests",
            _ => "module:" + worker,
        };

        public async Task<bool> IsHeldAsync(string worker, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrEmpty(worker);
            var registration = workers.FirstOrDefault(w => w.Name == worker);
            if (registration is null || registration.Module != module)
            {
                throw new ArgumentException($"'{worker}' is not a leased worker of module '{module}'.", nameof(worker));
            }
            return await WorkerLease.IsHeldAsync(db, LeaseNameOf(module, worker), ct);
        }
    }
}
