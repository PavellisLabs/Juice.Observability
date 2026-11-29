using System.Globalization;
using System.Text.Json;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Rules;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Tests.CoreServices
{
    /// <summary>
    /// The three platform-managed <c>SloBurn</c> rules as the 1.x core wrote them, kept here as test data now the SLO code has moved out: the rows an upgraded
    /// database holds, and the specs a module asks the core's managed-rules seam to ensure. The numbers are the 1.x ones, so a hash that differs is a bug.
    /// </summary>
    internal static class BurnRules
    {
        internal sealed record Burn(string RuleKey, string Name, AlertSeverity Severity, double Rate, TimeSpan Window, TimeSpan Short);

        public static readonly IReadOnlyList<Burn> All =
        [
            new(SloBurnRules.FastBurn, "SLO fast burn: 14.4× over 1 h and 5 min", AlertSeverity.Critical, 14.4, TimeSpan.FromHours(1), TimeSpan.FromMinutes(5)),
            new(SloBurnRules.SlowBurn, "SLO slow burn: 6× over 6 h and 30 min", AlertSeverity.Warning, 6, TimeSpan.FromHours(6), TimeSpan.FromMinutes(30)),
            new(SloBurnRules.SlowBurn3d, "SLO slow burn: 1× over 3 days and 6 h", AlertSeverity.Warning, 1, TimeSpan.FromDays(3), TimeSpan.FromHours(6)),
        ];

        /// <summary>A burn's dedup key: one open alert per rule and objective.</summary>
        public static string DedupKey(string ruleKey, string objective) => $"{ruleKey}|slo:{objective}";

        /// <summary>After a burn alert resolves a new one waits its short window, and at least 10 minutes.</summary>
        public static TimeSpan Cooldown(Burn burn) => burn.Short > TimeSpan.FromMinutes(10) ? burn.Short : TimeSpan.FromMinutes(10);

        public static RuleDefinition Definition(Burn burn) => new()
        {
            Key = burn.RuleKey, Name = burn.Name, Template = RuleTemplate.SloBurn, Severity = burn.Severity, Threshold = burn.Rate, RecoveryThreshold = burn.Rate,
            Window = burn.Window, Schedule = TimeSpan.FromSeconds(30), ForDuration = TimeSpan.Zero, RecoveryDuration = TimeSpan.Zero, Cooldown = Cooldown(burn), MinimumSamples = 1,
        };

        /// <summary>The specs a module passes to <c>IManagedAlertRules.EnsureAsync</c>: the same definitions, so the same hashes.</summary>
        public static IReadOnlyList<ManagedRuleSpec> Specs() => [.. All.Select(b => new ManagedRuleSpec(b.RuleKey, b.Name, b.Severity == AlertSeverity.Critical ? "critical" : "warning",
            b.Window, b.Rate, b.Rate, 1, JsonDocument.Parse($"{{\"cooldown\":\"{Cooldown(b).ToString("c", CultureInfo.InvariantCulture)}\"}}").RootElement))];

        /// <summary>Adds the three rules as 1.4 wrote them (with their audit and change records) when absent. The caller saves.</summary>
        public static async Task EnsureRulesAsync(PlatformDbContext db, Guid tenantId, DateTimeOffset now, CancellationToken ct)
        {
            foreach (var burn in All)
            {
                if (await db.Rules.AnyAsync(r => r.TenantId == tenantId && r.Key == burn.RuleKey, ct))
                {
                    continue;
                }
                var definition = Definition(burn);
                var hash = definition.Hash();
                db.Rules.Add(new Rule
                {
                    TenantId = tenantId, Key = burn.RuleKey, Name = burn.Name, Template = RuleTemplate.SloBurn, Severity = burn.Severity,
                    Definition = definition.ToJson(), DefinitionHash = hash, Enabled = true, LoadedAt = now, ManagedBy = ManagedBy.Platform,
                });
                db.AuditRecords.Add(new AuditRecord
                {
                    TenantId = tenantId, Actor = "platform", Operation = "rule.create", TargetType = "rule", TargetId = burn.RuleKey, Outcome = AuditOutcome.Succeeded,
                    Metadata = new() { ["hash"] = hash, ["template"] = nameof(RuleTemplate.SloBurn) },
                });
                db.ChangeEvents.Add(new ChangeEvent
                {
                    TenantId = tenantId, Kind = ChangeKind.Configuration, Source = ChangeEvent.PlatformSource, Actor = "platform",
                    Summary = $"Rule {burn.RuleKey}: create", Attributes = new() { [ChangeEvent.RuleAttribute] = burn.RuleKey }, OccurredAt = now, RecordedAt = now,
                });
            }
        }
    }
}
