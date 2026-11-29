using System.Diagnostics.Metrics;
using System.Text.Json;
using Juice.Notifications;
using Juice.Notifications.Types;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Notifications.Incidents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Tests.Incidents
{
    /// <summary>
    /// Hardening H1 slice B (W-30): the incident notices. The sender is driven by hand against a recording client, so what is checked is what the platform
    /// asks of the pipeline: the type, the key, the recipients, the data, and when it does not ask. One class, so its tests run one after another: the
    /// metric test reads a process-wide meter.
    /// </summary>
    public class IncidentNoticeTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

        private sealed class FixedClock : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => Now;
        }

        /// <summary>Accepts every request, keeping what it was sent; a hook can refuse one.</summary>
        internal sealed class RecordingClient(Func<NotificationToSend, int, Exception?>? refuse = null) : INotificationClient
        {
            private int _calls;
            public List<NotificationToSend> Sent { get; } = [];
            public int Calls => _calls;

            public Task<NotificationAccepted> SendAsync(NotificationToSend request, CancellationToken cancellationToken = default)
            {
                var call = Interlocked.Increment(ref _calls);
                if (refuse?.Invoke(request, call) is { } refusal)
                {
                    throw refusal;
                }
                lock (Sent)
                {
                    Sent.Add(request);
                }
                return Task.FromResult(new NotificationAccepted(Guid.NewGuid(), request.IdempotencyKey, 0, Now, false));
            }

            public Task<CorrelationState> AcknowledgeAsync(string correlationKey, string? by, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task<CorrelationState> ResolveAsync(string correlationKey, string? outcome, string? by, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task<CorrelationState> CancelAsync(string correlationKey, string? by, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task<CorrelationHold> HoldAsync(string correlationKey, string reason, string? by, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task<CorrelationHold> ReleaseAsync(string correlationKey, string? by, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        }

        private static IncidentNoticeSender Sender(PlatformDbContext db, INotificationClient client, IncidentNoticeOptions? options = null, bool inbox = false, TimeProvider? clock = null)
        {
            var console = new PlatformNotificationsOptions { ConsoleUrl = "https://console.example" };
            console.Inbox.Enabled = inbox;
            return new IncidentNoticeSender(client, db, Options.Create(new PlatformOptions { TenantKey = LocalStack.TenantKey }), Options.Create(console),
                Options.Create(options ?? new IncidentNoticeOptions()), clock ?? new FixedClock(), NullLogger<IncidentNoticeSender>.Instance);
        }

        /// <summary>An incident of the deployment's tenant with the events of its life; <c>noticed</c> is what the upgrade backfill did to them.</summary>
        private static async Task<(Incident Incident, IncidentEvent Created)> SeedAsync(ScratchDatabase database, Action<Incident>? change = null, bool noticed = false, DateTimeOffset? at = null,
            Action<Incident, List<IncidentEvent>>? events = null)
        {
            await using var db = database.Context();
            var tenant = (await db.Tenants.SingleAsync(Ct)).Id;
            var when = at ?? Now.AddSeconds(-10);
            var incident = new Incident { TenantId = tenant, Title = "Checkout is failing", Severity = AlertSeverity.Critical, State = IncidentState.Open, CreatedBy = "erin", CreatedAt = when, UpdatedAt = when };
            change?.Invoke(incident);
            var created = new IncidentEvent { TenantId = tenant, IncidentId = incident.Id, At = when, Actor = "erin", Type = IncidentEventTypes.Created, ToState = IncidentState.Open, Text = "SECRET-NOTE-TEXT" };
            var all = new List<IncidentEvent> { created };
            events?.Invoke(incident, all);
            foreach (var e in all)
            {
                e.NoticedAt = noticed ? Now : null;
            }
            db.Incidents.Add(incident);
            db.IncidentEvents.AddRange(all);
            await db.SaveChangesAsync(Ct);
            return (incident, created);
        }

        private static IncidentEvent StateEvent(Incident i, IncidentState from, IncidentState to, DateTimeOffset at, string text = "SECRET-COMMENT")
            => new() { TenantId = i.TenantId, IncidentId = i.Id, At = at, Actor = "erin", Type = IncidentEventTypes.State, FromState = from, ToState = to, Text = text };

        private static IncidentEvent AssignEvent(Incident i, string? subject, string? name, DateTimeOffset at)
            => new() { TenantId = i.TenantId, IncidentId = i.Id, At = at, Actor = "erin", Type = IncidentEventTypes.Assigned, AssigneeSubject = subject, Text = name };

        private static async Task<List<IncidentEvent>> EventsAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            return await db.IncidentEvents.AsNoTracking().OrderBy(e => e.At).ToListAsync(Ct);
        }

        // ── Pure ─────────────────────────────────────────────────────────────────

        [Fact]
        public void Notice_type_for_event()
        {
            Assert.Equal(IncidentTypes.Opened, IncidentNotices.TypeFor(IncidentEventTypes.Created, null, IncidentState.Open, null));
            Assert.Equal(IncidentTypes.Resolved, IncidentNotices.TypeFor(IncidentEventTypes.State, IncidentState.Mitigated, IncidentState.Resolved, null));
            Assert.Equal(IncidentTypes.Opened, IncidentNotices.TypeFor(IncidentEventTypes.State, IncidentState.Resolved, IncidentState.Investigating, null));   // a reopening
            Assert.Null(IncidentNotices.TypeFor(IncidentEventTypes.State, IncidentState.Open, IncidentState.Investigating, null));
            Assert.Null(IncidentNotices.TypeFor(IncidentEventTypes.State, IncidentState.Investigating, IncidentState.Mitigated, null));
            Assert.Equal(IncidentTypes.Assigned, IncidentNotices.TypeFor(IncidentEventTypes.Assigned, null, null, "sub-1"));
            Assert.Null(IncidentNotices.TypeFor(IncidentEventTypes.Assigned, null, null, null));   // unassigned
            Assert.Null(IncidentNotices.TypeFor(IncidentEventTypes.Note, null, null, null));
            Assert.Null(IncidentNotices.TypeFor(IncidentEventTypes.AlertAdded, null, null, null));
        }

        [Fact]
        public void Payload_has_no_note_text_or_subject()
        {
            var tenant = Guid.CreateVersion7();
            var incident = new Incident { TenantId = tenant, Title = "Checkout is failing", Severity = AlertSeverity.Critical, State = IncidentState.Investigating, CreatedBy = "erin",
                AssigneeSubject = "sub-secret-1", AssigneeName = "Erin" };
            var e = new IncidentEvent { TenantId = tenant, IncidentId = incident.Id, At = Now, Actor = "erin", Type = IncidentEventTypes.Assigned, AssigneeSubject = "sub-secret-1", Text = "Erin" };
            var withText = new IncidentEvent { TenantId = tenant, IncidentId = incident.Id, At = Now, Actor = "erin", Type = IncidentEventTypes.Created, Text = "SECRET-NOTE-TEXT" };

            foreach (var evt in new[] { e, withText })
            {
                var json = IncidentNotices.Payload("incident.assigned", "tenant-key", incident, evt, "Erin", "https://console.example/incidents/x").GetRawText();
                Assert.DoesNotContain("SECRET-NOTE-TEXT", json);
                Assert.DoesNotContain("sub-secret-1", json);
                Assert.Contains("\"assignee\":\"Erin\"", json);
                Assert.Contains("\"title\":\"Checkout is failing\"", json);
            }
        }

        [Fact]
        public void Stale_when_the_incident_moved_on()
        {
            var tenant = Guid.CreateVersion7();
            Incident At(IncidentState state, string? assignee = null) => new() { TenantId = tenant, Title = "t", CreatedBy = "x", State = state, AssigneeSubject = assignee };
            var created = new IncidentEvent { TenantId = tenant, At = Now, Actor = "x", Type = IncidentEventTypes.Created, ToState = IncidentState.Open };
            Assert.False(IncidentNotices.IsStale(created, At(IncidentState.Investigating)));   // still worth telling it opened
            Assert.True(IncidentNotices.IsStale(created, At(IncidentState.Resolved)));
            var resolved = new IncidentEvent { TenantId = tenant, At = Now, Actor = "x", Type = IncidentEventTypes.State, FromState = IncidentState.Open, ToState = IncidentState.Resolved };
            Assert.False(IncidentNotices.IsStale(resolved, At(IncidentState.Resolved)));
            Assert.True(IncidentNotices.IsStale(resolved, At(IncidentState.Investigating)));   // reopened since
            var assigned = new IncidentEvent { TenantId = tenant, At = Now, Actor = "x", Type = IncidentEventTypes.Assigned, AssigneeSubject = "a" };
            Assert.False(IncidentNotices.IsStale(assigned, At(IncidentState.Open, "a")));
            Assert.True(IncidentNotices.IsStale(assigned, At(IncidentState.Open, "b")));
            Assert.True(IncidentNotices.IsStale(assigned, At(IncidentState.Open)));
        }

        [Fact]
        public void Options_out_of_range_refuse_start_naming_key()
        {
            Assert.Empty(new IncidentNoticeOptions().Problems());
            Assert.Contains("Incidents:Notifications:PollInterval", Assert.Single(new IncidentNoticeOptions { PollInterval = TimeSpan.FromMilliseconds(10) }.Problems()));
            Assert.Contains("Incidents:Notifications:MaxAge", Assert.Single(new IncidentNoticeOptions { MaxAge = TimeSpan.Zero }.Problems()));
            Assert.Contains("Incidents:Notifications:Batch", Assert.Single(new IncidentNoticeOptions { Batch = 0 }.Problems()));
        }

        [Fact]
        public void Notice_item_has_no_actions_bell_cannot_change_incident()
        {
            var types = IncidentTypes.All().ToList();
            Assert.Equal([IncidentTypes.Opened, IncidentTypes.Assigned, IncidentTypes.Resolved], types.Select(t => t.Key));
            foreach (var type in types)
            {
                Assert.Null(type.Actions);   // W-21: nothing in the bell can change an incident
                Assert.True(type.ExternalRecipients);
                Assert.Equal("incidents", type.Category);
                // Send-only: no escalate step, and no policy label to escalate by.
                Assert.Equal(TypeRules.SendOnlyWorkflow, type.Workflow!.Value.GetRawText());
                Assert.DoesNotContain("escalat", type.Workflow!.Value.GetRawText(), StringComparison.OrdinalIgnoreCase);
            }
        }

        // ── Sending ──────────────────────────────────────────────────────────────

        [Fact]
        public async Task Open_assign_resolve_send_one_notice_each_with_idempotency_key_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (incident, created) = await SeedAsync(database, events: (i, all) =>
            {
                all.Add(AssignEvent(i, "sub-1", "Erin", Now.AddSeconds(-8)));
                all.Add(StateEvent(i, IncidentState.Open, IncidentState.Investigating, Now.AddSeconds(-5)));
                all.Add(StateEvent(i, IncidentState.Investigating, IncidentState.Resolved, Now.AddSeconds(-2)));
            }, change: i => { i.State = IncidentState.Resolved; i.AssigneeSubject = "sub-1"; i.AssigneeName = "Erin"; i.ResolvedAt = Now; });
            var client = new RecordingClient();
            await using var db = database.Context();

            var claimed = await Sender(db, client).RunOnceAsync(Ct);

            // The created notice is stale: the incident is resolved now, and its resolve has its own notice. The move to Investigating has none.
            Assert.Equal(4, claimed);
            Assert.Equal([IncidentTypes.Assigned, IncidentTypes.Resolved], client.Sent.Select(r => r.Type));
            var assigned = client.Sent[0];
            Assert.Equal($"incident:{incident.Id:D}", assigned.CorrelationKey);
            Assert.Equal("Erin", assigned.Data!.Value.GetProperty("incident").GetProperty("assignee").GetString());
            Assert.Equal($"https://console.example/incidents/{incident.Id}", assigned.Links!["self"]);
            Assert.All(await EventsAsync(database), e => Assert.NotNull(e.NoticedAt));
            Assert.Equal(0, await Sender(db, client).RunOnceAsync(Ct));   // nothing again
            Assert.Equal(2, client.Calls);
            Assert.Contains(client.Sent, r => r.IdempotencyKey.StartsWith("incident-event:", StringComparison.Ordinal) && r.IdempotencyKey.Length == "incident-event:".Length + 32);
            Assert.DoesNotContain("SECRET", string.Join(' ', client.Sent.Select(r => r.Data!.Value.GetRawText())));
            _ = created;
        }

        [Fact]
        public async Task Each_event_of_a_fresh_incident_sends_one_notice_with_its_key_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (incident, created) = await SeedAsync(database);
            var client = new RecordingClient();
            await using var db = database.Context();

            await Sender(db, client).RunOnceAsync(Ct);

            var request = Assert.Single(client.Sent);
            Assert.Equal((IncidentTypes.Opened, $"incident-event:{created.Id:N}", $"incident:{incident.Id:D}"), (request.Type, request.IdempotencyKey, request.CorrelationKey));
            Assert.Equal(created.At, request.OccurredAt);
            Assert.Equal("incident.opened", request.Labels!["event"]);
            Assert.Null(request.Recipients);   // inbox off: the routes the request matches
            var data = request.Data!.Value;
            Assert.Equal("incident.opened", data.GetProperty("type").GetString());
            Assert.Equal(LocalStack.TenantKey, data.GetProperty("tenant").GetString());
            Assert.Equal(("Checkout is failing", "critical", "Open"), (data.GetProperty("incident").GetProperty("title").GetString(), data.GetProperty("incident").GetProperty("severity").GetString(),
                data.GetProperty("incident").GetProperty("state").GetString()));
            Assert.Equal("erin", data.GetProperty("actor").GetString());
        }

        [Fact]
        public async Task Inbox_on_sends_to_the_routes_and_the_configured_roles_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await SeedAsync(database);
            var client = new RecordingClient();
            await using var db = database.Context();

            await Sender(db, client, inbox: true).RunOnceAsync(Ct);

            var recipients = Assert.Single(client.Sent).Recipients!;
            Assert.Equal([RecipientKinds.Route, RecipientKinds.Role, RecipientKinds.Role], recipients.Select(r => r.Kind));
            Assert.Equal(["operator", "admin"], recipients.Where(r => r.Kind == RecipientKinds.Role).Select(r => r.Id));
        }

        [Fact]
        public async Task Role_recipients_refused_resent_routes_only_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await SeedAsync(database);
            var client = new RecordingClient((request, call) => call == 1
                ? new NotificationRefusedException(ErrorCodes.RecipientNotAllowed, "roles refused",
                    [new NotificationFieldError("/recipients/1", "no inbox"), new NotificationFieldError("/recipients/2", "no inbox")])
                : null);
            await using var db = database.Context();

            await Sender(db, client, inbox: true).RunOnceAsync(Ct);

            Assert.Equal(2, client.Calls);
            var sent = Assert.Single(client.Sent);
            Assert.Equal([RecipientKinds.Route], sent.Recipients!.Select(r => r.Kind));
            Assert.All(await EventsAsync(database), e => Assert.NotNull(e.NoticedAt));
        }

        [Fact]
        public async Task Worker_crash_after_send_before_mark_resends_same_key_pipeline_dedups_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await SeedAsync(database);
            var client = new RecordingClient();
            await using (var db = database.Context())
            {
                await Sender(db, client).RunOnceAsync(Ct);
            }
            // The mark is lost (the transaction that held it never committed): the event is claimed again and sent with the same key, which the pipeline answers as a duplicate.
            await using (var db = database.Context())
            {
                await db.Database.ExecuteSqlRawAsync("UPDATE incident_events SET noticed_at = NULL", Ct);
            }
            await using (var db = database.Context())
            {
                await Sender(db, client).RunOnceAsync(Ct);
            }

            Assert.Equal(2, client.Calls);
            Assert.Single(client.Sent.Select(r => r.IdempotencyKey).Distinct());
        }

        [Fact]
        public async Task A_send_that_throws_marks_nothing_and_the_next_pass_sends_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await SeedAsync(database);
            var failing = new RecordingClient((_, _) => new InvalidOperationException("database away"));
            await using (var db = database.Context())
            {
                Assert.Equal(0, await Sender(db, failing).RunOnceAsync(Ct));   // the failure is the event's own: nothing settled, nothing thrown
            }
            Assert.All(await EventsAsync(database), e => Assert.Null(e.NoticedAt));

            var client = new RecordingClient();
            await using (var db = database.Context())
            {
                await Sender(db, client).RunOnceAsync(Ct);
            }
            Assert.Single(client.Sent);
        }

        [Fact]
        public async Task One_poison_event_does_not_block_the_good_ones_after_it_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (poison, _) = await SeedAsync(database, at: Now.AddSeconds(-30));
            await SeedAsync(database, at: Now.AddSeconds(-20));
            await SeedAsync(database, at: Now.AddSeconds(-10));
            var client = new RecordingClient((request, _) => request.Labels!["incident"] == poison.Id.ToString() ? new InvalidOperationException("poison") : null);

            await using (var db = database.Context())
            {
                Assert.Equal(2, await Sender(db, client).RunOnceAsync(Ct));
            }

            Assert.Equal(2, client.Sent.Count);
            Assert.DoesNotContain(client.Sent, r => r.Labels!["incident"] == poison.Id.ToString());
            Assert.Equal([false, true, true], (await EventsAsync(database)).Select(e => e.NoticedAt is not null));   // the poison one waits, and is retried alone
            await using (var db = database.Context())
            {
                Assert.Equal(1, await Sender(db, new RecordingClient()).RunOnceAsync(Ct));
            }
        }

        [Fact]
        public async Task Stale_assign_notice_dropped_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            // Assigned to sub-1, then to sub-2 before the notice went: the first says what is no longer so.
            await SeedAsync(database, change: i => { i.AssigneeSubject = "sub-2"; i.AssigneeName = "Frank"; }, events: (i, all) =>
            {
                all.Add(AssignEvent(i, "sub-1", "Erin", Now.AddSeconds(-8)));
                all.Add(AssignEvent(i, "sub-2", "Frank", Now.AddSeconds(-5)));
            });
            var client = new RecordingClient();
            await using var db = database.Context();

            var seen = new List<(string Type, string Outcome)>();
            using var listener = Listen(seen);
            await Sender(db, client).RunOnceAsync(Ct);

            Assert.Equal([("opened", "sent"), ("assigned", "dropped"), ("assigned", "sent")], seen);   // the moved-on assignment is dropped, never "stale"
            Assert.Equal([IncidentTypes.Opened, IncidentTypes.Assigned], client.Sent.Select(r => r.Type));
            Assert.Equal("Frank", client.Sent[1].Data!.Value.GetProperty("incident").GetProperty("assignee").GetString());
            Assert.All(await EventsAsync(database), e => Assert.NotNull(e.NoticedAt));
        }

        [Fact]
        public async Task Past_max_age_given_up_counted_failed_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await SeedAsync(database, at: Now.AddHours(-30));
            var client = new RecordingClient();
            await using var db = database.Context();

            var seen = new List<(string Type, string Outcome)>();
            using var listener = Listen(seen);
            await Sender(db, client).RunOnceAsync(Ct);
            listener.RecordObservableInstruments();

            Assert.Empty(client.Sent);
            Assert.Equal([("opened", "failed")], seen);
            Assert.All(await EventsAsync(database), e => Assert.NotNull(e.NoticedAt));
        }

        [Fact]
        public async Task Disabled_marks_noticed_sends_nothing_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await SeedAsync(database);
            var client = new RecordingClient();
            await using var db = database.Context();

            var seen = new List<(string Type, string Outcome)>();
            using var listener = Listen(seen);
            await Sender(db, client, new IncidentNoticeOptions { Enabled = false }).RunOnceAsync(Ct);

            Assert.Equal(0, client.Calls);
            Assert.Equal([("opened", "disabled")], seen);
            Assert.All(await EventsAsync(database), e => Assert.NotNull(e.NoticedAt));
        }

        [Fact]
        public async Task Upgrade_existing_events_send_no_notices_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            // What the H1 migration did to the history that was there: noticed_at = at.
            await SeedAsync(database, noticed: true, at: Now.AddHours(-2));
            var client = new RecordingClient();
            await using var db = database.Context();

            Assert.Equal(0, await Sender(db, client).RunOnceAsync(Ct));
            Assert.Equal(0, client.Calls);
        }

        [Fact]
        public async Task Pro_style_merge_via_open_helper_notifies_opened_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            // A module opening an incident through the helper the endpoints use: its events are the incident's own, and the worker needs nothing else.
            Guid id;
            await using (var db = database.Context())
            {
                var tenant = (await db.Tenants.SingleAsync(Ct)).Id;
                var incident = Api.Endpoints.IncidentEndpoints.Open(db, tenant, "Merged", AlertSeverity.Warning, "module:pro", null, [], Now.AddSeconds(-3));
                id = incident.Id;
                await db.SaveChangesAsync(Ct);
            }
            var client = new RecordingClient();
            await using (var db = database.Context())
            {
                await Sender(db, client).RunOnceAsync(Ct);
            }

            var request = Assert.Single(client.Sent);
            Assert.Equal((IncidentTypes.Opened, $"incident:{id:D}"), (request.Type, request.CorrelationKey));
        }

        [Fact]
        public async Task Two_replicas_one_notice_per_event_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            for (var i = 0; i < 12; i++)
            {
                await SeedAsync(database, at: Now.AddSeconds(-30 + i));
            }
            var client = new RecordingClient();
            await using var one = database.Context();
            await using var two = database.Context();

            await Task.WhenAll(Sender(one, client, new IncidentNoticeOptions { Batch = 5 }).RunOnceAsync(Ct), Sender(two, client, new IncidentNoticeOptions { Batch = 5 }).RunOnceAsync(Ct));
            await Task.WhenAll(Sender(one, client, new IncidentNoticeOptions { Batch = 5 }).RunOnceAsync(Ct), Sender(two, client, new IncidentNoticeOptions { Batch = 5 }).RunOnceAsync(Ct));
            await Task.WhenAll(Sender(one, client, new IncidentNoticeOptions { Batch = 5 }).RunOnceAsync(Ct), Sender(two, client, new IncidentNoticeOptions { Batch = 5 }).RunOnceAsync(Ct));

            Assert.Equal(12, client.Sent.Count);
            Assert.Equal(12, client.Sent.Select(r => r.IdempotencyKey).Distinct().Count());
        }

        [Fact]
        public async Task Another_tenants_events_are_not_noticed_Async()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using (var db = database.Context())
            {
                var other = new PlatformTenant { Key = "other-tenant", DisplayName = "Other" };
                db.Tenants.Add(other);
                var incident = new Incident { TenantId = other.Id, Title = "Theirs", CreatedBy = "x", CreatedAt = Now, UpdatedAt = Now };
                db.Incidents.Add(incident);
                db.IncidentEvents.Add(new IncidentEvent { TenantId = other.Id, IncidentId = incident.Id, At = Now.AddSeconds(-5), Actor = "x", Type = IncidentEventTypes.Created, ToState = IncidentState.Open });
                await db.SaveChangesAsync(Ct);
            }
            var client = new RecordingClient();
            await using var send = database.Context();

            Assert.Equal(0, await Sender(send, client).RunOnceAsync(Ct));
            Assert.Equal(0, client.Calls);
        }

        private static MeterListener Listen(List<(string Type, string Outcome)> seen)
        {
            var listener = new MeterListener();
            listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == "Juice.Observability" && instrument.Name == "juice.incident.notices") l.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                string? type = null, outcome = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "type") type = (string?)tag.Value;
                    if (tag.Key == "outcome") outcome = (string?)tag.Value;
                }
                Assert.Equal(1, value);
                lock (seen) seen.Add((type!, outcome!));
            });
            listener.Start();
            return listener;
        }
    }
}
