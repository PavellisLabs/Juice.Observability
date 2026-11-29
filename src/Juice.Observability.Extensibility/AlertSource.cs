namespace Juice.Observability.Extensibility;

/// <summary>
/// A keyed scoped service, keyed by the module that declared it and the template (<see cref="AlertSourceKeys.Key"/>):
/// <c>GetRequiredKeyedService&lt;IAlertSource&gt;(AlertSourceKeys.Key(module, template))</c>. The template alone names none, so a module can't pick up another
/// module's source (the core's <c>SloBurn</c> is the <c>slos</c> module's).
/// <para>
/// <see cref="ApplyAsync"/> joins the command it is called in, and then it must be the handler's last step: it may open the transaction the command's
/// behavior goes on to commit, and a handler that throws after it leaves that transaction open on the scope.
/// </para>
/// </summary>
public interface IAlertSource
{
    string Template { get; }

    Task<IReadOnlyList<SourceAlert>> OpenAlertsAsync(CancellationToken ct);

    /// <summary>Fired, then resolved for <paramref name="reason"/>.</summary>
    Task<IReadOnlyDictionary<string, DateTimeOffset>> LastResolvedAsync(IReadOnlyCollection<string> dedupKeys, string reason, CancellationToken ct);

    Task<AlertSourceResult> ApplyAsync(IReadOnlyList<AlertSignal> signals, CancellationToken ct);
}

/// <summary><paramref name="ResolvedAt"/> and <paramref name="Severity"/> (<c>Warning</c> or <c>Critical</c>) are filled by <see cref="IManagedAlertRules.AlertsAsync"/>.</summary>
public sealed record SourceAlert(Guid Id, string RuleKey, string DedupKey, string SubjectKey, string State, DateTimeOffset? FiredAt, double? LastValue,
    DateTimeOffset? ResolvedAt = null, string? Severity = null)
{
    /// <summary>The alert's last evaluation had no data (a window without a rate): it was held, neither fired nor resolved. Filled by <see cref="IManagedAlertRules.AlertsAsync"/>.</summary>
    public bool NoData { get; init; }

    /// <summary>The seven-argument form of before <c>ResolvedAt</c> and <c>Severity</c>, kept for binary compatibility.</summary>
    public SourceAlert(Guid id, string ruleKey, string dedupKey, string subjectKey, string state, DateTimeOffset? firedAt, double? lastValue)
        : this(id, ruleKey, dedupKey, subjectKey, state, firedAt, lastValue, null, null)
    {
    }

    /// <summary>The seven-value deconstruction of before <c>ResolvedAt</c> and <c>Severity</c>, kept for binary compatibility.</summary>
    public void Deconstruct(out Guid id, out string ruleKey, out string dedupKey, out string subjectKey, out string state, out DateTimeOffset? firedAt, out double? lastValue)
        => (id, ruleKey, dedupKey, subjectKey, state, firedAt, lastValue) = (Id, RuleKey, DedupKey, SubjectKey, State, FiredAt, LastValue);
}

public sealed record AlertSubject(AlertSubjectKind Kind, string Key, Guid? SubjectId = null, Guid? EnvironmentId = null);

public enum AlertSignalKind { Fire, Resolve, Observe }

/// <summary>A null Value keeps the last.</summary>
public sealed record AlertSignal(string RuleKey, string DedupKey, AlertSignalKind Kind, DateTimeOffset At, string Reason, AlertSubject? Subject = null,
    double? Value = null, long? Samples = null, bool NoData = false, IReadOnlyDictionary<string, string>? Evidence = null);

public sealed record AlertSourceResult(int Fired, int Resolved, int Observed);

/// <summary>Host plumbing: an alert source a module declared, so the rule template registry can refuse a template that has the same key.</summary>
public sealed class ModuleAlertSourceDeclaration
{
    internal ModuleAlertSourceDeclaration(string module, string template) => (Module, Template) = (module, template);

    public string Module { get; }

    public string Template { get; }
}

public static class AlertSourceKeys
{
    /// <summary>The service key of the source a module declared for a template.</summary>
    public static string Key(string module, string template) => $"{module}:{template}";
}

public static class AlertSourceModuleExtensions
{
    /// <summary>
    /// Declares an alert source: the module's alerts of <paramref name="template"/>, applied through <see cref="IAlertSource"/> (a keyed scoped service). The
    /// template is not a registry template and is declared once per host: refused when it is one of the built-ins or already declared. It is
    /// <c>&lt;module&gt;.&lt;name&gt;</c>, or a moved key of the core (<c>SloBurn</c>), which exactly one module may claim: the claim is refused while another holds it.
    /// The module also gets <see cref="IManagedAlertRules"/> for the template, keyed the same way.
    /// </summary>
    public static IModuleServicesBuilder AddAlertSource(this IModuleServicesBuilder b, string template)
    {
        ArgumentNullException.ThrowIfNull(b);
        HostComposers.Find<IAlertSourceComposer>(b).AddAlertSource(b, template);
        return b;
    }
}

/// <summary>The host's side of <see cref="AlertSourceModuleExtensions.AddAlertSource"/>: internal, implemented and registered by the host (see <c>IModuleDataComposer</c>).</summary>
internal interface IAlertSourceComposer
{
    void AddAlertSource(IModuleServicesBuilder b, string template);
}
