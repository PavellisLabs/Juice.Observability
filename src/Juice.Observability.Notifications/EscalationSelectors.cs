using Juice.Observability.Data;
using Juice.Observability.Extensibility;
using Juice.Observability.Rules.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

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

    /// <summary>
    /// The core's own selection while it carries escalation (<c>Modules:escalation:Internal</c>): the enabled policies of the platform's own table that match the alert
    /// (<see cref="EscalationSelection"/>), the first by key. It is the selector of the host, as a module's is once the core's is off, so the adapter asks one thing.
    /// </summary>
    internal sealed class BuiltInEscalationSelector(PlatformDbContext db, ILogger<BuiltInEscalationSelector> logger) : IAlertEscalationSelector
    {
        public async Task<string?> SelectAsync(AlertEscalationContext alert, CancellationToken ct)
        {
            var row = await db.Alerts.AsNoTracking().Where(a => a.Id == alert.AlertId).Select(a => new { a.TenantId, a.Severity }).SingleOrDefaultAsync(ct);
            if (row is null)
            {
                return null;
            }
            return await PickAsync(db, logger, alert.AlertId, row.TenantId, new AlertContext(alert.RuleKey, alert.SubjectKey, row.Severity), row.Severity, ct);
        }

        /// <summary>The first matching enabled policy's key; more than one is logged.</summary>
        internal static async Task<string?> PickAsync(PlatformDbContext db, ILogger logger, Guid alertId, Guid tenantId, AlertContext context, AlertSeverity severity, CancellationToken ct)
        {
            var enabled = await db.EscalationPolicies.AsNoTracking().Where(p => p.TenantId == tenantId && p.Enabled).ToListAsync(ct);
            var matching = EscalationSelection.Match(enabled, context, severity);
            if (matching.Count == 0)
            {
                return null;
            }
            if (matching.Count > 1)
            {
                logger.LogWarning("Alert {Alert} matches {Count} escalation policies ({Policies}); the notification pipeline escalates by {Policy} only",
                    alertId, matching.Count, string.Join(", ", matching.Select(p => p.Key)), matching[0].Key);
            }
            return matching[0].Key;
        }
    }

    /// <summary>The host's selector while the core has none and no module took escalation over: nothing escalates (alerts still fire and send).</summary>
    internal sealed class NoEscalationSelector : IAlertEscalationSelector
    {
        public Task<string?> SelectAsync(AlertEscalationContext alert, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    public static class EscalationSelectorExtensions
    {
        /// <summary>
        /// The module's selector of the escalation policy of a firing alert (<see cref="IAlertEscalationSelector"/>): one per host. Refused while the core selects itself
        /// (<c>Modules:escalation:Internal</c>), and when another module's selector is registered. It is a scoped service, built from the container.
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
            if (current.ImplementationType == typeof(BuiltInEscalationSelector))
            {
                throw new ModuleCompositionException($"Module '{module}' escalation selector is refused: the core selects escalation policies itself ({Data.CoreMovedFeatures.SwitchKey(Data.CoreMovedFeatures.Escalation)} is true).");
            }
            if (current.ImplementationType != typeof(NoEscalationSelector))
            {
                var by = b.Services.Where(d => d.ServiceType == typeof(ModuleEscalationSelector)).Select(d => d.ImplementationInstance).OfType<ModuleEscalationSelector>().FirstOrDefault()?.Module;
                throw new ModuleCompositionException($"Module '{module}' escalation selector is refused: a selector is already registered{(by is null ? "" : $" by module '{by}'")}.");
            }
            b.Services.Remove(current);
            b.Services.AddScoped<IAlertEscalationSelector, T>();
            b.Services.AddSingleton(new ModuleEscalationSelector(module));
            return b;
        }
    }

    /// <summary>The module that holds the host's escalation selector (the host's own record: only <see cref="EscalationSelectorExtensions"/> makes it).</summary>
    internal sealed record ModuleEscalationSelector(string Module);
}
