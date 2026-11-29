using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Juice.Observability.Api;
using Juice.Observability.Data;
using Juice.Observability.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Juice.Observability.Tests.InboxHostTests;
using static Juice.Observability.Tests.ProducerAdapterTests;
using ApiFactory = Juice.Observability.Tests.ApiTests.ApiFactory;

namespace Juice.Observability.Tests
{
    /// <summary>
    /// The bell acknowledges (M56, slice C): Acknowledge on an inbox item runs the Alert page's own method in-process, with the current token's authority,
    /// and every refusal is the page's refusal. Needs the local stack. The approval's Approve and Reject moved with the agents to the agents module (core 2.0 M5
    /// D2, W-29): the core answers an approval item <c>interaction_unhandled</c> when no module claimed the type.
    /// </summary>
    [Trait("Milestone", "M56")]
    public sealed class InboxInteractionTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        /// <summary>A host with the inbox on and the pipeline's stages running.</summary>
        private sealed class Rig : IAsyncDisposable
        {
            public required ScratchDatabase Database { get; init; }
            public required ApiFactory Factory { get; init; }
            public required HttpClient Client { get; init; }
            public required Guid Tenant { get; init; }
            public required LogCapture Logs { get; init; }

            public static async Task<Rig> StartAsync(Dictionary<string, string>? extra = null, bool claimsHeader = false, Action<IServiceCollection>? services = null)
            {
                LocalStack.RequireAvailable();
                var database = await LocalStack.CreateDatabaseAsync();
                var settings = new Dictionary<string, string>
                {
                    ["Notifications:Inbox:Enabled"] = "true", ["Notifications:ConsoleUrl"] = "https://console.example.com",
                    ["Notifications:ReleasePassInterval"] = "00:00:01", ["Notifications:HoldPassInterval"] = "01:00:00",
                };
                foreach (var (key, value) in extra ?? [])
                {
                    settings[key] = value;
                }
                var logs = new LogCapture();
                var factory = new ApiFactory(database, settings: settings, services: collection =>
                {
                    collection.AddSingleton<ILoggerProvider>(logs);
                    if (claimsHeader)
                    {
                        SignInByHeader(collection);
                    }
                    services?.Invoke(collection);
                });
                var client = factory.CreateClient();
                var tenant = await TenantAsync(database);
                return new Rig { Database = database, Factory = factory, Client = client, Tenant = tenant, Logs = logs };
            }

            public async ValueTask DisposeAsync()
            {
                Client.Dispose();
                await Factory.DisposeAsync();
                await Database.DisposeAsync();
            }

            public static async Task<Caller> CallerAsync(Rig rig, string user) => new(rig.Client, await LocalStack.TokenAsync(user));

            public async Task<JsonElement[]> ItemsAsync(Caller caller, string? type = null)
                => [.. (await Caller.JsonAsync(await caller.GetAsync(Me()))).EnumerateArray().Where(i => type is null || i.GetProperty("type").GetString() == type)];

            /// <summary>The first item of the type (in <paramref name="state"/>, when given) that isn't one of <paramref name="except"/>, once there is one.</summary>
            public async Task<JsonElement> WaitItemAsync(Caller caller, string type, string? state = null, ISet<Guid>? except = null, string? titleContains = null)
            {
                JsonElement found = default;
                await ProvisionedHost.WaitAsync(() =>
                {
                    var match = ItemsAsync(caller, type).GetAwaiter().GetResult().Where(i => (except is null || !except.Contains(i.GetProperty("id").GetGuid()))
                        && (titleContains is null || i.GetProperty("title").GetString()!.Contains(titleContains, StringComparison.Ordinal))
                        && (state is null || string.Equals(i.GetProperty("correlation").GetProperty("state").GetString(), state, StringComparison.OrdinalIgnoreCase))).ToList();
                    if (match.Count == 0)
                    {
                        return false;
                    }
                    found = match[0];
                    return true;
                }, $"the {type} item {state}");
                return found;
            }

            public Task<HttpResponseMessage> BellAsync(Caller caller, Guid item, string action)
                => caller.PostAsync(Me($"/{item}/actions/{action}"), new { });

            public Task<HttpResponseMessage> BellAcknowledgeAsync(Caller caller, Guid item) => caller.PostAsync(Me($"/{item}/acknowledge"), new { });

            public async Task<List<AuditRecord>> AuditAsync(string operation)
            {
                await using var db = Database.Context();
                return await db.AuditRecords.AsNoTracking().Where(a => a.Operation == operation).OrderBy(a => a.OccurredAt).ToListAsync(Ct);
            }

            public async Task<long> InteractionsAsync()
                => (long)(await ScalarAsync(Database, "SELECT count(*) FROM notifications.interactions WHERE kind IN ('action', 'acknowledged')") ?? 0L);
        }

        // ─── Acknowledge ──────────────────────────────────────────────────────

        [Fact]
        public async Task BellAck_Alert_SamePath_CorrelationAcknowledged_AuditViaInbox_ViewerItem_403_ResolvedAlert_409()
        {
            await using var rig = await Rig.StartAsync(new() { ["Notifications:Inbox:Roles:0"] = "viewer", ["Notifications:Inbox:Roles:1"] = "operator" });
            var (erin, victor) = (await Rig.CallerAsync(rig, "erin"), await Rig.CallerAsync(rig, "victor"));
            Assert.Empty(await rig.ItemsAsync(erin));
            Assert.Empty(await rig.ItemsAsync(victor));
            // The alert escalates: a policy the platform selects and the pipeline has.
            await using (var policies = rig.Database.Context())
            {
                policies.EscalationPolicies.Add(new EscalationPolicy { TenantId = rig.Tenant, Key = "pager-a", Name = "pager-a", MinimumSeverity = AlertSeverity.Info, Enabled = true });
                await policies.SaveChangesAsync(Ct);
            }
            await PipelinePolicyAsync(rig.Factory, "pager-a");
            var (alert, firing) = await FireAsync(rig.Database);
            await PlanAsync(rig.Factory, rig.Database, firing);
            string EscalationSql(string column) => $"SELECT {column} FROM notifications.escalations e JOIN notifications.correlations c ON c.id = e.correlation_id AND c.tenant_id = e.tenant_id WHERE c.key = 'alert:{alert}'";
            await ProvisionedHost.WaitAsync(() => ScalarAsync(rig.Database, EscalationSql("count(*)")).GetAwaiter().GetResult() is long n && n == 1, "the escalation to start");
            Assert.Null(await ScalarAsync(rig.Database, EscalationSql("e.stop_reason")));
            var (operatorItem, viewerItem) = (await rig.WaitItemAsync(erin, ObservabilityTypes.AlertFiring), await rig.WaitItemAsync(victor, ObservabilityTypes.AlertFiring));

            // A viewer may see the alert, not acknowledge it: the page's 403, nothing recorded.
            Assert.Equal(HttpStatusCode.Forbidden, (await rig.BellAcknowledgeAsync(victor, viewerItem.GetProperty("id").GetGuid())).StatusCode);
            Assert.Equal(0L, await rig.InteractionsAsync());
            Assert.Equal(AuditOutcome.Denied, Assert.Single(await rig.AuditAsync("alert.acknowledge")).Outcome);

            Assert.Equal(HttpStatusCode.OK, (await rig.BellAcknowledgeAsync(erin, operatorItem.GetProperty("id").GetGuid())).StatusCode);

            await using (var db = rig.Database.Context())
            {
                var row = await db.Alerts.AsNoTracking().SingleAsync(a => a.Id == alert, Ct);
                Assert.Equal("erin", row.AcknowledgedBy);
            }
            var audits = await rig.AuditAsync("alert.acknowledge");
            Assert.Equal((AuditOutcome.Succeeded, "inbox"), (audits[^1].Outcome, audits[^1].Metadata["via"]));
            var acknowledged = await rig.WaitItemAsync(erin, ObservabilityTypes.AlertFiring, state: "acknowledged");
            Assert.Equal("erin", acknowledged.GetProperty("correlation").GetProperty("acknowledgedBy").GetString());
            Assert.Equal("acknowledged", (await CorrelationStateAsync(rig.Database, $"alert:{alert}"))?.ToLowerInvariant());
            // The escalation stopped: no step is left to page an alert someone took.
            await ProvisionedHost.WaitAsync(() => ScalarAsync(rig.Database, EscalationSql("e.stop_reason")).GetAwaiter().GetResult() is not null, "the escalation to stop");
            Assert.Equal("acknowledged", await ScalarAsync(rig.Database, EscalationSql("e.stop_reason")));
            Assert.Null(await ScalarAsync(rig.Database, EscalationSql("e.next_at")));

            // Resolved: the item is closed, and a click on it records nothing.
            await PlanAsync(rig.Factory, rig.Database, await ResolveAsync(rig.Database, alert));
            await rig.WaitItemAsync(victor, ObservabilityTypes.AlertFiring, state: "resolved");
            var before = await rig.InteractionsAsync();
            Assert.Equal(HttpStatusCode.Conflict, (await rig.BellAcknowledgeAsync(victor, viewerItem.GetProperty("id").GetGuid())).StatusCode);
            Assert.Equal(before, await rig.InteractionsAsync());
        }

        /// <summary>Records the source of the message context each acknowledgement's event is handled in.</summary>
        private sealed class SourceSpy : Juice.MediatR.INotificationHandler<AlertAcknowledged>
        {
            public static readonly ConcurrentQueue<string?> Sources = new();

            public ValueTask Handle(AlertAcknowledged notification, CancellationToken cancellationToken)
            {
                Sources.Enqueue(Juice.Messaging.MessageContext.IsInitialized ? Juice.Messaging.MessageContext.Current.Source : null);
                return ValueTask.CompletedTask;
            }
        }

        [Fact]
        public async Task BellAck_RunsInTheInboxContext_AndReadsNoIdempotencyKeyFromTheBellsRequest()
        {
            await using var rig = await Rig.StartAsync(services: s => s.AddScoped<Juice.MediatR.INotificationHandler<AlertAcknowledged>, SourceSpy>());
            SourceSpy.Sources.Clear();
            var erin = await Rig.CallerAsync(rig, "erin");
            Assert.Empty(await rig.ItemsAsync(erin));
            var (_, firing) = await FireAsync(rig.Database);
            await PlanAsync(rig.Factory, rig.Database, firing);
            var item = await rig.WaitItemAsync(erin, ObservabilityTypes.AlertFiring);

            var response = await erin.SendAsync(HttpMethod.Post, Me($"/{item.GetProperty("id").GetGuid()}/acknowledge"), new { }, key: "bell-key-1");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            // The bell's context, not the API endpoint's; and the bell's own header is no idempotency key of the acknowledgement.
            Assert.Equal("inbox", Assert.Single(SourceSpy.Sources));
            await using var db = rig.Database.Context();
            Assert.Empty(await db.IdempotencyRecords.Where(r => r.Key == "bell-key-1").ToListAsync(Ct));
        }

        // ─── The handler's own gates ──────────────────────────────────────────

        // The approval is the agents module's (W-29): the core parses only an alert's key, so any approval key is unparsed here.
        [Theory]
        [InlineData(ObservabilityTypes.AlertFiring, "alert:0193f0aa-0000-7000-8000-0000000000a1", true)]
        [InlineData(ObservabilityTypes.ActionApproval, "approval:0193f0aa-0000-7000-8000-0000000000a1", false)]
        [InlineData(ObservabilityTypes.ActionApproval, "APPROVAL:0193f0aa-0000-7000-8000-0000000000a1", false)]
        [InlineData(ObservabilityTypes.AlertFiring, "ALERT:0193f0aa-0000-7000-8000-0000000000a1", false)]
        [InlineData(ObservabilityTypes.AlertFiring, "alert:0193F0AA-0000-7000-8000-0000000000A1", false)]
        [InlineData(ObservabilityTypes.AlertFiring, "alert: 0193f0aa-0000-7000-8000-0000000000a1", false)]
        [InlineData(ObservabilityTypes.AlertFiring, "alert:0193f0aa-0000-7000-8000-0000000000a1\n", false)]
        [InlineData(ObservabilityTypes.AlertFiring, "alert:0193f0aa00007000800000000000a1", false)]
        [InlineData(ObservabilityTypes.AlertFiring, "alert:{0193f0aa-0000-7000-8000-0000000000a1}", false)]
        [InlineData(ObservabilityTypes.ActionApproval, "alert:0193f0aa-0000-7000-8000-0000000000a1", false)]
        [InlineData(ObservabilityTypes.AlertFiring, "approval:0193f0aa-0000-7000-8000-0000000000a1", false)]
        [InlineData("observability.alert.resolved", "alert:0193f0aa-0000-7000-8000-0000000000a1", false)]
        [InlineData(ObservabilityTypes.AlertFiring, null, false)]
        public void Handler_CorrelationKeyNonCanonical_NotParsed_409Unhandled(string type, string? key, bool parsed)
            => Assert.Equal(parsed, ObservabilityInboxInteractions.TryParse(type, key, out _));

        [Fact]
        public async Task Handler_NonCanonicalKey_AnswersInteractionUnhandled_409()
        {
            await using var rig = await Rig.StartAsync();
            var result = await DecideAsync(rig, ObservabilityTypes.AlertFiring, "ALERT:" + Guid.NewGuid(), Juice.Notifications.Inbox.InteractionKinds.Acknowledged, null);

            Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(result);
            Assert.Equal(409, ((Microsoft.AspNetCore.Http.IStatusCodeHttpResult)result!).StatusCode);
            Assert.Equal(0L, await rig.InteractionsAsync());
        }

        /// <summary>Core-only (D2): an approval item, whatever its key, is answered <c>interaction_unhandled</c> and decided by nothing.</summary>
        [Fact]
        public async Task Approval_item_with_no_agents_module_answers_interaction_unhandled_409()
        {
            await using var rig = await Rig.StartAsync();
            foreach (var action in new[] { ObservabilityTypes.ApproveAction, ObservabilityTypes.RejectAction })
            {
                var result = await DecideAsync(rig, ObservabilityTypes.ActionApproval, $"approval:{Guid.NewGuid():D}", Juice.Notifications.Inbox.InteractionKinds.Action, action);

                var problem = Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult>(result);
                Assert.Equal(409, problem.StatusCode);
                Assert.Equal(Juice.Notifications.ErrorCodes.InteractionUnhandled, problem.ProblemDetails.Extensions["code"]);
            }
            Assert.Equal(0L, await rig.InteractionsAsync());
            // The handler claims the alert only: the approval isn't among its types.
            await using var scope = rig.Factory.Services.CreateAsyncScope();
            var handler = scope.ServiceProvider.GetServices<Juice.Notifications.Inbox.IInboxInteractionHandler>().OfType<ObservabilityInboxInteractions>().Single();
            Assert.Equal([ObservabilityTypes.AlertFiring], handler.Types);
        }

        private static async Task<Microsoft.AspNetCore.Http.IResult?> DecideAsync(Rig rig, string type, string key, string kind, string? action)
        {
            await using var scope = rig.Factory.Services.CreateAsyncScope();
            var handler = scope.ServiceProvider.GetServices<Juice.Notifications.Inbox.IInboxInteractionHandler>().OfType<ObservabilityInboxInteractions>().Single();
            var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = scope.ServiceProvider };
            http.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                [new(scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<AuthOptions>>().Value.TenantClaim, LocalStack.TenantKey),
                    new("roles", "admin"), new("preferred_username", "alice")], "test", "preferred_username", "roles"));
            return await handler.DecideAsync(new Juice.Notifications.Inbox.InboxInteraction(Tenant, Guid.NewGuid(), Guid.NewGuid(), type, key, kind, action), http, Ct);
        }

        [Fact]
        public async Task InboxOff_ActionsAndAcknowledge_404()
        {
            await using var rig = await Rig.StartAsync(new() { ["Notifications:Inbox:Enabled"] = "false" });
            var alice = await Rig.CallerAsync(rig, "alice");
            var item = Guid.NewGuid();

            // Nothing is mapped: the Console's fallback route takes the path and answers a POST with 405 (a GET with 404), as it does the hub's.
            var expected = new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed };
            Assert.Contains((await rig.BellAsync(alice, item, "approve")).StatusCode, expected);
            Assert.Contains((await rig.BellAcknowledgeAsync(alice, item)).StatusCode, expected);
            Assert.Equal(HttpStatusCode.NotFound, (await alice.GetAsync(Me($"/{item}"))).StatusCode);
            Assert.Equal(0L, await rig.InteractionsAsync());
        }

        [Fact]
        public async Task InboxAction_Logs_NoAuthorizationHeaderOrAccessToken()
        {
            await using var rig = await Rig.StartAsync();
            var erin = await Rig.CallerAsync(rig, "erin");
            var token = await LocalStack.TokenAsync("erin");
            Assert.Empty(await rig.ItemsAsync(erin));
            var (_, firing) = await FireAsync(rig.Database);
            await PlanAsync(rig.Factory, rig.Database, firing);
            var item = await rig.WaitItemAsync(erin, ObservabilityTypes.AlertFiring);

            using var request = new HttpRequestMessage(HttpMethod.Post, Me($"/{item.GetProperty("id").GetGuid()}/acknowledge?access_token={Uri.EscapeDataString(token)}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = System.Net.Http.Json.JsonContent.Create(new { });
            using var response = await rig.Client.SendAsync(request, Ct);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.DoesNotContain(rig.Logs.Entries, e => e.Message.Contains(token, StringComparison.Ordinal) || e.Message.Contains(token.Split('.')[2], StringComparison.Ordinal));
            Assert.DoesNotContain(rig.Logs.Entries, e => e.Message.Contains("Bearer ", StringComparison.Ordinal));
        }

        // ─── Races ────────────────────────────────────────────────────────────

        [Fact]
        public async Task BellAck_AlreadyAcknowledgedAlert_WritesNoSecondAuditRow()
        {
            await using var rig = await Rig.StartAsync();
            var (erin, alice) = (await Rig.CallerAsync(rig, "erin"), await Rig.CallerAsync(rig, "alice"));
            Assert.Empty(await rig.ItemsAsync(erin));
            Assert.Empty(await rig.ItemsAsync(alice));
            var (alert, firing) = await FireAsync(rig.Database);
            await PlanAsync(rig.Factory, rig.Database, firing);
            var item = await rig.WaitItemAsync(erin, ObservabilityTypes.AlertFiring);
            var other = await rig.WaitItemAsync(alice, ObservabilityTypes.AlertFiring);

            Assert.Equal(HttpStatusCode.OK, (await rig.BellAcknowledgeAsync(erin, item.GetProperty("id").GetGuid())).StatusCode);
            var first = (await rig.AuditAsync("alert.acknowledge")).Count;
            // Another person's item for the same alert: the alert is acknowledged already, so the page's path writes nothing more.
            var again = await rig.BellAcknowledgeAsync(alice, other.GetProperty("id").GetGuid());

            Assert.True(again.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict);
            Assert.Equal((1, first), (first, (await rig.AuditAsync("alert.acknowledge")).Count));
            _ = alert;
        }
    }
}
