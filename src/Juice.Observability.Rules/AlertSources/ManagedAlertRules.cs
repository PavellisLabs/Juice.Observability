using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Rules
{
    /// <summary>
    /// What the scope's core-side writes share (core 2.0 M4): the transaction <see cref="ManagedAlertRules"/> began for its flush, so that
    /// <c>IModuleSystemWrites.SaveAsync</c> commits it with the module's own writes. Scoped; absent in a bare container, which then has no
    /// managed rules either.
    /// </summary>
    internal sealed class SystemWriteScope
    {
        /// <summary>The transaction begun on the scope's <see cref="PlatformDbContext"/> by a managed-rules call, or null.</summary>
        public IDbContextTransaction? Own { get; set; }

        /// <summary>Set by the host: puts the scope's module contexts in a transaction just begun (null when there are none).</summary>
        public Func<System.Data.Common.DbTransaction, CancellationToken, Task>? Enlist { get; set; }

        /// <summary>Set by the host: takes the module contexts out of a transaction that ended.</summary>
        public Func<CancellationToken, Task>? Release { get; set; }
    }

    /// <summary>
    /// The platform tenant's row id, read once and kept (it never changes: a re-key renames the row). Singleton. The tenant is the host's:
    /// <c>Platform:TenantKey</c>.
    /// </summary>
    internal sealed class PlatformTenantCache(IOptions<PlatformOptions> platform)
    {
        // A boxed Guid in a volatile reference: a Guid is 16 bytes, and a plain field could be read half written. Every writer stores the same value.
        private volatile object? _id;

        public string Key => platform.Value.TenantKey;

        public async ValueTask<Guid> GetAsync(PlatformDbContext db, CancellationToken ct)
        {
            if (_id is Guid known)
            {
                return known;
            }
            var key = Key;
            var id = await db.Tenants.AsNoTracking().Where(t => t.Key == key).Select(t => t.Id).SingleAsync(ct);
            _id = id;
            return id;
        }

        /// <summary>For the one property that can't await: a synchronous read (not a wait on an async one), made until it is known, then kept.</summary>
        public Guid Get(PlatformDbContext db)
        {
            if (_id is Guid known)
            {
                return known;
            }
            var key = Key;
            var id = db.Tenants.AsNoTracking().Where(t => t.Key == key).Select(t => t.Id).Single();
            _id = id;
            return id;
        }
    }

    /// <summary>
    /// <see cref="IManagedAlertRules"/> for the template one module claimed (W-28): the platform-managed rules its alerts belong to. The tenant is the
    /// platform tenant, always the core's; a key held by a rule of another owner is never taken over. See <see cref="ManagedRuleSpec"/> for the definition the core builds.
    /// </summary>
    internal sealed partial class ManagedAlertRules(string module, string template, PlatformDbContext db, PlatformTenantCache tenant, SystemWriteScope scope, TimeProvider clock)
        : IManagedAlertRules
    {
        /// <summary>The most rules and dedup keys one call takes: a module has a handful of rules, and its keys are asked for a page at a time.</summary>
        internal const int MaxRules = 50, MaxDedupKeys = 500, MaxResolved = 50;

        public string Template { get; } = template;

        [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,62}$", RegexOptions.CultureInvariant)]
        private static partial Regex KeyPattern();

        private static readonly string[] ParameterNames = ["schedule", "forDuration", "recoveryDuration", "cooldown"];

        private bool Known(out RuleTemplate known) => Enum.TryParse<RuleTemplate>(Template, out known) && Enum.IsDefined(known) && known.ToString() == Template;

        /// <summary>
        /// Exactly what the rollback steps of docs/deployment.md leave a burn rule as: platform-managed, disabled, template <c>ErrorRate</c>, one of the burn
        /// keys. Nothing else of another template is restored.
        /// </summary>
        private static bool SetAside(Rule rule, RuleTemplate known)
            => known == RuleTemplate.SloBurn && rule.ManagedBy == ManagedBy.Platform && !rule.Enabled && rule.Template == RuleTemplate.ErrorRate && SloBurnRules.Keys.Contains(rule.Key);

        private IQueryable<Rule> Rules(Guid tenantId, RuleTemplate known)
            => db.Rules.Where(r => r.TenantId == tenantId && r.ManagedBy == ManagedBy.Platform && r.Template == known);

        /// <summary>What the core stores for the spec: the template's shape, with the spec's own numbers and the platform-managed defaults.</summary>
        internal static RuleDefinition Build(RuleTemplate known, ManagedRuleSpec spec)
        {
            var definition = new RuleDefinition
            {
                Key = spec.Key, Name = spec.Name, Template = known,
                Severity = spec.Severity switch
                {
                    "warning" => AlertSeverity.Warning,
                    "critical" => AlertSeverity.Critical,
                    _ => throw new ArgumentException($"Rule '{spec.Key}': severity is 'warning' or 'critical'.", nameof(spec)),
                },
                Threshold = spec.Threshold, RecoveryThreshold = spec.RecoveryThreshold, Window = spec.Window, MinimumSamples = spec.MinimumSamples,
                // What nothing schedules but a module's source: evaluated about every half minute, no for or recovery duration of its own.
                Schedule = TimeSpan.FromSeconds(30), ForDuration = TimeSpan.Zero, RecoveryDuration = TimeSpan.Zero, Cooldown = TimeSpan.FromMinutes(10),
            };
            if (spec.Parameters is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } parameters)
            {
                if (parameters.ValueKind != JsonValueKind.Object)
                {
                    throw new ArgumentException($"Rule '{spec.Key}': Parameters is an object.", nameof(spec));
                }
                foreach (var property in parameters.EnumerateObject())
                {
                    var name = ParameterNames.FirstOrDefault(n => string.Equals(n, property.Name, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ArgumentException($"Rule '{spec.Key}': Parameters has no '{property.Name}' (use {string.Join(", ", ParameterNames)}).", nameof(spec));
                    if (property.Value.ValueKind != JsonValueKind.String || !TimeSpan.TryParse(property.Value.GetString(), CultureInfo.InvariantCulture, out var value)
                        || value < TimeSpan.Zero || value > TimeSpan.FromDays(1))
                    {
                        throw new ArgumentException($"Rule '{spec.Key}': Parameters.{name} is a duration of 0 to 24 h such as \"00:10:00\".", nameof(spec));
                    }
                    switch (name)
                    {
                        case "schedule": definition.Schedule = value; break;
                        case "forDuration": definition.ForDuration = value; break;
                        case "recoveryDuration": definition.RecoveryDuration = value; break;
                        default: definition.Cooldown = value; break;
                    }
                }
            }
            return definition;
        }

        private void Check(IReadOnlyList<ManagedRuleSpec> rules)
        {
            if (rules.Count > MaxRules)
            {
                throw new ArgumentException($"At most {MaxRules} rules in one call.", nameof(rules));
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var spec in rules)
            {
                if (spec is null || spec.Key is null || !KeyPattern().IsMatch(spec.Key) || !seen.Add(spec.Key))
                {
                    throw new ArgumentException($"A rule key is 2 to 63 of [a-z0-9-] and appears once: '{spec?.Key}'.", nameof(rules));
                }
                if (string.IsNullOrEmpty(spec.Name) || spec.Name.Length > 200 || spec.Window <= TimeSpan.Zero || spec.Window > TimeSpan.FromDays(7)
                    || spec.MinimumSamples is < 1 or > 1_000_000 || double.IsNaN(spec.Threshold) || double.IsNaN(spec.RecoveryThreshold)
                    || double.IsInfinity(spec.Threshold) || double.IsInfinity(spec.RecoveryThreshold))
                {
                    throw new ArgumentException($"Rule '{spec.Key}': a name (at most 200 characters), a window up to 7 days, 1 to 1,000,000 minimum samples and finite thresholds.", nameof(rules));
                }
            }
        }

        public async Task<ManagedRulesResult> EnsureAsync(IReadOnlyList<ManagedRuleSpec> rules, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(rules);
            if (!Known(out var known))
            {
                throw new InvalidOperationException($"No rule can name the template '{Template}' yet: managed rules are for the core's own template names.");
            }
            Check(rules);
            var definitions = rules.Select(spec => (Spec: spec, Definition: Build(known, spec))).ToList();
            var tenantId = await tenant.GetAsync(db, ct);
            // The lock needs a transaction, and what the call writes is the module's to commit with its own (IModuleSystemWrites.SaveAsync): the open one,
            // or one begun here and held on the scope. A call that fails gives up the one it begun.
            var begun = false;
            if (db.Database.CurrentTransaction is null)
            {
                scope.Own = await db.Database.BeginTransactionAsync(ct);
                begun = true;
            }
            try
            {
                if (begun && scope.Enlist is { } enlist)
                {
                    await enlist(scope.Own!.GetDbTransaction(), ct);
                }
                await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({WorkerLease.KeyOf($"managed-rules:{Template}")})", ct);
                var now = clock.GetUtcNow();
                var keys = definitions.Select(d => d.Spec.Key).ToList();
                // Every rule of the key, whoever owns it: a key is the tenant's, and a rule of another owner holds it.
                var existing = await db.Rules.Where(r => r.TenantId == tenantId && keys.Contains(r.Key)).ToDictionaryAsync(r => r.Key, ct);
                int created = 0, updated = 0;
                var conflicts = new List<string>();
                var conflictKeys = new List<string>();
                foreach (var (spec, definition) in definitions)
                {
                    var hash = definition.Hash();
                    string operation;
                    if (!existing.TryGetValue(spec.Key, out var rule))
                    {
                        rule = new Rule
                        {
                            TenantId = tenantId, Key = spec.Key, Name = definition.Name, Template = known, Severity = definition.Severity,
                            Definition = definition.ToJson(), DefinitionHash = hash, Enabled = true, LoadedAt = now, ManagedBy = ManagedBy.Platform,
                        };
                        db.Rules.Add(rule);
                        operation = "rule.create";
                        created++;
                    }
                    else if (rule.ManagedBy != ManagedBy.Platform || (rule.Template != known && !SetAside(rule, known)))
                    {
                        // A user's rule, or a platform rule of another template (another module's, or the core's own): never taken over or changed.
                        // The one exception is a burn rule set aside by the documented rollback (docs/deployment.md), restored below.
                        conflicts.Add($"rule '{spec.Key}' ({rule.ManagedBy}, {rule.Template}) holds a key the platform keeps for {Template} alerts, so '{spec.Key}' alerts are not raised");
                        conflictKeys.Add(spec.Key);
                        continue;
                    }
                    else if (rule.DefinitionHash != hash || !rule.Enabled || rule.Template != known)
                    {
                        // Changed here, or set aside for a rollback to a build without these alerts: put back as the platform's.
                        rule.Template = known;
                        rule.Enabled = true;
                        rule.Name = definition.Name;
                        rule.Severity = definition.Severity;
                        rule.Definition = definition.ToJson();
                        rule.DefinitionHash = hash;
                        rule.LoadedAt = now;
                        operation = "rule.update";
                        updated++;
                    }
                    else
                    {
                        continue;
                    }
                    db.AuditRecords.Add(new AuditRecord
                    {
                        TenantId = tenantId, Actor = "platform", Operation = operation, TargetType = "rule", TargetId = rule.Key, Outcome = AuditOutcome.Succeeded,
                        Metadata = new() { ["hash"] = hash, ["template"] = Template, ["module"] = module }, OccurredAt = now,
                    });
                    db.ChangeEvents.Add(new ChangeEvent
                    {
                        TenantId = tenantId, Kind = ChangeKind.Configuration, Source = ChangeEvent.PlatformSource, Actor = "platform",
                        Summary = $"Rule {rule.Key}: {operation.Replace("rule.", "", StringComparison.Ordinal)}", Attributes = new() { [ChangeEvent.RuleAttribute] = rule.Key },
                        OccurredAt = now, RecordedAt = now,
                    });
                }
                // Flushed in the transaction, not committed: a second call in the scope sees these rows, and nothing else does until the module saves.
                await db.SaveChangesAsync(ct);
                return new ManagedRulesResult(created, updated, conflicts) { ConflictKeys = conflictKeys };
            }
            catch
            {
                if (begun && scope.Own is { } own)
                {
                    scope.Own = null;
                    await own.DisposeAsync();
                    if (scope.Release is { } release)
                    {
                        await release(CancellationToken.None);
                    }
                }
                throw;
            }
        }

        public async Task<IReadOnlyList<SourceAlert>> AlertsAsync(IReadOnlyCollection<string> dedupKeys, int resolvedLimit, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(dedupKeys);
            if (dedupKeys.Count > MaxDedupKeys)
            {
                throw new ArgumentException($"At most {MaxDedupKeys} dedup keys in one call.", nameof(dedupKeys));
            }
            if (!Known(out var known) || dedupKeys.Count == 0)
            {
                return [];
            }
            var tenantId = await tenant.GetAsync(db, ct);
            var keys = dedupKeys.Distinct(StringComparer.Ordinal).ToList();
            // Only alerts of this template's platform-managed rules, in the platform tenant: another rule's alert is not the module's to read.
            var ruleIds = Rules(tenantId, known).AsNoTracking().Select(r => new { r.Id, r.Key });
            var alerts = from a in db.Alerts.AsNoTracking().Where(a => a.TenantId == tenantId && keys.Contains(a.DedupKey))
                         join r in ruleIds on a.RuleId equals r.Id
                         select new { a.Id, RuleKey = r.Key, a.DedupKey, a.SubjectKey, a.State, a.FiredAt, a.LastValue, a.ResolvedAt, a.Severity, a.NoData };
            var open = await alerts.Where(a => a.State != AlertState.Resolved).OrderByDescending(a => a.Id).ToListAsync(ct);
            var resolved = await alerts.Where(a => a.State == AlertState.Resolved).OrderByDescending(a => a.Id).Take(Math.Clamp(resolvedLimit, 0, MaxResolved)).ToListAsync(ct);
            return [.. open.Concat(resolved).Select(a => new SourceAlert(a.Id, a.RuleKey, a.DedupKey, a.SubjectKey, a.State.ToString(), a.FiredAt, a.LastValue, a.ResolvedAt, a.Severity.ToString()) { NoData = a.NoData })];
        }
    }
}
