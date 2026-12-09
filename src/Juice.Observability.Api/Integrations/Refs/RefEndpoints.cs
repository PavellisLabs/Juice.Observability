using Juice.Observability.Api.Endpoints;
using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Integrations
{
    /// <summary>
    /// External references and their mappings under <c>/integrations/external-refs</c>. Reads take the route tenant's rows only. The two mutations (declare and
    /// remove a Declared mapping) are the admin's, in the deployment's own tenant, audited, and lock the reference row so they take turns with a run's commit.
    /// </summary>
    internal static class RefEndpoints
    {
        private const string TargetType = "external-ref";
        private const int MaxListMappings = 50, MaxHistory = 20;

        public static void Map(RouteGroupBuilder group)
        {
            group.MapGet("/external-refs", ListAsync);
            group.MapGet("/external-refs/{refId:guid}", GetAsync);
            group.MapPut("/external-refs/{refId:guid}/mappings/declared/{subjectType}", DeclareAsync);
            group.MapDelete("/external-refs/{refId:guid}/mappings/declared/{subjectType}", RemoveAsync);
        }

        private static IResult NotFound(Guid id) => IntegrationEndpoints.Problem(StatusCodes.Status404NotFound, "Reference not found", $"No external reference {id:N}.");

        // ── Reads ──────────────────────────────────────────────────────────────

        private static async Task<IResult> ListAsync(Guid tenantId, Guid? instance, string? kind, string? q, bool? stale, int? limit, string? cursor, IntegrationsDbContext db,
            PlatformDbContext platform, TimeProvider clock, CancellationToken ct)
        {
            if (Paging.Validate(limit, cursor, out var take, out var after) is { } bad)
            {
                return bad;
            }
            var now = clock.GetUtcNow();
            var query = db.ExternalRefs.AsNoTracking().Where(r => r.TenantId == tenantId);
            if (instance is { } instanceId)
            {
                query = query.Where(r => r.InstanceId == instanceId);
            }
            if (!string.IsNullOrEmpty(kind))
            {
                query = query.Where(r => r.Kind == kind);
            }
            if (!string.IsNullOrEmpty(q))
            {
                var pattern = "%" + q.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
                query = query.Where(r => Microsoft.EntityFrameworkCore.EF.Functions.ILike(r.DisplayName, pattern, "\\") || Microsoft.EntityFrameworkCore.EF.Functions.ILike(r.ExternalId, pattern, "\\"));
            }
            if (stale is { } wantStale)
            {
                query = wantStale ? query.Where(r => r.StaleAt <= now) : query.Where(r => r.StaleAt > now);
            }
            if (after is not null)
            {
                var last = after.After;
                query = query.Where(r => r.Id.CompareTo(last) < 0);
            }
            // Newest first: the id is a version 7 uuid, which sorts by creation time.
            var rows = await query.OrderByDescending(r => r.Id).Take(take + 1).ToListAsync(ct);
            var page = rows.Take(take).ToList();
            var items = await BuildAsync(page, includeHistory: false, tenantId, db, platform, now, ct);
            return Results.Ok(new Page<ExternalRefDto>(items, rows.Count > take ? new PageCursor("r", page[^1].Id).Encode() : null));
        }

        private static async Task<IResult> GetAsync(Guid tenantId, Guid refId, HttpContext http, IntegrationsDbContext db, PlatformDbContext platform, TimeProvider clock, CancellationToken ct)
        {
            var row = await db.ExternalRefs.AsNoTracking().SingleOrDefaultAsync(r => r.TenantId == tenantId && r.Id == refId, ct);
            if (row is null)
            {
                return NotFound(refId);
            }
            var dto = (await BuildAsync([row], includeHistory: true, tenantId, db, platform, clock.GetUtcNow(), ct))[0];
            http.Response.Headers.ETag = dto.Etag;
            return Results.Ok(dto);
        }

        /// <summary>The DTOs of the references (all in <paramref name="tenantId"/>): their instances' names and mappings, and the subjects' names in the same tenant.</summary>
        private static async Task<List<ExternalRefDto>> BuildAsync(List<ExternalRef> rows, bool includeHistory, Guid tenantId, IntegrationsDbContext db, PlatformDbContext platform,
            DateTimeOffset now, CancellationToken ct)
        {
            var ids = rows.Select(r => r.Id).ToList();
            var instanceIds = rows.Select(r => r.InstanceId).Distinct().ToList();
            var instances = await db.Instances.AsNoTracking().Where(i => i.TenantId == tenantId && instanceIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id, i => i.Name, ct);
            var mappings = await db.Mappings.AsNoTracking().Where(m => m.TenantId == tenantId && ids.Contains(m.ExternalRefId) && m.SupersededAt == null)
                .OrderByDescending(m => m.LastSeen).ToListAsync(ct);
            var history = includeHistory
                ? await db.Mappings.AsNoTracking().Where(m => m.TenantId == tenantId && ids.Contains(m.ExternalRefId) && m.SupersededAt != null).OrderByDescending(m => m.SupersededAt).ToListAsync(ct)
                : [];
            var perRef = mappings.GroupBy(m => m.ExternalRefId).ToDictionary(g => g.Key, g => g.Take(includeHistory ? int.MaxValue : MaxListMappings).ToList());
            var oldPerRef = history.GroupBy(m => m.ExternalRefId).ToDictionary(g => g.Key, g => g.Take(MaxHistory).ToList());
            var shown = perRef.Values.SelectMany(l => l).Concat(oldPerRef.Values.SelectMany(l => l)).ToList();
            var names = await RefMapping.NamesAsync(platform, tenantId, shown, ct);
            return [.. rows.Select(r => RefMapping.ToDto(r, instances.GetValueOrDefault(r.InstanceId),
                [.. perRef.GetValueOrDefault(r.Id, []).Concat(oldPerRef.GetValueOrDefault(r.Id, [])).Select(m => RefMapping.ToDto(m, names))], now))];
        }

        // ── Declared mappings ──────────────────────────────────────────────────

        /// <summary>The reference's row, locked until the transaction ends (null: none in this tenant). A commit of a run and an admin's change wait for each other here.</summary>
        private static async Task<ExternalRef?> LockAsync(IntegrationsDbContext db, Guid tenantId, Guid refId, CancellationToken ct)
            => (await db.ExternalRefs.FromSql($"SELECT * FROM integrations.external_refs WHERE id = {refId} AND tenant_id = {tenantId} FOR UPDATE").ToListAsync(ct)).FirstOrDefault();

        /// <summary>
        /// Ends the transaction a mutation opened when the request is refused or changes nothing: rolled back now, so the connection doesn't hold the reference's
        /// row lock (or an open transaction) until the request's scope is disposed.
        /// </summary>
        private static async Task<IResult> AbortAsync(PlatformDbContext platform, IResult result)
        {
            if (platform.Database.CurrentTransaction is { } transaction)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
            return result;
        }

        private static async Task<IResult> DeclareAsync(Guid tenantId, Guid refId, string subjectType, DeclareMappingRequest? request, HttpContext http, IntegrationsDbContext db,
            PlatformDbContext platform, TimeProvider clock, CancellationToken ct)
        {
            var (mutation, refused) = await IntegrationEndpoints.BeginAdminAsync(http, tenantId, "integrations.mapping.declare", TargetType, refId.ToString(), ct);
            if (mutation is null)
            {
                return refused!;
            }
            if (!RefMapping.TryParseSubject(subjectType, out var type))
            {
                return IntegrationEndpoints.Invalid(new() { ["subjectType"] = ["is one of service, serviceInstance, resource, environment, application"] });
            }
            var errors = new Dictionary<string, List<string>>();
            if (request?.SubjectId is not { } subjectId || subjectId == Guid.Empty)
            {
                errors["subjectId"] = ["is required"];
            }
            if (request?.Note is { } note && !SinkChecks.Text(note))
            {
                errors["note"] = ["is 1 to 256 characters, no control characters"];
            }
            if (errors.Count > 0)
            {
                return IntegrationEndpoints.Invalid(errors);
            }
            var subject = request!.SubjectId!.Value;
            // A declare replaces what is there, so it needs the tag of what was read: "*" (any version) is not one.
            if (http.Request.Headers.IfMatch.ToString().Split(',').Any(t => t.Trim() == "*"))
            {
                return IntegrationEndpoints.Problem(StatusCodes.Status428PreconditionRequired, "If-Match required", "Send the ETag you read in If-Match; * is not accepted.");
            }

            await mutation.BeginTransactionAsync(ct);
            var row = await LockAsync(db, tenantId, refId, ct);
            if (row is null)
            {
                return await AbortAsync(platform, NotFound(refId));
            }
            if (IntegrationEndpoints.PreconditionFailure(http, row.RowVersion) is { } precondition)
            {
                return await AbortAsync(platform, precondition);
            }
            // The subject must be an entity of the route's tenant: another tenant's id is as good as none.
            if (!await RefMapping.ExistsAsync(platform, tenantId, type, subject, ct))
            {
                return await AbortAsync(platform, IntegrationEndpoints.Invalid(new() { ["subjectId"] = ["is not a " + RefMapping.Lower(type.ToString()) + " of this deployment"] }));
            }
            var now = clock.GetUtcNow();
            var current = await db.Mappings.Where(m => m.ExternalRefId == refId && m.SubjectType == type && m.Basis == StoredBasis.Declared && m.SupersededAt == null).SingleOrDefaultAsync(ct);
            if (current is not null && current.SubjectId == subject)
            {
                // The same subject again: nothing changes, so no new row and no new tag.
                http.Response.Headers.ETag = RefMapping.Etag(row);
                return await AbortAsync(platform, Results.Ok((await BuildAsync([row], includeHistory: true, tenantId, db, platform, now, ct))[0]));
            }
            if (current is not null)
            {
                await db.Mappings.Where(m => m.Id == current.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.SupersededAt, (DateTimeOffset?)now), ct);
            }
            db.Mappings.Add(new EntityMapping
            {
                TenantId = tenantId, ExternalRefId = refId, SubjectType = type, SubjectId = subject, Basis = StoredBasis.Declared, Confidence = 1f,
                Evidence = request.Note ?? "declared by an admin", CreatedBy = mutation.Actor, FirstSeen = now, LastSeen = now,
            });
            await ApplySupersessionAsync(db, refId, type, subject, now, ct);
            row.RowVersion++;
            mutation.Audit(ModuleAuditOutcome.Succeeded, refId.ToString(), new Dictionary<string, string>
            {
                ["ref"] = refId.ToString("N"), ["subjectType"] = type.ToString(), ["oldSubjectId"] = current?.SubjectId.ToString("N") ?? "", ["newSubjectId"] = subject.ToString("N"),
            });
            if (await IntegrationEndpoints.SaveAsync(mutation, StatusCodes.Status412PreconditionFailed, "Reference changed", ct) is { } problem)
            {
                return problem;
            }
            http.Response.Headers.ETag = RefMapping.Etag(row);
            return Results.Ok((await BuildAsync([row], includeHistory: true, tenantId, db, platform, now, ct))[0]);
        }

        private static async Task<IResult> RemoveAsync(Guid tenantId, Guid refId, string subjectType, HttpContext http, IntegrationsDbContext db, PlatformDbContext platform, TimeProvider clock, CancellationToken ct)
        {
            var (mutation, refused) = await IntegrationEndpoints.BeginAdminAsync(http, tenantId, "integrations.mapping.remove", TargetType, refId.ToString(), ct);
            if (mutation is null)
            {
                return refused!;
            }
            if (!RefMapping.TryParseSubject(subjectType, out var type))
            {
                return IntegrationEndpoints.Invalid(new() { ["subjectType"] = ["is one of service, serviceInstance, resource, environment, application"] });
            }
            await mutation.BeginTransactionAsync(ct);
            var row = await LockAsync(db, tenantId, refId, ct);
            if (row is null)
            {
                return await AbortAsync(platform, NotFound(refId));
            }
            var current = await db.Mappings.Where(m => m.ExternalRefId == refId && m.SubjectType == type && m.Basis == StoredBasis.Declared && m.SupersededAt == null).SingleOrDefaultAsync(ct);
            if (current is null)
            {
                // Already gone: removing it again is not an error and changes nothing.
                return await AbortAsync(platform, Results.NoContent());
            }
            var now = clock.GetUtcNow();
            await db.Mappings.Where(m => m.Id == current.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.SupersededAt, (DateTimeOffset?)now), ct);
            await ApplySupersessionAsync(db, refId, type, null, now, ct);
            row.RowVersion++;
            mutation.Audit(ModuleAuditOutcome.Succeeded, refId.ToString(), new Dictionary<string, string>
            {
                ["ref"] = refId.ToString("N"), ["subjectType"] = type.ToString(), ["oldSubjectId"] = current.SubjectId.ToString("N"),
            });
            if (await IntegrationEndpoints.SaveAsync(mutation, StatusCodes.Status412PreconditionFailed, "Reference changed", ct) is { } problem)
            {
                return problem;
            }
            return Results.NoContent();
        }

        /// <summary>
        /// What an active Declared mapping of a type does to the reference's plugin mappings of that type (decision 6): the ones to another subject are superseded, the
        /// ones to the declared subject are not, and with no Declared mapping (<paramref name="declared"/> null) every one is active again.
        /// </summary>
        internal static async Task ApplySupersessionAsync(IntegrationsDbContext db, Guid refId, MappingSubject type, Guid? declared, DateTimeOffset now, CancellationToken ct)
        {
            var plugin = db.Mappings.Where(m => m.ExternalRefId == refId && m.SubjectType == type && m.Basis != StoredBasis.Declared);
            if (declared is { } subject)
            {
                await plugin.Where(m => m.SupersededAt == null && m.SubjectId != subject).ExecuteUpdateAsync(s => s.SetProperty(m => m.SupersededAt, (DateTimeOffset?)now), ct);
                await plugin.Where(m => m.SupersededAt != null && m.SubjectId == subject).ExecuteUpdateAsync(s => s.SetProperty(m => m.SupersededAt, (DateTimeOffset?)null), ct);
            }
            else
            {
                await plugin.Where(m => m.SupersededAt != null).ExecuteUpdateAsync(s => s.SetProperty(m => m.SupersededAt, (DateTimeOffset?)null), ct);
            }
        }
    }
}
