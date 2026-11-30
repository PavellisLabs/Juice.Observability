using Juice.Notifications.Api.Contracts;
using Juice.Notifications.Embedded;
using Juice.Notifications.Hosting;
using Juice.Observability.Extensibility;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Observability.Notifications
{
    /// <summary>
    /// The pipeline's escalation policies, as a module that took escalation over may ask (core 2.0 M5, W-29): the embedded tenant's, in the same process, never
    /// another tenant's. The platform keeps which policy an alert escalates by (the module's selector); the pipeline keeps what it does, under the same key.
    /// </summary>
    public interface IPipelineEscalationPolicies
    {
        /// <summary>Whether the embedded tenant has a pipeline escalation policy with this key.</summary>
        Task<bool> ExistsAsync(string key, CancellationToken ct);
    }

    /// <summary>The host's selector while no module took escalation over: nothing escalates (alerts still fire and send; the alert types' escalate step finds no label).</summary>
    internal sealed class NoEscalationSelector : IAlertEscalationSelector
    {
        public Task<string?> SelectAsync(AlertEscalationContext alert, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    public static class EscalationSelectorExtensions
    {
        /// <summary>
        /// The module's selector of the escalation policy of a firing alert (<see cref="IAlertEscalationSelector"/>): one per host. Refused when another module's selector is
        /// registered. It is a scoped service, built from the container. The core offers no escalation policy page (<c>AdminPages.EscalationPolicies</c>) until a module has a
        /// selector: registering one adds the page to the pipeline's admin pages (its endpoints are mapped and <c>/access</c> lists it), and a refused module takes it back.
        /// </summary>
        public static IModuleServicesBuilder AddEscalationSelector<T>(this IModuleServicesBuilder b) where T : class, IAlertEscalationSelector
        {
            ArgumentNullException.ThrowIfNull(b);
            NotificationModuleExtensions.RequireHost(b);
            var module = b.Module.Name;
            var current = b.Services.LastOrDefault(d => d.ServiceType == typeof(IAlertEscalationSelector));
            if (current is null)
            {
                throw new ModuleCompositionException($"Module '{module}' escalation selector is refused: the notification pipeline isn't registered (AddJuiceObservability registers it).");
            }
            if (current.ImplementationType != typeof(NoEscalationSelector))
            {
                var by = b.Services.Where(d => d.ServiceType == typeof(ModuleEscalationSelector)).Select(d => d.ImplementationInstance).OfType<ModuleEscalationSelector>().FirstOrDefault()?.Module;
                throw new ModuleCompositionException($"Module '{module}' escalation selector is refused: a selector is already registered{(by is null ? "" : $" by module '{by}'")}.");
            }
            b.Services.Remove(current);
            b.Services.AddScoped<IAlertEscalationSelector, T>();
            b.Services.AddSingleton(new ModuleEscalationSelector(module));
            SyncAdminPages(NotificationModuleExtensions.Options(b), b.Services);
            return b;
        }

        /// <summary>
        /// Puts the pipeline's escalation policy page back in the admin pages while a module holds the host's selector, and takes it out otherwise (a refused module's selector goes with its
        /// services; the options are the host's own object and need this, as the types' templates do). The page keeps its place in the menu order.
        /// </summary>
        internal static void SyncAdminPages(NotificationsEmbeddedOptions options, IServiceCollection services)
        {
            var held = services.Any(d => d.ServiceType == typeof(ModuleEscalationSelector));
            var has = options.AdminPages.Contains(AdminPages.EscalationPolicies);
            if (held && !has)
            {
                var offered = AdminPages.Embedded.Where(p => p == AdminPages.EscalationPolicies || options.AdminPages.Contains(p)).ToList();
                options.AdminPages.Clear();
                options.AdminPages.AddRange(offered);
            }
            else if (!held && has)
            {
                options.AdminPages.Remove(AdminPages.EscalationPolicies);
            }
            // The pipeline copied the pages into its hosting singleton when it was registered, before the modules composed: that copy is what maps the endpoints and what
            // /access lists, so it is replaced (not yet resolved: modules compose while services are being added) by one with the options' pages.
            var hosting = services.LastOrDefault(d => d.ServiceType == typeof(NotificationsHosting));
            if (hosting?.ImplementationInstance is NotificationsHosting current && !(current.AdminPages ?? []).SequenceEqual(options.AdminPages))
            {
                services.Remove(hosting);
                services.AddSingleton(new NotificationsHosting(current.Mode, current.EmbeddedTenantId, current.Inbox, options.AdminPages.ToList()));
            }
        }
    }

    /// <summary>The module that holds the host's escalation selector (the host's own record: only <see cref="EscalationSelectorExtensions"/> makes it).</summary>
    internal sealed record ModuleEscalationSelector(string Module);
}
