using System.Diagnostics.Metrics;
using Juice.Notifications;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Notifications.Incidents
{
    /// <summary>
    /// The leased <c>incident-notices</c> worker (hardening H1, W-30): one <see cref="IncidentNoticeSender"/> pass every
    /// <see cref="IncidentNoticeOptions.PollInterval"/>. It is a hosted service registered inside the pipeline's gate, so it doesn't start when the pipeline
    /// didn't: the events then wait, and are sent once it does (up to <see cref="IncidentNoticeOptions.MaxAge"/>).
    /// </summary>
    public sealed class IncidentNoticeWorker(IServiceScopeFactory scopes, IOptions<IncidentNoticeOptions> options, ILogger<IncidentNoticeWorker> logger)
        : LeasedWorkerService(Name, scopes, logger)
    {
        public const string Name = "incident-notices";

        protected override TimeSpan Interval => options.Value.PollInterval;

        protected override async Task<LeasedPassOutcome> RunOnceAsync(LeasedPass pass, CancellationToken cancellationToken)
        {
            // Claimed in batches until a batch isn't full; a lost lease stops it between batches (what a batch did is committed, and its notices keyed).
            var claimed = 0;
            while (!pass.LeaseLost.IsCancellationRequested)
            {
                await using var scope = Scopes.CreateAsyncScope();
                var sender = scope.ServiceProvider.GetRequiredService<IncidentNoticeSender>();
                var count = await sender.RunOnceAsync(cancellationToken);
                claimed += count;
                if (count < options.Value.Batch)
                {
                    break;
                }
            }
            return claimed == 0 ? LeasedPassOutcome.Idle : LeasedPassOutcome.Succeeded;
        }
    }

    /// <summary>
    /// One batch of incident notices: the incident's unnoticed events, oldest first, locked (<c>FOR UPDATE SKIP LOCKED</c>) in one transaction, each sent to
    /// the pipeline in that transaction and marked noticed in it, so a notice is marked only once the pipeline accepted it and a rollback leaves both undone
    /// (the key makes a resend the same notice). Nothing is marked early: a failed send, or the database going away, is tried again next pass.
    /// <list type="bullet">
    /// <item>disabled (<see cref="IncidentNoticeOptions.Enabled"/> false): marked, nothing sent;</item>
    /// <item>older than <see cref="IncidentNoticeOptions.MaxAge"/>, or refused for good by the pipeline: given up, counted <c>failed</c>;</item>
    /// <item>its incident moved on (state or assignee changed since, or the incident is gone): dropped, counted <c>stale</c>;</item>
    /// <item>the routes, and (inbox on) the configured roles; a refusal of the roles only is sent again without them.</item>
    /// </list>
    /// </summary>
    public sealed class IncidentNoticeSender(INotificationClient client, PlatformDbContext db, IOptions<PlatformOptions> platform,
        IOptions<PlatformNotificationsOptions> console, IOptions<IncidentNoticeOptions> options, TimeProvider clock, ILogger<IncidentNoticeSender> logger)
    {
        private static readonly Meter Meter = new("Juice.Observability");
        private static readonly Counter<long> Notices = Meter.CreateCounter<long>("juice.incident.notices", "{notice}",
            "Incident notices, by type (opened, assigned, resolved) and outcome (sent, dropped, stale, failed, disabled)");

        public const string Sent = "sent";
        public const string Dropped = "dropped";
        public const string Stale = "stale";
        public const string Failed = "failed";
        public const string Disabled = "disabled";

        private const int ConflictRetries = 3;

        /// <summary>One batch; returns how many events it settled (marked noticed). One that failed is left for the next pass and not counted.</summary>
        public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
        {
            using var context = PlatformMessageContext.Begin(IncidentNoticeWorker.Name);
            var settings = options.Value;
            var now = clock.GetUtcNow();
            // The deployment's tenant row, by its key (its Id in the platform's tables is its own, not the pipeline's): only its incidents get notices.
            if (await db.Tenants.AsNoTracking().Where(t => t.Key == platform.Value.TenantKey).Select(t => (Guid?)t.Id).SingleOrDefaultAsync(cancellationToken) is not { } tenantId)
            {
                return 0;
            }
            var outcomes = new List<(string Type, string Outcome)>();
            var settled = 0;
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var batch = settings.Batch;
            var events = await db.IncidentEvents
                .FromSql($"SELECT * FROM incident_events WHERE tenant_id = {tenantId} AND noticed_at IS NULL AND type IN ('created', 'state', 'assigned') ORDER BY at, id LIMIT {batch} FOR UPDATE SKIP LOCKED")
                .ToListAsync(cancellationToken);
            if (events.Count == 0)
            {
                await transaction.CommitAsync(cancellationToken);
                return 0;
            }
            var ids = events.Select(e => e.IncidentId).Distinct().ToList();
            var incidents = await db.Incidents.AsNoTracking().Where(i => i.TenantId == tenantId && ids.Contains(i.Id)).ToDictionaryAsync(i => i.Id, cancellationToken);
            foreach (var e in events)
            {
                var type = IncidentNotices.TypeFor(e);
                if (type is null)
                {
                    e.NoticedAt = now;
                    settled++;
                    continue;
                }
                var name = IncidentTypes.Short(type);
                string outcome;
                if (!settings.Enabled)
                {
                    outcome = Disabled;
                }
                else if (now - e.At > settings.MaxAge)
                {
                    logger.LogWarning("Incident notice for event {Event} is given up: older than {MaxAge}", e.Id, settings.MaxAge);
                    outcome = Failed;
                }
                else if (!incidents.TryGetValue(e.IncidentId, out var incident) || IncidentNotices.IsStale(e, incident))
                {
                    outcome = Stale;
                }
                else
                {
                    // Its own savepoint: an event that fails (the pipeline throws, a concurrent change that stays) undoes only its own writes, is left
                    // unnoticed for the next pass (or given up past MaxAge), and the events after it go on.
                    const string savepoint = "incident_notice";
                    await transaction.CreateSavepointAsync(savepoint, cancellationToken);
                    try
                    {
                        outcome = await SendAsync(type, e, incident, cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        await transaction.RollbackToSavepointAsync(savepoint, cancellationToken);
                        logger.LogError(ex, "Incident notice for event {Event} failed; it is tried again next pass", e.Id);
                        continue;
                    }
                    await transaction.ReleaseSavepointAsync(savepoint, cancellationToken);
                }
                e.NoticedAt = now;
                settled++;
                outcomes.Add((name, outcome));
            }
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            foreach (var (type, outcome) in outcomes)
            {
                Notices.Add(1, new KeyValuePair<string, object?>("type", type), new KeyValuePair<string, object?>("outcome", outcome));
            }
            return settled;
        }

        /// <summary>The notice for the event, sent in the open transaction; <c>sent</c>, or <c>failed</c> when the pipeline refused it for good.</summary>
        private async Task<string> SendAsync(string type, IncidentEvent e, Incident incident, CancellationToken cancellationToken)
        {
            var name = type["observability.".Length..];
            var assignee = e.Type == IncidentEventTypes.Assigned ? e.Text : incident.AssigneeName;
            var inbox = console.Value.Inbox;
            var request = new NotificationToSend(type, IncidentNotices.Key(e.Id))
            {
                CorrelationKey = IncidentNotices.Correlation(incident.Id),
                // Naming recipients replaces the default (the routes the request matches), so the routes are named too, as an alert's firing does.
                Recipients = inbox.Enabled
                    ? [new NotificationRecipientSpec(RecipientKinds.Route), .. inbox.EffectiveRoles.Select(role => new NotificationRecipientSpec(RecipientKinds.Role, Id: role, Resolver: ProducerAdapter.SignedInResolver))]
                    : null,
                OccurredAt = e.At,
                Labels = new Dictionary<string, string>
                {
                    ["event"] = name, ["severity"] = incident.Severity.ToString().ToLowerInvariant(), ["incident"] = incident.Id.ToString(),
                },
                Data = IncidentNotices.Payload(name, platform.Value.TenantKey, incident, e, assignee, console.Value.Link($"incidents/{incident.Id}")),
                Links = console.Value.Link($"incidents/{incident.Id}") is { } link ? new Dictionary<string, string> { ["self"] = link } : null,
            };
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await SendOrWithoutRolesAsync(request, cancellationToken);
                    return Sent;
                }
                catch (NotificationRefusedException refused) when (refused.Code is ErrorCodes.ConcurrentChange && attempt < ConflictRetries)
                {
                    logger.LogInformation("Incident notice {Key}: {Code}, tried again ({Attempt})", request.IdempotencyKey, refused.Code, attempt + 1);
                }
                catch (NotificationRefusedException refused) when (refused.Code is ErrorCodes.ConcurrentChange)
                {
                    // Thrown on: the pass rolls back, and the event is sent again next pass (the key makes it the same notice).
                    throw;
                }
                catch (NotificationRefusedException refused)
                {
                    logger.LogError("The notification pipeline refused incident notice {Key}: {Code} {Message}; it is given up", request.IdempotencyKey, refused.Code, refused.Message);
                    return Failed;
                }
            }
        }

        /// <summary>Sends it; when the pipeline refuses only its role recipients (the inbox is off on a replica that restarted), once more without them: the routes never depend on the inbox.</summary>
        private async Task SendOrWithoutRolesAsync(NotificationToSend request, CancellationToken cancellationToken)
        {
            try
            {
                await client.SendAsync(request, cancellationToken);
            }
            catch (NotificationRefusedException refused) when (refused.Code is ErrorCodes.RecipientNotAllowed && OnlyRoles(request, refused))
            {
                logger.LogWarning("The notification pipeline refused the role recipients of {Key} (the inbox is off on another replica?): it is sent without them", request.IdempotencyKey);
                var rest = request.Recipients!.Where(r => r.Kind != RecipientKinds.Role).ToList();
                await client.SendAsync(request with { Recipients = rest.Count == 0 ? null : rest }, cancellationToken);
            }
        }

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
    }
}
