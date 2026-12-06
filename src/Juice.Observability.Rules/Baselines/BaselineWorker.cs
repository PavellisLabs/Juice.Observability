using System.Collections.Concurrent;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Rules
{
    /// <summary>
    /// The <c>baselines</c> worker (W-53), one replica at a time. Each pass, for each enabled baseline rule: start learning again when its learned rows rest on
    /// another definition; sample its 5-minute windows oldest first, within the pass budget, through the rule's own template query; and compute each subject's
    /// buckets from its history less the windows its fired alerts cover. Rules that no longer name <c>baseline</c> lose their rows; a disabled one keeps them.
    /// A ClickHouse or PostgreSQL failure fails the pass, and its cursor stays where it was.
    /// </summary>
    internal sealed class BaselineWorker(IServiceScopeFactory scopes, RuleTemplates templates, IOptions<BaselineOptions> options, IOptions<RulesOptions> rules,
        IOptions<PlatformOptions> platform, TimeProvider clock, ILogger<BaselineWorker> logger) : LeasedWorkerService(Name, scopes, logger)
    {
        public const string Name = "baselines";

        /// <summary>The subjects one rule learns; beyond it a new subject stays learning.</summary>
        internal const int MaxSubjects = 1000;

        private static readonly TimeSpan Window = BaselineSettings.Window;

        /// <summary>The rules whose subject cap was logged.</summary>
        private readonly ConcurrentDictionary<Guid, byte> _cappedLogged = new();

        private sealed record Work(Guid RuleId, RuleDefinition Definition, BaselineSettings Settings, string Hash, DateTimeOffset SampledTo, DateTimeOffset Start, int Pending);

        protected override TimeSpan Interval => options.Value.Interval;

        protected override async Task<LeasedPassOutcome> RunOnceAsync(LeasedPass pass, CancellationToken cancellationToken)
        {
            using var held = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, pass.LeaseLost);
            await PassAsync(held.Token);
            return LeasedPassOutcome.Succeeded;
        }

        /// <summary>One pass; returns the windows sampled. Exposed for tests.</summary>
        internal async Task<int> PassAsync(CancellationToken ct)
        {
            await using var scope = Scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            // By key, as the rules' own tenant: a deployment renamed to its Id keeps its old tenant row (Hosting's rename).
            var tenantId = await db.Tenants.AsNoTracking().Where(t => t.Key == platform.Value.TenantKey).Select(t => t.Id).SingleAsync(ct);
            var zone = TimeZoneInfo.FindSystemTimeZoneById(platform.Value.TimeZone);
            var now = clock.GetUtcNow();
            var stored = await db.Rules.AsNoTracking().Where(r => r.TenantId == tenantId).Select(r => new { r.Id, r.Enabled, r.Definition }).ToListAsync(ct);
            var named = stored.Select(r => (r.Id, r.Enabled, Definition: RuleDefinition.FromJson(r.Definition))).Where(r => BaselineSettings.Names(r.Definition)).ToList();

            var keep = named.Select(r => r.Id).ToList();
            await db.RuleBaselines.Where(b => b.TenantId == tenantId && !keep.Contains(b.RuleId)).ExecuteDeleteAsync(ct);
            await db.RuleBaselineSamples.Where(s => s.TenantId == tenantId && !keep.Contains(s.RuleId)).ExecuteDeleteAsync(ct);
            await db.RuleBaselineCursors.Where(c => c.TenantId == tenantId && !keep.Contains(c.RuleId)).ExecuteDeleteAsync(ct);

            var end = Floor(now - rules.Value.Lag);
            var cursors = await db.RuleBaselineCursors.AsNoTracking().Where(c => c.TenantId == tenantId).ToDictionaryAsync(c => c.RuleId, ct);
            var work = new List<Work>();
            foreach (var (id, _, definition) in named.Where(r => r.Enabled))
            {
                if (BaselineSettings.Read(definition).Settings is not { } settings) continue;
                var hash = BaselineSettings.SourceHash(definition);
                var earliest = Floor(now - TimeSpan.FromDays(settings.History));
                if (!cursors.TryGetValue(id, out var cursor) || cursor.SourceHash != hash) cursor = await ResetAsync(db, tenantId, id, hash, earliest, ct);
                // A rule disabled for longer than its history catches up from the start of it.
                var start = cursor.SampledTo > earliest ? cursor.SampledTo : earliest;
                work.Add(new Work(id, definition, settings, hash, cursor.SampledTo, start, Math.Max(0, (int)((end - start) / Window))));
            }

            var takes = Budget([.. work.Select(w => w.Pending)], Math.Max(1, (int)Math.Ceiling(options.Value.Interval / Window)), options.Value.WindowsPerPass);
            var sampled = 0;
            for (var i = 0; i < work.Count; i++)
            {
                if (takes[i] > 0) sampled += await SampleAsync(db, tenantId, work[i], takes[i], ct);
            }
            foreach (var w in work)
            {
                await ComputeAsync(db, tenantId, w, zone, now, ct);
            }
            return sampled;
        }

        /// <summary>
        /// The windows each rule samples this pass. A rule no further behind than one interval accrues takes all it has; the rest share what is left of
        /// <c>max(windowsPerPass, Σ accrued)</c> evenly, and at least one window more than they accrue, so a rule behind always catches up (when the
        /// accrued windows alone fill the budget, the pass exceeds it by one window per rule behind).
        /// </summary>
        internal static int[] Budget(IReadOnlyList<int> pending, int accrued, int windowsPerPass)
        {
            var takes = pending.Select(p => p <= accrued ? p : 0).ToArray();
            var behind = pending.Count(p => p > accrued);
            if (behind == 0) return takes;
            var share = Math.Max(accrued + 1, (Math.Max(windowsPerPass, accrued * pending.Count) - takes.Sum()) / behind);
            for (var i = 0; i < pending.Count; i++)
            {
                if (pending[i] > accrued) takes[i] = Math.Min(pending[i], share);
            }
            return takes;
        }

        private static DateTimeOffset Floor(DateTimeOffset at) => new(at.UtcTicks / Window.Ticks * Window.Ticks, TimeSpan.Zero);

        private static async Task<RuleBaselineCursor> ResetAsync(PlatformDbContext db, Guid tenantId, Guid ruleId, string hash, DateTimeOffset from, CancellationToken ct)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            // The cursor first, as sampling and computing lock it, so a reset and a compute never deadlock.
            await db.Database.ExecuteSqlAsync($"SELECT 1 FROM rule_baseline_cursors WHERE tenant_id = {tenantId} AND rule_id = {ruleId} FOR UPDATE", ct);
            await db.RuleBaselines.Where(b => b.TenantId == tenantId && b.RuleId == ruleId).ExecuteDeleteAsync(ct);
            await db.RuleBaselineSamples.Where(s => s.TenantId == tenantId && s.RuleId == ruleId).ExecuteDeleteAsync(ct);
            // An upsert: a reset beside this one may insert the cursor first.
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO rule_baseline_cursors (tenant_id, rule_id, source_hash, learning_from, sampled_to) VALUES ({tenantId}, {ruleId}, {hash}, {from}, {from})
                ON CONFLICT (tenant_id, rule_id) DO UPDATE SET source_hash = excluded.source_hash, learning_from = excluded.learning_from, sampled_to = excluded.sampled_to
                """, ct);
            await transaction.CommitAsync(ct);
            return new RuleBaselineCursor { TenantId = tenantId, RuleId = ruleId, SourceHash = hash, LearningFrom = from, SampledTo = from };
        }

        /// <summary>
        /// Samples <paramref name="take"/> windows from <see cref="Work.Start"/>, one query at a time, and stores them with the cursor in one transaction: only if
        /// the rule still has the definition they were read with, and the cursor is where it was read. Otherwise nothing of this rule is kept (0).
        /// </summary>
        private async Task<int> SampleAsync(PlatformDbContext db, Guid tenantId, Work w, int take, CancellationToken ct)
        {
            var observed = new List<(DateTimeOffset From, RuleObservation Observation)>();
            for (var i = 0; i < take; i++)
            {
                var from = w.Start + i * Window;
                foreach (var o in await templates.ObserveAsync(w.Definition, new TelemetryWindow(platform.Value.TenantKey, from, from + Window, rules.Value.RowLimit), ct))
                {
                    observed.Add((from, o));
                }
            }
            var known = (await db.RuleBaselineSamples.AsNoTracking().Where(s => s.TenantId == tenantId && s.RuleId == w.RuleId)
                .Select(s => s.SubjectKey).Distinct().ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
            var days = observed.Select(x => DateOnly.FromDateTime(x.From.UtcDateTime)).Distinct().ToList();

            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var current = await db.Rules.AsNoTracking().Where(r => r.TenantId == tenantId && r.Id == w.RuleId).Select(r => new { r.Enabled, r.Definition }).SingleAsync(ct);
            if (!current.Enabled || BaselineSettings.SourceHash(RuleDefinition.FromJson(current.Definition)) != w.Hash) return 0;   // the next pass starts it again
            var moved = await db.RuleBaselineCursors.Where(c => c.TenantId == tenantId && c.RuleId == w.RuleId && c.SourceHash == w.Hash && c.SampledTo == w.SampledTo)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.SampledTo, w.Start + take * Window), ct);
            if (moved != 1) return 0;
            var rows = await db.RuleBaselineSamples.Where(s => s.TenantId == tenantId && s.RuleId == w.RuleId && days.Contains(s.Day))
                .ToDictionaryAsync(s => (s.SubjectKey, s.Day), ct);
            var capped = 0;
            foreach (var (from, o) in observed)
            {
                if (!known.Contains(o.SubjectKey))
                {
                    if (known.Count >= MaxSubjects)
                    {
                        capped++;
                        continue;
                    }
                    known.Add(o.SubjectKey);
                }
                var day = DateOnly.FromDateTime(from.UtcDateTime);
                if (!rows.TryGetValue((o.SubjectKey, day), out var row))
                {
                    row = new RuleBaselineSample { TenantId = tenantId, RuleId = w.RuleId, SubjectKey = o.SubjectKey, Day = day, Values = [.. Enumerable.Repeat(double.NaN, 288)] };
                    db.RuleBaselineSamples.Add(row);
                    rows[(o.SubjectKey, day)] = row;
                }
                row.Values[(int)((from - new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)) / Window)] = BaselineMath.Sample(w.Definition, o.Value, o.Samples);
            }
            foreach (var row in rows.Values)
            {
                if (db.Entry(row).State == EntityState.Unchanged) db.Entry(row).Property(r => r.Values).IsModified = true;
            }
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            db.ChangeTracker.Clear();
            if (capped > 0 && _cappedLogged.TryAdd(w.RuleId, 0))
            {
                Logger.LogWarning("Baseline rule {Rule} has {Max} subjects: {Count} observations of further subjects were not learned, and those subjects stay learning",
                    w.Definition.Key, MaxSubjects, capped);
            }
            return take;
        }

        /// <summary>
        /// Each subject's buckets from <c>[sampledTo − history, sampledTo)</c> less its fired alerts' windows, replacing the rule's; then old samples go. The
        /// cursor's row is locked first, so passes that meet (across a failover) replace the rows one after the other.
        /// </summary>
        private static async Task ComputeAsync(PlatformDbContext db, Guid tenantId, Work w, TimeZoneInfo zone, DateTimeOffset now, CancellationToken ct)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var cursor = (await db.RuleBaselineCursors.FromSql(
                    $"SELECT * FROM rule_baseline_cursors WHERE tenant_id = {tenantId} AND rule_id = {w.RuleId} AND source_hash = {w.Hash} FOR UPDATE")
                .AsNoTracking().ToListAsync(ct)).SingleOrDefault();
            if (cursor is null) return;
            var to = cursor.SampledTo;
            var from = to - TimeSpan.FromDays(w.Settings.History);
            var samples = await db.RuleBaselineSamples.AsNoTracking().Where(s => s.TenantId == tenantId && s.RuleId == w.RuleId).ToListAsync(ct);
            var fired = await db.Alerts.AsNoTracking()
                .Where(a => a.TenantId == tenantId && a.RuleId == w.RuleId && a.FiredAt != null && a.BreachStartedAt < to && (a.ResolvedAt == null || a.ResolvedAt > from))
                .Select(a => new { a.SubjectKey, a.BreachStartedAt, a.ResolvedAt }).ToListAsync(ct);
            var excluded = fired.ToLookup(a => a.SubjectKey, a => BaselineMath.Exclusion(a.BreachStartedAt, a.ResolvedAt, now), StringComparer.Ordinal);
            var rows = new List<RuleBaseline>();
            foreach (var subject in samples.GroupBy(s => s.SubjectKey, StringComparer.Ordinal))
            {
                var learned = BaselineMath.Learn(subject.Select(s => (s.Day, s.Values)), [.. excluded[subject.Key]], from, to, w.Settings.Weekly, zone);
                rows.AddRange(learned.Buckets.Select(b => new RuleBaseline
                {
                    TenantId = tenantId, RuleId = w.RuleId, SubjectKey = subject.Key, Bucket = b.Bucket, Centre = b.Centre, Mad = b.Mad, Count = b.Count,
                    LearnedDays = learned.LearnedDays, ComputedAt = now,
                }));
            }
            var oldest = DateOnly.FromDateTime((to - TimeSpan.FromDays(w.Settings.History + 1)).UtcDateTime);
            await db.RuleBaselines.Where(b => b.TenantId == tenantId && b.RuleId == w.RuleId).ExecuteDeleteAsync(ct);
            db.RuleBaselines.AddRange(rows);
            await db.SaveChangesAsync(ct);
            await db.RuleBaselineSamples.Where(s => s.TenantId == tenantId && s.RuleId == w.RuleId && s.Day < oldest).ExecuteDeleteAsync(ct);
            await transaction.CommitAsync(ct);
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>With <c>Database:Migrate=false</c>, a schema that lacks this build's migrations stops the host before the baselines worker runs on it.</summary>
    internal sealed class BaselineSchemaGuard(IServiceScopeFactory scopes, bool migrates) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            if (migrates) return;
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
            if ((await db.Database.GetPendingMigrationsAsync(cancellationToken)).FirstOrDefault() is { } pending)
            {
                throw new InvalidOperationException($"The platform schema has a migration that is not applied ({pending}), Database:Migrate is false and Baselines:Enabled is true: " +
                    "apply the migrations, or start once with Database:Migrate=true.");
            }
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
