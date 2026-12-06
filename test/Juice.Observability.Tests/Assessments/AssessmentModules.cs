using Juice.Observability.Api.Assessments;
using Juice.Observability.Api.Evidence;
using Juice.Observability.Extensibility;

namespace Juice.Observability.Tests.Assessments
{
    public sealed class GuessProducer;

    public sealed class ChangesProducer;

    public sealed class SecondProducer;

    /// <summary>The <c>ai-x</c> module of the review's attack: it writes as its own producer, and may not write as <c>pro-changes</c>.</summary>
    public sealed class AiModule : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("ai-x", "AI", "1.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module) => module.AddAssessmentProducer<GuessProducer>("guess", "ai");
    }

    public sealed class ProModule : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("pro-changes", "Pro", "1.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module) => module.AddAssessmentProducer<ChangesProducer>("changes", "rule");
    }

    public sealed class ForeignTypeModule : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("foreign-type", "Foreign", "1.0.0", "[2.0.0,3.0.0)");

        // A type of the Data assembly: not this module's.
        public void ConfigureServices(IModuleServicesBuilder module) => module.AddAssessmentProducer<Juice.Observability.Data.PlatformTenant>("tenant", "rule");
    }

    public sealed class TwiceModule : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("twice-module", "Twice", "1.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module) => module.AddAssessmentProducer<SecondProducer>("a", "rule").AddAssessmentProducer<SecondProducer>("b", "rule");
    }

    /// <summary>Another module claiming the type <see cref="ProModule"/> registered.</summary>
    public sealed class ThiefModule : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("thief-module", "Thief", "1.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module) => module.AddAssessmentProducer<ChangesProducer>("changes", "rule");
    }

    public sealed class AiRuleModule : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("ai-rules", "AI rules", "1.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module) => module.AddAssessmentProducer<GuessProducer>("guess", "rule");
    }

    public sealed class PlainAiModule : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("plain-module", "Plain", "1.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module) => module.AddAssessmentProducer<GuessProducer>("guess", "ai");
    }

    public sealed class BadNameModule : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("badname-module", "Bad name", "1.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module) => module.AddAssessmentProducer<GuessProducer>("Bad_Name", "rule");
    }

    public sealed class BadKindModule : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("badkind-module", "Bad kind", "1.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module) => module.AddAssessmentProducer<GuessProducer>("guess", "magic");
    }

    public sealed class P1; public sealed class P2; public sealed class P3; public sealed class P4; public sealed class P5; public sealed class P6;
    public sealed class P7; public sealed class P8; public sealed class P9; public sealed class P10; public sealed class P11;

    public sealed class TooManyModule : IObservabilityModule
    {
        public ModuleInfo Info { get; } = new("many-module", "Many", "1.0.0", "[2.0.0,3.0.0)");

        public void ConfigureServices(IModuleServicesBuilder module) => module
            .AddAssessmentProducer<P1>("p1", "rule").AddAssessmentProducer<P2>("p2", "rule").AddAssessmentProducer<P3>("p3", "rule").AddAssessmentProducer<P4>("p4", "rule")
            .AddAssessmentProducer<P5>("p5", "rule").AddAssessmentProducer<P6>("p6", "rule").AddAssessmentProducer<P7>("p7", "rule").AddAssessmentProducer<P8>("p8", "rule")
            .AddAssessmentProducer<P9>("p9", "rule").AddAssessmentProducer<P10>("p10", "rule").AddAssessmentProducer<P11>("p11", "rule");
    }

    /// <summary>What the writer stores, and which subjects exist, with no database.</summary>
    internal sealed class FakeStore : IAssessmentStore
    {
        public List<(Guid Tenant, Assessment Assessment)> Saved { get; } = [];

        public bool SubjectExists { get; set; } = true;

        public Task<bool> SubjectExistsAsync(Guid tenantId, EvidenceTarget target, Guid subjectId, CancellationToken ct) => Task.FromResult(SubjectExists);

        public bool Moved { get; set; }

        public Task<bool> SaveAsync(Guid tenantId, Assessment assessment, CancellationToken ct)
        {
            if (Moved) return Task.FromResult(false);
            Saved.Add((tenantId, assessment));
            return Task.FromResult(true);
        }
    }

    /// <summary>Resolves every reference as found, except those a test names; remembers the tenant it was asked in.</summary>
    internal sealed class FakeResolver : IEvidenceResolver
    {
        public Dictionary<EvidenceRef, EvidenceResolution> Answers { get; } = [];

        public List<Guid> Tenants { get; } = [];

        public Task<IReadOnlyDictionary<EvidenceRef, (EvidenceResolution State, EvidenceRecordDto? Record)>> ResolveAsync(Guid tenantId, IReadOnlyCollection<EvidenceRef> refs, CancellationToken ct)
        {
            Tenants.Add(tenantId);
            return Task.FromResult<IReadOnlyDictionary<EvidenceRef, (EvidenceResolution, EvidenceRecordDto?)>>(
                refs.ToDictionary(r => r, r => (Answers.GetValueOrDefault(r, EvidenceResolution.Found), (EvidenceRecordDto?)null)));
        }
    }
}
