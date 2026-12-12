using System.Security.Claims;
using System.Text.Json;
using Juice.Notifications;
using Juice.Notifications.Api.Contracts;
using Juice.Notifications.Embedded;
using Juice.Notifications.Inbox;
using Juice.Notifications.Types;
using Juice.Observability.Api;
using Juice.Observability.Api.Modules;
using Juice.Observability.Data;
using Microsoft.EntityFrameworkCore;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Juice.Observability.Notifications;
using Juice.Observability.Tests.ModuleNotifications;
using Juice.Observability.Tests.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Tests.M5Seams
{
    /// <summary>
    /// What the modules that took escalation and agents over send and decide through the core (core 2.0 M5, W-29): the moved chat channels, the chat templates of the alert
    /// types, the notifications a module queues, the escalation selector and the inbox decisions. The composition ones need no database.
    /// </summary>
    [Trait("Milestone", "C2-M5")]
    public sealed class NotificationSeamTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static WebApplicationBuilder Core()
        {
            var builder = CoreHost.CreateBuilder();
            builder.Services.AddJuiceObservability(builder.Configuration);
            return builder;
        }

        private static NotificationsEmbeddedOptions Embedded(IServiceCollection services)
            => (NotificationsEmbeddedOptions)services.Single(s => s.ServiceType == typeof(NotificationsEmbeddedOptions)).ImplementationInstance!;

        private static ChannelDefinition Channel(string key) => new(key, AddressKind.None, default, ContentShape.Body, false, false);

        private static string Refused<T>(WebApplicationBuilder builder) where T : IObservabilityModule, new()
            => Assert.Throws<ModuleCompositionException>(() => builder.AddObservabilityModule<T>()).Message;

        // ─── Moved channels ────────────────────────────────────────────────────

        public abstract class ChatModule(string name, params string[] channels) : IObservabilityModule
        {
            public ModuleInfo Info { get; } = new(name, name, "2.0.0", "[2.0.0,3.0.0)");

            protected virtual void Register(IServiceCollection services)
            {
                foreach (var channel in channels)
                {
                    services.AddSingleton(Channel(channel));
                    services.AddSingleton<INotificationProvider>(new ChatStub(channel));
                }
            }

            public virtual void ConfigureServices(IModuleServicesBuilder module) => module.AddMovedChannels(Register, channels);
        }

        public sealed class SlackA() : ChatModule("chat-a", "slack");

        public sealed class SlackB() : ChatModule("chat-b", "slack");

        public sealed class TeamsOnly() : ChatModule("chat-c", "teams");

        public sealed class NotMoved() : ChatModule("chat-d", "pager");

        public sealed class ExtraChannel() : ChatModule("chat-e", "slack")
        {
            protected override void Register(IServiceCollection services)
            {
                base.Register(services);
                services.AddSingleton(Channel("pager"));
            }
        }

        public sealed class ForeignProvider() : ChatModule("chat-f", "slack")
        {
            protected override void Register(IServiceCollection services)
            {
                services.AddSingleton(Channel("slack"));
                services.AddSingleton<INotificationProvider>(new ChatStub("teams"));
            }
        }

        public sealed class ByType() : ChatModule("chat-g", "slack")
        {
            protected override void Register(IServiceCollection services)
            {
                services.AddSingleton(Channel("slack"));
                services.AddSingleton<INotificationProvider, SlackStub>();
            }
        }

        public sealed class SlackStub() : ChatStub("slack");

        [Fact]
        public void Moved_channel_claimed_once()
        {
            var builder = Core();
            builder.AddObservabilityModule<SlackA>();
            // Each channel has one module: the second claim names the first, and a refused module leaves nothing of its own behind.
            var before = builder.Services.Count;
            Assert.Contains("'slack' is already claimed by module 'chat-a'", Refused<SlackB>(builder));
            Assert.Equal(before, builder.Services.Count);
            Assert.Equal(1, builder.Services.Count(d => d.ServiceType == typeof(ModuleProviderRegistration)));
            // The other moved channel is free, and a type-built provider is accepted (checked when the host starts).
            builder.AddObservabilityModule<TeamsOnly>();
            Core().AddObservabilityModule<ByType>();

            // Only the moved ones, only what was claimed, only its own providers.
            Assert.Contains("name each of", Refused<NotMoved>(Core()));
            Assert.Contains("adds channel 'pager', which isn't one of those it claimed", Refused<ExtraChannel>(Core()));
            Assert.Contains("serves a channel the module didn't claim", Refused<ForeignProvider>(Core()));
            // The ordinary path still refuses a core channel: a module can't take slack with AddNotificationChannels.
            Assert.Contains("core channel", Refused<SlackByTheOrdinaryWay>(Core()));
        }

        public sealed class SlackByTheOrdinaryWay : IObservabilityModule
        {
            public ModuleInfo Info { get; } = new("chat-h", "Chat h", "2.0.0", "[2.0.0,3.0.0)");

            public void ConfigureServices(IModuleServicesBuilder module) => module.AddNotificationChannels(s => s.AddSingleton(Channel("slack")));
        }

        [Fact]
        public void The_core_registers_no_chat_provider_and_no_chat_template()
        {
            var builder = Core();
            Assert.DoesNotContain(builder.Services, d => d.ServiceType == typeof(INotificationProvider) && d.ImplementationType?.Namespace?.Contains("Chat", StringComparison.Ordinal) == true);
            var types = Embedded(builder.Services).Types.ToList();
            Assert.All(types.Where(t => t.Key!.StartsWith("observability.alert.", StringComparison.Ordinal)), t =>
            {
                Assert.False(t.Templates!.Value.TryGetProperty("slack", out _) || t.Templates.Value.TryGetProperty("teams", out _));
                Assert.True(t.Templates.Value.TryGetProperty("webhook", out _) && t.Templates.Value.TryGetProperty("email", out _) && t.Templates.Value.TryGetProperty("inbox", out _));
            });
        }

        // ─── Chat templates ────────────────────────────────────────────────────

        private static readonly Dictionary<string, string> Firing = new() { [ObservabilityTypes.AlertFiring] = "Title: x\ny" };

        public sealed class TemplatesWithoutClaim : IObservabilityModule
        {
            public ModuleInfo Info { get; } = new("tpl-a", "Tpl a", "2.0.0", "[2.0.0,3.0.0)");

            public void ConfigureServices(IModuleServicesBuilder module) => module.AddAlertChannelTemplates("slack", Firing);
        }

        public sealed class TemplatesOfAnotherType() : ChatModule("tpl-b", "slack")
        {
            public override void ConfigureServices(IModuleServicesBuilder module)
            {
                base.ConfigureServices(module);
                module.AddAlertChannelTemplates("slack", new Dictionary<string, string> { [ObservabilityTypes.ActionApproval] = "Title: x\ny" });
            }
        }

        public sealed class TemplatesOfAnotherChannel() : ChatModule("tpl-e", "slack")
        {
            public override void ConfigureServices(IModuleServicesBuilder module)
            {
                base.ConfigureServices(module);
                module.AddAlertChannelTemplates("teams", Firing);
            }
        }

        public sealed class TemplatesThenRefused() : ChatModule("tpl-c", "slack")
        {
            public override void ConfigureServices(IModuleServicesBuilder module)
            {
                base.ConfigureServices(module);
                module.AddAlertChannelTemplates("slack", Firing);
                throw new ModuleCompositionException("the module fails after adding its templates");
            }
        }

        public sealed class TemplatesFromTheClaimer() : ChatModule("tpl-d", "slack")
        {
            public override void ConfigureServices(IModuleServicesBuilder module)
            {
                base.ConfigureServices(module);
                module.AddAlertChannelTemplates("slack", Firing);
            }
        }

        private static JsonElement TemplatesOf(IServiceCollection services, string type) => Embedded(services).Types.Single(t => t.Key == type).Templates!.Value;

        [Fact]
        public void Chat_templates_only_on_alert_types_of_claiming_module()
        {
            Assert.Contains("didn't claim the channel", Refused<TemplatesWithoutClaim>(Core()));
            Assert.Contains("isn't an alert type of the core", Refused<TemplatesOfAnotherType>(Core()));
            Assert.Contains("didn't claim the channel", Refused<TemplatesOfAnotherChannel>(Core()));

            // The claimer's go on the firing type and only there; the core's other channels' templates are as they were.
            var builder = Core();
            var resolved = TemplatesOf(builder.Services, ObservabilityTypes.AlertResolved).GetRawText();
            builder.AddObservabilityModule<TemplatesFromTheClaimer>();
            Assert.Equal("Title: x\ny", TemplatesOf(builder.Services, ObservabilityTypes.AlertFiring).GetProperty("slack").GetString());
            Assert.True(TemplatesOf(builder.Services, ObservabilityTypes.AlertFiring).TryGetProperty("webhook", out _));
            Assert.Equal(resolved, TemplatesOf(builder.Services, ObservabilityTypes.AlertResolved).GetRawText());
        }

        /// <summary>
        /// A recovered alert leaves one inbox item (#439): the resolved type stays out of the inbox (the firing's item shows "Recovered"), the
        /// firing keeps it, and a module adding chat templates changes neither.
        /// </summary>
        [Fact]
        public void The_resolved_type_stays_out_of_the_inbox()
        {
            var builder = Core();
            builder.AddObservabilityModule<TemplatesFromTheClaimer>();
            var types = Embedded(builder.Services).Types;
            Assert.False(types.Single(t => t.Key == ObservabilityTypes.AlertResolved).Inbox);
            Assert.NotEqual(false, types.Single(t => t.Key == ObservabilityTypes.AlertFiring).Inbox);
        }

        [Fact]
        public void A_refused_module_takes_its_chat_templates_back()
        {
            var builder = Core();
            var before = TemplatesOf(builder.Services, ObservabilityTypes.AlertFiring).GetRawText();
            Assert.Contains("fails after adding", Refused<TemplatesThenRefused>(builder));
            Assert.Equal(before, TemplatesOf(builder.Services, ObservabilityTypes.AlertFiring).GetRawText());
            // The claim went with it: the channel is free again.
            builder.AddObservabilityModule<SlackA>();
        }

        // ─── What a module sends ───────────────────────────────────────────────

        [Fact]
        public async Task Module_enqueue_unknown_type_refused()
        {
            await using var host = await ModuleTestHost.StartAsync(b => b.AddObservabilityModule<NotifySampleModule>());
            await using var scope = host.App.Services.CreateAsyncScope();
            var notifications = scope.ServiceProvider.GetRequiredKeyedService<IModuleNotifications>(NotifySampleModule.Name);
            Assert.Null(scope.ServiceProvider.GetService<IModuleNotifications>());

            // A core type, a type nobody declared and another module's own: none is the module's to send.
            foreach (var type in new[] { ObservabilityTypes.AlertFiring, ObservabilityTypes.ActionApproval, "observability.nobody.ping", "" })
            {
                var refused = Assert.Throws<InvalidOperationException>(() => notifications.Enqueue(new NotificationToSend(type, "k")));
                Assert.Contains("declared or claimed", refused.Message);
            }
            Assert.False(ModuleNotificationFlush.HasPending(scope.ServiceProvider, NotifySampleModule.Name));

            // Its own is queued, and waits for a save: nothing is sent from here.
            notifications.Enqueue(new NotificationToSend(NotifySampleModule.Ping, "k1"));
            Assert.True(ModuleNotificationFlush.HasPending(scope.ServiceProvider, NotifySampleModule.Name));
            Assert.False(ModuleNotificationFlush.HasPending(scope.ServiceProvider, "other"));
            for (var i = 1; i < ModuleNotificationQueue.MaxQueued; i++)
            {
                notifications.Enqueue(new NotificationToSend(NotifySampleModule.Ping, $"k{i + 1}"));
            }
            Assert.Throws<InvalidOperationException>(() => notifications.Enqueue(new NotificationToSend(NotifySampleModule.Ping, "one-too-many")));
        }

        // ─── The escalation selector ───────────────────────────────────────────

        public sealed class SelectorA : IObservabilityModule
        {
            public ModuleInfo Info { get; } = new("sel-a", "Sel a", "2.0.0", "[2.0.0,3.0.0)");

            public void ConfigureServices(IModuleServicesBuilder module) => module.AddEscalationSelector<FixedSelector>();
        }

        public sealed class SelectorB : IObservabilityModule
        {
            public ModuleInfo Info { get; } = new("sel-b", "Sel b", "2.0.0", "[2.0.0,3.0.0)");

            public void ConfigureServices(IModuleServicesBuilder module) => module.AddEscalationSelector<FixedSelector>();
        }

        [Fact]
        public void Second_escalation_selector_refused()
        {
            var builder = Core();
            // The host starts with one that selects nothing; the first module's replaces it.
            Assert.Equal(typeof(NoEscalationSelector), builder.Services.Last(d => d.ServiceType == typeof(IAlertEscalationSelector)).ImplementationType);
            builder.AddObservabilityModule<SelectorA>();
            Assert.Equal(typeof(FixedSelector), builder.Services.Last(d => d.ServiceType == typeof(IAlertEscalationSelector)).ImplementationType);
            var before = builder.Services.Count;
            Assert.Contains("already registered by module 'sel-a'", Refused<SelectorB>(builder));
            Assert.Equal(before, builder.Services.Count);
            Assert.Single(builder.Services, d => d.ServiceType == typeof(IAlertEscalationSelector));
        }

        // ─── N1 and N3: the pipeline's admin pages and optional channels ───────

        [Fact]
        public void The_core_offers_no_escalation_policy_page_and_lists_the_chat_channels_as_optional()
        {
            var options = Embedded(Core().Services);
            // N1: the embedded pages less the escalation policies (their endpoints are unmapped, /access lists only these).
            Assert.Equal(AdminPages.Embedded.Where(p => p != AdminPages.EscalationPolicies), options.AdminPages);
            Assert.DoesNotContain(AdminPages.EscalationPolicies, options.AdminPages);
            // N3: slack and teams are the escalation module's; an integration of one is kept, unavailable, and the pipeline still starts.
            Assert.Equal(["slack", "teams"], options.OptionalChannels.Order());
        }

        [Fact]
        public void A_module_with_the_selector_brings_the_escalation_policy_page_back_in_menu_order()
        {
            var builder = Core();
            builder.AddObservabilityModule<SelectorA>();
            Assert.Equal(AdminPages.Embedded, Embedded(builder.Services).AdminPages);
            // A refused second selector changes nothing: the page stays, once.
            Refused<SelectorB>(builder);
            Assert.Equal(AdminPages.Embedded, Embedded(builder.Services).AdminPages);
        }

        public sealed class SelectorThenBad : IObservabilityModule
        {
            public ModuleInfo Info { get; } = new("sel-bad", "Sel bad", "2.0.0", "[2.0.0,3.0.0)");

            public void ConfigureServices(IModuleServicesBuilder module)
            {
                module.AddEscalationSelector<FixedSelector>();
                throw new ModuleCompositionException("the module fails after its selector");
            }
        }

        [Fact]
        public void A_module_refused_after_its_selector_takes_the_escalation_policy_page_back()
        {
            var builder = Core();
            Refused<SelectorThenBad>(builder);
            Assert.DoesNotContain(AdminPages.EscalationPolicies, Embedded(builder.Services).AdminPages);
            Assert.Equal(typeof(NoEscalationSelector), builder.Services.Last(d => d.ServiceType == typeof(IAlertEscalationSelector)).ImplementationType);
        }

        // ─── Inbox decisions ───────────────────────────────────────────────────

        public sealed class Decisions : IModuleInboxDecisions
        {
            public static int Called;

            public const string Own = "observability.inbox-mod.item";

            // The module also names a type of the core and one it never declared: neither is its to decide.
            public IReadOnlyCollection<string> Types { get; } = [Own, ObservabilityTypes.AlertFiring, "observability.nobody.item"];

            public Task<IResult?> DecideAsync(Guid tenantId, InboxInteraction interaction, HttpContext http, CancellationToken ct)
            {
                Interlocked.Increment(ref Called);
                return Task.FromResult<IResult?>(null);
            }
        }

        public sealed class InboxModule : IObservabilityModule
        {
            public ModuleInfo Info { get; } = new("inbox-mod", "Inbox mod", "2.0.0", "[2.0.0,3.0.0)");

            public void ConfigureServices(IModuleServicesBuilder module)
            {
                module.AddNotificationTypes(NotifySampleModule.Declare(Decisions.Own));
                module.AddInboxDecisions<Decisions>();
            }
        }

        private static InboxInteraction Interaction(string type, Guid tenant)
        {
            var constructor = typeof(InboxInteraction).GetConstructors().Single();
            var arguments = constructor.GetParameters().Select(p => p.ParameterType == typeof(Guid)
                ? (p.Name!.Equals("TenantId", StringComparison.OrdinalIgnoreCase) ? tenant : Guid.NewGuid())
                : (object?)(p.Name!.ToLowerInvariant() switch
                {
                    "typekey" => type, "correlationkey" => "item:1", "kind" => InteractionKinds.Action, "actionid" => "approve", _ => "x",
                })).ToArray();
            return (InboxInteraction)constructor.Invoke(arguments);
        }

        private static async Task<(ModuleTestHost Host, IInboxInteractionHandler Handler, AsyncServiceScope Scope)> InboxAsync(ScratchDatabase database, Action<WebApplicationBuilder> compose,
            Dictionary<string, string?>? settings = null)
        {
            var host = await ModuleTestHost.StartAsync(compose, database, hostedServices: false, settings);
            var scope = host.App.Services.CreateAsyncScope();
            return (host, ActivatorUtilities.CreateInstance<ObservabilityInboxInteractions>(scope.ServiceProvider), scope);
        }

        private static HttpContext Caller(AsyncServiceScope scope, string tenantClaim)
        {
            var claim = scope.ServiceProvider.GetRequiredService<IOptions<AuthOptions>>().Value.TenantClaim;
            return new DefaultHttpContext
            {
                RequestServices = scope.ServiceProvider,
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(claim, tenantClaim), new Claim(ClaimTypes.Role, "admin")], "test")),
            };
        }

        [Fact]
        public async Task Inbox_decision_other_tenant_403_before_module_called()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (host, handler, scope) = await InboxAsync(database, b => b.AddObservabilityModule<InboxModule>());
            await using var _ = host;
            await using var __ = scope;
            var platformTenant = PlatformOptions.TenantId(LocalStack.TenantKey);
            Decisions.Called = 0;

            // The module decides only its own type: the core's alert type and a type nobody declared are left to the core and the inbox.
            Assert.Equal([ObservabilityTypes.AlertFiring, Decisions.Own], handler.Types.Order(StringComparer.Ordinal));

            // A token of another tenant, or of none, or an item of another tenant: 403, and the module was never asked.
            foreach (var (claim, tenant) in new[] { ("someone-else", platformTenant), (LocalStack.TenantKey, Guid.NewGuid()), ("", platformTenant) })
            {
                var denied = await handler.DecideAsync(Interaction(Decisions.Own, tenant), Caller(scope, claim), Ct);
                Assert.Equal(StatusCodes.Status403Forbidden, (denied as IStatusCodeHttpResult)?.StatusCode);
            }
            Assert.Equal(0, Decisions.Called);

            // This deployment's own token and tenant: the module decides.
            Assert.Null(await handler.DecideAsync(Interaction(Decisions.Own, platformTenant), Caller(scope, LocalStack.TenantKey), Ct));
            Assert.Equal(1, Decisions.Called);
        }

        [Fact]
        public async Task Inbox_decision_on_inactive_tenant_row_403_before_module_called()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (host, handler, scope) = await InboxAsync(database, b => b.AddObservabilityModule<InboxModule>());
            await using var _ = host;
            await using var __ = scope;
            var platformTenant = PlatformOptions.TenantId(LocalStack.TenantKey);
            await using (var db = database.Context())
            {
                await db.Tenants.Where(t => t.Key == LocalStack.TenantKey).ExecuteUpdateAsync(t => t.SetProperty(x => x.Status, TenantStatus.Suspended), Ct);
            }
            Decisions.Called = 0;

            // A bell decision (an approve action) with the right token on a tenant row that is no longer Active: the core refuses before any module decides.
            var approve = new InboxInteraction(platformTenant, Guid.NewGuid(), Guid.NewGuid(), Decisions.Own, "item:1", InteractionKinds.Action, ObservabilityTypes.ApproveAction);
            var denied = await handler.DecideAsync(approve, Caller(scope, LocalStack.TenantKey), Ct);

            Assert.Equal(StatusCodes.Status403Forbidden, (denied as IStatusCodeHttpResult)?.StatusCode);
            Assert.Equal(0, Decisions.Called);
        }

        [Fact]
        public async Task Inbox_type_of_unclaimed_module_unhandled()
        {
            LocalStack.RequireAvailable();
            await using var database = await LocalStack.CreateDatabaseAsync();
            var (host, handler, scope) = await InboxAsync(database, _ => { });
            await using var _ = host;
            await using var __ = scope;
            var platformTenant = PlatformOptions.TenantId(LocalStack.TenantKey);

            // With agents the core's no more, and no module claiming the approval, the handler decides no approval: the inbox answers interaction_unhandled for a type no handler names.
            Assert.DoesNotContain(ObservabilityTypes.ActionApproval, handler.Types);
            var approval = Interaction(ObservabilityTypes.ActionApproval, platformTenant);
            var unhandled = await handler.DecideAsync(approval, Caller(scope, LocalStack.TenantKey), Ct);
            Assert.Equal(StatusCodes.Status409Conflict, (unhandled as IStatusCodeHttpResult)?.StatusCode);
        }
    }
}
