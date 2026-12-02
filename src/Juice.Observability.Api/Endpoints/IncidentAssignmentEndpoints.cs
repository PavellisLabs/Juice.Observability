using System.Security.Claims;
using Juice.Notifications.Data;
using Juice.Notifications.Hosting;
using Juice.Notifications.Inbox;
using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Endpoints
{
    /// <param name="Subject">The sign-in subject of the person to assign, or null to unassign.</param>
    public sealed record IncidentAssigneeRequest(string? Subject);

    /// <summary>A person the inbox recorded: who they are and a role their token carried, seen at <paramref name="SeenAt"/> (W-17).</summary>
    internal sealed record RecordedPerson(string Subject, string? Name, string Role, DateTimeOffset SeenAt);

    /// <summary>
    /// Who an incident can be assigned to (hardening H1, W-30). Pure, so every rule is unit-tested: the caller themselves, or a person the embedded inbox
    /// recorded for this deployment's tenant with <c>operator</c> or <c>admin</c> seen within <see cref="RoleSeen"/>. The recorded roles judge only who can
    /// be named, never what the caller may do (W-21: that is the caller's current token).
    /// </summary>
    internal static class IncidentAssignment
    {
        /// <summary>How recently a recorded role must have been seen (the inbox's own expiry).</summary>
        public static readonly TimeSpan RoleSeen = TimeSpan.FromDays(30);

        public static readonly string[] AssignableRoles = [Roles.Operator, Roles.Admin];

        /// <summary>The recorded people who may be named: an assignable role seen in time, one entry each, by name.</summary>
        public static IReadOnlyList<IncidentAssigneeDto> Eligible(IEnumerable<RecordedPerson> recorded, DateTimeOffset now)
            => recorded.Where(p => AssignableRoles.Contains(p.Role, StringComparer.Ordinal) && p.SeenAt >= now - RoleSeen && p.Subject.Length is > 0 and <= IncidentAssignmentEndpoints.MaxSubject && p.Subject is not ("me" or "none"))
                .GroupBy(p => p.Subject, StringComparer.Ordinal)
                .Select(g => new IncidentAssigneeDto(g.Key, DisplayName(g.Select(p => p.Name).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)), g.Key)))
                .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Subject, StringComparer.Ordinal).ToList();

        /// <summary>
        /// The person to assign for <paramref name="requested"/>: the caller (who needs no directory), or an eligible one; null when not assignable.
        /// With no people (the inbox is off) only the caller is.
        /// </summary>
        public static IncidentAssigneeDto? Resolve(string requested, string? callerSubject, string callerName, IReadOnlyList<IncidentAssigneeDto> eligible)
        {
            if (callerSubject is not null && string.Equals(requested, callerSubject, StringComparison.Ordinal))
            {
                return new IncidentAssigneeDto(callerSubject, callerName);
            }
            return eligible.FirstOrDefault(p => string.Equals(p.Subject, requested, StringComparison.Ordinal));
        }

        /// <summary>The name to show, bounded as incident text is; the subject when the person has none.</summary>
        public static string DisplayName(string? name, string subject)
            => ChangeSanitizer.Text(name, IncidentAssignmentEndpoints.MaxName) is { Length: > 0 } clean ? clean : ChangeSanitizer.Text(subject, IncidentAssignmentEndpoints.MaxName);
    }

    /// <summary>
    /// Assigning an incident (<c>PUT /incidents/{id}/assignee</c>, operator or admin, judged from the caller's current token) and the people to choose from
    /// (<c>GET /incidents/assignees</c>). Every change writes an audit record (<c>incident.assign</c>) and an event on the incident's own record in one
    /// transaction, under the incident's row lock. A resolved incident is not assigned (409); the same assignee again changes nothing.
    /// </summary>
    public static class IncidentAssignmentEndpoints
    {
        public const int MaxSubject = 256;
        public const int MaxName = 200;
        private const int MaxPeople = 500;

        public static RouteGroupBuilder MapIncidentAssignmentEndpoints(this RouteGroupBuilder tenant)
        {
            tenant.MapGet("/incidents/assignees", AssigneesAsync);
            tenant.MapPut("/incidents/{incidentId:guid}/assignee", AssignAsync);
            return tenant;
        }

        /// <summary>The caller's sign-in subject (<c>sub</c>), or null for a token with none or a program's token (never a person to assign).</summary>
        internal static string? SubjectOf(ClaimsPrincipal user, AuthOptions auth)
            => !auth.IsMachine(user) && user.FindFirstValue("sub") is { Length: > 0 and <= MaxSubject } subject ? subject : null;

        /// <summary>The caller's name to show: the one the inbox would record (the configured <c>Auth:NameClaim</c>), else the token's <c>name</c>.</summary>
        private static string NameOf(ClaimsPrincipal user, string subject, string nameClaim)
            => IncidentAssignment.DisplayName(user.FindFirstValue(nameClaim) ?? user.FindFirstValue("name") ?? user.Identity?.Name, subject);

        /// <summary>
        /// The people the inbox recorded for this deployment's tenant who may be named, newest sign-in rules applied; empty with the inbox off (only the caller
        /// can then be assigned). Read from the pipeline's own tables, of the deployment's tenant only.
        /// </summary>
        private static async Task<IReadOnlyList<IncidentAssigneeDto>> PeopleAsync(IServiceProvider services, DateTimeOffset now, CancellationToken ct)
        {
            if (!services.GetRequiredService<IOptions<PlatformNotificationsOptions>>().Value.Inbox.Enabled
                || services.GetService<NotificationsHosting>()?.EmbeddedTenantId is not { } tenant
                || services.GetService<NotificationsDbContext>() is not { } db)
            {
                return [];
            }
            var since = now - IncidentAssignment.RoleSeen;
            var rows = await (from r in db.SubscriberRoles.AsNoTracking()
                              join s in db.Subscribers.AsNoTracking() on r.SubscriberId equals s.Id
                              where r.TenantId == tenant && s.TenantId == tenant && s.Source == InboxPeople.OidcSource
                                  && IncidentAssignment.AssignableRoles.Contains(r.Role) && r.SeenAt >= since
                              orderby s.Name
                              select new RecordedPerson(s.ExternalId, s.Name, r.Role, r.SeenAt)).Take(MaxPeople).ToListAsync(ct);
            return IncidentAssignment.Eligible(rows, now);
        }

        private static async Task<IResult> AssigneesAsync(Guid tenantId, HttpContext http, TimeProvider clock, CancellationToken ct)
        {
            if (!http.User.IsInRole(Roles.Operator) && !http.User.IsInRole(Roles.Admin))
            {
                return Mutation.Problem(StatusCodes.Status403Forbidden, "Forbidden", $"This needs the {Roles.Operator} or {Roles.Admin} role.");
            }
            return Results.Ok(await PeopleAsync(http.RequestServices, clock.GetUtcNow(), ct));
        }

        private static async Task<IResult> AssignAsync(Guid tenantId, Guid incidentId, IncidentAssigneeRequest? request, HttpContext http, PlatformDbContext db, TimeProvider clock,
            IPlatformEventPublisher events, CancellationToken ct)
        {
            var mutation = new Mutation(http, db, tenantId, "incident.assign", "incident");
            if (await mutation.RequireAsync(incidentId.ToString(), ct, Roles.Operator, Roles.Admin) is { } denied) return denied;
            if (request is null) return Mutation.Invalid(["A body is required."]);
            var requested = request.Subject;
            if (requested is not null && (requested.Length == 0 || requested.Length > MaxSubject || requested.Any(char.IsControl)))
            {
                return Mutation.Invalid(["subject is a person's subject, or null to unassign."]);
            }
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            if (!await IncidentEndpoints.LockRowAsync(db, tenantId, incidentId, ct)) return Mutation.Problem(StatusCodes.Status404NotFound, "Incident not found", "No such incident.");
            var incident = await db.Incidents.SingleAsync(i => i.TenantId == tenantId && i.Id == incidentId, ct);
            if (incident.State == IncidentState.Resolved)
            {
                mutation.Audit(AuditOutcome.Failed, incidentId.ToString(), new() { ["reason"] = "resolved" });
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return Mutation.Problem(StatusCodes.Status409Conflict, "Incident is resolved", "A resolved incident is not assigned: reopen it first.");
            }
            IncidentAssigneeDto? assignee = null;
            if (requested is not null)
            {
                var auth = http.RequestServices.GetRequiredService<IOptions<AuthOptions>>().Value;
                var callerSubject = SubjectOf(http.User, auth);
                // "me" is the caller (the Console doesn't read its own token), as for the list filter.
                if (requested == "me" && callerSubject is not null) requested = callerSubject;
                var people = callerSubject is not null && requested == callerSubject ? [] : await PeopleAsync(http.RequestServices, clock.GetUtcNow(), ct);
                assignee = IncidentAssignment.Resolve(requested, callerSubject, callerSubject is null ? "" : NameOf(http.User, callerSubject, auth.EffectiveNameClaim), people);
                if (assignee is null)
                {
                    mutation.Audit(AuditOutcome.Failed, incidentId.ToString(), new() { ["reason"] = "not_assignable" });
                    await db.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    return Mutation.Invalid(["That person can't be assigned: an incident is assigned to yourself or to an operator or admin who signed in to the Console in the last 30 days."]);
                }
            }
            if (string.Equals(incident.AssigneeSubject, assignee?.Subject, StringComparison.Ordinal))
            {
                await transaction.CommitAsync(ct);
                return Results.Ok(IncidentEndpoints.ToSummary(incident));
            }
            var now = clock.GetUtcNow();
            incident.AssigneeSubject = assignee?.Subject;
            incident.AssigneeName = assignee?.Name;
            incident.AssignedAt = assignee is null ? null : now;
            incident.UpdatedAt = now;
            db.IncidentEvents.Add(new IncidentEvent
            {
                TenantId = tenantId, IncidentId = incidentId, At = now, Actor = mutation.Actor, Type = IncidentEventTypes.Assigned,
                AssigneeSubject = assignee?.Subject, Text = assignee?.Name,
            });
            mutation.Audit(AuditOutcome.Succeeded, incidentId.ToString(), new() { ["assignee"] = assignee?.Subject ?? "none" });
            await db.SaveChangesAsync(ct);
            await IncidentEndpoints.EmitAsync(events, tenantId, incidentId, "assigned", incident.State, now, ct);
            await transaction.CommitAsync(ct);
            return Results.Ok(IncidentEndpoints.ToSummary(incident));
        }
    }
}
