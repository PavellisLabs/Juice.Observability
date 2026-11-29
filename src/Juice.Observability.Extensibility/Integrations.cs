using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Juice.Observability.Extensibility;

// Integration plugins (integration core I1). A plugin is a compiled-in module that registers a descriptor and a class; the core owns instances,
// secrets, scheduling and health. Grows additively: members are never removed or changed.

/// <summary>Checks an instance's configuration against the target system. Scoped per run; resolve nothing else from the host.</summary>
public interface IIntegrationPlugin
{
    Task<ValidationReport> ValidateAsync(IntegrationRunContext context, CancellationToken ct);
}

/// <summary>A plugin that collects (every capability but <see cref="IntegrationCapability.Context"/> and <see cref="IntegrationCapability.Health"/>).</summary>
public interface IIntegrationCollector
{
    Task<CollectionOutcome> CollectAsync(IntegrationRunContext context, ICollectionSinks sinks, CancellationToken ct);
}

/// <summary>
/// Where a collector puts what it found: external references, mappings of them to core entities, and relationship evidence between core entities. Implemented by
/// the core only. A write is checked and buffered; the buffer is saved with the run's outcome, only for a run that Succeeded or was Partial, and the sinks are
/// closed once <see cref="IIntegrationCollector.CollectAsync"/> returns. Changes arrived in I3.
/// </summary>
public interface ICollectionSinks
{
    IExternalRefSink ExternalRefs { get; }

    IMappingSink Mappings { get; }

    IRelationshipEvidenceSink Relationships { get; }

    /// <summary>Needs the Events capability (otherwise every write is <see cref="SinkWrite.NotDeclared"/>).</summary>
    IChangeSink Changes { get; }
}

public enum IntegrationChangeKind { Deployment, Version, Configuration, Other }

/// <summary>
/// A change a plugin reports (a deployment, a version, a configuration change). It is checked and sanitized like <c>POST /changes</c>: <see cref="ExternalKey"/> is
/// required (1 to 128 of <c>[A-Za-z0-9._:/-]</c>), <see cref="OccurredAt"/> is within the last 7 days and at most 5 minutes ahead, a <see cref="IntegrationChangeKind.Version"/>
/// change needs <see cref="ToVersion"/>, and <see cref="Subject"/> is a Service or Resource <see cref="CoreEntityRef"/>, or null. Only the attributes the core allows are kept.
/// </summary>
public sealed record IntegrationChange(IntegrationChangeKind Kind, string ExternalKey, string Summary, DateTimeOffset OccurredAt, CoreEntityRef? Subject = null,
    string? Environment = null, string? FromVersion = null, string? ToVersion = null, IReadOnlyDictionary<string, string>? Attributes = null);

public interface IChangeSink
{
    /// <summary>
    /// Needs the Events capability. Buffered like the other sinks and saved with the run's outcome, under the source <c>integration:&lt;instance id&gt;</c>. A repeated
    /// key in the same run keeps the first; a key an earlier run saved is kept as it was. At most <c>Modules:integrations:MaxChangesPerRun</c> per run.
    /// </summary>
    SinkWrite Record(IntegrationChange change);
}

/// <summary>
/// What a sink did with a write. <see cref="Accepted"/> means buffered: whether it was saved (and whether a core entity it names exists) is known only at the
/// commit, which is counted in the metrics and never reported back.
/// </summary>
public enum SinkWrite { Accepted, Invalid, NotDeclared, OverLimit, Closed }

public interface IExternalRefSink
{
    /// <summary>Needs the Discovery or Metadata capability. Kind <c>&lt;module&gt;.&lt;name&gt;</c> of the plugin's module.</summary>
    SinkWrite Upsert(ExternalRefInput reference);
}

public sealed record ExternalRefInput(string Kind, string ExternalId, string DisplayName, IReadOnlyDictionary<string, string>? Attributes = null);

/// <summary>How a mapping was made. <see cref="Declared"/> comes only from an admin: a plugin's mapping with it is refused.</summary>
public enum MappingBasis { Identifier, Declared, Rule, Inferred }

public interface IMappingSink
{
    /// <summary>
    /// Maps a reference (reported earlier or in this run) to a core entity. Needs the Discovery or Correlation capability. <paramref name="confidence"/> is for
    /// <see cref="MappingBasis.Inferred"/> only (above 0, below 1); any other basis is 1.0.
    /// </summary>
    SinkWrite Map(string kind, string externalId, CoreEntityRef subject, MappingBasis basis, string evidence, double confidence = 1.0);
}

public enum IntegrationRelation { Calls, PublishesTo, ConsumesFrom, UsesDatabase }

public interface IRelationshipEvidenceSink
{
    /// <summary>Needs the Relationship capability. The source must be a Service and the target a Service or a Resource; anything else is Invalid.</summary>
    SinkWrite Report(CoreEntityRef source, IntegrationRelation relation, CoreEntityRef target, string evidence, string? environment = null);
}

public enum CoreEntityKind { Service, ServiceInstance, Resource, Environment, Application }

public enum CoreResourceType { Host, Container, KubernetesPod, MessagingDestination, Database }

/// <summary>
/// A core entity named by its natural key, never by id. It is resolved at the commit, only in the instance's tenant; a key that matches nothing is dropped, and
/// nothing is created for it.
/// </summary>
public sealed record CoreEntityRef
{
    private CoreEntityRef(CoreEntityKind kind, string? serviceNamespace, string? name, CoreResourceType? resourceType, string? key, string? environment, string? instanceKey)
    {
        Kind = kind;
        ServiceNamespace = serviceNamespace;
        Name = name;
        ResourceType = resourceType;
        Key = key;
        EnvironmentKey = environment;
        InstanceKey = instanceKey;
    }

    public static CoreEntityRef Service(string serviceNamespace, string name) => new(CoreEntityKind.Service, serviceNamespace ?? "", name ?? "", null, null, null, null);

    public static CoreEntityRef Resource(CoreResourceType type, string key) => new(CoreEntityKind.Resource, null, null, type, key ?? "", null, null);

    public static CoreEntityRef ServiceInstance(string serviceNamespace, string name, string environment, string instanceKey)
        => new(CoreEntityKind.ServiceInstance, serviceNamespace ?? "", name ?? "", null, null, environment ?? "", instanceKey ?? "");

    public static CoreEntityRef Environment(string key) => new(CoreEntityKind.Environment, null, null, null, key ?? "", null, null);

    public static CoreEntityRef Application(string key) => new(CoreEntityKind.Application, null, null, null, key ?? "", null, null);

    public CoreEntityKind Kind { get; }

    /// <summary>Service and ServiceInstance.</summary>
    public string? ServiceNamespace { get; }

    /// <summary>Service and ServiceInstance.</summary>
    public string? Name { get; }

    /// <summary>Resource.</summary>
    public CoreResourceType? ResourceType { get; }

    /// <summary>Resource, Environment and Application.</summary>
    public string? Key { get; }

    /// <summary>ServiceInstance.</summary>
    public string? EnvironmentKey { get; }

    /// <summary>ServiceInstance.</summary>
    public string? InstanceKey { get; }
}

/// <summary>What a plugin is, declared once at registration and validated at composition.</summary>
public sealed record IntegrationDescriptor(string Key, string DisplayName, string Version, IReadOnlySet<IntegrationCapability> Capabilities,
    IntegrationConfigSchema Config, IntegrationConfigSchema Scope, IReadOnlyList<IntegrationSecretSpec> Secrets, IReadOnlyList<string> RequiredPermissions,
    TimeSpan DefaultInterval, TimeSpan MinInterval);

public enum IntegrationCapability { Discovery, Metadata, Context, Relationship, Correlation, Events, Actions, Health }

public sealed record IntegrationConfigSchema(int Version, IReadOnlyList<IntegrationConfigField> Fields);

public sealed record IntegrationConfigField(string Name, IntegrationFieldKind Kind, string Label, bool Required = false, int? MaxLength = null,
    double? Min = null, double? Max = null, IReadOnlyList<string>? Allowed = null, string? Pattern = null, int? MaxItems = null);

public enum IntegrationFieldKind { String, Integer, Number, Boolean, Enum, StringList, Duration }

public sealed record IntegrationSecretSpec(string Name, string Label, bool Required = true);

public sealed record ValidationReport(bool Passed, IReadOnlyList<ValidationCheck> Checks);

/// <summary>A check's name is <c>connectivity</c>, <c>authentication</c>, <c>permissions</c>, <c>capabilities</c> or the plugin's own.</summary>
public sealed record ValidationCheck(string Name, bool Passed, string? Detail = null);

public enum CollectionResult { Succeeded, Partial, Failed }

public enum IntegrationFailure { None, Connectivity, Authentication, Permission, RateLimited, Configuration, Remote, Timeout, Internal }

public sealed record CollectionOutcome(CollectionResult Result, IntegrationFailure Failure = IntegrationFailure.None, string? Detail = null, long Items = 0, TimeSpan? RetryAfter = null);

/// <summary>What one validation or run gets. Only the host builds it; members may be added.</summary>
public sealed class IntegrationRunContext
{
    internal IntegrationRunContext(Guid instanceId, Guid tenantId, string pluginKey, JsonElement config, int configVersion, JsonElement scope, IIntegrationSecrets secrets,
        IIntegrationCheckpoints checkpoints, TimeProvider clock, ILogger logger, IIntegrationHttpClient http, IIntegrationTelemetry telemetry)
    {
        InstanceId = instanceId;
        TenantId = tenantId;
        PluginKey = pluginKey;
        Config = config;
        ConfigVersion = configVersion;
        Scope = scope;
        Secrets = secrets;
        Checkpoints = checkpoints;
        Clock = clock;
        Logger = logger;
        Http = http;
        Telemetry = telemetry;
    }

    public Guid InstanceId { get; }

    /// <summary>The instance's tenant, never one the plugin names.</summary>
    public Guid TenantId { get; }

    public string PluginKey { get; }

    public JsonElement Config { get; }

    public int ConfigVersion { get; }

    public JsonElement Scope { get; }

    public IIntegrationSecrets Secrets { get; }

    public IIntegrationCheckpoints Checkpoints { get; }

    public TimeProvider Clock { get; }

    /// <summary>Resolved secret values are removed from what is logged through it.</summary>
    public ILogger Logger { get; }

    /// <summary>The only way out of the host: calls go to the destinations an admin listed for the instance, and nowhere else. Closed when the run or validation returns.</summary>
    public IIntegrationHttpClient Http { get; }

    /// <summary>Spans of this run, exported with the instance's identity. <see cref="IIntegrationTelemetry.Enabled"/> is false when it isn't set up.</summary>
    public IIntegrationTelemetry Telemetry { get; }
}

public interface IIntegrationSecrets
{
    /// <summary>Resolves a declared secret name from its reference, now. Throws <see cref="IntegrationSecretException"/> (the name, never the value).</summary>
    ValueTask<string> GetAsync(string name, CancellationToken ct);
}

public sealed class IntegrationSecretException(string name, string reason) : Exception($"Secret '{name}': {reason}")
{
    public string SecretName { get; } = name;
}

public interface IIntegrationCheckpoints
{
    ValueTask<IntegrationCheckpoint?> GetAsync(string stream, CancellationToken ct);

    /// <summary>Stream <c>^[a-z0-9._-]{1,64}$</c>, cursor at most 1024 characters, at most 32 streams. Committed with the run's outcome, or not at all.</summary>
    void Set(string stream, DateTimeOffset watermark, string? cursor = null);
}

public sealed record IntegrationCheckpoint(string Stream, DateTimeOffset Watermark, string? Cursor);

public static class IntegrationModuleExtensions
{
    /// <summary>
    /// Registers a plugin of the module: the key is <c>&lt;module&gt;.&lt;name&gt;</c> (name <c>^[a-z][a-z0-9-]{0,30}$</c>) and the descriptor is validated here, so a bad
    /// one refuses the module. <typeparamref name="TPlugin"/> is created per run (scoped); a collection capability needs it to be an <see cref="IIntegrationCollector"/> too.
    /// </summary>
    public static IModuleServicesBuilder AddIntegrationPlugin<TPlugin>(this IModuleServicesBuilder b, IntegrationDescriptor descriptor) where TPlugin : class, IIntegrationPlugin
    {
        ArgumentNullException.ThrowIfNull(b);
        ArgumentNullException.ThrowIfNull(descriptor);
        CoreBuilders.Require(b);
        HostComposers.Find<IIntegrationPluginComposer>(b).AddPlugin<TPlugin>(b, descriptor);
        return b;
    }
}

/// <summary>The host's side of <see cref="IntegrationModuleExtensions.AddIntegrationPlugin{TPlugin}"/>: internal, implemented and registered by the host (see <c>IAlertSourceComposer</c>).</summary>
internal interface IIntegrationPluginComposer
{
    void AddPlugin<TPlugin>(IModuleServicesBuilder b, IntegrationDescriptor descriptor) where TPlugin : class, IIntegrationPlugin;
}
