using System.Globalization;
using System.Text.Json;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Rules
{
    /// <summary>Configuration section <c>Baselines</c>: the baselines worker and the cap on baseline rules (W-53).</summary>
    public sealed class BaselineOptions
    {
        public const string Section = "Baselines";

        public bool Enabled { get; set; } = true;
        /// <summary>How often the worker samples and recomputes. A baseline not recomputed for 3 intervals is no data.</summary>
        public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);
        /// <summary>A baseline computed longer ago than this is stale: no data (W-53 §3.13).</summary>
        public TimeSpan StaleAfter => 3 * Interval;
        /// <summary>The 5-minute windows one pass reads, shared between the rules that are behind.</summary>
        public int WindowsPerPass { get; set; } = 2000;
        /// <summary>Enabled baseline rules a tenant may have.</summary>
        public int MaxRules { get; set; } = 100;

        public IEnumerable<string> Validate()
        {
            if (Interval < TimeSpan.FromMinutes(1) || Interval > TimeSpan.FromHours(1)) yield return "Baselines:Interval must be 00:01:00 to 01:00:00";
            if (WindowsPerPass < 100) yield return "Baselines:WindowsPerPass must be at least 100";
            if (MaxRules is < 1 or > 200) yield return "Baselines:MaxRules must be 1 to 200";
        }
    }

    /// <summary>The baseline thresholds of a rule's ready subjects, with each one's evidence detail.</summary>
    internal sealed class BaselineThresholdResult : Dictionary<string, RuleThreshold>, IThresholdDetail
    {
        private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _detail = new(StringComparer.Ordinal);

        public BaselineThresholdResult() : base(StringComparer.Ordinal)
        {
        }

        public void Add(string subjectKey, RuleThreshold threshold, IReadOnlyDictionary<string, string> detail)
        {
            this[subjectKey] = threshold;
            _detail[subjectKey] = detail;
        }

        public IReadOnlyDictionary<string, string>? Detail(string subjectKey) => _detail.GetValueOrDefault(subjectKey);
    }

    /// <summary>
    /// The core's <c>baseline</c> provider (W-53): each subject's threshold from its learned normal range, at the bucket of the time evaluated. A subject is
    /// left out (no data, silent) when it has no row, the rule's learned rows rest on another definition, the row is stale, it has less history than
    /// <c>minimumHistory</c>, or its bucket has too few samples. Without <paramref name="scopes"/> it validates rules only: resolving throws, so an evaluation
    /// through it fails visibly rather than going silent.
    /// </summary>
    internal sealed class BaselineThresholdProvider(IServiceScopeFactory? scopes) : IRuleThresholdProvider
    {
        public string Key => BaselineSettings.Provider;

        internal bool HasStore => scopes is not null;

        public IEnumerable<string> Validate(RuleSpec rule, JsonElement? settings) => BaselineSettings.Read(RuleDefinition.FromJson(rule.Definition.GetRawText())).Errors;

        public async ValueTask<IReadOnlyDictionary<string, RuleThreshold>> ResolveAsync(RuleSpec rule, JsonElement? settings, IReadOnlyCollection<string> subjectKeys,
            DateTimeOffset at, CancellationToken ct)
        {
            if (scopes is null) throw new InvalidOperationException("This baseline provider validates rules only; it has no store behind it");
            var definition = RuleDefinition.FromJson(rule.Definition.GetRawText());
            var (read, errors) = BaselineSettings.Read(definition);
            if (read is null) throw new InvalidOperationException($"rule '{rule.Key}': {string.Join("; ", errors)}");
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            var platform = scope.ServiceProvider.GetRequiredService<IOptions<PlatformOptions>>().Value;
            var staleAfter = (scope.ServiceProvider.GetService<IOptions<BaselineOptions>>()?.Value ?? new BaselineOptions()).StaleAfter;
            // By key, as the rules' own tenant: a deployment renamed to its Id keeps its old tenant row (Hosting's rename).
            var tenantId = await db.Tenants.AsNoTracking().Where(t => t.Key == platform.TenantKey).Select(t => t.Id).SingleAsync(ct);
            var zone = TimeZoneInfo.FindSystemTimeZoneById(platform.TimeZone);
            var cursor = await (from r in db.Rules
                                join c in db.RuleBaselineCursors on new { r.TenantId, RuleId = r.Id } equals new { c.TenantId, c.RuleId }
                                where r.TenantId == tenantId && r.Key == rule.Key
                                select c).AsNoTracking().SingleOrDefaultAsync(ct);
            if (cursor is null || cursor.SourceHash != BaselineSettings.SourceHash(definition)) return new BaselineThresholdResult();
            var bucket = (short)(read.Weekly ? BaselineMath.HourOfWeek(at, zone) : -1);
            var keys = subjectKeys.ToList();
            var rows = await db.RuleBaselines.AsNoTracking()
                .Where(b => b.TenantId == tenantId && b.RuleId == cursor.RuleId && b.Bucket == bucket && keys.Contains(b.SubjectKey)).ToListAsync(ct);
            return Resolve(definition, read, rows, at, staleAfter, platform.TimeZone);
        }

        /// <summary>The thresholds of the rows that are ready at <paramref name="at"/>; the rows are the bucket of that time.</summary>
        internal static BaselineThresholdResult Resolve(RuleDefinition rule, BaselineSettings settings, IEnumerable<RuleBaseline> rows, DateTimeOffset at,
            TimeSpan staleAfter, string timeZone)
        {
            var result = new BaselineThresholdResult();
            var defaults = BaselineSettings.DefaultsOf(rule.Template)!;
            foreach (var row in rows)
            {
                if (row.ComputedAt < at - staleAfter || row.LearnedDays < settings.MinimumHistory || row.Count < BaselineMath.ReadyAt(settings.Weekly)) continue;
                var spread = BaselineMath.Spread(row.Centre, row.Mad, defaults);
                if (BaselineMath.Threshold(rule.FiresAbove, row.Centre, spread, settings.Deviations, settings.Floor) is not { } threshold) continue;
                result.Add(row.SubjectKey, threshold, new Dictionary<string, string>
                {
                    ["centre"] = Text(row.Centre),
                    ["spread"] = Text(spread),
                    ["k"] = Text(settings.Deviations),
                    ["floor"] = Text(settings.Floor),
                    ["direction"] = rule.FiresAbove ? "above" : "below",
                    ["seasonality"] = settings.Weekly ? "weekly" : "none",
                    ["bucket"] = BaselineMath.BucketLabel(row.Bucket),
                    ["timeZone"] = timeZone,
                    ["history"] = row.LearnedDays.ToString(CultureInfo.InvariantCulture),
                    ["baselineSamples"] = row.Count.ToString(CultureInfo.InvariantCulture),
                    ["baselineComputedAt"] = row.ComputedAt.ToString("O", CultureInfo.InvariantCulture),
                });
            }
            return result;
        }

        private static string Text(double value) => value.ToString("R", CultureInfo.InvariantCulture);
    }
}
