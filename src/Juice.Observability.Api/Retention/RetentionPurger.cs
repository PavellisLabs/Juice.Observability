using System.Diagnostics.Metrics;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Retention
{
    /// <summary>What retention deletes (the <c>kind</c> of its metric and audit record).</summary>
    public static class RetentionKinds
    {
        public const string Silences = "silences";
        public const string Incidents = "incidents";
        public const string Holds = "holds";
        public const string ParkedCalls = "parked_calls";
        public const string Assessments = "assessments";
        public const string SecurityEvents = "security_events";

        public static readonly IReadOnlyList<string> All = [Silences, Incidents, Holds, ParkedCalls, Assessments, SecurityEvents];
    }

    /// <summary>
    /// Deletes finished rows past their age (hardening H1, W-30), per tenant and kind, in batches. Every statement names the tenant, takes at
    /// most <see cref="RetentionOptions.Batch"/> rows with <c>FOR UPDATE SKIP LOCKED</c> and repeats the predicate in the DELETE itself, so a
    /// row someone locked or changed since it was chosen is kept. Each batch is one transaction: its rows, its audit record
    /// (<c>retention.purge</c>, actor <c>system:retention</c>, kind and count) and, for incidents, the <c>purged</c> events.
    /// </summary>
    internal sealed class RetentionPurger
    {
        public const string Actor = "system:retention";
        public const string Operation = "retention.purge";

        private static readonly Meter Meter = new(WorkerPulse.MeterName);
        private static readonly Counter<long> Purged = Meter.CreateCounter<long>("juice.retention.purged", "{row}",
            "Rows retention deleted, by kind (silences, incidents, holds, parked_calls, assessments, security_events)");

        private readonly PlatformDbContext _db;
        private readonly IOptions<RetentionOptions> _options;
        private readonly TimeProvider _clock;
        private readonly ILogger<RetentionPurger> _logger;
        private readonly IPlatformEventPublisher? _events;

        public RetentionPurger(PlatformDbContext db, IOptions<RetentionOptions> options, TimeProvider clock, ILogger<RetentionPurger> logger,
            IPlatformEventPublisher? events = null)
        {
            _db = db;
            _options = options;
            _clock = clock;
            _logger = logger;
            _events = events;
        }

        /// <summary>One pass over every tenant and kind. Returns the rows deleted, and whether a kind stopped at <see cref="RetentionOptions.MaxBatchesPerPass"/>.</summary>
        public async Task<RetentionResult> PurgeAsync(CancellationToken ct, CancellationToken leaseLost = default)
        {
            var o = _options.Value;
            if (!o.Enabled)
            {
                return new RetentionResult(0, false);
            }
            var now = _clock.GetUtcNow();
            var tenants = await _db.Tenants.AsNoTracking().OrderBy(t => t.Id).Select(t => t.Id).ToListAsync(ct);
            var total = 0;
            var more = false;
            foreach (var tenant in tenants)
            {
                foreach (var kind in RetentionKinds.All)
                {
                    var (count, capped) = await PurgeKindAsync(tenant, kind, now, o, ct, leaseLost);
                    total += count;
                    more |= capped;
                }
            }
            return new RetentionResult(total, more);
        }

        private async Task<(int Count, bool Capped)> PurgeKindAsync(Guid tenant, string kind, DateTimeOffset now, RetentionOptions o,
            CancellationToken ct, CancellationToken leaseLost)
        {
            var cutoff = now - TimeSpan.FromDays(kind switch
            {
                RetentionKinds.Silences => o.SilencesDays,
                RetentionKinds.Incidents => o.IncidentsDays,
                RetentionKinds.Assessments => o.AssessmentsDays,
                RetentionKinds.SecurityEvents => o.SecurityEventsDays,
                _ => o.NotificationHoldsDays,
            });
            var total = 0;
            for (var batch = 0; batch < o.MaxBatchesPerPass; batch++)
            {
                // Whoever else holds the lease now, this pass is stale: what it committed is consistent, and it stops here.
                if (leaseLost.IsCancellationRequested)
                {
                    return (total, false);
                }
                var ids = await PurgeBatchAsync(tenant, kind, cutoff, now, o.Batch, ct);
                total += ids;
                if (ids < o.Batch)
                {
                    return (total, false);
                }
            }
            return (total, true);
        }

        private async Task<int> PurgeBatchAsync(Guid tenant, string kind, DateTimeOffset cutoff, DateTimeOffset now, int batch, CancellationToken ct)
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            var ids = await DeleteAsync(tenant, kind, cutoff, batch, ct);
            if (ids.Count == 0)
            {
                await transaction.RollbackAsync(ct);
                return 0;
            }
            _db.AuditRecords.Add(new AuditRecord
            {
                TenantId = tenant, Actor = Actor, Operation = Operation, TargetType = kind, Outcome = AuditOutcome.Succeeded, OccurredAt = now,
                Metadata = new Dictionary<string, string> { ["kind"] = kind, ["count"] = ids.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            });
            if (kind == RetentionKinds.Incidents && _events?.HasSubscribers<IncidentChangedEvent>() == true)
            {
                await _events.PublishAsync([.. ids.Select(id => new IncidentChangedEvent(id, "purged", nameof(IncidentState.Resolved))
                    { EventId = Guid.CreateVersion7(), TenantId = tenant, At = now })], ct);
            }
            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            _db.ChangeTracker.Clear();
            Purged.Add(ids.Count, new KeyValuePair<string, object?>("kind", kind));
            _logger.LogInformation("Retention purged {Count} {Kind} for tenant {Tenant}", ids.Count, kind, tenant);
            return ids.Count;
        }

        // The predicate is in the picking select (to choose) and in the DELETE (to re-check what is locked): every statement names the tenant.
        // The pick is a MATERIALIZED CTE: as an IN subquery the planner may re-run it per row and delete more than one batch.
        private Task<List<Guid>> DeleteAsync(Guid tenant, string kind, DateTimeOffset cutoff, int batch, CancellationToken ct) => kind switch
        {
            RetentionKinds.Silences => _db.Database.SqlQuery<Guid>($"""
                WITH picked AS MATERIALIZED (
                    SELECT c.id FROM silences c
                    WHERE c.tenant_id = {tenant}
                      AND (c.cancelled_at < {cutoff} OR (NOT c.repeat_weekly AND c.cancelled_at IS NULL AND c.ends_at < {cutoff}))
                      AND NOT EXISTS (SELECT 1 FROM notification_holds h WHERE h.tenant_id = c.tenant_id AND h.silence_id = c.id)
                      AND NOT EXISTS (SELECT 1 FROM alert_holds a WHERE a.tenant_id = c.tenant_id AND a.silence_id = c.id)
                    ORDER BY c.id LIMIT {batch} FOR UPDATE SKIP LOCKED)
                DELETE FROM silences s USING picked p
                WHERE s.id = p.id
                  AND s.tenant_id = {tenant}
                  AND (s.cancelled_at < {cutoff} OR (NOT s.repeat_weekly AND s.cancelled_at IS NULL AND s.ends_at < {cutoff}))
                  AND NOT EXISTS (SELECT 1 FROM notification_holds h WHERE h.tenant_id = s.tenant_id AND h.silence_id = s.id)
                  AND NOT EXISTS (SELECT 1 FROM alert_holds a WHERE a.tenant_id = s.tenant_id AND a.silence_id = s.id)
                RETURNING s.id AS "Value"
                """).ToListAsync(ct),
            RetentionKinds.Incidents => _db.Database.SqlQuery<Guid>($"""
                WITH picked AS MATERIALIZED (
                    SELECT c.id FROM incidents c
                    WHERE c.tenant_id = {tenant} AND c.state = 'Resolved' AND c.resolved_at < {cutoff}
                    ORDER BY c.id LIMIT {batch} FOR UPDATE SKIP LOCKED)
                DELETE FROM incidents i USING picked p
                WHERE i.id = p.id
                  AND i.tenant_id = {tenant} AND i.state = 'Resolved' AND i.resolved_at < {cutoff}
                RETURNING i.id AS "Value"
                """).ToListAsync(ct),
            RetentionKinds.Holds => _db.Database.SqlQuery<Guid>($"""
                WITH picked AS MATERIALIZED (
                    SELECT c.id FROM notification_holds c
                    WHERE c.tenant_id = {tenant} AND c.decided_at < {cutoff}
                    ORDER BY c.id LIMIT {batch} FOR UPDATE SKIP LOCKED)
                DELETE FROM notification_holds x USING picked p
                WHERE x.id = p.id
                  AND x.tenant_id = {tenant} AND x.decided_at < {cutoff}
                RETURNING x.id AS "Value"
                """).ToListAsync(ct),
            RetentionKinds.ParkedCalls => _db.Database.SqlQuery<Guid>($"""
                WITH picked AS MATERIALIZED (
                    SELECT c.id FROM notification_parked_calls c
                    WHERE c.tenant_id = {tenant} AND c.replayed_at < {cutoff}
                    ORDER BY c.id LIMIT {batch} FOR UPDATE SKIP LOCKED)
                DELETE FROM notification_parked_calls x USING picked p
                WHERE x.id = p.id
                  AND x.tenant_id = {tenant} AND x.replayed_at < {cutoff}
                RETURNING x.id AS "Value"
                """).ToListAsync(ct),
            RetentionKinds.Assessments => _db.Database.SqlQuery<Guid>($"""
                WITH picked AS MATERIALIZED (
                    SELECT c.id FROM assessments c
                    WHERE c.tenant_id = {tenant} AND c.at < {cutoff}
                    ORDER BY c.id LIMIT {batch} FOR UPDATE SKIP LOCKED)
                DELETE FROM assessments x USING picked p
                WHERE x.id = p.id
                  AND x.tenant_id = {tenant} AND x.at < {cutoff}
                RETURNING x.id AS "Value"
                """).ToListAsync(ct),
            RetentionKinds.SecurityEvents => _db.Database.SqlQuery<Guid>($"""
                WITH picked AS MATERIALIZED (
                    SELECT c.id FROM audit_records c
                    WHERE c.tenant_id = {tenant} AND c.outcome = 'Denied' AND c.occurred_at < {cutoff}
                    ORDER BY c.id LIMIT {batch} FOR UPDATE SKIP LOCKED)
                DELETE FROM audit_records x USING picked p
                WHERE x.id = p.id
                  AND x.tenant_id = {tenant} AND x.outcome = 'Denied' AND x.occurred_at < {cutoff}
                RETURNING x.id AS "Value"
                """).ToListAsync(ct),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a retention kind."),
        };
    }

    /// <summary>What a pass deleted, and whether some kind stopped at the pass's batch limit (more waits for the next pass).</summary>
    public sealed record RetentionResult(int Deleted, bool More);
}
