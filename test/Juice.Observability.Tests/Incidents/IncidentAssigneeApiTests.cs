using System.Net;
using System.Text;
using System.Text.Json;
using Juice.Notifications.Data;
using Juice.Notifications.Inbox;
using Juice.Observability.Api.Endpoints;
using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ApiFactory = Juice.Observability.Tests.ApiTests.ApiFactory;

namespace Juice.Observability.Tests.Incidents
{
    /// <summary>
    /// Hardening H1 slice B (W-30): who can assign an incident, to whom, and what it leaves behind. The caller's authority is the token's roles (W-21);
    /// the people of the inbox only decide who can be named.
    /// </summary>
    public class IncidentAssigneeApiTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

        // ── Pure ─────────────────────────────────────────────────────────────────

        [Fact]
        public void Assignable_self_or_recorded_operator_admin_within_30d()
        {
            var seen = Now.AddDays(-3);
            var recorded = new RecordedPerson[]
            {
                new("op-1", "Olga", "operator", seen),
                new("ad-1", "Adam", "admin", Now.AddDays(-29)),
                new("ad-1", "Adam", "viewer", seen),                    // one entry per person
                new("old-1", "Old", "operator", Now.AddDays(-31)),      // seen too long ago
                new("vw-1", "Vera", "viewer", seen),                    // a role that can't be named
                new("", "Nobody", "admin", seen),
            };
            var eligible = IncidentAssignment.Eligible(recorded, Now);

            Assert.Equal(["ad-1", "op-1"], eligible.Select(p => p.Subject));
            Assert.Equal("Olga", eligible.Single(p => p.Subject == "op-1").Name);

            // The caller needs no directory; anyone else must be on it.
            Assert.Equal(new IncidentAssigneeDto("me-1", "Me"), IncidentAssignment.Resolve("me-1", "me-1", "Me", []));
            Assert.Equal("Olga", IncidentAssignment.Resolve("op-1", "me-1", "Me", eligible)!.Name);
            Assert.Null(IncidentAssignment.Resolve("old-1", "me-1", "Me", eligible));
            Assert.Null(IncidentAssignment.Resolve("vw-1", "me-1", "Me", eligible));
            Assert.Null(IncidentAssignment.Resolve("op-1", null, "", []));   // inbox off: only the caller
            Assert.Null(IncidentAssignment.Resolve("me-1", null, "", eligible));   // a token with no subject can't be assigned to itself
            Assert.Equal("op-1", IncidentAssignment.Eligible([new("op-1", null, "operator", seen)], Now).Single().Name);   // no name: the subject shows
        }

        // ── Host ─────────────────────────────────────────────────────────────────

        private sealed record Host(ScratchDatabase Database, ApiFactory Factory, HttpClient Client, Caller Viewer, Caller Operator, Caller Admin, Guid Tenant, string OperatorSubject, string AdminSubject, string ViewerSubject) : IAsyncDisposable
        {
            public string Incidents => $"/api/v1/tenants/{Tenant}/incidents";

            public async ValueTask DisposeAsync()
            {
                Client.Dispose();
                await Factory.DisposeAsync();
            }
        }

        private static string SubjectOf(string token)
        {
            var payload = token.Split('.')[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var document = JsonDocument.Parse(Convert.FromBase64String(payload));
            return document.RootElement.GetProperty("sub").GetString()!;
        }

        private static async Task<Host> StartAsync(ScratchDatabase database, bool inbox = true)
        {
            var settings = inbox ? InboxHostTests.On() : new Dictionary<string, string>(ProducerAdapterTests.Quiet());
            // The notice worker waits: these tests look at the assignment, not at its notice.
            settings["Incidents:Notifications:PollInterval"] = "01:00:00";
            var factory = new ApiFactory(database, settings: settings);
            var client = factory.CreateClient();
            var (viewer, @operator, admin, tenant) = await Caller.AllAsync(client, database);
            return new Host(database, factory, client, viewer, @operator, admin, tenant, SubjectOf(await LocalStack.TokenAsync("erin")), SubjectOf(await LocalStack.TokenAsync("alice")),
                SubjectOf(await LocalStack.TokenAsync("victor")));
        }

        /// <summary>A person the inbox recorded for the deployment's tenant, with one role seen at <paramref name="seen"/>.</summary>
        private static async Task RecordAsync(Host host, string subject, string name, string role, DateTimeOffset seen, Guid? pipelineTenant = null)
        {
            await using var scope = host.Factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<NotificationsDbContext>();
            var tenant = pipelineTenant ?? InboxHostTests.Tenant;
            var person = new Subscriber { TenantId = tenant, Source = InboxPeople.OidcSource, ExternalId = subject, Name = name };
            db.Subscribers.Add(person);
            db.SubscriberRoles.Add(new SubscriberRole { TenantId = tenant, SubscriberId = person.Id, Role = role, SeenAt = seen });
            await db.SaveChangesAsync(Ct);
        }

        private static async Task<Guid> OpenAsync(Host host, string title = "Checkout is failing")
            => (await Caller.JsonAsync(await host.Operator.PostAsync(host.Incidents, new { title }))).GetProperty("id").GetGuid();

        private static string Assignee(Guid id) => $"/incidents/{id}/assignee";

        private static Task<HttpResponseMessage> AssignAsync(Host host, Caller caller, Guid id, string? subject)
            => caller.PutAsync($"{host.Incidents}/{id}/assignee", new { subject });

        // ── Assign ───────────────────────────────────────────────────────────────

        [Fact]
        public async Task Assign_audited_event_and_summary_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await StartAsync(database);
            var id = await OpenAsync(host);

            var assigned = await Caller.JsonAsync(await AssignAsync(host, host.Operator, id, host.OperatorSubject));

            Assert.Equal((host.OperatorSubject, "erin"), (assigned.GetProperty("assignee").GetProperty("subject").GetString(), assigned.GetProperty("assignee").GetProperty("name").GetString()));
            Assert.Equal(JsonValueKind.String, assigned.GetProperty("assignedAt").ValueKind);
            var detail = await Caller.JsonAsync(await host.Viewer.GetAsync($"{host.Incidents}/{id}"));
            Assert.Equal("erin", detail.GetProperty("incident").GetProperty("assignee").GetProperty("name").GetString());
            var events = detail.GetProperty("events").EnumerateArray().ToList();
            var evt = events.Single(e => e.GetProperty("type").GetString() == "assigned");
            Assert.Equal(("erin", "erin"), (evt.GetProperty("actor").GetString(), evt.GetProperty("text").GetString()));

            await using var db = database.Context();
            var audit = await db.AuditRecords.AsNoTracking().SingleAsync(a => a.Operation == "incident.assign" && a.Outcome == AuditOutcome.Succeeded, Ct);
            Assert.Equal((id.ToString(), host.OperatorSubject), (audit.TargetId, audit.Metadata["assignee"]));

            // Unassigning is an event too, with no name.
            var unassigned = await Caller.JsonAsync(await AssignAsync(host, host.Operator, id, null));
            Assert.Equal(JsonValueKind.Null, unassigned.GetProperty("assignee").ValueKind);
            Assert.Equal(2, await db.IncidentEvents.CountAsync(e => e.IncidentId == id && e.Type == IncidentEventTypes.Assigned, Ct));
        }

        [Fact]
        public async Task Assign_me_is_the_caller_even_with_the_inbox_off_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await StartAsync(database, inbox: false);
            var id = await OpenAsync(host);

            var assigned = await Caller.JsonAsync(await AssignAsync(host, host.Operator, id, "me"));

            Assert.Equal((host.OperatorSubject, "erin"), (assigned.GetProperty("assignee").GetProperty("subject").GetString(), assigned.GetProperty("assignee").GetProperty("name").GetString()));
            Assert.Equal(HttpStatusCode.OK, (await AssignAsync(host, host.Operator, id, "me")).StatusCode);   // the same person: no second event
            await using var db = database.Context();
            Assert.Equal(1, await db.IncidentEvents.CountAsync(e => e.IncidentId == id && e.Type == IncidentEventTypes.Assigned, Ct));
        }

        [Fact]
        public async Task Same_assignee_no_new_event_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await StartAsync(database);
            var id = await OpenAsync(host);

            Assert.Equal(HttpStatusCode.OK, (await AssignAsync(host, host.Operator, id, host.OperatorSubject)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await AssignAsync(host, host.Operator, id, host.OperatorSubject)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await AssignAsync(host, host.Operator, id, null)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await AssignAsync(host, host.Operator, id, null)).StatusCode);   // none to none

            await using var db = database.Context();
            Assert.Equal(2, await db.IncidentEvents.CountAsync(e => e.IncidentId == id && e.Type == IncidentEventTypes.Assigned, Ct));
        }

        [Fact]
        public async Task Viewer_assign_403_audited_denied_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await StartAsync(database);
            var id = await OpenAsync(host);

            Assert.Equal(HttpStatusCode.Forbidden, (await AssignAsync(host, host.Viewer, id, host.ViewerSubject)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await host.Viewer.GetAsync($"{host.Incidents}/assignees")).StatusCode);

            await using var db = database.Context();
            var audit = await db.AuditRecords.AsNoTracking().SingleAsync(a => a.Operation == "incident.assign", Ct);
            Assert.Equal((AuditOutcome.Denied, "role"), (audit.Outcome, audit.Metadata["reason"]));
            Assert.Null((await db.Incidents.AsNoTracking().SingleAsync(i => i.Id == id, Ct)).AssigneeSubject);
        }

        [Fact]
        public async Task Admin_demoted_since_token_refresh_403_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await StartAsync(database);
            var id = await OpenAsync(host);
            // The inbox recorded this person as an admin (seen a day ago); their token now says viewer. What they may do is the token's, not the record's.
            await RecordAsync(host, host.ViewerSubject, "victor", "admin", DateTimeOffset.UtcNow.AddDays(-1));

            Assert.Equal(HttpStatusCode.Forbidden, (await AssignAsync(host, host.Viewer, id, host.ViewerSubject)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await AssignAsync(host, host.Viewer, id, null)).StatusCode);
        }

        [Fact]
        public async Task Assign_viewer_or_expired_role_or_unknown_400_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await StartAsync(database);
            var id = await OpenAsync(host);
            await RecordAsync(host, "viewer-subject", "Vera", "viewer", DateTimeOffset.UtcNow);
            await RecordAsync(host, "expired-subject", "Old", "operator", DateTimeOffset.UtcNow.AddDays(-31));
            await RecordAsync(host, host.AdminSubject, "alice", "admin", DateTimeOffset.UtcNow.AddDays(-2));

            foreach (var subject in new[] { "viewer-subject", "expired-subject", "unknown-subject" })
            {
                Assert.Equal(HttpStatusCode.BadRequest, (await AssignAsync(host, host.Operator, id, subject)).StatusCode);
            }
            var people = await Caller.JsonAsync(await host.Operator.GetAsync($"{host.Incidents}/assignees"));
            Assert.Equal([host.AdminSubject], people.EnumerateArray().Select(p => p.GetProperty("subject").GetString()));

            var named = await Caller.JsonAsync(await AssignAsync(host, host.Operator, id, host.AdminSubject));
            Assert.Equal("alice", named.GetProperty("assignee").GetProperty("name").GetString());
            await using var db = database.Context();
            Assert.Equal(3, (await db.AuditRecords.AsNoTracking().Where(a => a.Operation == "incident.assign" && a.Outcome == AuditOutcome.Failed).ToListAsync(Ct)).Count(a => a.Metadata["reason"] == "not_assignable"));
        }

        [Fact]
        public async Task People_of_another_tenant_are_not_listed_or_assignable_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await StartAsync(database);
            var id = await OpenAsync(host);
            // An operator the inbox recorded under some other tenant of the notifications tables (not this deployment's): they match nothing here.
            await RecordAsync(host, "foreign-operator", "Mallory", "operator", DateTimeOffset.UtcNow, pipelineTenant: Guid.CreateVersion7());
            await RecordAsync(host, host.AdminSubject, "alice", "admin", DateTimeOffset.UtcNow);

            var people = await Caller.JsonAsync(await host.Operator.GetAsync($"{host.Incidents}/assignees"));
            Assert.Equal([host.AdminSubject], people.EnumerateArray().Select(p => p.GetProperty("subject").GetString()));
            Assert.Equal(HttpStatusCode.BadRequest, (await AssignAsync(host, host.Operator, id, "foreign-operator")).StatusCode);
            // And the platform's route of another tenant never reaches the list.
            Assert.Equal(HttpStatusCode.Forbidden, (await host.Operator.GetAsync($"/api/v1/tenants/{Guid.CreateVersion7()}/incidents/assignees")).StatusCode);
        }

        [Fact]
        public async Task Inbox_off_only_self_assign_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await StartAsync(database, inbox: false);
            var id = await OpenAsync(host);

            Assert.Equal(HttpStatusCode.BadRequest, (await AssignAsync(host, host.Operator, id, host.AdminSubject)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await AssignAsync(host, host.Operator, id, host.OperatorSubject)).StatusCode);
            Assert.Empty((await Caller.JsonAsync(await host.Operator.GetAsync($"{host.Incidents}/assignees"))).EnumerateArray());
        }

        [Fact]
        public async Task Other_tenant_route_403_other_tenant_incident_404_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await StartAsync(database);
            Guid theirs, theirIncident;
            await using (var db = database.Context())
            {
                var other = new PlatformTenant { Key = $"other-{Guid.NewGuid():N}", DisplayName = "Other" };
                var incident = new Incident { TenantId = other.Id, Title = "Theirs", CreatedBy = "x", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
                db.AddRange(other, incident);
                await db.SaveChangesAsync(Ct);
                (theirs, theirIncident) = (other.Id, incident.Id);
            }

            // Their route: the caller isn't of that tenant. Their incident on the caller's route: not found.
            Assert.Equal(HttpStatusCode.Forbidden, (await host.Operator.PutAsync($"/api/v1/tenants/{theirs}/incidents/{theirIncident}/assignee", new { subject = host.OperatorSubject })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await AssignAsync(host, host.Operator, theirIncident, host.OperatorSubject)).StatusCode);
            await using var check = database.Context();
            Assert.Null((await check.Incidents.AsNoTracking().SingleAsync(i => i.Id == theirIncident, Ct)).AssigneeSubject);
        }

        [Fact]
        public async Task Assign_resolved_409_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await StartAsync(database);
            var id = await OpenAsync(host);
            (await host.Operator.PostAsync($"{host.Incidents}/{id}/transitions", new { to = "resolved", comment = "fixed" })).EnsureSuccessStatusCode();

            Assert.Equal(HttpStatusCode.Conflict, (await AssignAsync(host, host.Operator, id, host.OperatorSubject)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await AssignAsync(host, host.Operator, id, null)).StatusCode);
            await using var db = database.Context();
            Assert.Equal(0, await db.IncidentEvents.CountAsync(e => e.IncidentId == id && e.Type == IncidentEventTypes.Assigned, Ct));
        }

        [Fact]
        public async Task Concurrent_assigns_serialised_last_wins_two_events_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await StartAsync(database);
            var id = await OpenAsync(host);
            await RecordAsync(host, host.AdminSubject, "alice", "admin", DateTimeOffset.UtcNow);

            var responses = await Task.WhenAll(AssignAsync(host, host.Operator, id, host.OperatorSubject), AssignAsync(host, host.Operator, id, host.AdminSubject));

            Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
            await using var db = database.Context();
            var events = await db.IncidentEvents.AsNoTracking().Where(e => e.IncidentId == id && e.Type == IncidentEventTypes.Assigned).OrderBy(e => e.At).ToListAsync(Ct);
            Assert.Equal(2, events.Count);
            // Whichever came last is the assignee, and the event that says so is the later one.
            Assert.Equal(events[^1].AssigneeSubject, (await db.Incidents.AsNoTracking().SingleAsync(i => i.Id == id, Ct)).AssigneeSubject);
        }

        [Fact]
        public async Task Reopen_racing_purge_404_or_reopened_never_500_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await StartAsync(database);
            for (var round = 0; round < 5; round++)
            {
                var id = await OpenAsync(host, $"Round {round}");
                (await host.Operator.PostAsync($"{host.Incidents}/{id}/transitions", new { to = "resolved", comment = "fixed" })).EnsureSuccessStatusCode();
                var reopen = host.Operator.PostAsync($"{host.Incidents}/{id}/transitions", new { to = "investigating", comment = "back" });
                // What retention does, from another connection: delete the incident (its events and links go with it).
                var purge = Task.Run(async () =>
                {
                    await using var db = database.Context();
                    return await db.Incidents.Where(i => i.Id == id).ExecuteDeleteAsync(Ct);
                }, Ct);

                var response = await reopen;
                await purge;

                Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound, $"round {round}: {(int)response.StatusCode}");
                // And an assignment racing the delete is as clean.
                var assign = await AssignAsync(host, host.Operator, id, host.OperatorSubject);
                Assert.True(assign.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound or HttpStatusCode.Conflict, $"round {round}: {(int)assign.StatusCode}");
            }
        }

        // ── List ─────────────────────────────────────────────────────────────────

        [Fact]
        public async Task Mine_and_none_filter_the_list_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await StartAsync(database);
            var (mine, unassigned, other) = (await OpenAsync(host, "Mine"), await OpenAsync(host, "Nobody's"), await OpenAsync(host, "Alice's"));
            await RecordAsync(host, host.AdminSubject, "alice", "admin", DateTimeOffset.UtcNow);
            (await AssignAsync(host, host.Operator, mine, host.OperatorSubject)).EnsureSuccessStatusCode();
            (await AssignAsync(host, host.Operator, other, host.AdminSubject)).EnsureSuccessStatusCode();

            async Task<List<Guid>> ListAsync(Caller caller, string query)
                => (await Caller.JsonAsync(await caller.GetAsync($"{host.Incidents}?{query}"))).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();

            Assert.Equal([mine], await ListAsync(host.Operator, "assignee=me"));
            Assert.Equal([unassigned], await ListAsync(host.Operator, "assignee=none"));
            Assert.Equal([other], await ListAsync(host.Operator, $"assignee={host.AdminSubject}"));
            Assert.Equal([other], await ListAsync(host.Admin, "assignee=me"));
            Assert.Empty(await ListAsync(host.Viewer, "assignee=me"));
            Assert.Equal(3, (await ListAsync(host.Viewer, "")).Count);
        }

        // ── Timeline ─────────────────────────────────────────────────────────────

        [Fact]
        public async Task Timeline_shows_incident_events_in_window_and_service_filter_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await StartAsync(database);
            var now = DateTimeOffset.UtcNow;
            Guid orders, other, alert;
            await using (var db = database.Context())
            {
                var production = new DeploymentEnvironment { TenantId = host.Tenant, Key = "production", Type = EnvironmentType.Production, FirstSeen = now, LastSeen = now };
                Service NewService(string name) => new() { TenantId = host.Tenant, Namespace = "shop", Name = name, FirstSeen = now, LastSeen = now };
                var (ordersService, shipping) = (NewService("orders"), NewService("shipping"));
                var rule = new Rule { TenantId = host.Tenant, Key = "orders-errors", Name = "Orders errors", Template = RuleTemplate.ErrorRate, Severity = AlertSeverity.Critical, Definition = "{}", DefinitionHash = "h", LoadedAt = now };
                var firing = new Alert
                {
                    TenantId = host.Tenant, RuleId = rule.Id, DedupKey = "orders-errors|service:shop/orders@production", SubjectKey = "service:shop/orders@production", SubjectType = HealthSubject.Service,
                    SubjectId = ordersService.Id, EnvironmentId = production.Id, Severity = AlertSeverity.Critical, State = AlertState.Firing, BreachStartedAt = now, FiredAt = now, LastEvaluatedAt = now,
                };
                db.AddRange(production, ordersService, shipping, rule, firing);
                await db.SaveChangesAsync(Ct);
                (orders, other, alert) = (ordersService.Id, shipping.Id, firing.Id);
            }
            var withAlert = (await Caller.JsonAsync(await host.Operator.PostAsync(host.Incidents, new { title = "Orders are failing", alertIds = new[] { alert }, note = "SECRET-NOTE" }))).GetProperty("id").GetGuid();
            var without = await OpenAsync(host, "Unrelated outage");
            (await AssignAsync(host, host.Operator, withAlert, host.OperatorSubject)).EnsureSuccessStatusCode();
            (await host.Operator.PostAsync($"{host.Incidents}/{withAlert}/transitions", new { to = "resolved", comment = "SECRET-COMMENT" })).EnsureSuccessStatusCode();
            (await host.Operator.PostAsync($"{host.Incidents}/{withAlert}/notes", new { text = "SECRET-TEXT" })).EnsureSuccessStatusCode();
            var window = $"from={Uri.EscapeDataString(now.AddHours(-1).ToString("O"))}&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(1).ToString("O"))}";
            var root = $"/api/v1/tenants/{host.Tenant}/timeline";

            async Task<List<JsonElement>> EntriesAsync(string query)
                => (await Caller.JsonAsync(await host.Viewer.GetAsync($"{root}?{window}{query}"))).GetProperty("entries").EnumerateArray().Where(e => e.GetProperty("type").GetString() == "incident").ToList();

            var all = await EntriesAsync("");
            Assert.Equal(
                new[] { "Incident assigned to erin: Orders are failing", "Incident opened: Orders are failing", "Incident opened: Unrelated outage", "Incident resolved: Orders are failing" },
                all.Select(e => e.GetProperty("title").GetString()!).Order(StringComparer.Ordinal));
            Assert.Equal(withAlert, all.First(e => e.GetProperty("title").GetString()!.Contains("resolved")).GetProperty("id").GetGuid());
            Assert.DoesNotContain("SECRET", JsonSerializer.Serialize(all));   // never a note's or a comment's text

            // With a service, only the incidents that hold one of its alerts.
            Assert.All(await EntriesAsync($"&serviceId={orders}"), e => Assert.Equal(withAlert, e.GetProperty("id").GetGuid()));
            Assert.Equal(3, (await EntriesAsync($"&serviceId={orders}")).Count);
            Assert.Empty(await EntriesAsync($"&serviceId={other}"));
            Assert.Equal(3, (await EntriesAsync($"&serviceId={orders}&environment=production")).Count);
            Assert.Empty(await EntriesAsync($"&serviceId={orders}&environment=staging"));
            // Outside the window: none.
            var past = $"from={Uri.EscapeDataString(now.AddDays(-3).ToString("O"))}&to={Uri.EscapeDataString(now.AddDays(-2).ToString("O"))}";
            Assert.DoesNotContain((await Caller.JsonAsync(await host.Viewer.GetAsync($"{root}?{past}"))).GetProperty("entries").EnumerateArray(), e => e.GetProperty("type").GetString() == "incident");
            _ = without;
        }

        [Fact]
        public async Task Timeline_other_tenant_incidents_absent_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await StartAsync(database);
            var now = DateTimeOffset.UtcNow;
            await using (var db = database.Context())
            {
                var other = new PlatformTenant { Key = $"other-{Guid.NewGuid():N}", DisplayName = "Other" };
                var incident = new Incident { TenantId = other.Id, Title = "Theirs", CreatedBy = "x", CreatedAt = now, UpdatedAt = now };
                db.AddRange(other, incident, new IncidentEvent { TenantId = other.Id, IncidentId = incident.Id, At = now.AddMinutes(-5), Actor = "x", Type = IncidentEventTypes.Created, ToState = IncidentState.Open });
                await db.SaveChangesAsync(Ct);
            }
            var window = $"from={Uri.EscapeDataString(now.AddHours(-1).ToString("O"))}&to={Uri.EscapeDataString(now.AddMinutes(1).ToString("O"))}";

            var entries = (await Caller.JsonAsync(await host.Viewer.GetAsync($"/api/v1/tenants/{host.Tenant}/timeline?{window}"))).GetProperty("entries").EnumerateArray().ToList();

            Assert.DoesNotContain(entries, e => e.GetProperty("type").GetString() == "incident");
        }

        // ── The notice worker, in the host ───────────────────────────────────────

        [Fact]
        public async Task Pipeline_not_started_notices_wait_then_send_once_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            // A table in the way, so the pipeline's first migration fails: the host runs, and the pipeline's other services are not started, the notice worker among them.
            await using (var connection = new Npgsql.NpgsqlConnection(database.ConnectionString))
            {
                await connection.OpenAsync(Ct);
                await using var command = new Npgsql.NpgsqlCommand("CREATE SCHEMA notifications; CREATE TABLE notifications.applications (unrelated int);", connection);
                await command.ExecuteNonQueryAsync(Ct);
            }
            await using var factory = new ApiFactory(database);
            _ = factory.Server;
            var start = (Juice.Observability.Notifications.PipelineStart)factory.Services.GetRequiredService(typeof(Juice.Observability.Notifications.PipelineStart));

            Assert.NotNull(start.Failure);
            Assert.Contains(nameof(Juice.Observability.Notifications.Incidents.IncidentNoticeWorker), start.Skipped);
            // The events wait, unnoticed, for a pipeline that starts.
            using var client = factory.CreateClient();
            var (_, @operator, _, tenant) = await Caller.AllAsync(client, database);
            Assert.Equal(HttpStatusCode.Created, (await @operator.PostAsync($"/api/v1/tenants/{tenant}/incidents", new { title = "Waiting" })).StatusCode);
            await using var db = database.Context();
            Assert.All(await db.IncidentEvents.AsNoTracking().ToListAsync(Ct), e => Assert.Null(e.NoticedAt));
        }

        [Fact]
        public async Task Core_only_host_incident_notices_without_escalation_module_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var settings = InboxHostTests.On();
            settings["Modules:escalation:Internal"] = "false";   // nothing escalates: no module carries it
            settings["Incidents:Notifications:PollInterval"] = "00:00:01";
            await using var factory = new ApiFactory(database, settings: settings);
            using var client = factory.CreateClient();
            var (_, @operator, _, tenant) = await Caller.AllAsync(client, database);

            var id = (await Caller.JsonAsync(await @operator.PostAsync($"/api/v1/tenants/{tenant}/incidents", new { title = "Core only" }))).GetProperty("id").GetGuid();

            // The leased worker of the host sends it, with no escalation module.
            var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
            List<ProducerAdapterTests.Request> requests;
            do
            {
                await Task.Delay(500, Ct);
                requests = await ProducerAdapterTests.RequestsAsync(database);
            }
            while (!requests.Any(r => r.Type == Juice.Observability.Notifications.Incidents.IncidentTypes.Opened) && DateTimeOffset.UtcNow < deadline);
            var opened = Assert.Single(requests, r => r.Type == Juice.Observability.Notifications.Incidents.IncidentTypes.Opened);
            Assert.Equal($"incident:{id:D}", opened.Correlation);
            Assert.DoesNotContain(requests, r => r.Labels.ContainsKey("escalationPolicy"));
            await using var db = database.Context();
            Assert.All(await db.IncidentEvents.AsNoTracking().ToListAsync(Ct), e => Assert.NotNull(e.NoticedAt));
        }
    }
}
