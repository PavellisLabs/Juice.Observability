# Integrations: plugins and instances

Integration core I1. An **integration plugin** is compiled into a module and describes one kind of external system. An admin creates
**instances** of it: a name, a configuration, references to the secrets it needs and an interval. The platform validates an instance, runs it on a
schedule, tracks its health and raises an alert when it fails. The core builds, tests and runs with no plugin: with none installed, or with every
instance disabled or failing, ingest, health, rules and alerts behave exactly as before.

I1 has the contracts, the instances and their lifecycle. What a plugin may send back (entities, mappings, changes) arrives in I2 and I3, and the
outbound HTTP client in I3. Plugins run inside the host process: they are modules, not downloaded assemblies.

## A plugin

```csharp
public void ConfigureServices(IModuleServicesBuilder module)
    => module.AddIntegrationPlugin<JobsPlugin>(new IntegrationDescriptor(
        Key: "sample.jobs", DisplayName: "Sample jobs", Version: "1.0.0",
        Capabilities: new HashSet<IntegrationCapability> { IntegrationCapability.Health },
        Config: new IntegrationConfigSchema(1, [new("endpoint", IntegrationFieldKind.String, "Endpoint", Required: true, MaxLength: 200)]),
        Scope: new IntegrationConfigSchema(1, []),
        Secrets: [new IntegrationSecretSpec("token", "API token")],
        RequiredPermissions: ["jobs.read"],
        DefaultInterval: TimeSpan.FromMinutes(5), MinInterval: TimeSpan.FromMinutes(1)));
```

- The key is `<module>.<name>`: your module's name, a dot and a name matching `^[a-z][a-z0-9-]{0,30}$`. A key held twice, a version that is not
  SemVer, no capability, the `Actions` capability, a collection capability (`Discovery`, `Metadata`, `Relationship`, `Correlation`, `Events`) on a
  plugin that is not an `IIntegrationCollector`, a field or secret name outside `^[a-zA-Z][a-zA-Z0-9_]{0,39}$`, more than 50 fields or 10 secrets,
  a `Pattern` that does not compile within 100 ms, or an interval outside 1 minute <= `MinInterval` <= `DefaultInterval` <= 24 hours throws
  `ModuleCompositionException`, and the host does not start.
- `IIntegrationPlugin.ValidateAsync` checks the instance can work (connectivity, authentication, permissions, capabilities) and returns a
  `ValidationReport`. `IIntegrationCollector.CollectAsync` runs on the schedule and returns a `CollectionOutcome`.
- The plugin is a scoped service. It receives an `IntegrationRunContext` with the instance's id, **the instance's tenant**, its configuration and
  scope, `Secrets`, `Checkpoints`, a clock and a logger.

## Configuration and secrets

The configuration schema is the core's own typed field list: `String`, `Integer`, `Number`, `Boolean`, `Enum`, `StringList` and `Duration`, each with
optional length, range, allowed values, pattern and item limits. An unknown property, a wrong type, a value out of range or a missing required field
is refused with a 400 that names the field. A configuration is at most 16 KB and a scope 4 KB. A configuration saved under version N is not run by a
plugin that expects version M: the instance goes to Failed ("config version N, plugin expects M") and cannot be enabled until it is saved again.

An instance holds **references to secrets, never secrets**: `env:<NAME>` (the name must start with `Modules:integrations:SecretEnvPrefix`, by default
`JUICE_INTEGRATION_`) or `file:/path` (only inside `Modules:integrations:SecretDirectory`; refused when it is not set). A plugin reads a value with
`context.Secrets.GetAsync("token", ct)`, only for names its descriptor declares, and only when a run or validation needs it. A failure throws
`IntegrationSecretException`, which carries the name and a reason, never a value. Every resolved value is replaced by `***` in anything the platform
stores or logs from a plugin.

Plugin text (a validation check's detail, a failure's detail) is **untrusted**: capped at 500 characters, scrubbed of secret values, shown in the
Console as text and never put into an alert's evidence.

## States

`Configured` -> `Validated` -> `Enabled` -> `Degraded` -> `Disabled` or `Failed`.

| Action | From | Result |
| --- | --- | --- |
| Create | | Configured |
| Change configuration, scope, references or interval | any | Configured, the validation is forgotten, a run in flight is cancelled (at once on the replica that took the request, within one poll interval on the others); a rename alone changes none of this |
| Validate | Configured, Validated, Disabled, Failed | Validated if it passes, otherwise Configured with the report |
| Enable | Validated; Disabled when its validation is still current and the plugin is installed | Enabled, runs now |
| Disable | any | Disabled (repeating it changes nothing) |
| Delete | Configured, Validated, Disabled | gone, with its checkpoints |

A run that succeeds leaves the instance Enabled; a partial one makes it Degraded. A failed run, a timeout or a plugin that throws counts a
failure: Degraded, then Failed after `Modules:integrations:FailedAfter` (3) in a row. An authentication, permission or configuration failure goes to
Failed at once, as does a plugin that is no longer installed. Retries back off from the interval up to `MaxBackoff` (1 hour), never sooner than a
`RetryAfter` the plugin gave, so a failed instance recovers by itself once the cause is fixed.

An admin's disable or change always wins over a run in progress: its plugin's cancellation token is cancelled (at once on the replica that took the request, within one poll interval (`PollInterval`, 15 s) on the others), and the run's result and checkpoints are dropped. A plugin that ignores its token keeps its instance taken until it returns, so it is never called twice at once.

## The API

`/api/v1/tenants/{tenantId}/integrations`: `GET /plugins`, `GET /instances`, `GET /instances/{id}`, `POST /instances`, `PUT` and `DELETE
/instances/{id}`, and `POST /instances/{id}/validate|enable|disable`.

- Reading needs the Read floor. Without the admin role the list and the instance carry state and health only: configuration, scope, references and the
  validation report are null.
- Every change needs `admin` **and** the deployment's own tenant (`PlatformOptions.TenantKey`); otherwise 403, audited as denied. Changes are audited as
  `integrations.instance.{create|update|validate|enable|disable|delete}` with the plugin, state and hash, never the configuration or references.
- `POST /instances` takes an `Idempotency-Key`. `PUT` and `DELETE` need `If-Match` with the instance's ETag: 428 without it, 412 when stale.
- A 409 means the name is taken, the state does not allow it, a validation went stale, or the plugin is not installed.

## What a collection reports: references, mappings and relationships

A collector gets `ICollectionSinks` with four sinks (the last, changes, arrived in I3). Every call is checked and buffered, never saved at once; the buffer is saved in the same
transaction as the run's outcome, and only when the run **Succeeded** or was **Partial** and still holds its claim. A Failed run, a timeout, a thrown
exception, a lost lease, a disable or a change of the instance's configuration while it ran saves nothing. When the collection returns, the sinks close:
a plugin that keeps them gets `SinkWrite.Closed`. The tenant is always the instance's.

| Sink | Needs | What it takes |
|---|---|---|
| `ExternalRefs.Upsert(ExternalRefInput)` | Discovery or Metadata | A thing in the target system (a job, a queue) by its own id: kind, external id, display name, attributes |
| `Mappings.Map(kind, externalId, CoreEntityRef, basis, evidence, confidence)` | Discovery or Correlation | Ties a reference (reported earlier or in this run) to a core entity. Basis `Identifier`, `Rule` or `Inferred`; `Declared` is refused (`Invalid`): only an admin declares |
| `Relationships.Report(source, relation, target, evidence, environment?)` | Relationship | Evidence that a Service calls, publishes to, consumes from or uses a Service or Resource |
| `Changes.Record(IntegrationChange)` | Events | A change in the target system (a deployment, a version, a configuration change), see below |

Core entities are named by their **natural key**, never an id (`CoreEntityRef.Service(namespace, name)`, `Resource(type, key)`, `ServiceInstance(...)`,
`Environment(key)`, `Application(key)`), and resolved at the commit in the instance's tenant only (retired services don't resolve). A key that matches
nothing is dropped and counted `unresolved`; **a plugin never creates a core entity**, and never marks anything Observed: relationship evidence lives in
the module's own table, is never a `dependencies` row, and in this release feeds neither correlation nor blast radius.

A write returns `Accepted` (buffered), `Invalid`, `NotDeclared` (a sink the plugin's capabilities don't cover), `OverLimit` or `Closed`. A refused write
makes a Succeeded run **Partial** (the instance Degraded), with the core's own count as the reason ("2 writes refused: invalid 2"), never plugin text.

Bounds (`Modules:integrations:*`): per run `MaxRefsPerRun` 5000, `MaxMappingsPerRun` 5000, `MaxRelationshipsPerRun` 2000; per instance
`MaxRefsPerInstance` 50000 (a new reference past it is dropped and counted `over_limit`, the ones it has still update). A kind is
`<module>.<name>` of the plugin's own module (`^<module>\.[a-z][a-z0-9-]{0,30}$`); external id, display name, evidence and an entity key are 1 to 256
characters; at most 32 attributes (key `^[a-z][a-z0-9_.]{0,63}$`, value at most 256 characters, 4 KB of UTF-8 in all). Control and bidirectional
characters are `Invalid`. Inferred confidence is above 0 and below 1 (two places) and is always shown with the mapping; any other basis is 1.

**Stale and purge.** Each sighting sets `stale_at` to now plus `RefStaleAfter` (7 days, never under three intervals of the instance); a stale row is
marked and kept. The leased worker purges at most once per `RefSweepInterval` (1 hour), 1000 rows per table per pass: references and relationship evidence
stale for `RefRetention` (30 days), superseded mappings older than that, and mappings and evidence whose core entity no longer exists in the tenant. With
nothing stored it is one query and the pass stays Idle. Deleting an instance deletes all of its rows (foreign key cascade).

**Declared mappings.** An admin (deployment tenant only) declares which core entity a reference is: `PUT
/external-refs/{refId}/mappings/declared/{subjectType}` with `{ subjectId, note? }` and the reference's `If-Match` (428 without, 412 when stale; the
subject must exist in the route tenant, else 400 `errors.subjectId`), and removes it with `DELETE` (no `If-Match`, 204, repeating it changes nothing).
`subjectType` is `service`, `serviceInstance`, `resource`, `environment` or `application`. There is at most one active Declared mapping per reference
and subject type; changing or removing it keeps the old row as history. While one is active, the plugin's mappings of that type to *other* subjects are
superseded (shown as history; a plugin that reports one again keeps it superseded); removing it brings them back. Both changes are audited
(`integrations.mapping.declare|remove`, with the reference, subject type and subject ids, never attributes) and take turns with a run's commit by
locking the reference's row. `GET /external-refs` (`instance`, `kind`, `q`, `stale`, `limit`, `cursor`) and `GET /external-refs/{refId}` (active
mappings plus the last 20 superseded, and an ETag) are for the Read floor. All plugin text is returned as text; consumers render it as text.

**Changes (I3).** `Changes.Record(new IntegrationChange(kind, externalKey, summary, occurredAt, subject?, environment?, fromVersion?, toVersion?, attributes?))`
needs the **Events** capability (otherwise `NotDeclared`). It is checked as `POST /changes` is, and the text goes through the same `ChangeSanitizer`
(secrets masked, attributes limited to its allowlist, anything else dropped): `externalKey` is required (1 to 128 of `[A-Za-z0-9._:/-]`), `occurredAt` is
within the last 7 days and at most 5 minutes ahead, a `Version` change needs `toVersion`, and the subject is a `Service` or `Resource` natural key, or none
(any other kind is `Invalid`). Control and bidirectional characters are `Invalid`. At most `MaxChangesPerRun` (500) per run (`OverLimit`); a repeated key in
the same run keeps the first. The change is saved **with the run's outcome and its event in one transaction**, under the source `integration:<instance id,
N format>` with no actor; a failed publish rolls the changes and the outcome back. A subject that doesn't exist in the instance's tenant drops the change
(`unresolved`); a key the instance already saved is kept as it was (`duplicate`). Changes show in the timeline and in what relates to an alert like any
other. The `integration:` source prefix belongs to the integrations: `POST /changes` refuses it with 400.

**Rolling back.** An older build ignores the new tables (`external_refs`, `entity_mappings`, `relationship_evidence`); nothing needs deleting.

## Health, metrics and the alert

Each pass of the `integrations` leased worker runs the due instances (at most `MaxConcurrentRuns`, 4, at once, each within `RunTimeout`, 5 minutes).
Metrics on the platform meter: `juice_integration_runs_total{plugin,instance,outcome}`, `juice_integration_failures_total{plugin,instance,reason}`
`juice_integration_freshness_seconds{plugin,instance}` and `juice_integration_sink_writes_total{plugin,instance,sink,result}`; the instance label is its id, never its name.

A Failed instance raises one alert from the platform-managed rule `integration-health` (Warning), created the first time one is needed, so an install
without integrations has no such rule. The alert resolves when the instance is Enabled again, disabled or deleted. Its evidence names the plugin, the
instance, the failure kind and the failures in a row, and never the plugin's own text. The rule belongs to the platform: it is not offered when making
a rule, cannot be previewed and cannot be changed through the rules API or file. The service and host health the platform reports never include it.

**Silencing one instance.** A silence may name subject keys (`subjectKeys`, at most 20, each at most 300 characters), and an instance's alert has the
subject key `integration:<instance id, 32 hex digits>`. A silence with the rule `integration-health` and that one key holds that instance's alert and
no other's; the instance's page has **Silence this instance**, which opens the silences form with both filled in. Keys are matched exactly and
together with the rest of the silence's scope (every field that is set must match), so a key can only narrow a silence, never widen it, and a key
alone is a scope. They are checked for format only (`service:<name>`, `host:<name>` or `integration:` and 32 lowercase hex digits), not for
whether the thing exists. A silence belongs to its tenant, so another tenant's key matches nothing. An older build ignores subject keys: a silence
holding only keys then matches nothing and notifications are sent (it fails open). Silencing the `integration-health` rule alone still silences every instance.

## The Console

Configure > **Integrations** lists the instances with their state, health, last success and next run. With no plugin installed the page says "No
integration plugins are installed". An admin creates an instance with a form built from the plugin's schema; a secret is asked for as a reference in a
plain text box, never a value. An instance's page shows its health and last validation to everyone, and to an admin its configuration and references,
with Edit, Validate, Enable, Disable and Delete. Each change carries the instance's ETag: when someone else changed it first the page says so and
offers Reload. A viewer or operator gets the read-only view. An instance whose plugin is gone is marked "not installed" and can only be disabled or
deleted.

## Calls out of the host: `context.Http` and the analyzer (I3)

A plugin calls out only through `IntegrationRunContext.Http` (`IIntegrationHttpClient`): to the host:port pairs an admin listed for the instance, with the
core adding credentials from the secrets the descriptor declares (`IntegrationCredential.Bearer|Basic|Header`, by secret name, never a value). A refused
call throws `IntegrationEgressException` with the reason (`NotListed`, `BlockedAddress`, ...). The client is closed when the run or validation returns.
`context.Telemetry` carries the run's own spans (`Executions`, an `ActivitySource`); when it isn't set up, `Enabled` is false and nothing is recorded.

**The build check.** The `Juice.Observability.Extensibility` package ships a Roslyn analyzer (`analyzers/dotnet/cs`). **JOI0001** (error) fails the build of
an assembly that uses `HttpClient`, `HttpMessageInvoker`, `HttpClientHandler`, `SocketsHttpHandler`, `System.Net.Sockets.*`, `SslStream`, `WebRequest`,
`WebClient`, `ClientWebSocket`, `System.Net.Quic.*`, `IHttpClientFactory`, `AddHttpClient`, `SmtpClient`, `Ping`, `Dns` (every lookup: DNS can carry data
out), `Process` or `ProcessStartInfo`, or a type derived from one of them. It reads symbols, so an alias or a fully qualified name is seen too, and
generated code (`*.g.cs`, an `<auto-generated/>` header) is analyzed like any other. Exceptions and enums of those namespaces (`SocketException`, `SocketError`) open nothing and are allowed. It runs
in a compilation that declares a type implementing `IIntegrationPlugin` or `IIntegrationCollector`. **A helper project** of a plugin (a library with no plugin
type) opts in with `<JuiceIntegrationPlugin>true</JuiceIntegrationPlugin>` in its project file. Reflection and native code are not covered: they are left to
review, as are database and broker drivers.

**Known gaps (also in W-27).** The rule sees the assembly it runs in. A third-party client library a plugin references (its own HTTP stack, a vendor SDK, a
database or broker driver) opens its own sockets and isn't governed, and neither is a helper assembly that doesn't implement a plugin type and hasn't opted in
with `JuiceIntegrationPlugin`. Code review covers them; plugins are trusted, compiled-in code (W-15).
