using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Juice.Notifications;
using Juice.Observability.Data;
using Juice.Observability.Rules;
using Juice.Observability.Rules.Notifications;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Notifications
{
    /// <summary>
    /// The platform as a producer of the notification pipeline (phase-5-plan I64): an alert's transitions and its acknowledgement
    /// become requests, acknowledgements and resolves, written in the platform's transaction that made them happen. Never called
    /// outside one (the client refuses it with <c>no_transaction</c>).
    /// <list type="bullet">
    /// <item>firing: a request keyed <c>transition:{id}</c>, correlated <c>alert:{id}</c>, labelled for routing and with the policy to escalate by;</item>
    /// <item>resolved: <c>alert:{id}</c> resolved, then a request with no correlation (one would be cancelled by the resolve, or reopen it);</item>
    /// <item>a transition a silence covers is held (<see cref="NotificationHold"/>) instead of sent; the resolve is not held.</item>
    /// </list>
    /// A refusal (the request is invalid) is logged and counted, and never fails the platform's change: nothing was written, and the transaction
    /// is intact. A database error is not caught.
    /// </summary>
    public sealed class ProducerAdapter(INotificationClient client, PlatformDbContext db, IOptions<PlatformOptions> platform, PipelinePolicies policies,
        TimeProvider clock, ILogger<ProducerAdapter> logger, IOptions<PlatformNotificationsOptions> console, PipelineStart? start = null)
    {
        private readonly IAlertEscalationSelector? _selector;

        /// <summary>
        /// With the host's escalation selector (core 2.0 M5), which the container supplies: the policy is the selector's key, checked against the pipeline. The
        /// constructor above, with no selector, keeps the core's own selection, as before.
        /// </summary>
        public ProducerAdapter(INotificationClient client, PlatformDbContext db, IOptions<PlatformOptions> platform, PipelinePolicies policies, TimeProvider clock,
            ILogger<ProducerAdapter> logger, IOptions<PlatformNotificationsOptions> console, PipelineStart? start = null, IAlertEscalationSelector? selector = null)
            : this(client, db, platform, policies, clock, logger, console, start)
        {
            _selector = selector;
        }

        /// <summary>
        /// The silence of a hold kept because the pipeline didn't start (<see cref="PipelineStart.Failure"/>): none. Once a restart brings the
        /// pipeline up, the release pass decides it as any other hold whose silence is over.
        /// </summary>
        public static readonly Guid PipelineUnavailable = Guid.Empty;

        /// <summary>Whether the pipeline failed to start: nothing is asked of it, so the platform's change still commits.</summary>
        private bool Unavailable => start?.Failure is not null;

        private static readonly Meter Meter = new("Juice.Observability");
        private static readonly Counter<long> Refused = Meter.CreateCounter<long>("juice.observability.notifications.refused", "{request}",
            "Requests the notification pipeline refused, by call and code");

        /// <summary>The longest label value the pipeline takes.</summary>
        internal const int MaxLabel = 500;

        /// <summary>
        /// The key of the service-managed resolver of the people who signed in. Role recipients name it: with a second resolver of the kind (an admin may add
        /// one), a recipient naming none is refused as ambiguous.
        /// </summary>
        internal const string SignedInResolver = "signed-in";

        public static string AlertCorrelation(Guid alertId) => $"alert:{alertId}";

        /// <summary>
        /// The alert's severity as the pipeline's priority: it orders the queue, shows on the inbox item, and lets a route pick channels by it (SMS for
        /// Critical only, say). Info is Normal, not Low: an alert is never background news. Its resolution goes out at the same priority, so it
        /// reaches the channels the firing did.
        /// </summary>
        internal static string PriorityOf(AlertSeverity severity) => severity switch
        {
            AlertSeverity.Critical => "critical",
            AlertSeverity.Warning => "high",
            _ => "normal",
        };

        public static string TransitionKey(Guid transitionId) => $"transition:{transitionId}";


        /// <summary>A transition whose notifications were just planned: its request, or its hold if a silence covers it.</summary>
        public async Task TransitionAsync(Guid tenantId, Guid alertId, Guid transitionId, CancellationToken cancellationToken)
        {
            var transition = await db.AlertTransitions.SingleAsync(t => t.TenantId == tenantId && t.Id == transitionId, cancellationToken);
            var alert = await db.Alerts.SingleAsync(a => a.TenantId == tenantId && a.Id == alertId, cancellationToken);
            var rule = await db.Rules.AsNoTracking().SingleAsync(r => r.Id == alert.RuleId, cancellationToken);
            var context = new AlertContext(rule.Key, alert.SubjectKey, alert.Severity);
            var now = clock.GetUtcNow();
            NotificationToSend request;
            if (transition.ToState == AlertState.Firing)
            {
                // Resolved before its firing was planned: a resolve would have cancelled the queued firing (Q2), so it isn't sent.
                if (alert.State != AlertState.Firing)
                {
                    logger.LogInformation("Alert {Alert} resolved before its firing was planned; no firing request", alert.Id);
                    return;
                }
                request = Firing(rule, alert, transition, context, await PolicyAsync(rule, alert, context, cancellationToken));
            }
            else
            {
                // Parked while the pipeline is down: the release pass resolves it with the notice.
                if (!Unavailable)
                {
                    await ResolveAlertAsync(alert.Id, transition.Reason, cancellationToken);
                }
                request = Resolved(rule, alert, transition, context);
            }
            var silence = NotificationPlan.CoveringSilence(db, alert, context, now);
            if (silence is not null || Unavailable)
            {
                if (silence is null)
                {
                    logger.LogWarning("The notification pipeline didn't start ({Failure}): transition {Transition} is kept until it does", start!.Failure, transition.Id);
                }
                db.NotificationHolds.Add(new NotificationHold
                {
                    TenantId = tenantId, AlertId = alert.Id, TransitionId = transition.Id, SilenceId = silence?.Id ?? PipelineUnavailable, CreatedAt = now,
                    Event = transition.ToState == AlertState.Firing ? NotificationPlan.Firing : NotificationPlan.Resolved,
                    Request = JsonSerializer.Serialize(request, JsonSerializerOptions.Web),
                    Reason = silence is null ? NotificationHoldReasons.PipelineUnavailable : NotificationHoldReasons.Silence, Pipeline = Mode,
                    // Resolved above unless the pipeline was down (whatever the reason it is kept).
                    ResolveAsked = transition.ToState != AlertState.Firing && !Unavailable,
                });
                return;
            }
            await SendAsync(request, cancellationToken, conflictThrows: true);
        }

        /// <summary>Someone acknowledged the alert: its correlation is acknowledged (escalations that stop on it stop).</summary>
        public async Task AcknowledgeAsync(Guid tenantId, Guid alertId, string by, CancellationToken cancellationToken)
        {
            if (Unavailable)
            {
                // Kept, and replayed once the pipeline is up, before the transitions kept the same way: an escalation then stops as it should.
                Park(tenantId, NotificationParkedCalls.Acknowledge, AlertCorrelation(alertId), Bounded(by, 200), null);
                logger.LogWarning("The notification pipeline didn't start ({Failure}): the acknowledgement of alert {Alert} is kept until it does", start!.Failure, alertId);
                return;
            }
            // Still refused for a concurrent change: kept the same way, so the release pass replays it in order and the escalation stops.
            await TolerateAsync("acknowledge", () => client.AcknowledgeAsync(AlertCorrelation(alertId), Bounded(by, 200), cancellationToken),
                onConflict: () => Park(tenantId, NotificationParkedCalls.Acknowledge, AlertCorrelation(alertId), Bounded(by, 200), null));
        }

        private static readonly object ParkedIdLock = new();
        private static long _lastParkedMillisecond;

        /// <summary>
        /// The id of the next kept call: a version 7 id, whose order is the replay's. Two calls kept in the same millisecond (an approval's resolve
        /// and its notice) would otherwise get ids in no order, so each is at least a millisecond after the one before.
        /// Ordering is guaranteed within one process (and so within one transaction) only; above a thousand kept calls a second the ids run
        /// ahead of the clock, by the backlog, until the burst ends.
        /// </summary>
        private static Guid NextParkedId()
        {
            lock (ParkedIdLock)
            {
                _lastParkedMillisecond = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _lastParkedMillisecond + 1);
                return Guid.CreateVersion7(DateTimeOffset.FromUnixTimeMilliseconds(_lastParkedMillisecond));
            }
        }

        /// <summary>A call kept while the pipeline is down (<see cref="NotificationParkedCall"/>), in the change's transaction.</summary>
        private void Park(Guid tenantId, string kind, string? correlationKey, string? by, NotificationToSend? request)
            => db.NotificationParkedCalls.Add(new NotificationParkedCall
            {
                Id = NextParkedId(), TenantId = tenantId,
                Kind = kind, CorrelationKey = correlationKey, By = by, CreatedAt = clock.GetUtcNow(), Pipeline = Mode,
                Request = request is null ? null : JsonSerializer.Serialize(request, JsonSerializerOptions.Web),
            });

        /// <summary>
        /// Replays a kept call once the pipeline is up: an acknowledgement, or a resolve and the request. Always true now (taken): a call never stays
        /// kept for the next pass, since the approval whose request a decision could hold is the agents module's.
        /// </summary>
        internal async Task<bool> ReplayAsync(NotificationParkedCall call, CancellationToken cancellationToken)
        {
            if (call.Kind == NotificationParkedCalls.Acknowledge)
            {
                await TolerateAsync("acknowledge", () => client.AcknowledgeAsync(call.CorrelationKey!, call.By, cancellationToken), conflictThrows: true);
                return true;
            }
            if (call.Kind == NotificationParkedCalls.Resolve)
            {
                // A resolve alone (an approval's): By is its outcome. None to resolve (the inbox was never on) is no failure.
                await TolerateAsync("resolve", () => client.ResolveAsync(call.CorrelationKey!, call.By, null, cancellationToken), conflictThrows: true);
                return true;
            }
            if (call.CorrelationKey is { } resolve)
            {
                await TolerateAsync("resolve", () => client.ResolveAsync(resolve, null, null, cancellationToken), conflictThrows: true);
            }
            var kept = JsonSerializer.Deserialize<NotificationToSend>(call.Request!, JsonSerializerOptions.Web)!;
            if (CoreMovedNotificationTypes.All.Contains(kept.Type))
            {
                // An action request's notice kept by a core that carried agents (core 2.0 M5, W-29): the agents module owns that type and the request behind it,
                // so the core can't tell whether the notice still applies (an approval item for a decided request would stay open for good). Not sent.
                logger.LogWarning("Kept {Type} {Key} is dropped: the agents module owns that type, and the core can't tell whether it still applies", kept.Type, kept.IdempotencyKey);
                return true;
            }
            if (WithoutRolesIfInboxOff(kept) is { } request)
            {
                await SendAsync(request, cancellationToken, conflictThrows: true);
            }
            return true;
        }

        /// <summary>The hold's reason for a silence: <c>silence:{id}</c>.</summary>
        public static string SilenceReason(Guid silenceId) => $"silence:{silenceId}";

        /// <summary>
        /// Holds the alert's escalation for a silence (p5-d3): a step that falls due waits for <see cref="ReleaseAsync"/>. False when the
        /// pipeline has no correlation for it (its firing was never sent: held itself, or not planned yet) or refused, and when it didn't start.
        /// </summary>
        internal async Task<bool> HoldAlertAsync(Guid alertId, Guid silenceId, CancellationToken cancellationToken)
            => !Unavailable && await TolerateAsync("hold", () => client.HoldAsync(AlertCorrelation(alertId), SilenceReason(silenceId), "silence", cancellationToken));

        /// <summary>Whether the pipeline failed to start: nothing is asked of it.</summary>
        internal bool IsUnavailable => Unavailable;

        /// <summary>
        /// Releases a hold (an alert's, <c>alert:{id}</c>): steps that fell due under it run now if the correlation is still open.
        /// <see cref="HoldRelease.Gone"/> when the pipeline has no such correlation (nothing left to release); <see cref="HoldRelease.Failed"/> when it
        /// refused or didn't start, so the hold still stands and the platform's record of it must stay.
        /// </summary>
        internal async Task<HoldRelease> ReleaseAsync(string correlationKey, CancellationToken cancellationToken)
        {
            if (Unavailable)
            {
                return HoldRelease.Failed;
            }
            try
            {
                await client.ReleaseAsync(correlationKey, "silence", cancellationToken);
                return HoldRelease.Released;
            }
            catch (NotificationRefusedException refused) when (refused.Code is ErrorCodes.NotFound)
            {
                return HoldRelease.Gone;
            }
            catch (NotificationRefusedException refused)
            {
                Refused.Add(1, new KeyValuePair<string, object?>("call", "release"), new KeyValuePair<string, object?>("code", refused.Code));
                logger.LogError("The notification pipeline refused to release {Key}: {Code} {Message}; it is tried again", correlationKey, refused.Code, refused.Message);
                return HoldRelease.Failed;
            }
        }

        /// <summary>Resolves the alert's correlation (its escalation stops, what is still due is cancelled); none, or closed already, is no failure.</summary>
        internal Task ResolveAlertAsync(Guid alertId, string? reason, CancellationToken cancellationToken)
            => TolerateAsync("resolve", () => client.ResolveAsync(AlertCorrelation(alertId), Bounded(reason, 200), null, cancellationToken), conflictThrows: true);

        /// <summary>Sends a request kept by a hold, now that no silence covers it; false when the pipeline refused it.</summary>
        internal Task<bool> SendHeldAsync(NotificationHold hold, CancellationToken cancellationToken)
            => WithoutRolesIfInboxOff(JsonSerializer.Deserialize<NotificationToSend>(hold.Request, JsonSerializerOptions.Web)!) is { } request
                ? SendAsync(request, cancellationToken, conflictThrows: true)
                : Task.FromResult(false);

        /// <summary>
        /// A request kept while the inbox was on (a silence's hold, a parked send) and sent after it was turned off: the pipeline refuses a
        /// <c>role</c> recipient with no inbox, which would lose the notice for its routes too. Sent without them, its routes are as before.
        /// </summary>
        internal NotificationToSend? WithoutRolesIfInboxOff(NotificationToSend request)
        {
            if (console.Value.Inbox.Enabled || request.Recipients is not { } recipients || !recipients.Any(r => r.Kind == RecipientKinds.Role))
            {
                return request;
            }
            logger.LogWarning("The inbox is off: request {Key} is sent without its role recipients", request.IdempotencyKey);
            var rest = recipients.Where(r => r.Kind != RecipientKinds.Role).ToList();
            return request with { Recipients = rest.Count == 0 ? null : rest };
        }

        internal NotificationToSend Firing(Rule rule, Alert alert, AlertTransition transition, AlertContext context, string? policy)
        {
            var labels = Labels(rule, alert, context, NotificationPlan.Firing);
            if (policy is not null) labels["escalationPolicy"] = policy;
            return new NotificationToSend(ObservabilityTypes.AlertFiring, TransitionKey(transition.Id))
            {
                Priority = PriorityOf(alert.Severity),
                CorrelationKey = AlertCorrelation(alert.Id),
                // The people of the configured Console roles, when the inbox is on (M54): who signed in with one gets an item. Naming recipients
                // replaces the default (the routes the request matches), so the routes are named too: delivery to them is as it was.
                Recipients = console.Value.Inbox.Enabled
                    ? [new NotificationRecipientSpec(RecipientKinds.Route), .. console.Value.Inbox.EffectiveRoles.Select(role => new NotificationRecipientSpec(RecipientKinds.Role, Id: role, Resolver: SignedInResolver))]
                    : null,
                // When it fired: the escalation's first step is timed from it, so a firing sent late (held under a silence) still gets it on time.
                OccurredAt = transition.At,
                Labels = labels,
                Data = Data(NotificationPlan.Payload(Guid.Empty, NotificationPlan.Firing, platform.Value.TenantKey, rule, alert, transition, null), rule, alert, transition),
                Links = Link($"alerts/{alert.Id}"),
            };
        }

        internal NotificationToSend Resolved(Rule rule, Alert alert, AlertTransition transition, AlertContext context)
        {
            var labels = Labels(rule, alert, context, NotificationPlan.Resolved);
            labels["alert"] = alert.Id.ToString();
            return new NotificationToSend(ObservabilityTypes.AlertResolved, TransitionKey(transition.Id))
            {
                Priority = PriorityOf(alert.Severity),
                Labels = labels,
                Data = Data(NotificationPlan.Payload(Guid.Empty, NotificationPlan.Resolved, platform.Value.TenantKey, rule, alert, transition, null), rule, alert, transition),
                Links = Link($"alerts/{alert.Id}"),
            };
        }

        /// <summary>
        /// The policy the pipeline escalates by: the pipeline runs one escalation per notification, so it is the one key the host's selector returns (a module's,
        /// <see cref="IAlertEscalationSelector"/>; none, and nothing escalates). A selected policy the pipeline no longer has (deleted since) is logged, and the
        /// notification goes out without escalating.
        /// </summary>
        private async Task<string?> PolicyAsync(Rule rule, Alert alert, AlertContext context, CancellationToken cancellationToken)
        {
            // The host's selector (core 2.0 M5): a module's once one took escalation over, none otherwise. It returns a key and
            // nothing else: the pipeline's having a policy of that key, and the label, are this adapter's.
            if (_selector is not null)
            {
                string? picked;
                // The selector may read through this context (a module's does, on the same connection and transaction as the alert's writes): a
                // statement of its that fails aborts the transaction (25P02) unless it ran behind a savepoint, and the alert would roll back with it.
                var transaction = db.Database.CurrentTransaction;
                const string savepoint = "escalation_selector";
                if (transaction is not null) await transaction.CreateSavepointAsync(savepoint, cancellationToken);
                try
                {
                    picked = await _selector.SelectAsync(new AlertEscalationContext(alert.Id, rule.Key, alert.Severity.ToString(), context.Environment, alert.SubjectKey,
                        Labels(rule, alert, context, NotificationPlan.Firing)), cancellationToken);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // An alert is never held back by its selector: it goes out without escalating.
                    logger.LogError(ex, "The escalation selector failed for alert {Alert}; it is sent without escalating", alert.Id);
                    if (transaction is not null)
                    {
                        try
                        {
                            await transaction.RollbackToSavepointAsync(savepoint, cancellationToken);
                        }
                        catch (Exception rollback)
                        {
                            // The failure was not the selector's alone (the connection is gone): the alert's own writes fail next, as they would.
                            logger.LogWarning(rollback, "Could not roll back to the escalation selector's savepoint for alert {Alert}", alert.Id);
                        }
                    }
                    return null;
                }
                if (transaction is not null)
                {
                    try
                    {
                        await transaction.ReleaseSavepointAsync(savepoint, cancellationToken);
                    }
                    catch (Exception release) when (!cancellationToken.IsCancellationRequested)
                    {
                        // The selector succeeded, so its answer stands. But it may have swallowed a database error of its own, leaving the transaction aborted
                        // (25P02): rolling back to the savepoint clears that, so the alert's writes still commit.
                        try
                        {
                            await transaction.RollbackToSavepointAsync(savepoint, cancellationToken);
                            logger.LogWarning(release, "The escalation selector left the transaction aborted for alert {Alert}; rolled back to its savepoint", alert.Id);
                        }
                        catch (Exception rollback)
                        {
                            // Neither works: the connection is gone, and the alert's own writes surface it.
                            logger.LogWarning(rollback, "Could not release or roll back to the escalation selector's savepoint for alert {Alert}", alert.Id);
                        }
                    }
                }
                if (string.IsNullOrEmpty(picked))
                {
                    return null;
                }
                if (picked.Length > MaxLabel || !await policies.ExistsAsync(picked, cancellationToken))
                {
                    logger.LogWarning("Alert {Alert} is selected for escalation policy {Policy}, which the notification pipeline doesn't have; it is sent without escalating", alert.Id, Bounded(picked, 100));
                    return null;
                }
                return picked;
            }
            return null;
        }

        private static Dictionary<string, string> Labels(Rule rule, Alert alert, AlertContext context, string @event)
        {
            var labels = new Dictionary<string, string>
            {
                ["event"] = @event, ["rule"] = rule.Key, ["severity"] = alert.Severity.ToString().ToLowerInvariant(), ["subject"] = Bounded(alert.SubjectKey, MaxLabel)!,
            };
            if (context.Environment is { Length: > 0 } environment) labels["environment"] = Bounded(environment, MaxLabel)!;
            return labels;
        }

        /// <summary>The Console's page as <c>self</c>, when the Console's address is set (<c>Notifications:ConsoleUrl</c>, checked at start).</summary>
        private Dictionary<string, string>? Link(string page)
            => console.Value.Link(page) is { } link ? new() { ["self"] = link } : null;

        /// <summary>
        /// Today's payload, less its id (the pipeline gives each delivery its own), plus <c>alert.explanation</c> for the templates that read it (email,
        /// inbox); the webhook template names its fields one by one, so its body is unchanged. A transition is planned later, from the alert as it is then,
        /// whose evidence may be a later evaluation's: the transition's own value and outcome replace the evidence's, so the sentence agrees with the
        /// notification's value. Its thresholds and window are the latest evaluation's; so is its sample count, unless that evaluation found no data
        /// (its count is 0, not the transition's). A resolution that wasn't a measured recovery (a rule disabled or changed) says so instead.
        /// </summary>
        internal static JsonElement Data(string payload, Rule rule, Alert alert, AlertTransition transition)
        {
            var json = JsonNode.Parse(payload)!.AsObject();
            json.Remove("id");
            var evidence = new Dictionary<string, string>(alert.Evidence);
            if (evidence.GetValueOrDefault("condition") == nameof(Condition.NoData)) evidence.Remove("samples");
            evidence["condition"] = (transition.ToState == AlertState.Firing ? Condition.Breach : Condition.Recovered).ToString();
            if (transition.Value is { } value) evidence["value"] = value.ToString("G6", System.Globalization.CultureInfo.InvariantCulture);
            else evidence.Remove("value");
            var explanation = transition.ToState == AlertState.Resolved && transition.Reason != "recovered"
                ? new AlertExplanation($"It was closed without a measured recovery: {CloseReason(transition.Reason)}.", "It has resolved.")
                : AlertExplainer.Explain(RuleDefinition.FromJson(rule.Definition), evidence, transition.ToState, alert.SubjectKey, alert.FiredAt is not null);
            json["alert"]!["explanation"] = $"{explanation.Why} {explanation.Resolves}";
            return JsonSerializer.SerializeToElement(json);
        }

        /// <summary>A close reason in words; a module's own reason, or one added later, as it was given.</summary>
        internal static string CloseReason(string reason) => reason switch
        {
            "rule_disabled" => "Rule disabled",
            "rule_changed" => "Rule changed",
            "service_forgotten" => "Service forgotten",
            "cleared_before_firing" => "Cleared before firing",
            _ => reason,
        };

        private static string? Bounded(string? value, int max) => value is { Length: > 0 } ? value.Length > max ? value[..max] : value : null;

        /// <summary>Sends it; false when the pipeline refused it.</summary>
        private async Task<bool> SendAsync(NotificationToSend request, CancellationToken cancellationToken, bool conflictThrows = false, Action? onConflict = null)
        {
            var sent = false;
            var taken = await TolerateAsync("send", async () => (sent = await SendOrWithoutRolesAsync(request, cancellationToken) is not null), conflictThrows,
                request.IdempotencyKey, onConflict);
            return taken && sent;
        }

        /// <summary>
        /// Sends the request; when the pipeline refuses only its role recipients (<see cref="ErrorCodes.RecipientNotAllowed"/>: the shared
        /// <c>signed-in</c> resolver was disabled by a replica that restarted with the inbox off), sends it once more without them. Delivery to the
        /// routes never depends on the inbox, and the correlation must exist for the acknowledgement and the resolve.
        /// </summary>
        private async Task<NotificationAccepted?> SendOrWithoutRolesAsync(NotificationToSend request, CancellationToken cancellationToken)
        {
            try
            {
                return await client.SendAsync(request, cancellationToken);
            }
            catch (NotificationRefusedException refused) when (refused.Code is ErrorCodes.RecipientNotAllowed && OnlyRoles(request, refused))
            {
                logger.LogWarning("The notification pipeline refused the role recipients of {Key} (the inbox is off on another replica?): it is sent without its role recipients", request.IdempotencyKey);
                var rest = request.Recipients!.Where(r => r.Kind != RecipientKinds.Role).ToList();
                return await client.SendAsync(request with { Recipients = rest.Count == 0 ? null : rest }, cancellationToken);
            }
        }

        /// <summary>Whether every field the refusal names is a role recipient of the request.</summary>
        private static bool OnlyRoles(NotificationToSend request, NotificationRefusedException refused)
        {
            if (request.Recipients is not { } recipients || refused.Errors is not { Count: > 0 } errors)
            {
                return false;
            }
            return errors.All(e => e.Pointer.StartsWith("/recipients/", StringComparison.Ordinal)
                && int.TryParse(e.Pointer.AsSpan("/recipients/".Length).ToString().Split('/')[0], out var at)
                && at >= 0 && at < recipients.Count && recipients[at].Kind == RecipientKinds.Role);
        }

        /// <summary>The pipeline mode, as a kept call or hold records it: the pipeline is the only one since 2.0.</summary>
        private const string Mode = "new";

        /// <summary>
        /// A refusal is the pipeline's answer, not a failure of the platform's change: a correlation it doesn't have (its firing was never sent) or
        /// one already closed is expected; a concurrent change is transient (see the remarks); anything else is logged as an
        /// error and counted. True when the pipeline took the call.
        /// </summary>
        /// <remarks>
        /// A concurrent change (the correlation changed under the call: acknowledged or resolved elsewhere) is tried again here first, up to
        /// <see cref="ConflictRetries"/> times: the pipeline's lost update doesn't abort the host's transaction (m44 §6.2), so calling again is safe.
        /// Still refused, it is thrown on from the paths whose rollback is a retry (the outbox's planning, the release pass), and otherwise, on a
        /// person's or an agent's call (a silence, an acknowledgement, an action request), it is no failure of their change: false, and the
        /// hold pass reconciles a silence's hold, and an acknowledgement or an action request's notice is kept (<c>onConflict</c>, as when the pipeline is down) for the release pass to replay in order.
        /// </remarks>
        private async Task<bool> TolerateAsync<T>(string call, Func<Task<T>> work, bool conflictThrows = false, string? key = null, Action? onConflict = null)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await work();
                    return true;
                }
                catch (NotificationRefusedException refused) when (refused.Code is ErrorCodes.ConcurrentChange && attempt < ConflictRetries)
                {
                    logger.LogInformation("Notifications {Call} {Key}: {Code}, tried again ({Attempt})", call, key, refused.Code, attempt + 1);
                }
                catch (NotificationRefusedException refused) when (refused.Code is ErrorCodes.ConcurrentChange && conflictThrows)
                {
                    // Thrown on: the platform's change rolls back and is tried again against the new state (the outbox's retry, the release pass's next attempt).
                    logger.LogInformation("Notifications {Call} {Key}: {Code} after {Retries} retries, thrown on", call, key, refused.Code, ConflictRetries);
                    throw;
                }
                catch (NotificationRefusedException refused) when (refused.Code is ErrorCodes.ConcurrentChange)
                {
                    Refused.Add(1, new KeyValuePair<string, object?>("call", call), new KeyValuePair<string, object?>("code", refused.Code));
                    if (onConflict is not null)
                    {
                        onConflict();
                        logger.LogWarning("Notifications {Call} {Key}: {Code} after {Retries} retries; kept, and replayed by the release pass", call, key, refused.Code, ConflictRetries);
                    }
                    else
                    {
                        logger.LogWarning("Notifications {Call} {Key}: {Code} after {Retries} retries; left to heal", call, key, refused.Code, ConflictRetries);
                    }
                    return false;
                }
                catch (NotificationRefusedException refused) when (refused.Code is ErrorCodes.NotFound or ErrorCodes.CorrelationClosed && call != "send")
                {
                    logger.LogDebug("Notifications {Call}: {Code} ({Message})", call, refused.Code, refused.Message);
                    return false;
                }
                catch (NotificationRefusedException refused)
                {
                    Refused.Add(1, new KeyValuePair<string, object?>("call", call), new KeyValuePair<string, object?>("code", refused.Code));
                    logger.LogError("The notification pipeline refused {Call} {Key}: {Code} {Message} {Errors}", call, key, refused.Code, refused.Message,
                        string.Join("; ", refused.Errors?.Select(e => $"{e.Pointer} {e.Message}") ?? []));
                    return false;
                }
            }
        }

        /// <summary>How many times a call refused with a concurrent change is tried again at once, before it is thrown on or left to heal.</summary>
        internal const int ConflictRetries = 2;

    }
}

namespace Juice.Observability.Notifications
{
    /// <summary>What releasing a hold did.</summary>
    internal enum HoldRelease
    {
        /// <summary>Released (or wasn't held).</summary>
        Released,

        /// <summary>The pipeline has no such correlation: nothing is held.</summary>
        Gone,

        /// <summary>Refused, or the pipeline didn't start: the hold stands.</summary>
        Failed,
    }
}
