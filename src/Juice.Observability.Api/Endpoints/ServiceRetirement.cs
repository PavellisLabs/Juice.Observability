using Juice.MediatR;
using Juice.Observability.Data;
using Juice.Observability.Health;
using Juice.Observability.Rules;
using Microsoft.EntityFrameworkCore;

namespace Juice.Observability.Api.Endpoints
{
    /// <summary>
    /// Forgetting an unused service (<c>DELETE …/resources/{id}</c>, admin): the service, what discovery and health keep
    /// about it, and the baselines learned for it go. Unused is no telemetry for <see cref="UnusedAfter"/>, retired or not, so a service in use is never
    /// forgotten by mistake. Rules, alerts, incidents, silences, audit records and change events stay: they name the service by its key (a rule resumes
    /// if it comes back), and a change event's link to it is cleared. Telemetry seen afterwards makes it a new service.
    /// <para>
    /// An open alert whose last evaluation found no data (traffic stopped, which an unused service almost always has) can never resolve on its own: it
    /// resolves here as <see cref="ClosedServiceForgotten"/>, notifying as any resolve does. One still evaluated on data refuses the forget.
    /// </para>
    /// </summary>
    internal static class ServiceRetirement
    {
        /// <summary>How long a service must have sent nothing before it can be forgotten (owner, 10 Dec).</summary>
        public static readonly TimeSpan UnusedAfter = TimeSpan.FromDays(7);

        /// <summary>The reason of an alert resolved because its service was forgotten.</summary>
        public const string ClosedServiceForgotten = "service_forgotten";

        public static async Task<IResult> ForgetAsync(Guid tenantId, Guid resourceId, HttpContext http, PlatformDbContext db, IMediator mediator,
            CancellationToken ct)
        {
            var mutation = new Mutation(http, db, tenantId, "service.forget", "service");
            if (await mutation.RequireAsync(resourceId.ToString(), ct, Roles.Admin) is { } denied) return denied;
            using var context = PlatformMessageContext.Begin("api", CorrelationId.Get(http));
            return await mediator.Send(new ForgetService(tenantId, resourceId, mutation), ct);
        }

        /// <summary>
        /// The forget as a command, so the TransactionBehavior saves it, dispatches the resolved alerts' notifications and commits them together. A refusal
        /// commits only its audit record.
        /// </summary>
        internal sealed record ForgetService(Guid PlatformTenantId, Guid ResourceId, Mutation Mutation) : MessageBase, IRequest<IResult>;

        internal sealed class ForgetServiceHandler(PlatformDbContext db, TimeProvider clock) : IRequestHandler<ForgetService, IResult>
        {
            public async ValueTask<IResult> Handle(ForgetService request, CancellationToken ct)
            {
                var (tenantId, resourceId, mutation) = (request.PlatformTenantId, request.ResourceId, request.Mutation);
                var target = resourceId.ToString();
                // The TransactionBehavior begins its transaction only after the handler: this one, so the row lock lasts until its commit.
                if (db.Database.CurrentTransaction is null) await db.Database.BeginTransactionAsync(ct);
                // Discovery restoring it (new telemetry) and this wait for each other on the row: whichever is second sees what the first did.
                await db.Database.ExecuteSqlAsync($"SELECT 1 FROM services WHERE id = {resourceId} AND tenant_id = {tenantId} FOR UPDATE", ct);
                var service = await db.Services.SingleOrDefaultAsync(s => s.TenantId == tenantId && s.Id == resourceId, ct);
                if (service is null)
                {
                    if (await db.Resources.AsNoTracking().AnyAsync(r => r.TenantId == tenantId && r.Id == resourceId, ct))
                    {
                        return Refuse(mutation, target, "not_a_service", StatusCodes.Status409Conflict, "Not a service",
                            "Only a retired service can be forgotten; infrastructure resources are kept.");
                    }
                    return Mutation.Problem(StatusCodes.Status404NotFound, "Resource not found", "No such service.");
                }
                var name = HealthRunner.Name(service);
                var now = clock.GetUtcNow();
                if (now - service.LastSeen < UnusedAfter)
                {
                    return Refuse(mutation, target, "in_use", StatusCodes.Status409Conflict, "Service in use",
                        $"{name} sent telemetry at {service.LastSeen:u}. A service can be forgotten once it has sent nothing for {UnusedAfter.TotalDays:0} days.");
                }
                var open = await db.Alerts.Where(a => a.TenantId == tenantId && a.SubjectId == service.Id && a.State != AlertState.Resolved).ToListAsync(ct);
                var rules = await db.Rules.AsNoTracking().Where(r => open.Select(a => a.RuleId).Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
                if (open.Where(a => !a.NoData).Select(a => rules[a.RuleId].Name).Distinct().ToList() is { Count: > 0 } onData)
                {
                    return Refuse(mutation, target, "open_alerts", StatusCodes.Status409Conflict, "Open alerts",
                        $"{name} has an open alert still evaluated on its data: {string.Join(", ", onData.Select(n => $"\"{n}\""))}. Resolve it, or disable or rescope its rule, first.");
                }
                foreach (var alert in open)
                {
                    AlertChanges.Resolve(db, alert, ClosedServiceForgotten, now, rules[alert.RuleId].Template);
                }

                // Health keeps its states and transitions by subject id, without a foreign key: the service's and its instances' go here.
                var subjects = await db.Instances.AsNoTracking().Where(i => i.TenantId == tenantId && i.ServiceId == service.Id).Select(i => i.Id).ToListAsync(ct);
                subjects.Add(service.Id);
                await db.HealthSnapshots.Where(h => h.TenantId == tenantId && subjects.Contains(h.SubjectId)).ExecuteDeleteAsync(ct);
                await db.HealthTransitions.Where(h => h.TenantId == tenantId && subjects.Contains(h.SubjectId)).ExecuteDeleteAsync(ct);
                // Baselines learned for it, in every environment (subject key service:<name>@<env>); the rules that learned them stay.
                var subjectKeys = $"service:{name}@";
                var baselines = await db.RuleBaselines.Where(b => b.TenantId == tenantId && b.SubjectKey.StartsWith(subjectKeys)).ExecuteDeleteAsync(ct);
                await db.RuleBaselineSamples.Where(b => b.TenantId == tenantId && b.SubjectKey.StartsWith(subjectKeys)).ExecuteDeleteAsync(ct);
                // Instances, service environments and dependencies go with the row (cascade); change events keep theirs without the link.
                await db.Services.Where(s => s.Id == service.Id).ExecuteDeleteAsync(ct);

                // An application left with no service goes too, with its health.
                var application = false;
                if (service.ApplicationId is { } applicationId && !await db.Services.AnyAsync(s => s.TenantId == tenantId && s.ApplicationId == applicationId, ct))
                {
                    await db.HealthSnapshots.Where(h => h.TenantId == tenantId && h.SubjectId == applicationId).ExecuteDeleteAsync(ct);
                    await db.HealthTransitions.Where(h => h.TenantId == tenantId && h.SubjectId == applicationId).ExecuteDeleteAsync(ct);
                    application = await db.Applications.Where(a => a.TenantId == tenantId && a.Id == applicationId).ExecuteDeleteAsync(ct) > 0;
                }

                mutation.Audit(AuditOutcome.Succeeded, target, new()
                {
                    ["service"] = name, ["retiredAt"] = service.RetiredAt?.ToString("O") ?? "", ["lastSeen"] = service.LastSeen.ToString("O"),
                    ["baselinesRemoved"] = baselines.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["applicationRemoved"] = application ? "true" : "false",
                    ["alertsClosed"] = open.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
                mutation.RecordChange($"Service {name}: forgotten", now);
                return Results.NoContent();
            }

            /// <summary>The refusal, audited: the TransactionBehavior commits the record, nothing else having changed.</summary>
            private static IResult Refuse(Mutation mutation, string target, string reason, int status, string title, string detail)
            {
                mutation.Audit(AuditOutcome.Failed, target, new() { ["reason"] = reason });
                return Mutation.Problem(status, title, detail);
            }
        }
    }
}
