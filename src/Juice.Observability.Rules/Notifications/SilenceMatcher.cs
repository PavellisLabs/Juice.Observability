using Juice.Observability.Data;

namespace Juice.Observability.Rules.Notifications
{
    /// <summary>What a silence or a route is matched against, read from an alert.</summary>
    public sealed record AlertContext(string RuleKey, string SubjectKey, AlertSeverity Severity)
    {
        private const string ServicePrefix = "service:";
        private const string HostPrefix = "host:";
        private const string EnvironmentPrefix = "environment:";

        /// <summary>The environment of <c>service:shop/orders@production</c> or <c>environment:production</c> (ServiceDown's alert for the whole environment); null for a host.</summary>
        public string? Environment => SubjectKey.StartsWith(EnvironmentPrefix, StringComparison.Ordinal) ? SubjectKey[EnvironmentPrefix.Length..]
            : SubjectKey.StartsWith(ServicePrefix, StringComparison.Ordinal) && SubjectKey.LastIndexOf('@') is >= 0 and var at ? SubjectKey[(at + 1)..] : null;

        /// <summary><c>shop/orders</c>; null for a host.</summary>
        public string? Service => !SubjectKey.StartsWith(ServicePrefix, StringComparison.Ordinal) ? null
            : SubjectKey.LastIndexOf('@') is >= 0 and var at ? SubjectKey[ServicePrefix.Length..at] : SubjectKey[ServicePrefix.Length..];

        public string? Host => SubjectKey.StartsWith(HostPrefix, StringComparison.Ordinal) ? SubjectKey[HostPrefix.Length..] : null;

        /// <summary>A service is named <c>namespace/name</c> or just <c>name</c>, as in a rule.</summary>
        public bool IsService(string name)
            => Service is { } service && (service == name || service[(service.LastIndexOf('/') + 1)..] == name);
    }

    /// <summary>Whether a silence holds an alert's notifications at a moment. Pure, so every path is unit-tested.</summary>
    public static class SilenceMatcher
    {
        private static readonly TimeSpan Week = TimeSpan.FromDays(7);

        public static bool IsActive(Silence silence, DateTimeOffset at)
        {
            if (silence.CancelledAt is not null || at < silence.StartsAt)
            {
                return false;
            }
            if (!silence.RepeatWeekly)
            {
                return at < silence.EndsAt;
            }
            var intoWeek = TimeSpan.FromTicks((at - silence.StartsAt).Ticks % Week.Ticks);
            return intoWeek < silence.EndsAt - silence.StartsAt;
        }

        /// <summary>When the silence's current hold ends (this week's window for a weekly one), or null when it holds nothing at that moment.</summary>
        public static DateTimeOffset? HoldsUntil(Silence silence, DateTimeOffset at)
        {
            if (!IsActive(silence, at))
            {
                return null;
            }
            if (!silence.RepeatWeekly)
            {
                return silence.EndsAt;
            }
            var intoWeek = TimeSpan.FromTicks((at - silence.StartsAt).Ticks % Week.Ticks);
            return at + (silence.EndsAt - silence.StartsAt - intoWeek);
        }

        /// <summary>
        /// When <paramref name="holding"/> (the silences that match an alert) let it go: holds that meet or overlap chain, so a silence starting as
        /// another ends extends it. Null when none holds it at <paramref name="at"/>. A chain that never ends (weekly windows covering the week) stops
        /// after <see cref="MaxChain"/> links.
        /// </summary>
        public static DateTimeOffset? HeldUntil(IReadOnlyCollection<Silence> holding, DateTimeOffset at)
        {
            DateTimeOffset? until = null;
            for (var (t, i) = (at, 0); i < MaxChain; i++)
            {
                if (holding.Select(s => HoldsUntil(s, t)).Max() is not { } next)
                {
                    break;
                }
                until = t = next;
            }
            return until;
        }

        private const int MaxChain = 50;

        public static bool Matches(Silence silence, AlertContext alert)
        {
            if (silence.MaximumSeverity is { } maximum && alert.Severity > maximum)
            {
                return false;
            }
            if (silence.RuleKeys.Length > 0 && !silence.RuleKeys.Contains(alert.RuleKey))
            {
                return false;
            }
            if (silence.Service is { Length: > 0 } service && !alert.IsService(service))
            {
                return false;
            }
            if (silence.Environment is { Length: > 0 } environment && alert.Environment != environment)
            {
                return false;
            }
            if (silence.Host is { Length: > 0 } host && alert.Host != host)
            {
                return false;
            }
            // Exact and ordinal, ANDed with the rest: a subject key can only narrow a silence. Callers pass only the alert's own tenant's silences.
            if (silence.SubjectKeys.Length > 0 && !silence.SubjectKeys.Contains(alert.SubjectKey, StringComparer.Ordinal))
            {
                return false;
            }
            // A row with no scope can only come from AllAlerts: the API refuses any other.
            return silence.AllAlerts || HasScope(silence);
        }

        public static bool HasScope(Silence silence)
            => silence.RuleKeys.Length > 0 || silence.Service is { Length: > 0 } || silence.Environment is { Length: > 0 } || silence.Host is { Length: > 0 }
            || silence.MaximumSeverity is not null || silence.SubjectKeys.Length > 0;

        public static Silence? Find(IEnumerable<Silence> silences, AlertContext alert, DateTimeOffset at)
            => silences.FirstOrDefault(s => IsActive(s, at) && Matches(s, alert));
    }

    public enum HeldOutcome { Keep, Send, Drop }

    /// <summary>What happens to a notification a silence held, once no silence holds it.</summary>
    public static class HeldNotification
    {
        /// <param name="event">The delivery's event.</param>
        /// <param name="state">The alert's state now.</param>
        /// <param name="receiverToldOfFiring">The endpoint was already sent, or was being sent, this alert's firing.</param>
        /// <param name="acknowledged">Someone acknowledged the alert while it was held.</param>
        /// <param name="stopsOnAcknowledge">For an escalation step: its policy stops when the alert is acknowledged.</param>
        public static HeldOutcome Decide(string @event, AlertState state, bool receiverToldOfFiring, bool acknowledged, bool stopsOnAcknowledge = true) => @event switch
        {
            // Saying "resolved" about a firing it never heard of is noise; leaving it believing a resolved alert still fires is worse.
            NotificationPlan.Resolved => receiverToldOfFiring ? HeldOutcome.Send : HeldOutcome.Drop,
            _ when state != AlertState.Firing => HeldOutcome.Drop,
            // Someone is already on it: announcing the firing now only adds noise.
            NotificationPlan.Firing => acknowledged ? HeldOutcome.Drop : HeldOutcome.Send,
            // An escalation step follows its policy, as it would have if no silence had held it.
            NotificationPlan.Escalated => acknowledged && stopsOnAcknowledge ? HeldOutcome.Drop : HeldOutcome.Send,
            // Still firing when the silence ends: this is how a real outage after a maintenance window gets noticed.
            _ => HeldOutcome.Send,
        };
    }

    public enum EscalationAction { Wait, Hold, Notify, Stop }

    /// <summary>What an active escalation does now. Pure, so every path is unit-tested.</summary>
    public static class EscalationDecision
    {
        public static (EscalationAction Action, string? Reason) Next(AlertState state, bool acknowledged, bool stopOnAcknowledge, bool policyEnabled,
            bool silenced, DateTimeOffset nextAt, DateTimeOffset now)
        {
            if (state == AlertState.Resolved) return (EscalationAction.Stop, "resolved");
            if (acknowledged && stopOnAcknowledge) return (EscalationAction.Stop, "acknowledged");
            if (!policyEnabled) return (EscalationAction.Stop, "policy_disabled");
            if (now < nextAt) return (EscalationAction.Wait, null);
            return silenced ? (EscalationAction.Hold, "silenced") : (EscalationAction.Notify, null);
        }
    }
}
