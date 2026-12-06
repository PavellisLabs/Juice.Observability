using System.Reflection;
using System.Security.Claims;
using Claim = System.Security.Claims.Claim;
using Juice.Notifications;
using Juice.Notifications.Inbox;
using Juice.Observability.Api;
using Juice.Observability.Api.Modules;
using Juice.Observability.Api.Modules.CoreServices;
using Juice.Observability.Api.Modules.Listeners;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Juice.Observability.Notifications;
using Juice.Observability.Tests.ModuleNotifications;
using Juice.Observability.Tests.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Tests.M5Seams
{
    /// <summary>
    /// The agent module's follow-up seams (core 2.0 M5, A5, W-29): records written as the verified actor of the request (never a name a module passes), audit outcomes,
    /// change events with that actor, resolving a module's own notification items, and the evaluation times the evidence guard reads.
    /// </summary>
    [Trait("Milestone", "C2-M5")]
    public sealed class ActorSeamTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private const int ListenerPort = 9443;

        public sealed class ActorMod : IObservabilityModule
        {
            public const string Name = "actor-mod";
            public const string Item = "observability.actor-mod.item";
            public const string Event = "observability.actor-mod.event";

            public ModuleInfo Info { get; } = new(Name, "Actor mod", "2.0.0", "[2.0.0,3.0.0)");

            public void ConfigureServices(IModuleServicesBuilder module)
            {
                module.AddNotificationTypes(NotifySampleModule.Declare(Item), NotifySampleModule.Declare(Event));
                module.AddInboxDecisions<ActorDecisions>();
            }

            public void MapEndpoints(IModuleEndpointsBuilder endpoints)
                // The agent revocation of the core, from a module: the caller's role is checked, the audit and the change event carry the caller.
                => endpoints.Tenant.MapPost("/revoke", async (Guid tenantId, HttpContext http, IModuleMutations mutations, [FromKeyedServices(Name)] IModuleSystemWrites writes, CancellationToken ct) =>
                {
                    var mutation = mutations.Begin(http, tenantId, "actor-mod.revoke", "agent");
                    if (await mutation.RequireAsync("a1", ct, CoreRoles.Admin) is { } denied)
                    {
                        return denied;
                    }
                    mutation.RecordChange("Agent web-1: revoked", new Dictionary<string, string> { ["module"] = "somebody-else" });
                    writes.ForRequest(http).Audit(ModuleAuditOutcome.Succeeded, "actor-mod.revoke", "agent", "a1");
                    await writes.SaveAsync(ct);
                    return Results.Ok();
                });
        }

        public sealed class OtherMod : IObservabilityModule
        {
            public const string Item = "observability.other-mod.item";

            public ModuleInfo Info { get; } = new("other-mod", "Other mod", "2.0.0", "[2.0.0,3.0.0)");

            public void ConfigureServices(IModuleServicesBuilder module) => module.AddNotificationTypes(NotifySampleModule.Declare(Item));
        }

        /// <summary>The approval the agents module decides: the approver is the caller of the inbox request, whatever the module is told.</summary>
        public sealed class ActorDecisions([FromKeyedServices(ActorMod.Name)] IModuleSystemWrites writes, [FromKeyedServices(ActorMod.Name)] IModuleNotifications notifications) : IModuleInboxDecisions
        {
            public IReadOnlyCollection<string> Types { get; } = [ActorMod.Item];

            public async Task<IResult?> DecideAsync(Guid tenantId, InboxInteraction interaction, HttpContext http, CancellationToken ct)
            {
                var actor = writes.ForRequest(http);
                actor.Audit(ModuleAuditOutcome.Succeeded, "actor-mod.approve", "action_request", "r1", new Dictionary<string, string> { ["via"] = "the module's claim" });
                actor.Audit(ModuleAuditOutcome.Denied, "actor-mod.approve", "action_request", "r2", new Dictionary<string, string> { ["reason"] = "self" });
                actor.Change("Approved r1", new Dictionary<string, string> { ["request"] = "r1" });
                await notifications.ResolveAsync("approval:r1", $"approved by {actor.Actor}", ct);
                await writes.SaveAsync(ct);
                return null;
            }
        }

        private static Task<ModuleTestHost> HostAsync(ScratchDatabase? database, bool listener = false)
            => ModuleTestHost.StartAsync(b =>
            {
                b.AddObservabilityModule<ActorMod>();
                b.AddObservabilityModule<OtherMod>();
                if (listener)
                {
                    b.Services.AddSingleton(new ModuleListenerClaim(ActorMod.Name, ActorMod.Name, "/actor-mod/", ListenerPort));
                }
            }, database, hostedServices: database is not null);

        private static ClaimsPrincipal Person(string name, params string[] roles)
            => new(new ClaimsIdentity([new Claim(ClaimTypes.Name, name), .. roles.Select(r => new Claim(ClaimTypes.Role, r))], "test"));

        private static DefaultHttpContext Request(IServiceProvider services, ClaimsPrincipal user, string? module = null, int port = ListenerPort, bool listener = false)
        {
            var http = new DefaultHttpContext { RequestServices = services, User = user };
            http.Connection.LocalPort = port;
            if (module is not null)
            {
                http.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(listener ? new ModuleListenerMetadata(module) : new ModuleEndpointMetadata(module)), "test"));
            }
            return http;
        }

        private static IModuleSystemWrites Writes(IServiceProvider services, string module = ActorMod.Name) => services.GetRequiredKeyedService<IModuleSystemWrites>(module);

        private static InboxInteraction Interaction(string type, Guid tenant)
        {
            var constructor = typeof(InboxInteraction).GetConstructors().Single();
            var arguments = constructor.GetParameters().Select(p => p.ParameterType == typeof(Guid)
                ? (p.Name!.Equals("TenantId", StringComparison.OrdinalIgnoreCase) ? tenant : Guid.NewGuid())
                : (object?)(p.Name!.ToLowerInvariant() switch
                {
                    "typekey" => type, "correlationkey" => "approval:r1", "kind" => InteractionKinds.Action, "actionid" => "approve", _ => "x",
                })).ToArray();
            return (InboxInteraction)constructor.Invoke(arguments);
        }

        // ─── The actor is the core's ───────────────────────────────────────────

        [Fact]
        public async Task Inbox_approval_through_module_records_the_approver()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);
            await using var scope = host.App.Services.CreateAsyncScope();
            var handler = ActivatorUtilities.CreateInstance<ObservabilityInboxInteractions>(scope.ServiceProvider);
            var claim = scope.ServiceProvider.GetRequiredService<IOptions<AuthOptions>>().Value.TenantClaim;
            var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(claim, LocalStack.TenantKey), new Claim(ClaimTypes.Role, "admin"), new Claim(ClaimTypes.Name, "alice")], "test"));
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider, User = caller };

            Assert.Null(await handler.DecideAsync(Interaction(ActorMod.Item, PlatformOptions.TenantId(LocalStack.TenantKey)), http, Ct));

            await using var db = database.Context();
            var audit = await db.AuditRecords.AsNoTracking().Where(a => a.Operation == "actor-mod.approve").OrderBy(a => a.TargetId).ToListAsync(Ct);
            // The approver is the token's, not 'platform'; the outcome is the module's to say; the core marks the route, whatever the module put in 'via'.
            Assert.Equal([("alice", AuditOutcome.Succeeded, "r1"), ("alice", AuditOutcome.Denied, "r2")], audit.Select(a => (a.Actor, a.Outcome, a.TargetId!)));
            Assert.All(audit, a => Assert.Equal("inbox", a.Metadata["via"]));
            Assert.All(audit, a => Assert.False(string.IsNullOrEmpty(a.CorrelationId)));
            var change = await db.ChangeEvents.AsNoTracking().SingleAsync(c => c.Summary == "Approved r1", Ct);
            Assert.Equal(("alice", "actor-mod"), (change.Actor, change.Attributes["module"]));
        }

        [Fact]
        public async Task Module_cannot_pass_or_forge_an_actor()
        {
            await using var host = await HostAsync(null);
            await using var scope = host.App.Services.CreateAsyncScope();
            var writes = Writes(scope.ServiceProvider);

            // No parameter anywhere carries a name: the actor is read by the core from a request it vouched for.
            foreach (var method in new[] { typeof(IModuleSystemWrites).GetMethod(nameof(IModuleSystemWrites.ForRequest))!, typeof(IModuleSystemWrites).GetMethod(nameof(IModuleSystemWrites.ForAgent))! }
                .Concat(typeof(IModuleActor).GetMethods()))
            {
                Assert.DoesNotContain(method.GetParameters(), p => p.Name!.Contains("actor", StringComparison.OrdinalIgnoreCase) || p.Name.Equals("by", StringComparison.OrdinalIgnoreCase));
            }
            Assert.Null(typeof(IModuleActor).GetProperty(nameof(IModuleActor.Actor))!.SetMethod);

            // A request the module made up, with any token, however it is dressed: refused.
            var forged = Request(scope.ServiceProvider, Person("root", "admin"));
            Assert.Throws<InvalidOperationException>(() => writes.ForRequest(forged));
            var dressed = Request(scope.ServiceProvider, Person("root", "admin"), ActorMod.Name);
            Assert.Throws<InvalidOperationException>(() => writes.ForRequest(dressed));
            // Another module's endpoint is not this module's.
            var foreign = Request(scope.ServiceProvider, Person("root", "admin"), "other-mod");
            foreign.Items[Api.Endpoints.TelemetryEndpoints.TenantKeyItem] = LocalStack.TenantKey;
            Assert.Throws<InvalidOperationException>(() => writes.ForRequest(foreign));
            // The endpoint metadata and the tenant item are public: a context dressed with both is still one the core never vouched for.
            var own = Request(scope.ServiceProvider, Person("carol", "admin"), ActorMod.Name);
            own.Items[Api.Endpoints.TelemetryEndpoints.TenantKeyItem] = LocalStack.TenantKey;
            Assert.Throws<InvalidOperationException>(() => writes.ForRequest(own));
            // A request the core vouched for is for the module it was handed to, and no other.
            var verified = scope.ServiceProvider.GetRequiredService<VerifiedRequests>();
            var handed = Request(scope.ServiceProvider, Person("carol", "admin"));
            verified.Vouch(handed, "other-mod", null);
            Assert.Throws<InvalidOperationException>(() => writes.ForRequest(handed));
            Assert.Equal("carol", Writes(scope.ServiceProvider, "other-mod").ForRequest(handed).Actor);
            verified.Vouch(handed, ActorMod.Name, null);
            Assert.Equal("carol", writes.ForRequest(handed).Actor);
            // Kestrel reuses HttpContext objects: the same object under another request scope is not the request that was vouched for.
            await using var other = host.App.Services.CreateAsyncScope();
            handed.RequestServices = other.ServiceProvider;
            Assert.Throws<InvalidOperationException>(() => writes.ForRequest(handed));
            handed.RequestServices = scope.ServiceProvider;
            Assert.Equal("carol", writes.ForRequest(handed).Actor);

            // A vouched request by a caller whose name is one the platform writes itself: refused, so a person can't pass for the platform or an agent.
            foreach (var name in new[] { "platform", "Platform", "system:retention", "agent:7", "inbox" })
            {
                var http = Request(scope.ServiceProvider, Person(name, "admin"));
                verified.Vouch(http, ActorMod.Name, "inbox");
                Assert.Contains("writes itself", Assert.Throws<InvalidOperationException>(() => writes.ForRequest(http)).Message);
            }
            // An unauthenticated one is not vouched for at all.
            var anonymous = Request(scope.ServiceProvider, new ClaimsPrincipal(new ClaimsIdentity()));
            verified.Vouch(anonymous, ActorMod.Name, "inbox");
            Assert.Throws<InvalidOperationException>(() => writes.ForRequest(anonymous));
            // The writer without a verified request has no actor to write as, and the platform's own write is still 'platform'.
            Assert.Throws<NotSupportedException>(() => ((IModuleSystemWrites)new Bare()).ForRequest(forged));
        }

        private sealed class Bare : IModuleSystemWrites
        {
            public void Audit(string operation, string targetType, string? targetId, IReadOnlyDictionary<string, string>? metadata = null) { }

            public void Change(string summary, IReadOnlyDictionary<string, string> attributes) { }

            public Task SaveAsync(CancellationToken ct) => Task.CompletedTask;
        }

        [Fact]
        public async Task Agent_actor_comes_from_the_listeners_principal_and_is_namespaced()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database, listener: true);
            await using var scope = host.App.Services.CreateAsyncScope();
            var writes = Writes(scope.ServiceProvider);
            ClaimsPrincipal Agent(string id) => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id), new Claim(ClaimTypes.Name, "root")], "agent-cert"));

            // On the module's own listener, with the principal it set: agent:<id>, and nothing the module typed.
            var actor = writes.ForAgent(Request(scope.ServiceProvider, Agent("0198f3c2-aaaa-bbbb-cccc-000000000001"), ActorMod.Name, listener: true));
            Assert.Equal("agent:0198f3c2-aaaa-bbbb-cccc-000000000001", actor.Actor);
            actor.Audit(ModuleAuditOutcome.Succeeded, "actor-mod.command.result", "agent_command", "c1");
            actor.Change("Agent web-1: revoked", new Dictionary<string, string>());
            // The platform's own write, with the outcome the core's own audit carries.
            writes.Audit(ModuleAuditOutcome.Denied, "actor-mod.expire.refused", "action_request", "r9");
            await writes.SaveAsync(Ct);
            await using (var db = database.Context())
            {
                var row = await db.AuditRecords.AsNoTracking().SingleAsync(a => a.Operation == "actor-mod.command.result", Ct);
                Assert.Equal(("agent:0198f3c2-aaaa-bbbb-cccc-000000000001", AuditOutcome.Succeeded), (row.Actor, row.Outcome));
                Assert.Equal(row.Actor, (await db.ChangeEvents.AsNoTracking().SingleAsync(c => c.Summary == "Agent web-1: revoked", Ct)).Actor);
                var refused = await db.AuditRecords.AsNoTracking().SingleAsync(a => a.Operation == "actor-mod.expire.refused", Ct);
                Assert.Equal(("platform", AuditOutcome.Denied), (refused.Actor, refused.Outcome));
            }

            // Not on the listener (the tenant endpoint's request, a made-up one, the wrong port, another module's), not authenticated, or with no usable id: refused.
            Assert.Throws<InvalidOperationException>(() => writes.ForAgent(Request(scope.ServiceProvider, Agent("a1"), ActorMod.Name)));
            Assert.Throws<InvalidOperationException>(() => writes.ForAgent(Request(scope.ServiceProvider, Agent("a1"))));
            Assert.Throws<InvalidOperationException>(() => writes.ForAgent(Request(scope.ServiceProvider, Agent("a1"), ActorMod.Name, port: 443, listener: true)));
            Assert.Throws<InvalidOperationException>(() => writes.ForAgent(Request(scope.ServiceProvider, Agent("a1"), "other-mod", listener: true)));
            Assert.Throws<InvalidOperationException>(() => writes.ForAgent(Request(scope.ServiceProvider, new ClaimsPrincipal(new ClaimsIdentity()), ActorMod.Name, listener: true)));
            foreach (var id in new[] { "", "a b", "../x", "x:y", new string('a', 65) })
            {
                Assert.Throws<InvalidOperationException>(() => writes.ForAgent(Request(scope.ServiceProvider, Agent(id), ActorMod.Name, listener: true)));
            }
        }

        [Fact]
        public async Task Tenant_endpoint_change_event_and_audit_carry_the_caller()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);
            var url = $"/api/v1/tenants/{host.TenantId}/actor-mod/revoke";

            // An operator is refused (and the refusal is the core's), an admin is recorded under their own name on the audit record and the change event.
            using var operatorClient = host.As("operator");
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await operatorClient.PostAsync(url, null, Ct)).StatusCode);
            using var admin = host.As("admin");
            Assert.Equal(System.Net.HttpStatusCode.OK, (await admin.PostAsync(url, null, Ct)).StatusCode);

            await using var db = database.Context();
            Assert.Equal("admin-user", (await db.AuditRecords.AsNoTracking().SingleAsync(a => a.Operation == "actor-mod.revoke" && a.Outcome == AuditOutcome.Succeeded, Ct)).Actor);
            var change = await db.ChangeEvents.AsNoTracking().SingleAsync(c => c.Summary == "Agent web-1: revoked", Ct);
            // The core's own revocation event: the caller as actor, the platform as source, and the module's attribute is the core's, not the one the module sent.
            Assert.Equal(("admin-user", ChangeEvent.PlatformSource, "actor-mod"), (change.Actor, change.Source, change.Attributes["module"]));
        }

        // ─── Resolving a module's own items ────────────────────────────────────

        [Fact]
        public async Task Module_resolves_only_correlations_of_its_own_types()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);

            async Task SendAsync(string module, string type, string key, string correlation)
            {
                await using var scope = host.App.Services.CreateAsyncScope();
                scope.ServiceProvider.GetRequiredKeyedService<IModuleNotifications>(module).Enqueue(new NotificationToSend(type, key) { CorrelationKey = correlation });
                await Writes(scope.ServiceProvider, module).SaveAsync(Ct);
            }

            // The approval item and the action's correlation of the module, and another module's item.
            await SendAsync(ActorMod.Name, ActorMod.Item, "i1", "approval:r1");
            await SendAsync(ActorMod.Name, ActorMod.Event, "e1", "action:r1");
            await SendAsync("other-mod", OtherMod.Item, "o1", "approval:o1");
            Assert.Equal("Open", await ProducerAdapterTests.CorrelationStateAsync(database, "approval:r1"));

            await using (var scope = host.App.Services.CreateAsyncScope())
            {
                var notifications = scope.ServiceProvider.GetRequiredKeyedService<IModuleNotifications>(ActorMod.Name);
                // Another module's correlation, and one that mixes: refused, nothing queued. The module never names a type.
                await Assert.ThrowsAsync<InvalidOperationException>(() => notifications.ResolveAsync("approval:o1", "x", Ct));
                await Assert.ThrowsAsync<ArgumentException>(() => notifications.ResolveAsync("", null, Ct));
                Assert.False(ModuleNotificationFlush.HasPending(scope.ServiceProvider, ActorMod.Name));

                // Its own approval item and its action correlation, and a key with nothing under it (no failure), in the save's transaction.
                await notifications.ResolveAsync("approval:r1", "approved by alice", Ct);
                await notifications.ResolveAsync("action:r1", "succeeded", Ct);
                await notifications.ResolveAsync("approval:nothing", null, Ct);
                Assert.Equal("Open", await ProducerAdapterTests.CorrelationStateAsync(database, "approval:r1"));
                await Writes(scope.ServiceProvider).SaveAsync(Ct);
            }
            Assert.Equal("Resolved", await ProducerAdapterTests.CorrelationStateAsync(database, "approval:r1"));
            Assert.Equal("Resolved", await ProducerAdapterTests.CorrelationStateAsync(database, "action:r1"));
            Assert.Equal("Open", await ProducerAdapterTests.CorrelationStateAsync(database, "approval:o1"));

            // Asked while nothing held the key, then another module's request joins it before the save: the save checks again, refuses, and closes nothing.
            await using (var scope = host.App.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredKeyedService<IModuleNotifications>(ActorMod.Name).ResolveAsync("approval:late", "x", Ct);
                await SendAsync("other-mod", OtherMod.Item, "o2", "approval:late");
                await Assert.ThrowsAsync<InvalidOperationException>(() => Writes(scope.ServiceProvider).SaveAsync(Ct));
            }
            Assert.Equal("Open", await ProducerAdapterTests.CorrelationStateAsync(database, "approval:late"));
        }

        // ─── Evaluation times ──────────────────────────────────────────────────

        [Fact]
        public async Task Directory_gives_the_evaluation_times_the_evidence_guard_needs()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            await using var host = await HostAsync(database);
            var now = DateTimeOffset.UtcNow;
            Guid stale, fresh, noSnapshot, noData, instance, application, environment;
            await using (var db = database.Context())
            {
                var tenant = (await db.Tenants.SingleAsync(t => t.Key == LocalStack.TenantKey, Ct)).Id;
                var env = new DeploymentEnvironment { TenantId = tenant, Key = "production", Type = EnvironmentType.Production, FirstSeen = now, LastSeen = now };
                var service = new Service { TenantId = tenant, Namespace = "shop", Name = "orders", FirstSeen = now, LastSeen = now };
                var rule = new Rule { TenantId = tenant, Key = "errors", Name = "errors", Template = RuleTemplate.ErrorRate, Definition = "{}", DefinitionHash = "h", LoadedAt = now, ManagedBy = Juice.Observability.Data.ManagedBy.Api };
                Alert Make(string key, bool held, DateTimeOffset evaluated) => new()
                {
                    TenantId = tenant, RuleId = rule.Id, DedupKey = $"errors|{key}", SubjectKey = $"service:shop/orders@production#{key}", SubjectType = HealthSubject.Service, SubjectId = service.Id,
                    EnvironmentId = env.Id, Severity = AlertSeverity.Critical, State = AlertState.Firing, BreachStartedAt = now.AddHours(-2), FiredAt = now.AddHours(-2), LastEvaluatedAt = evaluated, NoData = held,
                };
                var (fresh1, held1) = (Make("fresh", false, now.AddSeconds(-30)), Make("held", true, now.AddMinutes(-20)));
                Resource Host(string key) => new() { TenantId = tenant, Type = ResourceType.Host, Key = key, DisplayName = key, FirstSeen = now, LastSeen = now };
                var (hostStale, hostFresh, hostNone) = (Host("stale-1"), Host("fresh-1"), Host("none-1"));
                (instance, application, environment) = (Guid.NewGuid(), Guid.NewGuid(), env.Id);
                HealthSnapshot Snapshot(HealthSubject type, Guid id, Guid? envId, DateTimeOffset evaluated, DateTimeOffset? evidence) => new()
                {
                    TenantId = tenant, SubjectType = type, SubjectId = id, EnvironmentId = envId, State = HealthState.Unhealthy, PolicyVersion = "p", EvaluatedAt = evaluated, LastEvidenceAt = evidence, Since = evaluated,
                };
                db.AddRange(env, service, rule, fresh1, held1, hostStale, hostFresh, hostNone);
                db.HealthSnapshots.AddRange(
                    Snapshot(HealthSubject.Host, hostStale.Id, null, now.AddHours(-1), null),
                    Snapshot(HealthSubject.Host, hostFresh.Id, null, now.AddSeconds(-20), now.AddSeconds(-25)),
                    Snapshot(HealthSubject.Service, service.Id, env.Id, now.AddHours(-1), now.AddHours(-1).AddMinutes(-1)),
                    Snapshot(HealthSubject.Instance, instance, env.Id, now.AddMinutes(-3), now.AddMinutes(-4)),
                    Snapshot(HealthSubject.Application, application, env.Id, now.AddMinutes(-2), null));
                await db.SaveChangesAsync(Ct);
                (fresh, noData, stale, noSnapshot) = (fresh1.Id, held1.Id, hostStale.Id, hostNone.Id);
                _ = hostFresh;
            }
            await using var scope = host.App.Services.CreateAsyncScope();
            var directory = scope.ServiceProvider.GetRequiredService<ICoreDirectory>();
            var staleAfter = TimeSpan.FromMinutes(10);

            // The alert: held without data (not confirmed by evidence), and last evaluated too long ago, against one evaluated just now.
            var held = (await directory.AlertAsync(noData, Ct))!;
            Assert.True(held.NoData);
            Assert.True(now - held.LastEvaluatedAt > staleAfter);
            var current = (await directory.AlertAsync(fresh, Ct))!;
            Assert.False(current.NoData);
            Assert.True(DateTimeOffset.UtcNow - current.LastEvaluatedAt < staleAfter);
            Assert.Contains(await directory.OpenAlertsAsync(10, Ct), a => a.Id == noData && a.NoData && a.LastEvaluatedAt is not null);

            // A stale host snapshot says so, with no telemetry behind it; a fresh one has both times; a host with no snapshot is Unknown with no time at all.
            var staleHost = (await directory.HostAsync("stale-1", Ct))!;
            Assert.Equal("Unhealthy", staleHost.Health);
            Assert.True(DateTimeOffset.UtcNow - staleHost.EvaluatedAt > staleAfter);
            Assert.Null(staleHost.LastEvidenceAt);
            var freshHost = (await directory.HostAsync("fresh-1", Ct))!;
            Assert.True(DateTimeOffset.UtcNow - freshHost.EvaluatedAt < staleAfter);
            Assert.True(freshHost.LastEvidenceAt < freshHost.EvaluatedAt);
            var none = (await directory.HostAsync("none-1", Ct))!;
            Assert.Equal(("Unknown", null, null), (none.Health, none.EvaluatedAt, none.LastEvidenceAt));
            Assert.NotEqual(noSnapshot, stale);

            // Services, instances and applications: the same two times, in their environment, and nothing for ids the tenant doesn't have.
            var serviceHealth = Assert.Single(await directory.ServiceHealthAsync([(await ServiceIdAsync(database))], Ct));
            Assert.True(DateTimeOffset.UtcNow - serviceHealth.EvaluatedAt > staleAfter);
            Assert.NotNull(serviceHealth.LastEvidenceAt);
            var instanceHealth = Assert.Single(await directory.InstanceHealthAsync([instance, Guid.NewGuid()], Ct));
            Assert.Equal((instance, environment, "Unhealthy"), (instanceHealth.SubjectId, instanceHealth.EnvironmentId, instanceHealth.State));
            Assert.True(DateTimeOffset.UtcNow - instanceHealth.EvaluatedAt < staleAfter);
            Assert.NotNull(instanceHealth.LastEvidenceAt);
            var applicationHealth = Assert.Single(await directory.ApplicationHealthAsync([application], Ct));
            Assert.Equal((application, environment, null), (applicationHealth.SubjectId, applicationHealth.EnvironmentId, applicationHealth.LastEvidenceAt));
            // An instance's id is no application's.
            Assert.Empty(await directory.ApplicationHealthAsync([instance], Ct));
            Assert.Empty(await directory.InstanceHealthAsync([], Ct));
            await Assert.ThrowsAsync<ArgumentException>(() => directory.InstanceHealthAsync([.. Enumerable.Range(0, 501).Select(_ => Guid.NewGuid())], Ct));
            var reads = scope.ServiceProvider.GetRequiredService<ICoreCorrelationReads>();
            Assert.NotNull(Assert.Single(await reads.ResourceHealthAsync([stale], Ct)).EvaluatedAt);
        }

        private static async Task<Guid> ServiceIdAsync(ScratchDatabase database)
        {
            await using var db = database.Context();
            return (await db.Services.AsNoTracking().SingleAsync(Ct)).Id;
        }
    }
}
