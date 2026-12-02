using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Integrations.Health
{
    /// <summary>
    /// One run of one instance (decision 7): the claim, the plugin's collection in a scope of its own, and the outcome written only if the claim still holds.
    /// The tenant of the run context is the instance's. Everything the plugin says is scrubbed of the secrets it resolved, and capped, before it is stored.
    /// </summary>
    internal sealed class IntegrationRunner(IServiceScopeFactory scopes, IOptions<IntegrationsOptions> options, TimeProvider clock, IntegrationHealthState state,
        IIntegrationPluginRegistry registry, ILogger<IntegrationRunner> logger)
    {
        private static readonly IntegrationState[] Active = [IntegrationState.Enabled, IntegrationState.Degraded, IntegrationState.Failed];

        private IntegrationsOptions Options => options.Value;

        /// <summary>
        /// Takes the run: only one replica or pass wins an instance, and only while it is as it was read (not run since, not changed by an admin, still
        /// active). Gives the token the outcome must carry, or null.
        /// </summary>
        public async Task<Guid?> ClaimAsync(IntegrationInstance seen, CancellationToken ct)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
            var token = Guid.NewGuid();
            var until = clock.GetUtcNow() + Options.RunTimeout;
            var id = seen.Id;
            var nextRunAt = seen.NextRunAt;
            var version = seen.Version;
            if (seen.RunToken is not null)
            {
                // Due with a claim still on it: the run before this one was never released (a graceful stop, a lost lease or a cancelled run release
                // theirs, see ReleaseAsync) and recorded no outcome: the host died or hung, or the write failed past its fallback. It would be claimed
                // again every RunTimeout without anything showing. It counts as one failed run in a row (Degraded, then Failed, which the
                // integration-health alert fires on) and the instance backs off like any failing one: it is NOT run now, so the count and the runs
                // metric are this claim's alone and the next, ordinary claim starts from the incremented failures.
                var decision = IntegrationOutcomes.Decide(new CollectionOutcome(CollectionResult.Failed, IntegrationFailure.Internal), seen.ConsecutiveFailures, Options.FailedAfter);
                var later = clock.GetUtcNow() + IntegrationBackoff.Delay(decision, TimeSpan.FromSeconds(seen.IntervalSeconds), Options.MaxBackoff, 0);
                var failures = decision.Failures;
                var newState = decision.State;
                var reason = $"The previous run recorded no outcome, {failures} in a row";
                var stale = await db.Instances.Where(i => i.Id == id && i.NextRunAt == nextRunAt && i.Version == version && Active.Contains(i.State))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(i => i.RunToken, (Guid?)null)
                        .SetProperty(i => i.NextRunAt, (DateTimeOffset?)later)
                        .SetProperty(i => i.State, newState)
                        .SetProperty(i => i.StateReason, reason)
                        .SetProperty(i => i.ConsecutiveFailures, failures)
                        .SetProperty(i => i.LastOutcome, nameof(CollectionResult.Failed))
                        .SetProperty(i => i.LastFailure, nameof(IntegrationFailure.Internal))
                        .SetProperty(i => i.LastFailureDetail, "The run ended without recording an outcome"), ct);
                if (stale == 1)
                {
                    state.Run(seen.PluginKey, id, "failed", IntegrationFailure.Internal);
                    logger.LogWarning("Integration {Plugin} instance {Instance}: the previous run recorded no outcome ({Failures} in a row, now {State})",
                        seen.PluginKey, id.ToString("N"), failures, newState);
                }
                return null;
            }
            var rows = await db.Instances.Where(i => i.Id == id && i.NextRunAt == nextRunAt && i.Version == version && Active.Contains(i.State))
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.RunToken, (Guid?)token).SetProperty(i => i.NextRunAt, (DateTimeOffset?)until), ct);
            return rows == 1 ? token : null;
        }

        /// <summary>
        /// Gives the claim back without an outcome: a run that was stopped (the host stopping, the lease lost or taken again, the run cancelled) was not
        /// abandoned, so it is no failure. Only the claim of this token is cleared, and the instance is due now. Written with its own short timeout,
        /// since the token of the run is cancelled by then.
        /// </summary>
        public async Task ReleaseAsync(IntegrationInstance instance, Guid token)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
                var id = instance.Id;
                var now = clock.GetUtcNow();
                await db.Instances.Where(i => i.Id == id && i.RunToken == token)
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.RunToken, (Guid?)null).SetProperty(i => i.NextRunAt, (DateTimeOffset?)now), timeout.Token);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Not released: the claim expires, and counts as an abandoned run.
                logger.LogWarning(e, "Integration {Plugin} instance {Instance}: the claim of a stopped run could not be released", instance.PluginKey, instance.Id.ToString("N"));
            }
        }

        /// <summary>Runs the claimed instance and writes its outcome. Returns false when nothing was written (the lease was lost, or the claim no longer held).</summary>
        public async Task<bool> RunAsync(IntegrationInstance instance, Guid token, CancellationToken leaseLost)
        {
            var sinks = new RunSinks(instance.PluginKey, registry.TryGet(instance.PluginKey, out var descriptor) ? descriptor.Capabilities : new HashSet<IntegrationCapability>(), Options,
                (sink, result) => state.SinkWrite(instance.PluginKey, instance.Id, sink, result), clock);
            var (outcome, pending, resolved) = await ExecuteAsync(instance, sinks, leaseLost);
            if (leaseLost.IsCancellationRequested)
            {
                return false;
            }
            // A write the sinks refused makes a Succeeded run Partial, with the core's own detail.
            outcome = IntegrationOutcomes.WithRefusals(outcome, sinks.Refused);
            var decision = IntegrationOutcomes.Decide(outcome, instance.ConsecutiveFailures, Options.FailedAfter);
            if (sinks.Refused.Detail is { } refused && decision.Result == CollectionResult.Partial)
            {
                decision = decision with { Reason = $"Collection was partial: {refused}" };
            }
            var detail = IntegrationScrubber.Clean(outcome.Detail, resolved);
            var now = clock.GetUtcNow();
            var delay = IntegrationBackoff.Delay(decision, TimeSpan.FromSeconds(instance.IntervalSeconds), Options.MaxBackoff, Random.Shared.NextDouble() * 2 - 1);
            // Only a Succeeded or Partial run saves what its sinks hold: the keys are resolved (read only, in the instance's tenant) before the transaction opens.
            var batch = decision.Success ? sinks.Batch() : SinkBatch.Empty;
            var entities = ResolvedEntities.None;
            if (!batch.IsEmpty)
            {
                await using var read = scopes.CreateAsyncScope();
                entities = await RefResolver.ResolveAsync(read.ServiceProvider.GetRequiredService<PlatformDbContext>(), instance.TenantId, batch, leaseLost);
            }
            bool written;
            RefCommitCounts counts;
            ChangeCommitCounts changes;
            try
            {
                (written, counts, changes) = await WriteAsync(instance, token, decision, detail, pending, batch, entities, now, now + delay, leaseLost);
            }
            catch (Exception e) when (e is not OperationCanceledException && e is not OutOfMemoryException && !leaseLost.IsCancellationRequested)
            {
                // The outcome could not be stored (a value the database refuses, a sink batch that fails): the claim would stay and the instance would be
                // run again every RunTimeout, never failing. A bare Failed/Internal outcome under the same claim takes it out of that loop; what the run
                // collected (checkpoints, sink batches) is dropped, as for any failed run. If this write fails too, the next claim counts the expiry.
                logger.LogError(e, "Integration {Plugin} instance {Instance}: the outcome could not be recorded; recording the run as failed", instance.PluginKey, instance.Id.ToString("N"));
                decision = IntegrationOutcomes.Decide(new CollectionOutcome(CollectionResult.Failed, IntegrationFailure.Internal), instance.ConsecutiveFailures, Options.FailedAfter);
                delay = IntegrationBackoff.Delay(decision, TimeSpan.FromSeconds(instance.IntervalSeconds), Options.MaxBackoff, 0);
                (written, counts, changes) = await WriteAsync(instance, token, decision, null, new Dictionary<string, IntegrationCheckpoint>(), SinkBatch.Empty, ResolvedEntities.None,
                    now, now + delay, leaseLost);
            }
            if (written)
            {
                state.SinkWrite(instance.PluginKey, instance.Id, RunSinks.RefsSink, "committed", counts.Refs);
                state.SinkWrite(instance.PluginKey, instance.Id, RunSinks.RefsSink, "over_limit", counts.OverLimitRefs);
                state.SinkWrite(instance.PluginKey, instance.Id, RunSinks.MappingsSink, "committed", counts.Mappings);
                state.SinkWrite(instance.PluginKey, instance.Id, RunSinks.MappingsSink, "unresolved", counts.UnresolvedMappings);
                state.SinkWrite(instance.PluginKey, instance.Id, RunSinks.MappingsSink, "over_limit", counts.OverLimitMappings);
                state.SinkWrite(instance.PluginKey, instance.Id, RunSinks.RelationshipsSink, "committed", counts.Relationships);
                state.SinkWrite(instance.PluginKey, instance.Id, RunSinks.RelationshipsSink, "unresolved", counts.UnresolvedRelationships);
                state.SinkWrite(instance.PluginKey, instance.Id, RunSinks.ChangesSink, "committed", changes.Committed);
                state.SinkWrite(instance.PluginKey, instance.Id, RunSinks.ChangesSink, "duplicate", changes.Duplicate);
                state.SinkWrite(instance.PluginKey, instance.Id, RunSinks.ChangesSink, "unresolved", changes.Unresolved);
                state.Run(instance.PluginKey, instance.Id, decision.Result.ToString().ToLowerInvariant(), decision.Failure);
                if (decision.Success)
                {
                    state.Succeeded(instance.Id, instance.PluginKey, now);
                }
            }
            return written;
        }

        private async Task<(CollectionOutcome Outcome, IReadOnlyDictionary<string, IntegrationCheckpoint> Pending, IReadOnlyCollection<string> Resolved)> ExecuteAsync(
            IntegrationInstance instance, RunSinks sinks, CancellationToken leaseLost)
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<IntegrationsDbContext>();
            var gate = new SemaphoreSlim(1);
            var id = instance.Id;
            var checkpoints = new RunCheckpoints(async (stream, ct) =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var row = await db.Checkpoints.AsNoTracking().SingleOrDefaultAsync(c => c.InstanceId == id && c.Stream == stream, ct);
                    return row is null ? null : new IntegrationCheckpoint(row.Stream, row.Watermark, row.Cursor);
                }
                finally
                {
                    gate.Release();
                }
            });
            IntegrationRunContext? context = null;
            IReadOnlyCollection<string> Resolved() => context is null ? [] : IntegrationContextFactory.ResolvedValues(context);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(leaseLost);
            timeout.CancelAfter(Options.RunTimeout);
            try
            {
                context = IntegrationContextFactory.Create(instance, services, checkpoints);
                var plugin = services.GetRequiredService<IIntegrationPluginRegistry>().Resolve(services, instance.PluginKey);
                CollectionOutcome outcome;
                if (plugin is IIntegrationCollector collector)
                {
                    var call = collector.CollectAsync(context, sinks, timeout.Token);
                    state.Attach(id, call);
                    outcome = await call.WaitAsync(timeout.Token);
                }
                else
                {
                    // A plugin with no collection is run as its health check.
                    var check = plugin.ValidateAsync(context, timeout.Token);
                    state.Attach(id, check);
                    var report = await check.WaitAsync(timeout.Token);
                    outcome = report.Passed ? new(CollectionResult.Succeeded)
                        : new(CollectionResult.Failed, IntegrationFailure.Remote, "Failed checks: " + string.Join(", ", report.Checks.Where(c => !c.Passed).Select(c => c.Name)));
                }
                if (!Enum.IsDefined(outcome.Result) || !Enum.IsDefined(outcome.Failure))
                {
                    outcome = new(CollectionResult.Failed, IntegrationFailure.Internal, "The plugin returned an unknown outcome");
                }
                return (outcome, checkpoints.Pending, Resolved());
            }
            catch (OperationCanceledException) when (leaseLost.IsCancellationRequested)
            {
                return (new(CollectionResult.Failed, IntegrationFailure.Internal, "Lease lost"), checkpoints.Pending, Resolved());
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                return (new(CollectionResult.Failed, IntegrationFailure.Timeout, $"The run took longer than {Options.RunTimeout}"), checkpoints.Pending, Resolved());
            }
            catch (IntegrationSecretException e)
            {
                return (new(CollectionResult.Failed, IntegrationFailure.Configuration, e.Message), checkpoints.Pending, Resolved());
            }
            catch (Exception e)
            {
                logger.LogWarning("Integration {Plugin} instance {Instance} threw {Type}", instance.PluginKey, instance.Id.ToString("N"), e.GetType().Name);
                return (new(CollectionResult.Failed, IntegrationFailure.Internal, $"{e.GetType().Name}: {e.Message}"), checkpoints.Pending, Resolved());
            }
            finally
            {
                // Whatever ended the collection (a return, a timeout, a throw, a lost lease), a plugin that still holds the sinks gets Closed from here on.
                sinks.Seal();
                // The run's own client and telemetry are closed the same way: later calls are refused (Closed) and the telemetry flushes, bounded. Never throws.
                await services.GetRequiredService<RunResources>().DisposeAsync();
            }
        }

        private async Task<(bool Written, RefCommitCounts Counts, ChangeCommitCounts Changes)> WriteAsync(IntegrationInstance instance, Guid token, RunDecision decision, string? detail,
            IReadOnlyDictionary<string, IntegrationCheckpoint> pending, SinkBatch batch, ResolvedEntities entities, DateTimeOffset now, DateTimeOffset next, CancellationToken ct)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
            var id = instance.Id;
            var version = instance.Version;
            var newState = decision.State;
            var reason = decision.Reason;
            var failures = decision.Failures;
            var result = decision.Result.ToString();
            string? failure = decision.Success && decision.Failure == IntegrationFailure.None ? null : decision.Failure.ToString();
            var failureDetail = decision.Success ? null : detail;
            var succeeded = decision.Success;
            // Only the worker writes it, and only under the claim, so the value read with the instance is current.
            var lastSuccess = succeeded ? now : instance.LastSuccessAt;
            // One transaction for the core's tables and this module's: opened on the platform's context, which the module's context shares the connection of and joins.
            // The outcome, the references and the changes with their events commit together, or none does.
            var platform = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            await using var transaction = await platform.Database.BeginTransactionAsync(ct);
            await db.Database.UseTransactionAsync(transaction.GetDbTransaction(), ct);
            // The claim, the version and the state: a disable, a change by an admin or a newer claim since the run began each drop the whole outcome.
            var rows = await db.Instances.Where(i => i.Id == id && i.RunToken == token && i.Version == version && Active.Contains(i.State))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(i => i.State, newState)
                    .SetProperty(i => i.StateReason, reason)
                    .SetProperty(i => i.ConsecutiveFailures, failures)
                    .SetProperty(i => i.LastOutcome, result)
                    .SetProperty(i => i.LastFailure, failure)
                    .SetProperty(i => i.LastFailureDetail, failureDetail)
                    .SetProperty(i => i.LastRunAt, (DateTimeOffset?)now)
                    .SetProperty(i => i.LastSuccessAt, (DateTimeOffset?)lastSuccess)
                    .SetProperty(i => i.NextRunAt, (DateTimeOffset?)next)
                    .SetProperty(i => i.RunToken, (Guid?)null), ct);
            if (rows != 1)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return (false, RefCommitCounts.None, ChangeCommitCounts.None);
            }
            // The streams the plugin set commit with an accepted outcome that collected something, or not at all.
            if (succeeded && pending.Count > 0)
            {
                var streams = pending.Keys.ToList();
                var existing = await db.Checkpoints.Where(c => c.InstanceId == id && streams.Contains(c.Stream)).ToDictionaryAsync(c => c.Stream, ct);
                foreach (var (stream, set) in pending)
                {
                    if (!existing.TryGetValue(stream, out var row))
                    {
                        db.Checkpoints.Add(new IntegrationCheckpointRow { InstanceId = id, Stream = stream, Watermark = set.Watermark, Cursor = set.Cursor, UpdatedAt = now });
                    }
                    else
                    {
                        row.Watermark = set.Watermark;
                        row.Cursor = set.Cursor;
                        row.UpdatedAt = now;
                    }
                }
                await db.SaveChangesAsync(ct);
            }
            // The references, mappings and relationship evidence the sinks hold commit with the outcome, under the same claim: a failure here rolls the outcome back too.
            var counts = succeeded ? await RefCommit.WriteAsync(db, instance, batch, entities, Options, now, ct) : RefCommitCounts.None;
            // The changes the plugin reported, and their events, under the same claim and in the same transaction.
            var changeCounts = succeeded ? await ChangeCommit.WriteAsync(platform, scope.ServiceProvider.GetRequiredService<IPlatformEventPublisher>(), instance, batch, entities, now, ct)
                : ChangeCommitCounts.None;
            await transaction.CommitAsync(ct);
            return (true, counts, changeCounts);
        }
    }
}
