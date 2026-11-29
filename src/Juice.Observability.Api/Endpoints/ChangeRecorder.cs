using System.Text.RegularExpressions;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Endpoints
{
    /// <summary>
    /// What <c>POST /changes</c> and an integration's change sink share (I3, decision 4): the key and time rules, the text normalization, the event, and the write.
    /// <c>POST /changes</c> keeps its own order of checks and its answers; only the pieces that must not differ moved here.
    /// </summary>
    internal static partial class ChangeRecorder
    {
        /// <summary>The source of an integration's changes is <c>integration:&lt;instance id, N format&gt;</c>. The prefix is reserved: the API refuses it.</summary>
        public const string IntegrationSourcePrefix = "integration:";

        public static string IntegrationSource(Guid instanceId) => IntegrationSourcePrefix + instanceId.ToString("N");

        public static bool IsReservedSource(string source) => source.StartsWith(IntegrationSourcePrefix, StringComparison.OrdinalIgnoreCase);

        [GeneratedRegex(@"^[A-Za-z0-9._:/-]{1,128}$")]
        private static partial Regex ExternalKeyPattern();

        public static bool IsExternalKey(string key) => ExternalKeyPattern().IsMatch(key);

        /// <summary>At most 7 days ago, and not more than the clock skew ahead.</summary>
        public static bool IsAcceptableTime(DateTimeOffset occurredAt, DateTimeOffset now)
            => occurredAt <= now + ChangeEndpoints.MaxClockSkew && occurredAt >= now - ChangeEndpoints.MaxBackdate;

        /// <summary>The environment key: masked text, lowercase; null when empty.</summary>
        public static string? Environment(string? value) => Optional(ChangeSanitizer.Text(value, ChangeEndpoints.MaxShortText).ToLowerInvariant());

        /// <summary>A version: masked text; null when empty.</summary>
        public static string? Version(string? value) => Optional(ChangeSanitizer.Text(value, ChangeEndpoints.MaxShortText));

        public static string? Optional(string text) => text.Length > 0 ? text : null;

        public static ChangeEvent Create(Guid tenantId, ChangeKind kind, string source, string? actor, string summary, Guid? serviceId, Guid? resourceId, string? environment,
            string? fromVersion, string? toVersion, Dictionary<string, string> attributes, DateTimeOffset occurredAt, DateTimeOffset now, string? externalKey)
            => new()
            {
                TenantId = tenantId, Kind = kind, Source = source, Actor = actor, Summary = summary, ServiceId = serviceId, ResourceId = resourceId, Environment = environment,
                FromVersion = fromVersion, ToVersion = toVersion, Attributes = attributes, OccurredAt = occurredAt, RecordedAt = now, ExternalKey = externalKey,
            };

        public static ChangeRecordedEvent Event(ChangeEvent change, DateTimeOffset now)
            => new(change.Id, change.Kind.ToString(), change.ServiceId) { EventId = Guid.CreateVersion7(), TenantId = change.TenantId, At = now };

        /// <summary>
        /// <c>POST /changes</c>: with a module listening, the event commits with the change (one transaction); otherwise it is one save. Reporting the same key twice
        /// at once stores one: the loser gets the winner's event back (<c>Created</c> false).
        /// </summary>
        public static async Task<(ChangeEvent Change, bool Created)> SaveReportedAsync(PlatformDbContext db, IPlatformEventPublisher events, ChangeEvent change, DateTimeOffset now,
            CancellationToken ct)
        {
            await using var transaction = events.HasSubscribers<ChangeRecordedEvent>() ? await db.Database.BeginTransactionAsync(ct) : null;
            try
            {
                await db.SaveChangesAsync(ct);
                if (transaction is not null)
                {
                    await events.PublishAsync(Event(change, now), ct);
                    await transaction.CommitAsync(ct);
                }
            }
            catch (DbUpdateException) when (change.ExternalKey is not null)
            {
                // Two reports of one change at once: the other one stored it (and, with a transaction, no event was written for this one).
                if (transaction is not null) await transaction.RollbackAsync(ct);
                db.ChangeTracker.Clear();
                var tenantId = change.TenantId;
                var source = change.Source;
                var externalKey = change.ExternalKey;
                var existing = await db.ChangeEvents.AsNoTracking().SingleOrDefaultAsync(c => c.TenantId == tenantId && c.Source == source && c.ExternalKey == externalKey, ct);
                if (existing is null) throw;
                return (existing, false);
            }
            return (change, true);
        }

        /// <summary>
        /// An integration's change, inside the transaction already open on <paramref name="db"/> (the run's outcome): inserted unless its (tenant, source, key) exists
        /// (<c>ON CONFLICT DO NOTHING</c>, so a repeat never fails the transaction). A new row publishes its event in the same transaction. False means a duplicate.
        /// </summary>
        public static async Task<bool> InsertIfNewAsync(PlatformDbContext db, IPlatformEventPublisher events, ChangeEvent change, DateTimeOffset now, CancellationToken ct)
        {
            if (db.Database.CurrentTransaction is null)
            {
                throw new InvalidOperationException("A change is recorded in the transaction of the run's outcome: none is open.");
            }
            var attributes = System.Text.Json.JsonSerializer.Serialize(change.Attributes);
            var rows = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO change_events (id, tenant_id, kind, source, actor, summary, service_id, resource_id, environment, from_version, to_version, attributes, occurred_at, recorded_at, external_key)
                VALUES ({change.Id}, {change.TenantId}, {change.Kind.ToString()}, {change.Source}, {change.Actor}, {change.Summary}, {change.ServiceId}, {change.ResourceId}, {change.Environment},
                    {change.FromVersion}, {change.ToVersion}, {attributes}::jsonb, {change.OccurredAt.ToUniversalTime()}, {change.RecordedAt.ToUniversalTime()}, {change.ExternalKey})
                ON CONFLICT (tenant_id, source, external_key) WHERE external_key IS NOT NULL DO NOTHING
                """, ct);
            if (rows == 0)
            {
                return false;
            }
            if (events.HasSubscribers<ChangeRecordedEvent>())
            {
                await events.PublishAsync(Event(change, now), ct);
            }
            return true;
        }
    }
}
