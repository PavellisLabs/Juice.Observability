using Juice.Observability.Api.Modules.CoreServices;
using Juice.Observability.Data;
using Juice.Observability.Discovery;
using Juice.Observability.Extensibility;
using Juice.Observability.Rules;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Api.Modules.AlertSources
{
    /// <summary>The host's <see cref="IAlertSourceComposer"/>, registered as an instance before any module composes.</summary>
    internal sealed class AlertSourceComposerService : IAlertSourceComposer
    {
        public void AddAlertSource(IModuleServicesBuilder b, string template) => AlertSourceComposer.Add(b, template);
    }

    /// <summary>
    /// <c>AddAlertSource</c> (reached through the contract assembly's extension): declares a template's alert source and registers it as a keyed scoped
    /// <see cref="IAlertSource"/>, with the template's <see cref="IManagedAlertRules"/> under the same key. A template is declared once per host, is never a
    /// registry template (the ten built-ins evaluate through the rule scheduler), and is <c>&lt;module&gt;.&lt;name&gt;</c> of the declaring module, or a key that
    /// moved out of the core (<see cref="CoreMovedTemplates"/>, <c>SloBurn</c>), which any one module may claim: the first claim stands, a second is refused.
    /// </summary>
    internal static partial class AlertSourceComposer
    {
        // The templates the registry evaluates: every RuleTemplate the core runs a query for. SloBurn (moved) and IntegrationHealth have alert sources instead.
        private static readonly HashSet<string> Registry = Enum.GetNames<RuleTemplate>()
            .Where(n => !CoreMovedTemplates.All.Contains(n) && n != IntegrationHealthTemplate).ToHashSet(StringComparer.Ordinal);

        private const string IntegrationHealthTemplate = IntegrationHealthRule.Template;

        public static void Add(IModuleServicesBuilder b, string template)
        {
            CoreBuilders.Require(b);
            var module = b.Module.Name;
            if (string.IsNullOrEmpty(template) || template.Length > 40)
            {
                throw new ModuleCompositionException($"Module '{module}' declares an alert source with no template, or one over 40 characters.");
            }
            if (Registry.Contains(template))
            {
                throw new ModuleCompositionException($"Module '{module}' can't declare an alert source for '{template}': it is a template of the rule registry, evaluated by the rule scheduler.");
            }
            // The core's own templates that moved or belong to a module keep their casing (the built-in's): a moved key is claimed by one module, whichever it is
            // (a guard against mistakes, not a security boundary: W-15), and the integration health template is the integrations module's. Any other template is
            // the declaring module's, by the same key rules as a module's rule template (RuleTemplateKeys).
            if (template == IntegrationHealthTemplate)
            {
                if (module != "integrations")
                {
                    throw new ModuleCompositionException($"Module '{module}' can't declare an alert source for '{template}': it is the integrations module's.");
                }
            }
            else if (!CoreMovedTemplates.All.Contains(template) && RuleTemplateKeys.Error(module, template) is { } invalid)
            {
                throw new ModuleCompositionException($"Module '{module}' can't declare an alert source for '{template}': {invalid}.");
            }
            // A module's rule template is a registry template too: the key is the template's, not an alert source's.
            if (b.Services.Any(d => d.ServiceType == typeof(ModuleRuleContribution) && d.ImplementationInstance is ModuleRuleContribution c
                && typeof(IRuleTemplate).IsAssignableFrom(c.Type) && c.Type.GetConstructor(Type.EmptyTypes) is not null
                && ((IRuleTemplate)Activator.CreateInstance(c.Type)!).Info.Key == template))
            {
                throw new ModuleCompositionException($"Module '{module}' can't declare an alert source for '{template}': it is a rule template of the registry.");
            }
            if (b.Services.Any(d => d.ServiceType == typeof(IAlertSource) && d.IsKeyedService && d.ServiceKey is string declared && declared.EndsWith(":" + template, StringComparison.Ordinal)))
            {
                var holder = b.Services.Where(d => d.ServiceType == typeof(ModuleAlertSourceDeclaration)).Select(d => d.ImplementationInstance).OfType<ModuleAlertSourceDeclaration>()
                    .FirstOrDefault(d => d.Template == template)?.Module;
                throw new ModuleCompositionException($"Module '{module}' can't declare an alert source for '{template}': it is already declared{(holder is null ? "" : $" by module '{holder}'")}.");
            }
            // For the registry, which refuses a rule template with the same key whichever way the template is built.
            b.Services.AddSingleton(new ModuleAlertSourceDeclaration(module, template));
            // The command an alert source sends outside a transaction: internal, so the mediator's assembly scan doesn't find it.
            b.Services.TryAddTransient<Juice.MediatR.IRequestHandler<ApplyAlertSignals, AlertSourceResult>, ApplyAlertSignalsHandler>();
            var key = AlertSourceKeys.Key(module, template);
            b.Services.AddKeyedScoped<IAlertSource>(key, (services, _) => new PlatformAlertSource(template, services.GetRequiredService<PlatformDbContext>(), services,
                services.GetRequiredService<IOptions<PlatformOptions>>(), services.GetRequiredService<TimeProvider>()));
            // The template's managed rules: resolvable by the same key, so only the module that claimed the template reaches them.
            b.Services.AddKeyedScoped<IManagedAlertRules>(key, (services, _) => new ManagedAlertRules(module, template, services.GetRequiredService<PlatformDbContext>(),
                services.GetRequiredService<PlatformTenantCache>(), services.GetRequiredService<SystemWriteScope>(), services.GetRequiredService<TimeProvider>()));
        }
    }
}
