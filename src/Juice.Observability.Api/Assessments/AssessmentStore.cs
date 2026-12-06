using System.Text.Json;
using System.Text.Json.Serialization;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Assessments
{
    /// <summary>What the writer needs of the database: the subject check, and the upsert.</summary>
    internal interface IAssessmentStore
    {
        Task<bool> SubjectExistsAsync(Guid tenantId, EvidenceTarget target, Guid subjectId, CancellationToken ct);

        /// <summary>False when the key already exists for another target or subject: a rewrite never moves an assessment, and so never its confirmations.</summary>
        Task<bool> SaveAsync(Guid tenantId, Assessment assessment, CancellationToken ct);
    }

    /// <summary>A person's confirmation of one claim: the claim as served (kind confirmed), the kind it had, who and when.</summary>
    internal sealed record ConfirmedEntry(AssessmentClaim Claim, ClaimKind From, string By, DateTimeOffset At);

    internal static class AssessmentJson
    {
        public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

        public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);

        public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Options)!;
    }

    internal sealed class AssessmentStore(PlatformDbContext db, TimeProvider clock) : IAssessmentStore
    {
        public Task<bool> SubjectExistsAsync(Guid tenantId, EvidenceTarget target, Guid subjectId, CancellationToken ct) => target switch
        {
            EvidenceTarget.Alert => db.Alerts.AnyAsync(x => x.TenantId == tenantId && x.Id == subjectId, ct),
            EvidenceTarget.Service => db.Services.AnyAsync(x => x.TenantId == tenantId && x.Id == subjectId, ct),
            EvidenceTarget.Resource => db.Resources.AnyAsync(x => x.TenantId == tenantId && x.Id == subjectId, ct),
            EvidenceTarget.Incident => db.Incidents.AnyAsync(x => x.TenantId == tenantId && x.Id == subjectId, ct),
            EvidenceTarget.Change => db.ChangeEvents.AnyAsync(x => x.TenantId == tenantId && x.Id == subjectId, ct),
            _ => Task.FromResult(false),
        };

        /// <summary>
        /// Insert, or rewrite the producer's own columns of the row with the same <c>(tenant, producer, key)</c> and bump its version. The statement never
        /// names <c>confirmed</c>, and a concurrent confirmation holds the row's lock, so the two serialise and neither is lost.
        /// </summary>
        public async Task<bool> SaveAsync(Guid tenantId, Assessment a, CancellationToken ct)
        {
            var (id, now, target) = (Guid.CreateVersion7(), clock.GetUtcNow(), a.Target.ToString());
            var (claims, actions, verification) = (AssessmentJson.Write(a.Claims), AssessmentJson.Write(a.Actions), AssessmentJson.Write(a.Verification));
            var written = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO assessments (id, tenant_id, key, producer, producer_kind, producer_version, target, subject_id, at, finding, impact, confidence_level,
                    confidence_basis, claims, actions, verification, confirmed, version, recorded_at)
                VALUES ({id}, {tenantId}, {a.Key}, {a.Producer}, {a.ProducerKind}, {a.ProducerVersion}, {target}, {a.SubjectId}, {a.At.ToUniversalTime()}, {a.Finding}, {a.Impact}::text, {a.ConfidenceLevel},
                    {a.ConfidenceBasis}, {claims}::jsonb, {actions}::jsonb, {verification}::jsonb, '[]'::jsonb, 1, {now})
                ON CONFLICT (tenant_id, producer, key) DO UPDATE SET
                    producer_kind = EXCLUDED.producer_kind, producer_version = EXCLUDED.producer_version,
                    at = EXCLUDED.at, finding = EXCLUDED.finding, impact = EXCLUDED.impact, confidence_level = EXCLUDED.confidence_level,
                    confidence_basis = EXCLUDED.confidence_basis, claims = EXCLUDED.claims, actions = EXCLUDED.actions, verification = EXCLUDED.verification,
                    recorded_at = EXCLUDED.recorded_at, version = assessments.version + 1
                WHERE assessments.target = EXCLUDED.target AND assessments.subject_id = EXCLUDED.subject_id
                """, ct);
            return written == 1;
        }
    }
}
