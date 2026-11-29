using Juice.Observability.Data;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Modules.CoreServices
{
    /// <summary>
    /// <see cref="ILeasedWorkerStatus"/>: whether a module's leased worker holds its lease on some replica. Only a worker a module registered, and with a module's
    /// key only that module's: a core worker's lease, or another module's, is not one to ask about (W-28).
    /// <c>module</c> is the module the service is for, or null for any module's worker (never the core's).
    /// </summary>
    internal sealed class LeasedWorkerStatus(PlatformDbContext db, IEnumerable<LeasedWorkerRegistration> workers, string? module) : ILeasedWorkerStatus
    {
        /// <summary>A module worker's lease is named apart from every core lease (<c>LeasedWorkerHost</c>).</summary>
        internal const string LeasePrefix = "module:";

        public async Task<bool> IsHeldAsync(string worker, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrEmpty(worker);
            var registration = workers.FirstOrDefault(w => w.Name == worker);
            if (registration is null || (module is not null && registration.Module != module))
            {
                throw new ArgumentException(
                    module is null ? $"'{worker}' is not a leased worker of a module." : $"'{worker}' is not a leased worker of module '{module}'.", nameof(worker));
            }
            return await WorkerLease.IsHeldAsync(db, LeasePrefix + worker, ct);
        }
    }
}
