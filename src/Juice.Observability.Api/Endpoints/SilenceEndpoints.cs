using System.Text.RegularExpressions;
using Juice.Observability.Data;
using System.Text.Json;
using System.Text.Json.Serialization;
using Juice.Observability.Notifications;
using Juice.Observability.Rules.Notifications;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Endpoints
{
    public sealed record SilenceDto(Guid Id, string Kind, string Comment, IReadOnlyList<string> RuleKeys, string? Service, string? Environment, string? Host, string? MaximumSeverity, bool AllAlerts,
        DateTimeOffset StartsAt, DateTimeOffset EndsAt, bool RepeatWeekly, bool Active, string CreatedBy, DateTimeOffset CreatedAt, DateTimeOffset? CancelledAt, string? CancelledBy, int Held, IReadOnlyList<string> SubjectKeys);

    public sealed record SilenceRequest(string? Kind, string? Comment, List<string>? RuleKeys, string? Service, string? Environment, string? Host, string? MaximumSeverity, bool? AllAlerts,
        DateTimeOffset? StartsAt, DateTimeOffset? EndsAt, bool? RepeatWeekly, List<string>? SubjectKeys = null);

    /// <summary>One alert's notifications: its correlation in the notification pipeline (<c>alert:{id}</c>, whose deliveries and escalation its admin page shows), and what holds or groups it here.</summary>
    public sealed record AlertNotificationsDto(string CorrelationKey, IReadOnlyList<SilenceDto> Silences, IReadOnlyList<IncidentSummaryDto> Incidents);

    /// <summary>
    /// Silences and maintenance windows (operator or admin: stopping noise during an outage shouldn't need an admin), and one alert's notifications. A silence changes
    /// what is sent, never an alert. Cancelling keeps it as history. The escalation selection is the escalation module's (core 2.0 M5, W-29).
    /// </summary>
    public static partial class SilenceEndpoints
    {
        public const int MaxActive = 200;
        public static readonly TimeSpan MaxLength = TimeSpan.FromDays(7);
        /// <summary>Beyond this it would come round continuously, or nearly: a weekly window is for maintenance, not a permanent mute.</summary>
        public static readonly TimeSpan MaxWeeklyLength = TimeSpan.FromHours(72);
        public static readonly TimeSpan MaxAhead = TimeSpan.FromDays(90);

        /// <summary>The tenant's silences neither cancelled nor over at <paramref name="now"/>, later ones included (a chain of holds may reach them).</summary>
        internal static IQueryable<Silence> NotEnded(PlatformDbContext db, Guid tenantId, DateTimeOffset now)
            => db.Silences.AsNoTracking().Where(s => s.TenantId == tenantId && s.CancelledAt == null && (s.RepeatWeekly || s.EndsAt > now));

        public static RouteGroupBuilder MapSilenceEndpoints(this RouteGroupBuilder tenant)
        {
            tenant.MapGet("/silences", ListAsync);
            tenant.MapPost("/silences", CreateAsync);
            tenant.MapDelete("/silences/{silenceId:guid}", CancelAsync);
            tenant.MapGet("/alerts/{alertId:guid}/notifications", ForAlertAsync);
            return tenant;
        }

        private static SilenceDto ToDto(Silence s, DateTimeOffset now, int held = 0) => new(s.Id, s.Kind.ToString(), s.Comment, s.RuleKeys, s.Service, s.Environment, s.Host, s.MaximumSeverity?.ToString(), s.AllAlerts,
            s.StartsAt, s.EndsAt, s.RepeatWeekly, SilenceMatcher.IsActive(s, now), s.CreatedBy, s.CreatedAt, s.CancelledAt, s.CancelledBy, held, s.SubjectKeys);

        /// <summary>Silences newest first; by default only those not over, since those are the ones that matter. <c>all=true</c> for the history.</summary>
        private static async Task<IResult> ListAsync(Guid tenantId, bool? all, int? limit, string? cursor, PlatformDbContext db, TimeProvider clock, CancellationToken ct)
        {
            if (Cursor.Validate(limit, cursor, out var take, out var after) is { } invalid)
            {
                return invalid;
            }
            var now = clock.GetUtcNow();
            var query = db.Silences.AsNoTracking().Where(s => s.TenantId == tenantId);
            if (all != true) query = query.Where(s => s.CancelledAt == null && (s.RepeatWeekly || s.EndsAt > now));
            if (after is not null) query = query.Where(s => s.Id < after.After);
            var rows = await query.OrderByDescending(s => s.Id).Take(take + 1).ToListAsync(ct);
            var page = rows.Take(take).ToList();
            var ids = page.Select(s => s.Id).ToList();
            // What a silence holds: the notifications kept for it and not yet decided.
            var held = await db.NotificationHolds.AsNoTracking().Where(h => h.DecidedAt == null && ids.Contains(h.SilenceId))
                .GroupBy(h => h.SilenceId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
            return Results.Ok(new Page<SilenceDto>(page.Select(s => ToDto(s, now, held.GetValueOrDefault(s.Id))).ToList(), rows.Count > take ? new Cursor("si", page[^1].Id).Encode() : null));
        }

        private static async Task<IResult> CreateAsync(Guid tenantId, SilenceRequest? request, HttpContext http, PlatformDbContext db, TimeProvider clock, CancellationToken ct)
        {
            var mutation = new Mutation(http, db, tenantId, "silence.create", "silence");
            if (await mutation.RequireAsync(null, ct, Roles.Operator, Roles.Admin) is { } denied) return denied;
            if (request is null) return Mutation.Invalid(["A body is required."]);
            if (await mutation.ReplayAsync("POST silences", request, ct) is { } replay) return replay;

            var now = clock.GetUtcNow();
            var errors = new List<string>();
            var kind = SilenceKind.Silence;
            if (request.Kind is { Length: > 0 } && (!Enum.TryParse(request.Kind, ignoreCase: true, out kind) || !Enum.IsDefined(kind))) errors.Add("kind is silence or maintenance.");
            var comment = ChangeSanitizer.Text(request.Comment, 500);
            if (comment.Length == 0) errors.Add("comment is required: say why, for whoever wonders where the alerts went.");
            AlertSeverity? maximum = null;
            if (request.MaximumSeverity is { Length: > 0 })
            {
                if (Enum.TryParse<AlertSeverity>(request.MaximumSeverity, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)) maximum = parsed;
                else errors.Add("maximumSeverity is info, warning or critical.");
            }
            var starts = request.StartsAt ?? now;
            var ends = request.EndsAt ?? DateTimeOffset.MinValue;
            var weekly = request.RepeatWeekly == true;
            var length = ends - starts;
            if (ends <= starts) errors.Add("endsAt is required, and after startsAt: a silence nobody ends is how an outage goes unnoticed.");
            else if (length > MaxLength) errors.Add("A silence lasts at most 7 days.");
            if (ends <= now && !weekly) errors.Add("endsAt is in the past.");
            if (starts > now + MaxAhead) errors.Add("startsAt is at most 90 days ahead.");
            if (starts < now - TimeSpan.FromMinutes(5)) errors.Add("startsAt isn't in the past.");
            if (weekly && kind != SilenceKind.Maintenance) errors.Add("Only a maintenance window repeats.");
            if (weekly && length > MaxWeeklyLength) errors.Add("A weekly window lasts at most 72 hours.");
            var environment = request.Environment?.Trim().ToLowerInvariant();
            var silence = new Silence
            {
                TenantId = tenantId, Kind = kind, Comment = comment, RuleKeys = [.. (request.RuleKeys ?? []).Where(r => r.Length > 0).Distinct()],
                Service = Empty(request.Service), Environment = Empty(environment), Host = Empty(request.Host), MaximumSeverity = maximum, AllAlerts = request.AllAlerts == true, SubjectKeys = [.. (request.SubjectKeys ?? []).OfType<string>().Distinct(StringComparer.Ordinal)],
                StartsAt = starts, EndsAt = ends, RepeatWeekly = weekly, CreatedBy = mutation.Actor, CreatedAt = now,
            };
            if (!silence.AllAlerts && !SilenceMatcher.HasScope(silence)) errors.Add("Say what to silence: a rule, a service, an environment, a host or a severity. To silence everything, set allAlerts.");
            if (silence.AllAlerts && SilenceMatcher.HasScope(silence)) errors.Add("allAlerts takes no other scope.");
            if (new[] { silence.Service, silence.Environment, silence.Host }.Any(v => v is { Length: > 256 })) errors.Add("Scope values are at most 256 characters.");
            if (silence.RuleKeys.Length > 50) errors.Add("At most 50 rules.");
            if ((request.SubjectKeys?.Count ?? 0) > MaxSubjectKeys) errors.Add($"At most {MaxSubjectKeys} subject keys.");
            else if (request.SubjectKeys is { } keys && keys.FindIndex(k => !ValidSubjectKey(k)) is >= 0 and var bad)
            {
                errors.Add($"subjectKeys: '{Printable(keys[bad])}' isn't service:<name>, host:<name>, environment:<name> or integration:<32 hex digits> (at most {MaxSubjectKeyLength} characters).");
            }
            if (errors.Count > 0) return Mutation.Invalid(errors);
            if (await db.Silences.CountAsync(s => s.TenantId == tenantId && s.CancelledAt == null && (s.RepeatWeekly || s.EndsAt > now), ct) >= MaxActive)
            {
                return Mutation.Problem(StatusCodes.Status409Conflict, "Too many silences", $"This deployment has at most {MaxActive} silences at once.");
            }
            db.Silences.Add(silence);
            mutation.Audit(AuditOutcome.Succeeded, silence.Id.ToString(), new()
            {
                ["kind"] = kind.ToString(), ["startsAt"] = starts.ToString("O"), ["endsAt"] = ends.ToString("O"), ["allAlerts"] = silence.AllAlerts ? "true" : "false",
            });
            var result = mutation.Remember(StatusCodes.Status201Created, ToDto(silence, now), now);
            await SaveWithHoldsAsync(db, http, tenantId, ct);
            return result;
        }

        /// <summary>
        /// Saves the silence's change and the holds it makes or ends in the notification pipeline, in one transaction:
        /// an escalation step falling due right after the silence starts waits (p5-d3).
        /// </summary>
        private static async Task SaveWithHoldsAsync(PlatformDbContext db, HttpContext http, Guid tenantId, CancellationToken ct)
        {
            var holds = http.RequestServices.GetRequiredService<SilenceHolds>();
            await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
            await db.SaveChangesAsync(ct);
            using (PlatformMessageContext.Begin("api", CorrelationId.Get(http)))
            {
                await holds.ReconcileAsync(tenantId, ct);
            }
            if (transaction is not null)
            {
                await transaction.CommitAsync(ct);
            }
        }

        public const int MaxSubjectKeys = 20;
        public const int MaxSubjectKeyLength = 300;

        /// <summary>Format only (the key may name nothing yet): <c>service:…</c>, <c>host:…</c>, <c>environment:…</c> or <c>integration:</c> and 32 lowercase hex digits; no control characters or edge whitespace.</summary>
        internal static bool ValidSubjectKey(string? key)
            => key is { Length: > 0 and <= MaxSubjectKeyLength } && key == key.Trim() && !key.Any(char.IsControl) && SubjectKeyFormat().IsMatch(key);

        private static string Printable(string? key) => new([.. (key ?? "null").Take(40)]);

        private static string? Empty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        /// <summary>Ends a silence now. What it held is released on the worker's next pass. Cancelling twice changes nothing.</summary>
        private static async Task<IResult> CancelAsync(Guid tenantId, Guid silenceId, HttpContext http, PlatformDbContext db, TimeProvider clock, CancellationToken ct)
        {
            var mutation = new Mutation(http, db, tenantId, "silence.cancel", "silence");
            if (await mutation.RequireAsync(silenceId.ToString(), ct, Roles.Operator, Roles.Admin) is { } denied) return denied;
            var silence = await db.Silences.SingleOrDefaultAsync(s => s.TenantId == tenantId && s.Id == silenceId, ct);
            if (silence is null)
            {
                return Mutation.Problem(StatusCodes.Status404NotFound, "Silence not found", "No such silence.");
            }
            if (silence.CancelledAt is null)
            {
                silence.CancelledAt = clock.GetUtcNow();
                silence.CancelledBy = mutation.Actor;
                mutation.Audit(AuditOutcome.Succeeded, silenceId.ToString());
                await SaveWithHoldsAsync(db, http, tenantId, ct);
            }
            return Results.NoContent();
        }

        /// <summary>
        /// One alert's notifications: the silences that cover it now, the incidents it's in, and the correlation the notification pipeline keeps
        /// its deliveries and escalation under (read on the admin page <c>/notifications/.../correlations/{key}</c>).
        /// </summary>
        private static async Task<IResult> ForAlertAsync(Guid tenantId, Guid alertId, PlatformDbContext db, TimeProvider clock, CancellationToken ct)
        {
            var alert = await db.Alerts.AsNoTracking().SingleOrDefaultAsync(a => a.TenantId == tenantId && a.Id == alertId, ct);
            if (alert is null)
            {
                return Mutation.Problem(StatusCodes.Status404NotFound, "Alert not found", "No such alert.");
            }
            var now = clock.GetUtcNow();
            var rule = await db.Rules.AsNoTracking().Where(r => r.Id == alert.RuleId).Select(r => r.Key).SingleAsync(ct);
            var context = new AlertContext(rule, alert.SubjectKey, alert.Severity);
            var silences = (await NotEnded(db, tenantId, now).ToListAsync(ct))
                .Where(s => SilenceMatcher.IsActive(s, now) && SilenceMatcher.Matches(s, context)).Select(s => ToDto(s, now)).ToList();

            var incidents = await db.IncidentAlerts.AsNoTracking().Where(l => l.TenantId == tenantId && l.AlertId == alertId)
                .Join(db.Incidents.AsNoTracking(), l => l.IncidentId, i => i.Id, (l, i) => i).OrderByDescending(i => i.Id).ToListAsync(ct);
            return Results.Ok(new AlertNotificationsDto(ProducerAdapter.AlertCorrelation(alertId), silences, incidents.Select(IncidentEndpoints.ToSummary).ToList()));
        }

        [GeneratedRegex("^(?:(?:service|host|environment):.+|integration:[0-9a-f]{32})$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
        private static partial Regex SubjectKeyFormat();
    }
}
