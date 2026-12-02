using System.Diagnostics;
using Juice.MediatR;
using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Integrations.Health
{
    /// <summary>
    /// The <c>integrations</c> leased worker (decision 7). Every pass reads the active instances (Enabled, Degraded, Failed), fails the ones whose plugin is missing
    /// or whose config version isn't the plugin's, runs the due ones (at most <c>MaxConcurrentRuns</c> at once, each claimed first, in a scope of its own) and then
    /// reconciles the integration alerts. With no instance and no open alert it is one query and one cheap join, and returns Idle.
    /// </summary>
    internal sealed class IntegrationsWorker(IServiceProvider services, IntegrationsDbContext db, IIntegrationPluginRegistry registry, IntegrationRunner runner, IntegrationHealthState state,
        IntegrationRefSweeper sweeper, IOptions<IntegrationsOptions> options, TimeProvider clock, ILogger<IntegrationsWorker> logger) : ILeasedWorker
    {
        private static readonly IntegrationState[] Active = [IntegrationState.Enabled, IntegrationState.Degraded, IntegrationState.Failed];

        public TimeSpan Interval => options.Value.PollInterval;

        /// <summary>How long a stopping host waits for the runs it cancelled to end before letting go of the services they use.</summary>
        public static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(5);

        /// <summary>The least time between two iterations of one pass.</summary>
        public static readonly TimeSpan MinIterationGap = TimeSpan.FromMilliseconds(300);

        /// <summary>
        /// The pass starts the due runs and reconciles the alerts, and then, while any run is in flight, stays open and does the same at each poll interval, so a
        /// slow plugin holds back neither the other due instances nor the alerts. It stays open because only a pass has the lease watcher: the runs are cancelled
        /// (their token lives with the worker, not the pass) when the lease is lost, when the lease is retaken, and when the host stops, and a stopping host
        /// waits a short grace for them to end before its services are disposed.
        /// </summary>
        public async Task<LeasedPassOutcome> RunOnceAsync(LeasedPass pass, CancellationToken ct)
        {
            if (pass.Retaken)
            {
                // Another replica may have run meanwhile: whatever this one still has in flight is stale.
                state.CancelRuns();
                state.RuleReady = false;
            }
            using var onLost = pass.LeaseLost.Register(state.CancelRuns);
            using var onStop = ct.Register(state.CancelRuns);
            var runs = state.RunToken;
            var completed = false;
            try
            {
                // Every iteration is a pass of its own, timed over its own work only (its duration, its age while it runs, its failure if it throws): the pass the
                // service times stays open for as long as a run does, so it ends Idle and neither counts that length nor counts a failure a second time.
                // The pass goes on while a run is in flight, and for one more iteration after any run ends: an admin's change (a list, a disable) stops a run and
                // makes the instance due, and only an iteration that comes after the run's end can start it again. Judging by whether a run is still in flight
                // when the wait ends is a race (the set drops a run on a continuation of its own), and a run that ended during an iteration is not seen at all.
                var seen = state.RunsEnded;
                var last = Stopwatch.StartNew();
                await TimedIterateAsync(pass.Worker, runs, first: true, ct);
                while (!runs.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    // Runs in flight first, the count second: the count is raised before a run leaves the set, so finding no run here means any run that ended
                    // is already counted. The other order stops the pass when a run ends between the two reads.
                    var inFlight = state.HasRuns;
                    if (state.RunsEnded == seen)
                    {
                        if (!inFlight)
                        {
                            break;
                        }
                        await Task.WhenAny(state.WhenRunsDoneAsync(), Task.Delay(Interval, ct));
                        if (runs.IsCancellationRequested || ct.IsCancellationRequested)
                        {
                            break;
                        }
                    }
                    // A defence, not a path an admin can reach (the shortest interval the API accepts is a minute): instances whose runs end at once and are due
                    // again at once would otherwise make iterations back to back. Iterations of one pass are at least this far apart.
                    if (last.Elapsed < MinIterationGap)
                    {
                        await Task.Delay(MinIterationGap - last.Elapsed, ct);
                    }
                    last.Restart();
                    seen = state.RunsEnded;
                    try
                    {
                        await TimedIterateAsync(pass.Worker, runs, first: false, ct);
                    }
                    catch (Exception e) when (e is not OperationCanceledException && !ct.IsCancellationRequested)
                    {
                        // Recorded as a failed pass by the repetition itself: the runs don't go on without a pass that works, and the next pass starts afresh.
                        logger.LogError(e, "A repeated pass of the integrations worker failed; the runs in flight are cancelled");
                        state.CancelRuns();
                        break;
                    }
                }
                completed = true;
                return LeasedPassOutcome.Idle;
            }
            finally
            {
                if (!completed)
                {
                    // An error, or the host stopping: the runs don't go on without a pass, and so without a lease.
                    state.CancelRuns();
                }
                if (ct.IsCancellationRequested || pass.LeaseLost.IsCancellationRequested)
                {
                    state.CancelRuns();
                    await Task.WhenAny(state.WhenRunsDoneAsync(), Task.Delay(StopGrace, CancellationToken.None));
                }
            }
        }

        /// <summary>
        /// One iteration as a pass of its own. Nothing to do is a heartbeat only. The first iteration's error goes to the service's pass, which records that
        /// failure once, so here it is not a failure; a repetition's error is its own failure.
        /// </summary>
        private async Task TimedIterateAsync(string worker, CancellationToken runs, bool first, CancellationToken ct)
        {
            using var timed = WorkerPulse.Begin(worker, ct);
            try
            {
                var outcome = await IterateAsync(runs, ct);
                if (outcome == LeasedPassOutcome.Idle)
                {
                    timed.Idle();
                }
                else
                {
                    timed.Succeeded();
                }
            }
            catch (Exception) when (first)
            {
                timed.Idle();
                throw;
            }
        }

        private async Task<LeasedPassOutcome> IterateAsync(CancellationToken runs, CancellationToken ct)
        {
            await CancelStaleRunsAsync(ct);
            var now = clock.GetUtcNow();
            var active = await db.Instances.AsNoTracking().Where(i => Active.Contains(i.State)).ToListAsync(ct);
            var work = new List<IntegrationInstance>();
            foreach (var instance in active)
            {
                var due = instance.NextRunAt is null || instance.NextRunAt <= now;
                if (!registry.TryGet(instance.PluginKey, out var descriptor))
                {
                    if (instance.State != IntegrationState.Failed || due)
                    {
                        await FailAsync(instance, $"Plugin '{instance.PluginKey}' is not installed", now, ct);
                    }
                }
                else if (descriptor.Config.Version != instance.ConfigVersion)
                {
                    if (instance.State != IntegrationState.Failed || due)
                    {
                        await FailAsync(instance, $"Config version {instance.ConfigVersion}, plugin expects {descriptor.Config.Version}", now, ct);
                    }
                }
                else if (due)
                {
                    work.Add(instance);
                }
            }
            // The runs are started, not waited for: one slow plugin holds back neither the other due instances (next pass) nor the alert reconcile. An instance
            // whose previous run (or its plugin call, which may outlive the run's timeout) hasn't ended is not started again.
            foreach (var instance in work)
            {
                if (state.TryBegin(instance.Id, instance.Version, runs, out var token))
                {
                    state.Track(StartRun(instance, token));
                }
            }
            var reconciled = await ReconcileAsync(active.Count > 0, ct);
            // Memory for the freshness gauge: replaced whole, so a deleted instance's series ends with this pass. Only instances that are running well report.
            if (active.Count > 0 || reconciled)
            {
                var all = await db.Instances.AsNoTracking().Select(i => new { i.Id, i.PluginKey, i.LastSuccessAt, i.State }).ToListAsync(ct);
                state.Replace(all.Where(i => i.State is IntegrationState.Enabled or IntegrationState.Degraded).Select(i => (i.Id, i.PluginKey, i.LastSuccessAt)));
            }
            else
            {
                state.Replace([]);
            }
            // The purge of stale references and the like: at most once per interval, and one query when nothing is stored (so an install with no plugin stays Idle).
            // A failure of the purge is logged and tried again at the next interval: it never fails the pass, which would cancel the runs in flight.
            var swept = false;
            try
            {
                swept = await sweeper.SweepIfDueAsync(ct);
            }
            catch (Exception e) when (e is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogWarning(e, "The purge of integration references failed; it is tried again at the next interval");
            }
            return active.Count == 0 && !reconciled && !swept ? LeasedPassOutcome.Idle : LeasedPassOutcome.Succeeded;
        }

        /// <summary>
        /// Cancels the runs in flight whose instance is no longer what they began with: disabled (or otherwise out of the active states), deleted, or at a newer
        /// version (an admin's change). An admin's action on this replica cancels at once; this is how a run learns of one made on another, within a poll. With
        /// no run in flight it reads nothing.
        /// </summary>
        private async Task CancelStaleRunsAsync(CancellationToken ct)
        {
            var inFlight = state.InFlight();
            if (inFlight.Count == 0)
            {
                return;
            }
            var ids = inFlight.Select(r => r.Id).ToList();
            var current = (await db.Instances.AsNoTracking().Where(i => ids.Contains(i.Id)).Select(i => new { i.Id, i.State, i.Version }).ToListAsync(ct))
                .ToDictionary(i => i.Id);
            foreach (var (id, version) in inFlight)
            {
                if (!current.TryGetValue(id, out var row) || row.Version != version || !Active.Contains(row.State))
                {
                    state.Cancel(id);
                }
            }
        }

        private async Task StartRun(IntegrationInstance instance, CancellationToken leaseLost)
        {
            var slots = state.Slots(options.Value.MaxConcurrentRuns);
            var waited = false;
            Guid? claimed = null;
            try
            {
                await slots.WaitAsync(leaseLost);
                waited = true;
                if (await runner.ClaimAsync(instance, leaseLost) is not { } token)
                {
                    return;
                }
                claimed = token;
                await runner.RunAsync(instance, token, leaseLost);
            }
            catch (OperationCanceledException) when (leaseLost.IsCancellationRequested)
            {
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                logger.LogError(e, "Integration run of {Plugin} instance {Instance} failed to record", instance.PluginKey, instance.Id.ToString("N"));
            }
            finally
            {
                // Stopped (host stopping, lease lost or retaken, cancelled by a change): not abandoned. A claim an outcome already cleared is untouched.
                if (claimed is { } held && leaseLost.IsCancellationRequested)
                {
                    await runner.ReleaseAsync(instance, held);
                }
                if (waited)
                {
                    slots.Release();
                }
                state.End(instance.Id);
            }
        }

        /// <summary>A missing plugin or a config of another version: Failed, not run, and looked at again after the longest backoff.</summary>
        private async Task FailAsync(IntegrationInstance instance, string reason, DateTimeOffset now, CancellationToken ct)
        {
            var id = instance.Id;
            var version = instance.Version;
            var next = now + options.Value.MaxBackoff;
            var failures = instance.State == IntegrationState.Failed ? instance.ConsecutiveFailures : instance.ConsecutiveFailures + 1;
            var rows = await db.Instances.Where(i => i.Id == id && i.Version == version && Active.Contains(i.State))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(i => i.State, IntegrationState.Failed)
                    .SetProperty(i => i.StateReason, reason)
                    .SetProperty(i => i.ConsecutiveFailures, failures)
                    .SetProperty(i => i.LastOutcome, nameof(CollectionResult.Failed))
                    .SetProperty(i => i.LastFailure, nameof(IntegrationFailure.Configuration))
                    .SetProperty(i => i.LastFailureDetail, reason)
                    .SetProperty(i => i.LastRunAt, (DateTimeOffset?)now)
                    .SetProperty(i => i.NextRunAt, (DateTimeOffset?)next)
                    .SetProperty(i => i.RunToken, (Guid?)null), ct);
            // A failed run for the metrics too, so an instance the core failed shows up as failing: counted only when this write took effect.
            if (rows == 1)
            {
                state.Run(instance.PluginKey, id, nameof(CollectionResult.Failed).ToLowerInvariant(), IntegrationFailure.Configuration);
            }
        }

        /// <summary>True when there was something to reconcile (an instance in an active state, or an alert still open).</summary>
        private async Task<bool> ReconcileAsync(bool anyActive, CancellationToken ct)
        {
            var source = services.GetRequiredKeyedService<IAlertSource>(AlertSourceKeys.Key("integrations", IntegrationHealthRule.Template));
            var open = await source.OpenAlertsAsync(ct);
            if (!anyActive && open.Count == 0)
            {
                return false;
            }
            var rows = (await db.Instances.AsNoTracking().Select(i => new { i.Id, i.Name, i.PluginKey, i.State, i.LastFailure, i.ConsecutiveFailures }).ToListAsync(ct))
                .Select(i => new IntegrationAlerts.Row(i.Id, i.Name, i.PluginKey, i.State, i.LastFailure, i.ConsecutiveFailures)).ToList();
            var canFire = true;
            if (rows.Any(r => r.State == IntegrationState.Failed) && !state.RuleReady)
            {
                using var context = PlatformMessageContext.Begin("integrations");
                state.RuleReady = await services.GetRequiredService<IMediator>().Send(new EnsureIntegrationRule(), ct);
                if (!state.RuleReady && state.FirstConflict())
                {
                    logger.LogWarning("A rule that the platform doesn't manage holds the key '{Key}', so integration instances raise no alerts", IntegrationHealthRule.Key);
                }
                canFire = state.RuleReady;
            }
            var signals = IntegrationAlerts.Reconcile(rows, open, clock.GetUtcNow(), canFire);
            if (signals.Count > 0)
            {
                await source.ApplyAsync(signals, ct);
            }
            return true;
        }
    }
}
