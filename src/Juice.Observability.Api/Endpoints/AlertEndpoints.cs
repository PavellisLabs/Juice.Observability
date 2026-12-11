using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Juice.MediatR;
using Juice.Observability.Data;
using Juice.Observability.Health;
using Juice.Observability.Rules;
using Juice.Observability.Rules.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Endpoints
{
    /// <summary>
    /// <c>Etag</c> goes in <c>If-Match</c> when changing the rule. <c>Quiet</c>, in a listing: why the rule can never observe the service it names
    /// (<see cref="SignalCoverage"/>), or null. <c>TemplateInstalled</c> is false for a rule whose template nothing runs here: it is neither on the template
    /// registry nor claimed by a module's alert source (the SLO burn rules on a site with no slos module, core 2.0 M4). Such a rule is never evaluated, and its
    /// open alerts are held as they are. <c>Baseline</c>, in a listing, for a baseline rule only.
    /// </summary>
    public sealed record RuleDto(string Key, string Name, string Template, string Severity, bool Enabled, RuleDefinition Definition, DateTimeOffset LoadedAt, string ManagedBy, string Etag,
        string? Quiet = null, bool TemplateInstalled = true, AlertExplanation? Condition = null, RuleBaselineDto? Baseline = null);

    /// <summary>
    /// What a baseline rule learned (W-53): its subjects, those ready, the fewest days learned of the <c>MinimumDays</c> it needs, and when it last computed
    /// (<c>Stale</c> past the provider's cut-off: its subjects are no data). Of its alerts fired in the last 7 days, the share that resolved within 15 minutes
    /// unacknowledged; null below 5 fired.
    /// </summary>
    public sealed record RuleBaselineDto(int Subjects, int Ready, int LearnedDays, int MinimumDays, DateTimeOffset? ComputedAt, bool Stale, int FiredLast7Days,
        double? FalsePositiveShare);

    public sealed record AlertDto(Guid Id, string Rule, string SubjectKey, string SubjectType, Guid? SubjectId, string? Environment,
        string Severity, string State, DateTimeOffset BreachStartedAt, DateTimeOffset? FiredAt, DateTimeOffset? ResolvedAt,
        DateTimeOffset LastEvaluatedAt, double? LastValue, bool NoData, DateTimeOffset? AcknowledgedAt, string? AcknowledgedBy,
        // Filled by the list and the read of one alert; elsewhere (the acknowledgement's answer, an incident's alerts) it is left out.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? HeldUntil = null);

    public sealed record AlertTransitionDto(string? From, string To, DateTimeOffset At, double? Value, string Reason);

    public sealed record AlertDetailDto(AlertDto Alert, IReadOnlyDictionary<string, string> Evidence, string? AcknowledgeComment,
        IReadOnlyList<AlertTransitionDto> History, IReadOnlyList<HealthDto> SubjectHealth, IReadOnlyList<IntegrationLinkDto> Links,
        AlertExplanation? Explanation = null);

    public sealed record AcknowledgeRequest(string? Comment);

    /// <summary>Phase 3 endpoints (requirements §6.1): reading rules, alerts, acknowledgement. Changing rules is in <see cref="RuleAdminEndpoints"/>.</summary>
    public static partial class AlertEndpoints
    {
        public const int MaxHistory = 500;

        /// <summary>The reason of a resolution the evaluator measured (RuleDefinition's lifecycle), not a closure.</summary>
        private const string Recovered = "recovered";

        public static RouteGroupBuilder MapAlertEndpoints(this RouteGroupBuilder tenant)
        {
            tenant.MapGet("/rules", ListRulesAsync);
            tenant.MapGet("/alerts", ListAlertsAsync);
            tenant.MapGet("/alerts/{alertId:guid}", GetAlertAsync);
            tenant.MapPost("/alerts/{alertId:guid}/acknowledgement", AcknowledgeAsync);
            return tenant;
        }

        private static async Task<IResult> ListRulesAsync(Guid tenantId, int? limit, string? cursor, HttpContext http, PlatformDbContext db,
            Discovery.ClickHouseTelemetrySource clickHouse, TimeProvider clock, Microsoft.Extensions.Logging.ILoggerFactory loggers, BaselineReads baselines, IOptions<BaselineOptions> baselineOptions, CancellationToken ct)
        {
            if (Cursor.Validate(limit, cursor, out var take, out var after) is { } invalid)
            {
                return invalid;
            }
            var query = db.Rules.AsNoTracking().Where(r => r.TenantId == tenantId);
            if (after is not null) query = query.Where(r => r.Id > after.After);
            var rows = await query.OrderBy(r => r.Id).Take(take + 1).ToListAsync(ct);
            // Installed: on the template registry, or claimed by a module's alert source. Nothing else runs a template here.
            var registry = http.RequestServices.GetService<Extensibility.IRuleTemplateRegistry>();
            var claimed = http.RequestServices.GetServices<Extensibility.ModuleAlertSourceDeclaration>().Select(d => d.Template).ToHashSet(StringComparer.Ordinal);
            var page = rows.Take(take).Select(r => RuleAdminEndpoints.ToDto(r) with
            {
                TemplateInstalled = registry is null || claimed.Contains(r.Template.ToString()) || registry.TryGet(r.Template.ToString(), out _),
            }).ToList();
            var quiet = await SignalCoverage.QuietReasonsAsync(db, tenantId, page.Where(r => r.Enabled).Select(r => r.Definition).ToList(), ct);
            page = [.. page.Select(r => quiet.TryGetValue(r.Key, out var reason) ? r with { Quiet = reason } : r)];

            var now = clock.GetUtcNow();
            page = await WithBaselinesAsync(page, rows.Take(take).ToList(), tenantId, db, baselines, baselineOptions.Value, now, ct);
            page = await MarkNeverObservedAsync(page, now, (names, lookback) => MetricCatalog.LastSeenAsync(clickHouse,
                (string)http.Items[TelemetryEndpoints.TenantKeyItem]!, names, now, ct, lookback),
                loggers.CreateLogger("Juice.Observability.Api.RuleList"), ct,
                names => MetricCatalog.DeltaOnlyAsync(clickHouse, (string)http.Items[TelemetryEndpoints.TenantKeyItem]!, names, now, ct));
            return Results.Ok(new Page<RuleDto>(page, rows.Count > take ? new Cursor("r", rows[take - 1].Id).Encode() : null));
        }

        /// <summary>The page's baseline rules with what they learned and how often they fired (one alerts query for the page).</summary>
        private static async Task<List<RuleDto>> WithBaselinesAsync(List<RuleDto> page, List<Rule> rows, Guid tenantId, PlatformDbContext db, BaselineReads baselines,
            BaselineOptions options, DateTimeOffset now, CancellationToken ct)
        {
            var learned = new Dictionary<Guid, BaselineSummary>();
            foreach (var rule in rows)
            {
                if (await baselines.SummaryAsync(tenantId, rule, now, ct) is { } summary) learned[rule.Id] = summary;
            }
            if (learned.Count == 0) return page;
            var ids = learned.Keys.ToList();
            var since = now.AddDays(-7);
            var quick = TimeSpan.FromMinutes(15);
            var recent = db.Alerts.AsNoTracking().Where(a => a.TenantId == tenantId && ids.Contains(a.RuleId) && a.FiredAt >= since);
            var fired = await recent.GroupBy(a => a.RuleId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
            // Short and unacknowledged, and resolved by a measured recovery: a rule disabled or changed closes its alerts too.
            var falsePositives = await recent
                .Where(a => a.AcknowledgedAt == null && a.ResolvedAt <= a.FiredAt + quick && db.AlertTransitions.Any(t =>
                    t.TenantId == tenantId && t.AlertId == a.Id && t.ToState == AlertState.Resolved && t.Reason == Recovered))
                .GroupBy(a => a.RuleId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
            // The page is the rows', in order.
            return [.. page.Select((r, i) => learned.TryGetValue(rows[i].Id, out var s)
                ? r with { Baseline = ToBaselineDto(s, (fired.GetValueOrDefault(rows[i].Id), falsePositives.GetValueOrDefault(rows[i].Id)), options, now) } : r)];
        }

        internal static RuleBaselineDto ToBaselineDto(BaselineSummary s, (int Count, int FalsePositives) fired, BaselineOptions options, DateTimeOffset now)
            => new(s.Subjects, s.Ready, s.LearnedDays, s.MinimumDays, s.ComputedAt, s.ComputedAt < now - options.StaleAfter, fired.Count,
                fired.Count < 5 ? null : (double)fired.FalsePositives / fired.Count);

        /// <summary>
        /// An enabled metric rule whose metric the tenant hasn't reported over what a preview of it would read (24 h and its window): one catalog
        /// query for the page. The listing never depends on the catalog: whatever it throws, but the request's own cancellation, leaves the page
        /// without these marks, logged once.
        /// </summary>
        internal static async Task<List<RuleDto>> MarkNeverObservedAsync(List<RuleDto> page, DateTimeOffset now,
            Func<IReadOnlyCollection<string>, TimeSpan, Task<IReadOnlyDictionary<string, DateTimeOffset>>> lastSeenOf, Microsoft.Extensions.Logging.ILogger log, CancellationToken ct,
            Func<IReadOnlyCollection<string>, Task<IReadOnlySet<string>>>? deltaOnlyOf = null)
        {
            static bool Candidate(RuleDto r) => r.Quiet is null && r.Enabled && r.Definition is { Template: RuleTemplate.MetricThreshold, Metric.Name.Length: > 0 };
            var candidates = page.Where(Candidate).ToList();
            if (candidates.Count == 0) return page;
            try
            {
                var lookback = MetricCatalog.Lookback + candidates.Max(r => r.Definition.Window);
                var last = await lastSeenOf(candidates.Select(r => r.Definition.Metric!.Name).Distinct().ToList(), lookback);
                // Each rule against its own lookback: 24 h and its window, what a preview of it reads.
                page = [.. page.Select(r => Candidate(r) && !(last.TryGetValue(r.Definition.Metric!.Name, out var at) && at >= now - (MetricCatalog.Lookback + r.Definition.Window))
                    ? r with { Quiet = $"metric {r.Definition.Metric.Name} has not been reported in the last 24 h" } : r)];
                // An up-down counter reported only as deltas is seen but has no level to compare: its rule observes nothing.
                var updown = page.Where(r => Candidate(r) && r.Definition.Metric!.Kind == MetricKind.UpDownCounter).Select(r => r.Definition.Metric!.Name).Distinct().ToList();
                if (deltaOnlyOf is null || updown.Count == 0) return page;
                var deltaOnly = await deltaOnlyOf(updown);
                return [.. page.Select(r => Candidate(r) && r.Definition.Metric!.Kind == MetricKind.UpDownCounter && deltaOnly.Contains(r.Definition.Metric.Name)
                    ? r with { Quiet = MetricCatalog.DeltaOnlyReason(r.Definition.Metric.Name) } : r)];
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(log, e, "The metric catalog could not be read; the rule list has no 'never observes' marks");
                return page;
            }
        }

        /// <summary>
        /// Alerts, newest first by id order, filtered by <c>state</c>, <c>rule</c> key and <c>environment</c> key. A host alert
        /// has no environment, so an environment filter leaves it out.
        /// </summary>
        private static async Task<IResult> ListAlertsAsync(Guid tenantId, string? state, string? rule, string? environment, string? subjectType, Guid? subjectId,
            int? limit, string? cursor, PlatformDbContext db, TimeProvider clock, CancellationToken ct)
        {
            if (Cursor.Validate(limit, cursor, out var take, out var after) is { } invalid)
            {
                return invalid;
            }
            var query = db.Alerts.AsNoTracking().Where(a => a.TenantId == tenantId);
            if (state is not null)
            {
                if (!Enum.TryParse<AlertState>(state, ignoreCase: true, out var parsed))
                {
                    return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid state",
                        detail: "state must be one of: pending, firing, resolved.");
                }
                query = query.Where(a => a.State == parsed);
            }
            if (rule is not null)
            {
                query = query.Where(a => db.Rules.Any(r => r.Id == a.RuleId && r.Key == rule));
            }
            if (!string.IsNullOrEmpty(environment))
            {
                var key = environment.ToLowerInvariant();
                query = query.Where(a => db.Environments.Any(e => e.Id == a.EnvironmentId && e.Key == key));
            }
            // One subject's alerts (a service page reads its own, not the whole environment's, #390).
            if (subjectType is not null)
            {
                if (!Enum.TryParse<HealthSubject>(subjectType, ignoreCase: true, out var type))
                {
                    return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid subjectType",
                        detail: "subjectType must be one of: instance, service, application, host, integration.");
                }
                query = query.Where(a => a.SubjectType == type);
            }
            if (subjectId is not null) query = query.Where(a => a.SubjectId == subjectId);
            if (after is not null) query = query.Where(a => a.Id < after.After);
            var rows = await query.OrderByDescending(a => a.Id).Take(take + 1).ToListAsync(ct);
            var page = rows.Take(take).ToList();
            var items = await HeldAsync(db, tenantId, page, await ToDtosAsync(db, tenantId, page, ct), clock.GetUtcNow(), ct);
            return Results.Ok(new Page<AlertDto>(items, rows.Count > take ? new Cursor("al", page[^1].Id).Encode() : null));
        }

        /// <summary>An alert with its evidence, history, the subject's current health and any integration links (requirements §11 item 9).</summary>
        private static async Task<IResult> GetAlertAsync(Guid tenantId, Guid alertId, PlatformDbContext db, IOptions<HealthPolicy> policy,
            IOptions<IntegrationOptions> integrations, TimeProvider clock, CancellationToken ct)
        {
            var alert = await db.Alerts.AsNoTracking().SingleOrDefaultAsync(a => a.TenantId == tenantId && a.Id == alertId, ct);
            if (alert is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Alert not found");
            }
            var history = await db.AlertTransitions.AsNoTracking().Where(t => t.AlertId == alert.Id)
                .OrderBy(t => t.At).ThenBy(t => t.Id).Take(MaxHistory)
                .Select(t => new AlertTransitionDto(t.FromState.HasValue ? t.FromState.Value.ToString() : null, t.ToState.ToString(), t.At, t.Value, t.Reason))
                .ToListAsync(ct);
            var health = alert.SubjectId is { } subject
                ? await HealthEndpoints.ToDtosAsync(db, tenantId, await db.HealthSnapshots.AsNoTracking()
                    .Where(h => h.TenantId == tenantId && h.SubjectId == subject && (h.EnvironmentId == alert.EnvironmentId || h.EnvironmentId == null))
                    .ToListAsync(ct), policy.Value, clock, ct)
                : [];
            IReadOnlyList<IntegrationLinkDto> links = [];
            if (alert.SubjectType == HealthSubject.Service && alert.SubjectId is { } serviceId
                && await db.Services.AsNoTracking().SingleOrDefaultAsync(s => s.Id == serviceId, ct) is { } service)
            {
                links = IntegrationLinks.ForService(integrations.Value, service.Name, alert.ResolvedAt ?? clock.GetUtcNow());
            }
            var dto = (await HeldAsync(db, tenantId, [alert], await ToDtosAsync(db, tenantId, [alert], ct), clock.GetUtcNow(), ct))[0];
            var definition = await db.Rules.AsNoTracking().Where(r => r.Id == alert.RuleId).Select(r => r.Definition).SingleOrDefaultAsync(ct);
            var explanation = definition is null ? null : AlertExplainer.Explain(RuleDefinition.FromJson(definition), alert.Evidence, alert.State, alert.SubjectKey, alert.FiredAt is not null);
            return Results.Ok(new AlertDetailDto(dto, alert.Evidence, alert.AcknowledgeComment, history, health, links, explanation));
        }

        /// <summary>
        /// Acknowledges an open alert (operator or admin). Writes an audit record in the same transaction; a denied
        /// attempt is audited too. With an <c>Idempotency-Key</c>, a retry returns the first response and the same key
        /// with a different request is refused (requirements §6.1).
        /// </summary>
        private static async Task<IResult> AcknowledgeAsync(Guid tenantId, Guid alertId, AcknowledgeRequest? request, HttpContext http,
            PlatformDbContext db, IMediator mediator, CancellationToken ct)
        {
            // The endpoint's own context and key: the Core takes the caller's, so another entry point's work is its own.
            using var context = PlatformMessageContext.Begin("api", CorrelationId.Get(http));
            return await AcknowledgeCoreAsync(tenantId, alertId, request?.Comment, null, http.Request.Headers["Idempotency-Key"].ToString(), http, db, mediator, ct);
        }

        /// <summary>
        /// The acknowledgement itself, for the HTTP endpoint and for any other entry point that acts in-process: the role is the caller's own token's,
        /// and the message context is the caller's (begun before this is called). It reads no request header: <paramref name="key"/> is the
        /// <c>Idempotency-Key</c> the caller passes, empty for none.
        /// </summary>
        internal static async Task<IResult> AcknowledgeCoreAsync(Guid tenantId, Guid alertId, string? rawComment, string? via, string key, HttpContext http,
            PlatformDbContext db, IMediator mediator, CancellationToken ct)
        {
            var actor = http.User.Actor();
            var correlationId = CorrelationId.Get(http);
            var comment = rawComment?.Trim();
            void Audit(AuditOutcome outcome, string? reason = null) => db.AuditRecords.Add(new AuditRecord
            {
                TenantId = tenantId, Actor = actor, Operation = "alert.acknowledge", TargetType = "alert", TargetId = alertId.ToString(),
                Outcome = outcome, CorrelationId = correlationId, Metadata = AckMetadata(reason, via),
            });

            if (!http.User.IsInRole(Roles.Operator) && !http.User.IsInRole(Roles.Admin))
            {
                Audit(AuditOutcome.Denied, "role");
                await db.SaveChangesAsync(ct);
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Forbidden",
                    detail: "Acknowledging alerts needs the operator or admin role.");
            }
            if (comment is { Length: > 1000 })
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid comment", detail: "comment is at most 1000 characters.");
            }

            var operation = $"POST alerts/{alertId}/acknowledgement";
            var requestHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { alertId, comment }))));
            if (key.Length > 0)
            {
                if (!IdempotencyKey().IsMatch(key))
                {
                    return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid Idempotency-Key",
                        detail: "Idempotency-Key is 1 to 128 of [A-Za-z0-9_-].");
                }
                var previous = await db.IdempotencyRecords.AsNoTracking()
                    .SingleOrDefaultAsync(r => r.TenantId == tenantId && r.Key == key && r.Operation == operation, ct);
                if (previous is not null)
                {
                    if (previous.RequestHash != requestHash)
                    {
                        return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "Idempotency-Key reused",
                            detail: "This Idempotency-Key was used with a different request.");
                    }
                    http.Response.Headers["Idempotency-Replayed"] = "true";
                    return Results.Text(previous.ResponseBody, "application/json", Encoding.UTF8, previous.StatusCode);
                }
            }

            var outcome = await mediator.Send(new AcknowledgeAlert(tenantId, alertId, comment, actor, correlationId, key, operation, requestHash, via), ct);
            return outcome.Status switch
            {
                StatusCodes.Status404NotFound => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Alert not found"),
                StatusCodes.Status409Conflict => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Alert resolved", detail: "A resolved alert cannot be acknowledged."),
                _ => Results.Text(outcome.Body!, "application/json", Encoding.UTF8, outcome.Status),
            };
        }

        /// <summary>An acknowledgement's audit metadata: why it failed, and <c>via</c> when it didn't come through its own endpoint.</summary>
        internal static Dictionary<string, string> AckMetadata(string? reason, string? via)
        {
            var metadata = reason is null ? new Dictionary<string, string>() : new() { ["reason"] = reason };
            if (via is not null)
            {
                metadata["via"] = via;
            }
            return metadata;
        }

        /// <summary>
        /// Each open alert's HeldUntil: when the silences holding its notifications now let it go, back-to-back ones chained (#163). The tenant's
        /// silences are read once per call and matched with the notification pipeline's own SilenceMatcher.
        /// </summary>
        private static async Task<List<AlertDto>> HeldAsync(PlatformDbContext db, Guid tenantId, IReadOnlyList<Alert> alerts, List<AlertDto> dtos, DateTimeOffset now,
            CancellationToken ct)
        {
            if (!alerts.Any(a => a.State != AlertState.Resolved))
            {
                return dtos;
            }
            var silences = await SilenceEndpoints.NotEnded(db, tenantId, now).ToListAsync(ct);
            if (silences.Count == 0)
            {
                return dtos;
            }
            return [.. dtos.Select((d, i) =>
            {
                if (alerts[i].State == AlertState.Resolved)
                {
                    return d;
                }
                var context = new AlertContext(d.Rule, alerts[i].SubjectKey, alerts[i].Severity);
                var until = SilenceMatcher.HeldUntil([.. silences.Where(s => SilenceMatcher.Matches(s, context))], now);
                return until is null ? d : d with { HeldUntil = until };
            })];
        }

        internal static async Task<List<AlertDto>> ToDtosAsync(PlatformDbContext db, Guid tenantId, IReadOnlyList<Alert> alerts, CancellationToken ct)
        {
            var ruleIds = alerts.Select(a => a.RuleId).Distinct().ToList();
            var rules = await db.Rules.AsNoTracking().Where(r => r.TenantId == tenantId && ruleIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Key, ct);
            var environments = await db.Environments.AsNoTracking().Where(e => e.TenantId == tenantId).ToDictionaryAsync(e => e.Id, e => e.Key, ct);
            return alerts.Select(a => new AlertDto(a.Id, rules.GetValueOrDefault(a.RuleId, ""), a.SubjectKey, a.SubjectType.ToString().ToLowerInvariant(),
                a.SubjectId, a.EnvironmentId is { } e ? environments.GetValueOrDefault(e) : null, a.Severity.ToString(), a.State.ToString(),
                a.BreachStartedAt, a.FiredAt, a.ResolvedAt, a.LastEvaluatedAt, a.LastValue, a.NoData, a.AcknowledgedAt, a.AcknowledgedBy)).ToList();
        }

        [GeneratedRegex("^[A-Za-z0-9_-]{1,128}$")]
        private static partial Regex IdempotencyKey();
    }

    /// <summary>Acknowledge an alert, already checked by the endpoint (role, comment, a key not used before).</summary>
    internal sealed record AcknowledgeAlert(Guid PlatformTenantId, Guid AlertId, string? Comment, string Actor, string? CorrelationId,
        string IdempotencyKey, string Operation, string RequestHash, string? Via = null) : MessageBase, IRequest<AcknowledgeOutcome>;

    /// <summary>The status to answer with, and the alert as JSON when it's 200.</summary>
    internal sealed record AcknowledgeOutcome(int Status, string? Body);

    /// <summary>
    /// Marks the alert acknowledged, with its audit record, and stores the response for the <c>Idempotency-Key</c>. Only changes entities: the
    /// TransactionBehavior saves them. Its UPDATE takes the alert's row lock in that transaction, which is the lock the escalation worker takes
    /// (<c>FOR UPDATE</c>) before deciding a step: so an escalation either sees this acknowledgement or sent its step before it. Two acknowledgements
    /// at the same moment can both be recorded, and the later one's name is kept.
    /// </summary>
    internal sealed class AcknowledgeAlertHandler(PlatformDbContext db, TimeProvider clock) : IRequestHandler<AcknowledgeAlert, AcknowledgeOutcome>
    {
        public async ValueTask<AcknowledgeOutcome> Handle(AcknowledgeAlert request, CancellationToken cancellationToken)
        {
            void Audit(AuditOutcome outcome, string? reason = null) => db.AuditRecords.Add(new AuditRecord
            {
                TenantId = request.PlatformTenantId, Actor = request.Actor, Operation = "alert.acknowledge", TargetType = "alert", TargetId = request.AlertId.ToString(),
                Outcome = outcome, CorrelationId = request.CorrelationId, Metadata = AlertEndpoints.AckMetadata(reason, request.Via),
            });

            var alert = await db.Alerts.SingleOrDefaultAsync(a => a.TenantId == request.PlatformTenantId && a.Id == request.AlertId, cancellationToken);
            if (alert is null)
            {
                return new AcknowledgeOutcome(StatusCodes.Status404NotFound, null);
            }
            if (alert.State == AlertState.Resolved)
            {
                Audit(AuditOutcome.Failed, "resolved");
                return new AcknowledgeOutcome(StatusCodes.Status409Conflict, null);
            }
            if (alert.AcknowledgedAt is null)
            {
                alert.AcknowledgedAt = clock.GetUtcNow();
                alert.AcknowledgedBy = request.Actor;
                alert.AcknowledgeComment = request.Comment;
                // The notification pipeline's correlation is acknowledged in this transaction too.
                alert.DomainEvents.Add(new AlertAcknowledged(request.PlatformTenantId, alert.Id, request.Actor));
                Audit(AuditOutcome.Succeeded);
            }
            var body = JsonSerializer.Serialize((await AlertEndpoints.ToDtosAsync(db, request.PlatformTenantId, [alert], cancellationToken))[0], JsonSerializerOptions.Web);
            if (request.IdempotencyKey.Length > 0)
            {
                db.IdempotencyRecords.Add(new IdempotencyRecord
                {
                    TenantId = request.PlatformTenantId, Key = request.IdempotencyKey, Operation = request.Operation, RequestHash = request.RequestHash,
                    StatusCode = StatusCodes.Status200OK, ResponseBody = body, CreatedAt = clock.GetUtcNow(),
                });
            }
            return new AcknowledgeOutcome(StatusCodes.Status200OK, body);
        }
    }
}
