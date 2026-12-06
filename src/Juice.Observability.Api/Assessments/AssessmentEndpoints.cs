using Juice.Observability.Api.Endpoints;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Assessments
{
    /// <summary>A claim as served. A confirmed one has <c>kind: "confirmed"</c> and says who confirmed it, when, and the kind it had (<c>from</c>).</summary>
    public sealed record AssessmentClaimDto(string Kind, string Text, IReadOnlyList<EvidenceRef> Evidence, double? Confidence, string? Gap,
        string? ConfirmedBy = null, DateTimeOffset? ConfirmedAt = null, string? From = null);

    public sealed record AssessmentDto(Guid Id, string Key, string Producer, string ProducerKind, string ProducerVersion, string Target, Guid SubjectId, DateTimeOffset At,
        string Finding, string? Impact, string ConfidenceLevel, string ConfidenceBasis, IReadOnlyList<AssessmentClaimDto> Claims, IReadOnlyList<AssessmentClaimDto> Actions,
        IReadOnlyList<string> Verification, int Version, DateTimeOffset RecordedAt);

    /// <summary>
    /// Assessments under the tenant group: the list and one assessment (<c>ETag: "&lt;version&gt;"</c>), and a person's confirmation of one claim. The claims served
    /// are the confirmed entries first, then the producer's claims that no confirmed entry repeats; a confirmation names a claim by its index in that list and
    /// needs <c>If-Match</c>, so a reorder between read and click can't confirm another claim.
    /// </summary>
    public static class AssessmentEndpoints
    {
        public static RouteGroupBuilder MapAssessmentEndpoints(this RouteGroupBuilder tenant)
        {
            // Before the host starts: a producer type of another assembly refuses it here.
            ((IEndpointRouteBuilder)tenant).ServiceProvider.VerifyAssessmentProducers();
            tenant.MapGet("/assessments", ListAsync);
            tenant.MapGet("/assessments/{assessmentId:guid}", GetAsync);
            tenant.MapPost("/assessments/{assessmentId:guid}/claims/{index:int}/confirm", ConfirmAsync);
            return tenant;
        }

        private static IResult NotFound() => Mutation.Problem(StatusCodes.Status404NotFound, "Assessment not found", "No such assessment.");

        private static bool SameClaim(AssessmentClaim a, AssessmentClaim b) => a.Text == b.Text && a.Evidence.ToHashSet().SetEquals(b.Evidence);

        private static AssessmentClaimDto Dto(AssessmentClaim c) => new(c.Kind.ToString().ToLowerInvariant(), c.Text, c.Evidence, c.Confidence, c.Gap);

        /// <summary>The claims in the order they are served and indexed: confirmed entries, then the producer's claims they don't repeat.</summary>
        private static List<(AssessmentClaim Claim, ConfirmedEntry? Entry)> Served(AssessmentRecord row)
        {
            var confirmed = AssessmentJson.Read<List<ConfirmedEntry>>(row.Confirmed);
            return [.. confirmed.Select(e => (e.Claim, (ConfirmedEntry?)e)),
                .. AssessmentJson.Read<List<AssessmentClaim>>(row.Claims).Where(c => !confirmed.Any(e => SameClaim(e.Claim, c))).Select(c => (c, (ConfirmedEntry?)null))];
        }

        private static AssessmentDto ToDto(AssessmentRecord row)
            => new(row.Id, row.Key, row.Producer, row.ProducerKind, row.ProducerVersion, row.Target.ToString().ToLowerInvariant(), row.SubjectId, row.At, row.Finding, row.Impact,
                row.ConfidenceLevel, row.ConfidenceBasis,
                [.. Served(row).Select(s => s.Entry is { } e
                    ? Dto(s.Claim) with { ConfirmedBy = e.By, ConfirmedAt = e.At, From = e.From.ToString().ToLowerInvariant() }
                    : Dto(s.Claim))],
                [.. AssessmentJson.Read<List<AssessmentClaim>>(row.Actions).Select(Dto)], AssessmentJson.Read<List<string>>(row.Verification), row.Version, row.RecordedAt);

        private static async Task<IResult> ListAsync(Guid tenantId, string? target, Guid? subjectId, DateTimeOffset? from, DateTimeOffset? to, int? limit, string? cursor,
            PlatformDbContext db, CancellationToken ct)
        {
            if (Cursor.Validate(limit, cursor, out var take, out var after) is { } invalid)
            {
                return invalid;
            }
            var query = db.Assessments.AsNoTracking().Where(a => a.TenantId == tenantId);
            if (target is not null)
            {
                if (!Enum.TryParse<EvidenceTarget>(target, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                {
                    return Mutation.Invalid(["target is one of: alert, service, resource, incident, change."]);
                }
                query = query.Where(a => a.Target == parsed);
            }
            if (subjectId is { } subject) query = query.Where(a => a.SubjectId == subject);
            if (from is { } start) query = query.Where(a => a.At >= start);
            if (to is { } end) query = query.Where(a => a.At <= end);
            if (after is not null) query = query.Where(a => a.Id < after.After);
            var rows = await query.OrderByDescending(a => a.Id).Take(take + 1).ToListAsync(ct);
            var page = rows.Take(take).ToList();
            return Results.Ok(new Page<AssessmentDto>([.. page.Select(ToDto)], rows.Count > take ? new Cursor("as", page[^1].Id).Encode() : null));
        }

        private static async Task<IResult> GetAsync(Guid tenantId, Guid assessmentId, HttpContext http, PlatformDbContext db, CancellationToken ct)
        {
            var row = await db.Assessments.AsNoTracking().SingleOrDefaultAsync(a => a.TenantId == tenantId && a.Id == assessmentId, ct);
            if (row is null) return NotFound();
            http.Response.Headers.ETag = ETag(row.Version);
            return Results.Ok(ToDto(row));
        }

        private static string ETag(int version) => $"\"{version}\"";

        /// <summary>The version the caller read: <c>"3"</c> (a weak validator is taken as the same), or null when it isn't one.</summary>
        private static int? Version(string header)
            => int.TryParse(header.Trim().TrimStart('W', '/').Trim('"'), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;

        private static async Task<IResult> ConfirmAsync(Guid tenantId, Guid assessmentId, int index, HttpContext http, PlatformDbContext db, TimeProvider clock, CancellationToken ct)
        {
            var mutation = new Mutation(http, db, tenantId, "assessments.confirm", "assessment");
            if (await mutation.RequireAsync(assessmentId.ToString(), ct, Roles.Operator, Roles.Admin) is { } denied) return denied;
            var header = http.Request.Headers.IfMatch.ToString();
            if (header.Length == 0)
            {
                return Mutation.Problem(StatusCodes.Status428PreconditionRequired, "If-Match required", "Send If-Match with the ETag of the assessment you read.");
            }
            if (Version(header) is not { } expected) return Mutation.Invalid(["If-Match is the ETag of the assessment, such as \"3\"."]);

            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            // The row's lock serialises this with a producer's rewrite (an upsert takes it too) and with another confirmation.
            var row = (await db.Assessments.FromSql($"SELECT * FROM assessments WHERE tenant_id = {tenantId} AND id = {assessmentId} FOR UPDATE").AsTracking().ToListAsync(ct)).SingleOrDefault();
            if (row is null) return NotFound();
            if (await mutation.ReplayAsync($"POST assessments/{assessmentId}/claims/{index}/confirm", new { index, expected }, ct) is { } replay) return replay;
            if (row.Version != expected)
            {
                mutation.Audit(AuditOutcome.Failed, assessmentId.ToString(), new() { ["reason"] = "stale", ["index"] = index.ToString() });
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return Mutation.Problem(StatusCodes.Status412PreconditionFailed, "Assessment changed", "The assessment changed since you read it. Read it again.");
            }
            var served = Served(row);
            if (index < 0 || index >= served.Count) return Mutation.Problem(StatusCodes.Status404NotFound, "Claim not found", "No claim at that index.");
            var (claim, entry) = served[index];
            if (entry is not null)
            {
                http.Response.Headers.ETag = ETag(row.Version);
                return Results.Ok(ToDto(row));
            }
            if (claim.Kind is not (ClaimKind.Hypothesis or ClaimKind.Correlated or ClaimKind.Statistical))
            {
                mutation.Audit(AuditOutcome.Failed, assessmentId.ToString(), new() { ["reason"] = "kind", ["index"] = index.ToString() });
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return Mutation.Invalid(["Only a statistical, correlated or hypothesis claim can be confirmed."]);
            }
            var now = clock.GetUtcNow();
            var confirmed = AssessmentJson.Read<List<ConfirmedEntry>>(row.Confirmed);
            confirmed.Add(new ConfirmedEntry(claim with { Kind = ClaimKind.Confirmed }, claim.Kind, mutation.Actor, now));
            row.Confirmed = AssessmentJson.Write(confirmed);
            row.Version++;
            mutation.Audit(AuditOutcome.Succeeded, assessmentId.ToString(), new() { ["index"] = index.ToString(), ["from"] = claim.Kind.ToString().ToLowerInvariant() });
            await db.SaveChangesAsync(ct);
            var result = mutation.Remember(StatusCodes.Status200OK, ToDto(row), now);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            http.Response.Headers.ETag = ETag(row.Version);
            return result;
        }
    }
}
