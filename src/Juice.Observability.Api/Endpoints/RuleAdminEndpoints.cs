using System.Text.Json;
using System.Text.Json.Serialization;
using Juice.MediatR;
using Juice.Observability.Data;
using Juice.Observability.Rules;
using Juice.Observability.Signals;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Endpoints
{
    /// <summary>
    /// Creating and changing rules (admin). Rules stay typed templates: the body is a <see cref="RuleDefinition"/>, validated as the deployment file's are, and no query
    /// can be supplied. A rule is disabled, never deleted, since alerts keep their rule. <c>If-Match</c> with the <c>etag</c> refuses a change made over someone else's.
    /// </summary>
    public static class RuleAdminEndpoints
    {
        public const int MaxRules = 200;
        private const string File = "the rules file";

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

        public static RouteGroupBuilder MapRuleAdminEndpoints(this RouteGroupBuilder tenant)
        {
            tenant.MapPost("/rules", CreateAsync);
            tenant.MapPut("/rules/{key}", UpdateAsync);
            tenant.MapRulePreviewEndpoints();
            tenant.MapBaselineEndpoints();
            return tenant;
        }

        /// <summary>A rule's 400: the same <c>detail</c> as ever, and <c>errors</c>, one message each, for the Console to place by field.</summary>
        internal static IResult Invalid(IEnumerable<string> errors)
        {
            var list = errors.ToArray();
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid request", detail: string.Join(" ", list),
                extensions: new Dictionary<string, object?> { ["errors"] = list });
        }

        internal static RuleDto ToDto(Rule r)
        {
            var definition = RuleDefinition.FromJson(r.Definition);
            return new(r.Key, r.Name, r.Template.ToString(), r.Severity.ToString(), r.Enabled, definition, r.LoadedAt, r.ManagedBy, r.DefinitionHash,
                Condition: AlertExplainer.Explain(definition, null, null, definition.IsHostRule ? "a host" : "a service"));
        }

        /// <summary>The definition from the body; a missing template or threshold is an error, since their defaults would fire on everything.</summary>
        /// <summary>
        /// The definition from the body, and for a MetricThreshold rule its metric's kind from the route tenant's catalog (the last 24 h). A kind that
        /// conflicts with the catalog is refused; a metric not yet reported needs its kind and is accepted (<c>Unseen</c> says so, for the response's Quiet).
        /// When the catalog can't be read, a rule that gives its kind is accepted as it is, and one that doesn't is a 503.
        /// </summary>
        /// <param name="body">The create or update body.</param>
        /// <param name="key">The route's key (an update), or null.</param>
        /// <param name="http">The request, for the route tenant's key.</param>
        /// <param name="clock">The time the catalog's 24 h ends at.</param>
        /// <param name="ct">The request's cancellation.</param>
        /// <param name="preview">
        /// For the preview of a draft: an empty key or name is filled with <c>preview</c> before validation, and Enabled is taken as true (a preview is of
        /// the rule at work). The metric's catalog entry is returned too, for its unit.
        /// </param>
        /// <param name="stored">
        /// An update's stored threshold source. A body without a <c>thresholdSource</c> property keeps it (an older Console never sends one); an explicit
        /// <c>null</c> switches the rule to fixed. No other field merges.
        /// </param>
        internal static async Task<(RuleDefinition? Definition, IResult? Problem, string? Unseen, MetricCatalogEntry? Entry)> ReadAsync(JsonElement body, string? key,
            HttpContext http, TimeProvider clock, CancellationToken ct, bool preview = false, RuleThresholdSource? stored = null)
        {
            try
            {
                if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("template", out _))
                {
                    return (null, Invalid(["template and threshold are required."]), null, null);
                }
                var definition = body.Deserialize<RuleDefinition>(Json)!;
                // Absent, not null: binding reads both as null. The names match as the binder's do (case-insensitively).
                if (stored is not null && !body.EnumerateObject().Any(p => p.Name.Equals(nameof(RuleDefinition.ThresholdSource), StringComparison.OrdinalIgnoreCase)))
                {
                    definition.ThresholdSource = stored;
                }
                // A rule whose provider supplies the numbers may leave its threshold out.
                if (!body.TryGetProperty("threshold", out _) && !definition.ProvidesThresholds)
                {
                    return (null, Invalid(["template and threshold are required."]), null, null);
                }
                if (key is not null)
                {
                    if (definition.Key.Length > 0 && definition.Key != key)
                    {
                        return (null, Invalid(["A rule's key can't change."]), null, null);
                    }
                    definition.Key = key;
                }
                if (preview)
                {
                    if (string.IsNullOrEmpty(definition.Key)) definition.Key = "preview";
                    if (string.IsNullOrEmpty(definition.Name)) definition.Name = "preview";
                    definition.Enabled = true;
                }
                string? unseen = null;
                MetricCatalogEntry? catalog = null;
                if (definition is { Template: RuleTemplate.MetricThreshold, Metric: { } metric } && !string.IsNullOrEmpty(metric.Name)
                    && System.Text.RegularExpressions.Regex.IsMatch(metric.Name, MetricSpec.NamePattern) && !metric.Name.EndsWith('\n'))
                {
                    var tenantKey = (string)http.Items[TelemetryEndpoints.TenantKeyItem]!;
                    try
                    {
                        var entry = await MetricCatalog.FindAsync(http.RequestServices.GetRequiredService<Discovery.ClickHouseTelemetrySource>(), tenantKey,
                            metric.Name, clock.GetUtcNow(), ct);
                        if (entry is null)
                        {
                            if (metric.Kind is not null) unseen = $"metric {metric.Name} has not been reported in the last 24 h";
                            // The kind is filled from the last 24 h, as create does, so both agree. Only the short-circuit looks further: a preview reads back to
                            // the first point's window (24 h and the rule's window, validated to 6 h at most, so clamped here).
                            if (preview && unseen is not null && await MetricCatalog.FindAsync(http.RequestServices.GetRequiredService<Discovery.ClickHouseTelemetrySource>(),
                                tenantKey, metric.Name, clock.GetUtcNow(), ct,
                                MetricCatalog.Lookback + TimeSpan.FromTicks(Math.Clamp(definition.Window.Ticks, 0, TimeSpan.FromHours(6).Ticks))) is { } older)
                            {
                                unseen = null;
                                catalog = older;
                            }
                        }
                        else if (metric.Kind is { } given && given != entry.Kind)
                        {
                            return (null, Invalid([$"rule '{definition.Key}': Metric.Kind {given} conflicts with the catalog: {metric.Name} is a {entry.Kind}."]), null, null);
                        }
                        else
                        {
                            metric.Kind = entry.Kind;
                            catalog = entry;
                            if (entry.Kind == MetricKind.UpDownCounter && (await MetricCatalog.DeltaOnlyAsync(http.RequestServices.GetRequiredService<Discovery.ClickHouseTelemetrySource>(),
                                tenantKey, [metric.Name], clock.GetUtcNow(), ct)).Contains(metric.Name))
                            {
                                unseen = MetricCatalog.DeltaOnlyReason(metric.Name);
                            }
                        }
                    }
                    catch (Exception e) when (e is Discovery.TelemetryBusyException or Discovery.TelemetryUnavailableException && metric.Kind is not null)
                    {
                        // Accepted as given: the kind is checked against the aggregation, and the rule observes nothing if it is wrong.
                    }
                }
                var errors = definition.Validate(http.RequestServices.GetRequiredService<SignalPacks>(), http.RequestServices.GetService<Extensibility.IRuleTemplateRegistry>()).ToList();
                return errors.Count > 0 ? (null, Invalid(errors), null, null) : (definition, null, unseen, catalog);
            }
            catch (JsonException e)
            {
                return (null, Invalid([$"Unreadable definition at {e.Path}."]), null, null);
            }
        }

        private static async Task<IResult> CreateAsync(Guid tenantId, JsonElement body, HttpContext http, PlatformDbContext db, TimeProvider clock,
            IOptions<BaselineOptions> baselines, CancellationToken ct)
        {
            var mutation = new Mutation(http, db, tenantId, "rule.create", "rule");
            if (await mutation.RequireAsync(null, ct, Roles.Admin) is { } denied) return denied;
            var (definition, problem, unseen, _) = await ReadAsync(body, null, http, clock, ct);
            if (problem is not null) return problem;
            if (await QuietAsync(db, tenantId, definition!, ct) is { } quiet) return quiet;
            if (RuleDefinition.IsReservedKey(definition!.Key)) return Invalid([RuleDefinition.ReservedKeyError(definition.Key)]);
            // The baseline cap's lock until the insert commits, so two creates can't both count the same rules and pass it together.
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            if (await BaselineCap.RefusalAsync(db, tenantId, definition, baselines.Value.MaxRules, ct) is { } refusal) return TooManyBaselineRules(refusal);
            if (await db.Rules.AnyAsync(r => r.TenantId == tenantId && r.Key == definition!.Key, ct))
            {
                return Mutation.Problem(StatusCodes.Status409Conflict, "Rule exists", $"A rule with the key '{definition!.Key}' exists.");
            }
            // The platform's burn rules run no query, so they don't count against the cap.
            if (await db.Rules.CountAsync(r => r.TenantId == tenantId && r.ManagedBy != ManagedBy.Platform, ct) >= MaxRules)
            {
                return Mutation.Problem(StatusCodes.Status409Conflict, "Too many rules", $"This deployment has at most {MaxRules} rules: each one runs queries on its schedule.");
            }
            var now = clock.GetUtcNow();
            var rule = new Rule
            {
                TenantId = tenantId, Key = definition!.Key, Name = definition.Name, Template = definition.Template, Severity = definition.Severity,
                Definition = definition.ToJson(), DefinitionHash = definition.Hash(), Enabled = definition.Enabled, LoadedAt = now, ManagedBy = ManagedBy.Api,
            };
            db.Rules.Add(rule);
            mutation.Audit(AuditOutcome.Succeeded, rule.Key, Metadata(rule));
            mutation.RecordChange($"Rule {rule.Key}: create", now, new() { [ChangeEvent.RuleAttribute] = rule.Key });
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return Results.Created($"{http.Request.Path}/{rule.Key}", ToDto(rule) with { Quiet = unseen });
        }

        private static async Task<IResult> UpdateAsync(Guid tenantId, string key, JsonElement body, HttpContext http, PlatformDbContext db, IMediator mediator,
            TimeProvider clock, CancellationToken ct)
        {
            var mutation = new Mutation(http, db, tenantId, "rule.update", "rule");
            if (await mutation.RequireAsync(key, ct, Roles.Admin) is { } denied) return denied;
            var rule = await db.Rules.SingleOrDefaultAsync(r => r.TenantId == tenantId && r.Key == key, ct);
            if (rule is null)
            {
                return Mutation.Problem(StatusCodes.Status404NotFound, "Rule not found", $"No rule '{key}'.");
            }
            if (rule.ManagedBy == ManagedBy.Configuration) return await mutation.ManagedByConfigurationAsync(key, File, ct);
            if (rule.ManagedBy == ManagedBy.Platform)
            {
                return await mutation.ManagedByPlatformAsync(key, PlatformManagedDetail(http, key, rule.Template), ct);
            }
            if (http.Request.Headers.IfMatch.ToString() is { Length: > 0 } match && match.Trim('"') != rule.DefinitionHash)
            {
                return Mutation.Problem(StatusCodes.Status412PreconditionFailed, "Rule changed", "Someone changed this rule since you read it. Read it again.");
            }
            var (definition, problem, unseen, _) = await ReadAsync(body, key, http, clock, ct, stored: RuleDefinition.FromJson(rule.Definition).ThresholdSource);
            if (problem is not null) return problem;
            if (await QuietAsync(db, tenantId, definition!, ct) is { } quiet) return quiet;

            if (definition!.Hash() == rule.DefinitionHash)
            {
                return Results.Ok(ToDto(rule) with { Quiet = unseen });
            }
            using var context = PlatformMessageContext.Begin("api", CorrelationId.Get(http));
            var ifMatch = http.Request.Headers.IfMatch.ToString() is { Length: > 0 } given ? given.Trim('"') : null;
            var changed = await mediator.Send(new ChangeRule(tenantId, rule.Id, definition, ifMatch, mutation.Actor, CorrelationId.Get(http)), ct);
            return changed switch
            {
                { Refusal: { } refusal } => TooManyBaselineRules(refusal),
                { Rule: { } dto } => Results.Ok(dto with { Quiet = unseen }),
                { ManagedBy: ManagedBy.Configuration } => await mutation.ManagedByConfigurationAsync(key, File, ct),
                { ManagedBy: ManagedBy.Platform } => await mutation.ManagedByPlatformAsync(key, PlatformManagedDetail(http, key, rule.Template), ct),
                _ => Mutation.Problem(StatusCodes.Status412PreconditionFailed, "Rule changed", "Someone changed this rule since you read it. Read it again."),
            };
        }

        private static IResult TooManyBaselineRules(string refusal) => Mutation.Problem(StatusCodes.Status409Conflict, "Too many baseline rules", refusal);

        /// <summary>Why a platform-managed rule isn't changed here: raised for the module that claimed its template, or its template has no module (core 2.0 M4).</summary>
        private static string PlatformManagedDetail(HttpContext http, string key, RuleTemplate template)
            => http.RequestServices.GetServices<Extensibility.ModuleAlertSourceDeclaration>().FirstOrDefault(d => d.Template == template.ToString()) is { } source
                ? $"'{key}' is raised by the platform for module '{source.Module}' and changes with it. Route or silence its alerts instead."
                : $"'{key}' is raised by the platform for a module that is not installed (template {template}). Route or silence its alerts instead.";

        /// <summary>An enabled rule that could never observe its service is refused (<see cref="SignalCoverage"/>); a disabled one isn't watching anything.</summary>
        private static async Task<IResult?> QuietAsync(PlatformDbContext db, Guid tenantId, RuleDefinition definition, CancellationToken ct)
            => definition.Enabled && await SignalCoverage.QuietReasonAsync(db, tenantId, definition, ct) is { } reason
                ? Invalid([$"rule '{definition.Key}': {reason}"]) : null;

        internal static Dictionary<string, string> Metadata(Rule rule) => new() { ["hash"] = rule.DefinitionHash, ["template"] = rule.Template.ToString(), ["enabled"] = rule.Enabled ? "true" : "false" };
    }

    /// <summary>
    /// Change an API-owned rule, already checked by the endpoint (role, a valid and different definition). Owner and <c>If-Match</c> (null: none sent)
    /// are checked again under the rule's row lock, since the endpoint read the rule before it.
    /// </summary>
    internal sealed record ChangeRule(Guid PlatformTenantId, Guid RuleId, RuleDefinition Definition, string? IfMatch, string Actor, string? CorrelationId)
        : MessageBase, IRequest<ChangedRule>;

    /// <summary>
    /// The changed rule. Or no rule: <c>Refusal</c> set, as it would make more enabled baseline rules than the cap; otherwise refused for its owner if
    /// that's no longer the API, or else as changed since <c>If-Match</c>.
    /// </summary>
    internal sealed record ChangedRule(RuleDto? Rule, string ManagedBy, string? Refusal = null);

    /// <summary>
    /// Changes the rule, resolves the open alerts it no longer watches, and writes the audit record and change event. Only changes entities: the
    /// TransactionBehavior saves them, and the notifications the resolved alerts raise, in one transaction.
    /// </summary>
    internal sealed class ChangeRuleHandler(PlatformDbContext db, TimeProvider clock, IOptions<BaselineOptions> baselines) : IRequestHandler<ChangeRule, ChangedRule>
    {
        public async ValueTask<ChangedRule> Handle(ChangeRule request, CancellationToken cancellationToken)
        {
            var definition = request.Definition;
            // The TransactionBehavior begins its transaction only after the handler, and then saves and commits in this one: the cap's lock and the row
            // lock last until the commit. The cap lock first, as every baseline save takes it before any rule row; the cap is counted only after the
            // owner and If-Match checks, so a stale change gets 412, not 409.
            if (db.Database.CurrentTransaction is null) await db.Database.BeginTransactionAsync(cancellationToken);
            if (definition.Enabled && BaselineSettings.Names(definition)) await BaselineCap.LockAsync(db, request.PlatformTenantId, cancellationToken);
            var id = (await db.Database.SqlQuery<Guid>($"SELECT id AS \"Value\" FROM rules WHERE tenant_id = {request.PlatformTenantId} AND id = {request.RuleId} FOR UPDATE")
                .ToListAsync(cancellationToken)).Single();
            var rule = (await db.Rules.FindAsync([id], cancellationToken))!;
            // The endpoint's tracked copy was read before the lock.
            await db.Entry(rule).ReloadAsync(cancellationToken);
            if (rule.ManagedBy != ManagedBy.Api || request.IfMatch is { } match && match != rule.DefinitionHash)
            {
                return new(null, rule.ManagedBy);
            }
            if (definition.Hash() == rule.DefinitionHash)
            {
                return new(RuleAdminEndpoints.ToDto(rule), rule.ManagedBy);
            }
            if (await BaselineCap.RefusalAsync(db, request.PlatformTenantId, definition, baselines.Value.MaxRules, cancellationToken) is { } refusal)
            {
                return new(null, ManagedBy.Api, refusal);
            }
            var now = clock.GetUtcNow();
            var closed = 0;
            if (!definition.Enabled)
            {
                closed = await EvaluateRuleHandler.CloseOpenAlertsAsync(db, rule, RuleProvisioner.ClosedRuleDisabled, now, cancellationToken);
            }
            else if (RuleProvisioner.ChangesWhatItWatches(RuleDefinition.FromJson(rule.Definition), definition))
            {
                closed = await EvaluateRuleHandler.CloseOpenAlertsAsync(db, rule, RuleProvisioner.ClosedRuleChanged, now, cancellationToken);
            }
            var wasEnabled = rule.Enabled;
            rule.Name = definition.Name;
            rule.Template = definition.Template;
            rule.Severity = definition.Severity;
            rule.Definition = definition.ToJson();
            rule.DefinitionHash = definition.Hash();
            rule.Enabled = definition.Enabled;
            rule.LoadedAt = now;
            var verb = wasEnabled == rule.Enabled ? "update" : rule.Enabled ? "enable" : "disable";
            var audit = RuleAdminEndpoints.Metadata(rule);
            if (closed > 0) audit["alertsClosed"] = closed.ToString(System.Globalization.CultureInfo.InvariantCulture);
            db.AuditRecords.Add(new AuditRecord
            {
                TenantId = request.PlatformTenantId, Actor = request.Actor, Operation = "rule.update", TargetType = "rule", TargetId = rule.Key,
                Outcome = AuditOutcome.Succeeded, CorrelationId = request.CorrelationId, Metadata = audit,
            });
            db.ChangeEvents.Add(new ChangeEvent
            {
                TenantId = request.PlatformTenantId, Kind = ChangeKind.Configuration, Source = ChangeEvent.PlatformSource, Actor = request.Actor,
                Summary = $"Rule {rule.Key}: {verb}", Attributes = new() { [ChangeEvent.RuleAttribute] = rule.Key }, OccurredAt = now, RecordedAt = now,
            });
            return new(RuleAdminEndpoints.ToDto(rule), rule.ManagedBy);
        }
    }
}
