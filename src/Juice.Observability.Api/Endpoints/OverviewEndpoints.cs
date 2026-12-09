using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Juice.Observability.Api.Endpoints
{
    public sealed record OverviewDto(DateTimeOffset At, IReadOnlyList<AlertHourDto> AlertsPerHour, OpenIncidentsDto Incidents, UptimeDto Uptime);

    /// <summary>One UTC hour: the alerts whose <c>FiredAt</c> falls in it, whatever their state now.</summary>
    public sealed record AlertHourDto(DateTimeOffset Hour, int Fired, int Critical);

    /// <summary>Unresolved incidents, most severe then oldest first; <see cref="Items"/> holds at most <see cref="OverviewEndpoints.MaxIncidents"/>.</summary>
    public sealed record OpenIncidentsDto(int Open, IReadOnlyList<OpenIncidentDto> Items, bool Truncated);

    public sealed record OpenIncidentDto(Guid Id, string Title, string Severity, string State, DateTimeOffset CreatedAt, string? AssigneeName, IReadOnlyList<Guid> ServiceIds);

    /// <summary>
    /// Time-weighted share of known service health in <c>[From, To)</c> that was up (Healthy or Degraded); Unknown time and time before a subject's
    /// first transition are left out. <see cref="Ratio"/> is null under an hour of known time.
    /// </summary>
    public sealed record UptimeDto(double? Ratio, DateTimeOffset From, DateTimeOffset To, int Services, double KnownSeconds);

    /// <summary>
    /// The Overview's aggregates that the list endpoints can't give (docs/overview.md): alerts fired per hour over 24 hours, the open incidents with the
    /// oldest one always counted, and service uptime over 30 days. Postgres only, every statement filtered by the route tenant.
    /// </summary>
    public static class OverviewEndpoints
    {
        public const int MaxIncidents = 20;
        public const int MaxEnvironmentLength = 63;
        public static readonly TimeSpan UptimeWindow = TimeSpan.FromDays(30);
        private const double MinKnownSeconds = 3600;

        public static RouteGroupBuilder MapOverviewEndpoints(this RouteGroupBuilder tenant)
        {
            tenant.MapGet("/overview", GetOverviewAsync);
            return tenant;
        }

        internal static async Task<IResult> GetOverviewAsync(Guid tenantId, string? environment, PlatformDbContext db, TimeProvider clock, CancellationToken ct)
        {
            if (environment is { Length: > MaxEnvironmentLength })
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid environment",
                    detail: $"environment must be at most {MaxEnvironmentLength} characters.");
            }
            try
            {
                return Results.Ok(await ReadAsync(db, tenantId, environment, clock.GetUtcNow(), ct));
            }
            catch (Exception e) when (Unavailable(e))
            {
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Platform database unavailable",
                    detail: "The platform database can't be reached or is busy. Try again shortly.");
            }
        }

        // EF wraps a transient Npgsql failure in an InvalidOperationException, so the whole chain is looked at.
        private static bool Unavailable(Exception? e) => e is NpgsqlException { IsTransient: true } || (e?.InnerException is { } inner && Unavailable(inner));

        internal static async Task<OverviewDto> ReadAsync(PlatformDbContext db, Guid tenantId, string? environment, DateTimeOffset now, CancellationToken ct)
        {
            var firstHour = HourOf(now).AddHours(-23);
            var uptimeFrom = now - UptimeWindow;
            Guid? environmentId = null;
            if (environment is not null)
            {
                var key = environment.ToLowerInvariant();
                // Postgres refuses a NUL in text, and no key holds a control character: such a key is unknown without asking.
                environmentId = key.Any(char.IsControl) ? null : await db.Environments.AsNoTracking()
                    .Where(e => e.TenantId == tenantId && e.Key == key).Select(e => (Guid?)e.Id).FirstOrDefaultAsync(ct);
                if (environmentId is null)
                {
                    return new OverviewDto(now, Buckets(firstHour, []), new OpenIncidentsDto(0, [], false), new UptimeDto(null, uptimeFrom, now, 0, 0));
                }
            }
            // A bool and a non-null id instead of a nullable parameter: Postgres can't type a bare null.
            var all = environmentId is null;
            var env = environmentId ?? Guid.Empty;

            // alerts has no (tenant_id, fired_at) index: the tenant's rule ids go through (tenant_id, rule_id, fired_at).
            var hours = await db.Database.SqlQuery<HourRow>($"""
                SELECT floor(extract(epoch FROM a.fired_at - {firstHour}) / 3600)::int AS slot, count(*)::int AS fired,
                       (count(*) FILTER (WHERE a.severity = 'Critical'))::int AS critical
                FROM alerts a
                WHERE a.tenant_id = {tenantId} AND a.rule_id = ANY(ARRAY(SELECT r.id FROM rules r WHERE r.tenant_id = {tenantId}))
                  AND a.fired_at >= {firstHour} AND a.fired_at < {firstHour.AddHours(24)} AND ({all} OR a.environment_id = {env})
                GROUP BY 1
                """).ToListAsync(ct);

            var incidents = await db.Database.SqlQuery<IncidentRow>($"""
                SELECT i.id, i.title, i.severity, i.state, i.created_at, i.assignee_name, (count(*) OVER ())::int AS open,
                       ARRAY(SELECT DISTINCT a.subject_id FROM incident_alerts l JOIN alerts a ON a.tenant_id = {tenantId} AND a.id = l.alert_id
                             WHERE l.tenant_id = {tenantId} AND l.incident_id = i.id AND a.subject_type = 'Service' AND a.subject_id IS NOT NULL) AS service_ids
                FROM incidents i
                WHERE i.tenant_id = {tenantId} AND i.state IN ('Open', 'Investigating', 'Mitigated')
                  AND ({all}
                       OR NOT EXISTS (SELECT 1 FROM incident_alerts l JOIN alerts a ON a.tenant_id = {tenantId} AND a.id = l.alert_id
                                      WHERE l.tenant_id = {tenantId} AND l.incident_id = i.id)
                       OR EXISTS (SELECT 1 FROM incident_alerts l JOIN alerts a ON a.tenant_id = {tenantId} AND a.id = l.alert_id
                                  WHERE l.tenant_id = {tenantId} AND l.incident_id = i.id AND a.environment_id = {env}))
                ORDER BY CASE i.severity WHEN 'Critical' THEN 0 WHEN 'Warning' THEN 1 ELSE 2 END, i.created_at, i.id
                LIMIT {MaxIncidents}
                """).ToListAsync(ct);

            // Per (service, environment) subject: the last transition before the window (the seed) and those inside it, each on (tenant_id, subject_id, evaluated_at).
            var transitions = await db.Database.SqlQuery<TransitionRow>($"""
                SELECT s.subject_id, s.environment_id, x.to_state, x.evaluated_at
                FROM health_snapshots s
                JOIN services v ON v.tenant_id = {tenantId} AND v.id = s.subject_id AND v.retired_at IS NULL
                LEFT JOIN LATERAL (
                    (SELECT t.to_state, t.evaluated_at FROM health_transitions t
                     WHERE t.tenant_id = {tenantId} AND t.subject_id = s.subject_id AND t.subject_type = 'Service' AND t.environment_id = s.environment_id
                       AND t.evaluated_at < {uptimeFrom}
                     ORDER BY t.evaluated_at DESC LIMIT 1)
                    UNION ALL
                    (SELECT t.to_state, t.evaluated_at FROM health_transitions t
                     WHERE t.tenant_id = {tenantId} AND t.subject_id = s.subject_id AND t.subject_type = 'Service' AND t.environment_id = s.environment_id
                       AND t.evaluated_at >= {uptimeFrom} AND t.evaluated_at < {now})
                ) x ON true
                WHERE s.tenant_id = {tenantId} AND s.subject_type = 'Service' AND s.environment_id IS NOT NULL AND ({all} OR s.environment_id = {env})
                """).ToListAsync(ct);

            var open = incidents.Count == 0 ? 0 : incidents[0].Open;
            return new OverviewDto(now, Buckets(firstHour, hours),
                new OpenIncidentsDto(open, incidents.Select(i => new OpenIncidentDto(i.Id, i.Title, i.Severity, i.State, i.CreatedAt, i.AssigneeName, i.ServiceIds)).ToList(),
                    open > incidents.Count),
                Uptime(transitions, uptimeFrom, now));
        }

        internal static DateTimeOffset HourOf(DateTimeOffset at)
        {
            var utc = at.ToUniversalTime();
            return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
        }

        private static List<AlertHourDto> Buckets(DateTimeOffset firstHour, IReadOnlyList<HourRow> rows)
            => Enumerable.Range(0, 24).Select(i => rows.FirstOrDefault(r => r.Slot == i) is { } r
                ? new AlertHourDto(firstHour.AddHours(i), r.Fired, r.Critical)
                : new AlertHourDto(firstHour.AddHours(i), 0, 0)).ToList();

        internal static UptimeDto Uptime(IEnumerable<TransitionRow> rows, DateTimeOffset from, DateTimeOffset to)
        {
            double up = 0, down = 0;
            var subjects = rows.GroupBy(r => (r.SubjectId, r.EnvironmentId)).ToList();
            foreach (var subject in subjects)
            {
                HealthState? state = null;
                var cursor = from;
                foreach (var t in subject.Where(r => r.EvaluatedAt is not null).OrderBy(r => r.EvaluatedAt))
                {
                    var at = t.EvaluatedAt!.Value < from ? from : t.EvaluatedAt.Value;
                    Add(state, (at - cursor).TotalSeconds);
                    state = Enum.Parse<HealthState>(t.ToState!);
                    cursor = at;
                }
                Add(state, (to - cursor).TotalSeconds);
            }
            var known = up + down;
            return new UptimeDto(known < MinKnownSeconds ? null : up / known, from, to, subjects.Count, known);

            void Add(HealthState? state, double seconds)
            {
                switch (state)
                {
                    case HealthState.Healthy or HealthState.Degraded: up += seconds; break;
                    case HealthState.Critical or HealthState.Unhealthy or HealthState.Offline: down += seconds; break;
                }
            }
        }

        internal sealed record HourRow(int Slot, int Fired, int Critical);

        internal sealed record IncidentRow(Guid Id, string Title, string Severity, string State, DateTimeOffset CreatedAt, string? AssigneeName, int Open, Guid[] ServiceIds);

        internal sealed record TransitionRow(Guid SubjectId, Guid EnvironmentId, string? ToState, DateTimeOffset? EvaluatedAt);
    }
}
