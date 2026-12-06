using System.Text.RegularExpressions;
using Juice.Observability.Api.Evidence;
using Juice.Observability.Api.Modules;
using Juice.Observability.Data;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Api.Assessments
{
    /// <summary>What a module's registration fixed at composition: the producer's name and kind, bound to the module and to its type.</summary>
    internal sealed record AssessmentProducerBinding(string Module, string Producer, string Kind, Type Type);

    /// <summary>The host's <see cref="IAssessmentComposer"/>, registered as an instance before any module composes.</summary>
    internal sealed partial class AssessmentComposerService : IAssessmentComposer
    {
        public static readonly IReadOnlyList<string> Kinds = ["rule", "statistical", "correlation", "ai"];

        [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,29}$", RegexOptions.CultureInvariant)]
        private static partial Regex Name();

        public void AddProducer<TProducer>(IModuleServicesBuilder b, string name, string producerKind) where TProducer : class
        {
            // Only the host's own builder: a stand-in could report another module's name.
            CoreBuilders.Require(b);
            var module = b.Module.Name;
            if (!Name().IsMatch(name ?? ""))
            {
                throw new ModuleCompositionException($"Module '{module}' assessment producer name '{name}' is refused: lowercase letters, digits and '-', 1 to 30, starting with a letter or digit.");
            }
            if (!Kinds.Contains(producerKind))
            {
                throw new ModuleCompositionException($"Module '{module}' assessment producer '{name}' has kind '{producerKind}': one of {string.Join(", ", Kinds)}.");
            }
            // The kind ai and an ai-* module go together, so a producer's kind says what it is.
            if (module.StartsWith("ai-", StringComparison.Ordinal) != (producerKind == "ai"))
            {
                throw new ModuleCompositionException($"Module '{module}' assessment producer '{name}': the kind 'ai' is for modules named 'ai-*' only, and they write no other kind.");
            }
            var declared = b.Services.Where(d => d.ServiceType == typeof(AssessmentProducerBinding)).Select(d => (AssessmentProducerBinding)d.ImplementationInstance!).ToList();
            if (declared.Any(r => r.Type == typeof(TProducer)))
            {
                throw new ModuleCompositionException($"Module '{module}' registers assessment producer {typeof(TProducer).Name} twice, or another module already did.");
            }
            if (declared.Count(r => r.Module == module) >= AssessmentModuleExtensions.MaxProducersPerModule)
            {
                throw new ModuleCompositionException($"Module '{module}' registers more than {AssessmentModuleExtensions.MaxProducersPerModule} assessment producers.");
            }
            var binding = new AssessmentProducerBinding(module, $"{module}.{name}", producerKind, typeof(TProducer));
            b.Services.AddSingleton(binding);
            // The only way to a writer: the type, with the binding fixed here. No plain or keyed IAssessmentWriter exists.
            b.Services.AddScoped<IAssessmentWriter<TProducer>>(sp => new AssessmentWriter<TProducer>(binding, sp.GetRequiredService<IAssessmentStore>(), sp.GetRequiredService<IEvidenceResolver>()));
        }
    }

    public static class AssessmentServiceExtensions
    {
        /// <summary>The assessment composer and the store. Before <c>AddInternalModules</c>: modules compose against the composer.</summary>
        public static IServiceCollection AddPlatformAssessments(this IServiceCollection services)
        {
            services.AddSingleton<IAssessmentComposer>(new AssessmentComposerService());
            services.AddScoped<IAssessmentStore, AssessmentStore>();
            return services;
        }

        /// <summary>
        /// Run when the routes are mapped, before the host starts: a producer type must be declared in the assembly of the module that registered it. The module
        /// is not known to its builder, so the check is made here, where the registry holds each module.
        /// </summary>
        internal static void VerifyAssessmentProducers(this IServiceProvider services)
        {
            var registry = services.GetRequiredService<ModuleRegistry>();
            foreach (var binding in services.GetServices<AssessmentProducerBinding>())
            {
                var module = registry.Entries.First(e => e.Info.Name == binding.Module).Module;
                if (binding.Type.Assembly != module.GetType().Assembly)
                {
                    throw new ModuleCompositionException($"Module '{binding.Module}' registers assessment producer {binding.Type.FullName} from another assembly: a producer is a type of its own module.");
                }
            }
        }
    }
}
