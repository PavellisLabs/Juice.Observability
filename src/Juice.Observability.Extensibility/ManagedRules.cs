using System.Text.Json;

namespace Juice.Observability.Extensibility;

/// <summary>
/// The platform-managed rules of one alert-source template (core 2.0 M4, W-28): the rules a module's alerts belong to, which the core owns as rows
/// (<c>ManagedBy.Platform</c>) so alerts, silences, routing and incidents treat them as any rule's. Scoped; keyed like <see cref="IAlertSource"/> by
/// <see cref="AlertSourceKeys.Key"/>, so only the module that claimed the template with <see cref="AlertSourceModuleExtensions.AddAlertSource"/> can resolve it.
/// The tenant is the platform tenant, always the core's.
/// </summary>
public interface IManagedAlertRules
{
    string Template { get; }

    /// <summary>
    /// Creates, updates or re-enables the rules, in the platform tenant, under one advisory lock per template, so two replicas ensuring the same rules create
    /// each once. A rule that matches what is stored (the same definition hash, enabled) writes nothing, not even an audit record. A rule that is created, updated
    /// or re-enabled writes <c>rule.create</c> or <c>rule.update</c> (actor <c>platform</c>, metadata <c>module</c> and <c>template</c>) and a change event.
    /// A key held by a rule that isn't the platform's is a conflict, left untouched and never taken over. Throws <see cref="InvalidOperationException"/> for a
    /// template no rule can name yet (a module's own <c>&lt;module&gt;.&lt;name&gt;</c>, until rules can store one).
    /// <para>
    /// Nothing is committed here: the rows are flushed in a transaction (the open one, or one begun for the call and held on the scope), and
    /// <see cref="IModuleSystemWrites.SaveAsync"/> commits it with the module's own writes, or nothing is written.
    /// </para>
    /// </summary>
    Task<ManagedRulesResult> EnsureAsync(IReadOnlyList<ManagedRuleSpec> rules, CancellationToken ct);

    /// <summary>The platform tenant's alerts of this template's rules for the dedup keys: every open one, then the latest <paramref name="resolvedLimit"/> resolved (at most 50).</summary>
    Task<IReadOnlyList<SourceAlert>> AlertsAsync(IReadOnlyCollection<string> dedupKeys, int resolvedLimit, CancellationToken ct);
}

/// <summary>
/// What a managed rule is. The core builds the stored definition from it, with the template's usual shape, so the same inputs give the same definition and
/// hash as the core's own 1.x burn rules did. <paramref name="Severity"/> is <c>warning</c> or <c>critical</c>.
/// <paramref name="Parameters"/>, when given, is an object with any of <c>schedule</c>, <c>forDuration</c>, <c>recoveryDuration</c> and <c>cooldown</c> (durations as
/// <c>hh:mm:ss</c> or <c>d.hh:mm:ss</c>); a rule without them has the platform-managed defaults: schedule 30 s, no for or recovery duration, cooldown 10 min.
/// Any other key is refused.
/// </summary>
public sealed record ManagedRuleSpec(string Key, string Name, string Severity, TimeSpan Window,
    double Threshold, double RecoveryThreshold, int MinimumSamples, JsonElement? Parameters = null);

/// <summary><paramref name="Conflicts"/> says, for each key held by a rule that isn't the platform's, why it was left.</summary>
public sealed record ManagedRulesResult(int Created, int Updated, IReadOnlyList<string> Conflicts)
{
    /// <summary>The rule keys of <see cref="Conflicts"/>, one per conflict, in the order of the specs.</summary>
    public IReadOnlyList<string> ConflictKeys { get; init; } = [];
}
