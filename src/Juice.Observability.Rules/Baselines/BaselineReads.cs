using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Rules
{
    /// <summary>One 5-minute point of a band; null where the subject has no ready range at that hour.</summary>
    internal sealed record BaselinePoint(DateTimeOffset At, double? Centre, double? Lower, double? Upper);

    /// <summary>A baseline rule's normal range for one subject. <see cref="State"/> is Ready, Learning (less history than the minimum) or Insufficient.</summary>
    internal sealed record BaselineBand(string RuleKey, string Template, string SubjectKey, string State, string Seasonality, string TimeZone, double Deviations,
        double Floor, bool FiresAbove, int LearnedDays, int MinimumDays, IReadOnlyList<BaselinePoint> Points);

    /// <summary>What a baseline rule has learned: its subjects, those ready, the fewest learned days, and when it was last computed.</summary>
    internal sealed record BaselineSummary(int Subjects, int Ready, int LearnedDays, int MinimumDays, DateTimeOffset? ComputedAt);

    /// <summary>
    /// The reads of baseline rules for the API (W-53): internal until a module needs them. Every query is bounded by the tenant, and only learned rows that
    /// rest on the rule's current definition are read.
    /// </summary>
    internal sealed class BaselineReads(PlatformDbContext db, IOptions<PlatformOptions> platform, IOptions<BaselineOptions> options)
    {
        private static readonly TimeSpan Step = BaselineSettings.Window;

        /// <summary>
        /// One band per enabled baseline rule (or only <paramref name="ruleKey"/>) that has learned <paramref name="subjectKey"/>, with a point every 5 minutes
        /// from the first mark at or after <paramref name="from"/> to before <paramref name="to"/>, judged as of <paramref name="now"/>.
        /// </summary>
        public async Task<IReadOnlyList<BaselineBand>> BandsAsync(Guid tenantId, string subjectKey, string? ruleKey, DateTimeOffset from, DateTimeOffset to,
            DateTimeOffset now, CancellationToken ct)
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(platform.Value.TimeZone);
            var bands = new List<BaselineBand>();
            foreach (var (rule, definition, settings) in await RulesAsync(tenantId, ruleKey, ct))
            {
                var rows = await Learned(tenantId, rule.Id, definition, subjectKey).ToDictionaryAsync(r => r.Bucket, ct);
                if (rows.Count == 0) continue;
                var defaults = BaselineSettings.DefaultsOf(definition.Template)!;
                var learnedDays = rows.Values.Max(r => r.LearnedDays);
                var points = new List<BaselinePoint>();
                for (var at = new DateTimeOffset((from.UtcTicks + Step.Ticks - 1) / Step.Ticks * Step.Ticks, TimeSpan.Zero); at < to; at += Step)
                {
                    var bucket = (short)(settings.Weekly ? BaselineMath.HourOfWeek(at, zone) : -1);
                    points.Add(rows.TryGetValue(bucket, out var row) && Ready(row, settings, now)
                        ? Point(at, definition.FiresAbove, row.Centre, BaselineMath.Spread(row.Centre, row.Mad, defaults), settings)
                        : new BaselinePoint(at, null, null, null));
                }
                var state = learnedDays < settings.MinimumHistory ? "Learning" : points.Any(p => p.Centre is not null) ? "Ready" : "Insufficient";
                bands.Add(new BaselineBand(rule.Key, definition.Template.ToString(), subjectKey, state, settings.Weekly ? "weekly" : "none", platform.Value.TimeZone,
                    settings.Deviations, settings.Floor, definition.FiresAbove, learnedDays, settings.MinimumHistory, points));
            }
            return bands;
        }

        /// <summary>The rule's learning, or null when it isn't a baseline rule.</summary>
        public async Task<BaselineSummary?> SummaryAsync(Guid tenantId, Rule rule, DateTimeOffset now, CancellationToken ct)
        {
            var definition = RuleDefinition.FromJson(rule.Definition);
            if (!BaselineSettings.Names(definition) || BaselineSettings.Read(definition).Settings is not { } settings) return null;
            // Aggregated in the database: one row per subject, never every bucket (a weekly rule holds 168 per subject). Ready as Ready() has it.
            var fresh = now - 3 * options.Value.Interval;
            var readyAt = BaselineMath.ReadyAt(settings.Weekly);
            var subjects = await Learned(tenantId, rule.Id, definition, null).GroupBy(r => r.SubjectKey)
                .Select(g => new
                {
                    Ready = g.Any(r => r.ComputedAt >= fresh && r.LearnedDays >= settings.MinimumHistory && r.Count >= readyAt),
                    LearnedDays = g.Min(r => r.LearnedDays),
                    ComputedAt = g.Max(r => r.ComputedAt),
                }).ToListAsync(ct);
            return new BaselineSummary(subjects.Count, subjects.Count(s => s.Ready), subjects.Count == 0 ? 0 : subjects.Min(s => s.LearnedDays),
                settings.MinimumHistory, subjects.Count == 0 ? null : subjects.Max(s => s.ComputedAt));
        }

        private bool Ready(RuleBaseline row, BaselineSettings settings, DateTimeOffset now)
            => row.ComputedAt >= now - 3 * options.Value.Interval && row.LearnedDays >= settings.MinimumHistory && row.Count >= BaselineMath.ReadyAt(settings.Weekly);

        private static BaselinePoint Point(DateTimeOffset at, bool firesAbove, double centre, double spread, BaselineSettings settings)
        {
            var width = settings.Deviations * spread;
            if (!firesAbove && centre < settings.Floor) return new BaselinePoint(at, null, null, null);   // too little to judge, as the provider has it
            return firesAbove
                ? new BaselinePoint(at, centre, centre - width, Math.Max(centre + width, settings.Floor))
                : new BaselinePoint(at, centre, Math.Max(0, centre - width), centre + width);
        }

        private async Task<List<(Rule Rule, RuleDefinition Definition, BaselineSettings Settings)>> RulesAsync(Guid tenantId, string? ruleKey, CancellationToken ct)
        {
            var rules = await db.Rules.AsNoTracking().Where(r => r.TenantId == tenantId && r.Enabled && (ruleKey == null || r.Key == ruleKey)).OrderBy(r => r.Key).ToListAsync(ct);
            return [.. rules.Select(r => (Rule: r, Definition: RuleDefinition.FromJson(r.Definition)))
                .Where(r => BaselineSettings.Names(r.Definition))
                .Select(r => (r.Rule, r.Definition, Settings: BaselineSettings.Read(r.Definition).Settings))
                .Where(r => r.Settings is not null).Select(r => (r.Rule, r.Definition, r.Settings!))];
        }

        /// <summary>The rule's learned rows (of one subject, or all), when they rest on its current definition.</summary>
        private IQueryable<RuleBaseline> Learned(Guid tenantId, Guid ruleId, RuleDefinition definition, string? subjectKey)
        {
            var hash = BaselineSettings.SourceHash(definition);
            return from b in db.RuleBaselines.AsNoTracking()
                   join c in db.RuleBaselineCursors on new { b.TenantId, b.RuleId } equals new { c.TenantId, c.RuleId }
                   where b.TenantId == tenantId && b.RuleId == ruleId && c.SourceHash == hash && (subjectKey == null || b.SubjectKey == subjectKey)
                   select b;
        }
    }
}
