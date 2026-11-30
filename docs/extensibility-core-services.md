# Core services for a module that takes a feature over (core 2.0 M4)

A feature that leaves the core for a module (SLOs were the first, `slos`) reads and writes the core's records only through seams in the
`Juice.Observability.Extensibility` package. The decisions are W-28 in the security whitebook. Everything here is for the platform tenant, always the
core's: no seam takes a tenant, and none can see another tenant's rows.

## Resolving them

| Service | Lifetime | Resolve with | What it is |
|---|---|---|---|
| `ICoreDirectory` | scoped | `GetRequiredService` | The platform tenant's id and key, whether the Juice signal pack is on, its services by name (`namespace/name` or `name`) and its environments by key. At most 500 names or keys per call. |
| `ITemplateTelemetryFactory` | singleton | the module's name as key (keyed only) | `Create(TemplateWindow)` gives the same `ITemplateTelemetry` rule templates get: platform tenant, the workers' reader profile, SQL that carries the tenant, window and limit placeholders. Windows are at most 31 days and 100,000 rows. Queries are tagged `log_comment = juice:<module>`. |
| `ILeasedWorkerStatus` | scoped | the module's name as key (keyed only) | `IsHeldAsync(worker)`: whether some replica holds the lease of one of the module's own leased workers. A core worker's name, another module's name and a name nobody registered are refused (`ArgumentException`). A module worker's lease is `module:<name>`; the one exception is module `slos`, worker `slos`, which keeps the lease `slos` the core's counter held, so replicas of both builds contend for one counter in a rolling upgrade. |
| `IManagedAlertRules` | scoped | `AlertSourceKeys.Key(module, template)` | The platform-managed rules of the template the module claimed with `AddAlertSource`. Only the claiming module can resolve it. |
| `IModuleSystemWrites` | scoped | the module's name as key (keyed only) | Audit records and change events of the platform tenant, actor `platform`, in the transaction of the module's own contexts. Change events carry the attribute `module`. |

`ITemplateTelemetryFactory`, `ILeasedWorkerStatus` and `IModuleSystemWrites` have no unkeyed registration: only the keyed ones resolve. A module is
trusted code (W-15), so the key guards against mistakes (asking about another module's worker, writing under another prefix), not against a hostile module.

## Managed rules

`EnsureAsync(rules)` creates, updates or re-enables the rules of the template, under one advisory lock per template, so replicas that ensure together
create each rule once.

- A rule that already matches (same definition hash, enabled) writes nothing, not even an audit record.
- A rule that is created or updated writes `rule.create` or `rule.update` (actor `platform`, metadata `hash`, `template`, `module`) and a change event.
- A key held by any rule that isn't the platform's, or that is a rule of another template (the core's own, or another module's), is a conflict: it comes back in `Conflicts` (message text) and its key in `ConflictKeys` (structured, one per conflict), untouched, never taken over or changed.
- The core builds the stored definition from `ManagedRuleSpec`: the same inputs give the definition, and so the hash, that the 1.x core wrote for
  its SLO burn rules. `Parameters` may carry `schedule`, `forDuration`, `recoveryDuration` and `cooldown` (durations such as `"00:10:00"`); without them a
  managed rule has schedule 30 s, no for or recovery duration and cooldown 10 min. Any other key is refused. (The 1.x burn rules kept cooldown equal to
  the short window, at least 10 minutes: pass `cooldown` for the slow ones.)
- Nothing is committed by the call. The rows are flushed in a transaction (the open one, or one begun for the call and held on the scope), and
  `IModuleSystemWrites.SaveAsync` commits it with the module's own writes. A scope that ends without a save leaves nothing.

`AlertsAsync(dedupKeys, resolvedLimit)` returns the alerts of those dedup keys on the template's platform-managed rules: every open one, then the latest
`resolvedLimit` resolved (at most 50). They carry `ResolvedAt`, `Severity` and `NoData` (the last evaluation had no data, so the alert was held, neither fired nor resolved). `NoData` is an init property, so the seven-argument constructor and deconstruction still work.

## System writes

`Audit(operation, targetType, targetId, metadata)` and `Change(summary, attributes)` stage records; `SaveAsync` saves every module context of the scope and
the core's records in one transaction, or none. The operation is `<module>.<x>`. The records are written by the platform: actor `platform`, outcome
succeeded, and for a change event kind Configuration, source `platform` and the attribute `module`.

## Moved templates and core-only data

- `SloBurn` is a moved template key (`CoreMovedTemplates`). Exactly one module may claim it with `AddAlertSource("SloBurn")` (any other template is
  `<module>.<name>`); a second claim is refused at composition.
- With no module for a moved feature (`CoreMovedFeatures`), the core leaves its tables alone: it never drops, alters or reads their rows. Once at start it
  asks only whether each table has a row, logs a warning once per feature, and lists the features with data in `/api/v1/modules` (`unclaimed`; null until
  the check has answered or when it couldn't read the database). `/modules` itself makes no database access.
- The rules of a template nothing runs are listed with `templateInstalled: false`, are never evaluated, and their open alerts are held as they are.

## The name `slos`

The SLO code has left the core, so the core composes no SLO routes, workers, Console manifest or alert-source claim. The name `slos` (module name, leased worker
`slos`, Console routes `slos` and `slos/:key`, menu key `slos`) is free for the external module that took the feature over.

# Core 2.0 M5: the seams for correlation, capacity, escalation and agents (W-29)

These features move to modules. Everything below is additive, for the platform tenant only (the tenant is the deployment's, never a parameter), and a module-aware
service resolves only keyed by the module's name: there is no unkeyed form to resolve by mistake.

## No switches: the core carries none of the four

The core carries none of the moved features. Correlation and capacity (D1), agents (D2), and escalation with its chat (D3) have no code, routes, Console pages,
notification types, chat providers or templates, listener, reserved names or tenant-root route segments in the core: `correlation`, `capacity`, `agents` and
`escalation` are module names anyone may take, and the temporary `Modules:<feature>:Internal` switches are gone (a site that still sets one changes nothing). Their rows
stay, and are reported in `/api/v1/modules` `unclaimed` while a table holds rows and no module of that name is added. `Agents:Enabled=true` with no `agents` module
refuses the host's start and says so.

With no escalation module nothing escalates: the alert types keep their `escalate` step, which reads the `escalationPolicy` label, and the core never sets it (the engine
notes the missing label at Debug). The pipeline's Escalation policies admin page is not offered either (see "The pipeline's admin pages" below), and a provisioning file
may still name Slack and Teams integrations, which are kept and read as unavailable.

## Reads, merges and telemetry

- `ICoreDirectory` gains `AlertAsync`, `OpenAlertsAsync` (firing or acknowledged, at most 500), `OpenIncidentAlertsAsync`, `HostAsync` and `DependenciesAsync`.
  Another tenant's id answers as an unknown one (null, empty).
  - `IncidentAsync(id)` gives the incident's state (`CoreIncident`: `open`, `investigating`, `mitigated` or `resolved`), or null for an unknown id or another tenant's. Use it
    when `OpenIncidentAlertsAsync` is empty, which is the answer for a resolved incident and an unknown one alike.
  - `OpenAlertsAsync` keeps its newest-500 cap. To read further, `OpenAlertsAfterAsync(after, limit, from, to)` pages the same order (fired last first, then id): `from` and
    `to` (optional, inclusive) bound the time the alerts fired, so a module reads exactly the alerts in an incident's or alert's window; `limit` is 1 to 500 per call.
    `CoreAlertPage.Next` is the cursor for the following page, and `Truncated` says the cap was hit, so a storm is read page by page and nothing is missed silently.
- `ICoreCorrelationReads.PlacementsPageAsync(pairs, after)` and `RecentChangesPageAsync(..., limit, after)` are `PlacementsAsync` and `RecentChangesAsync` with the same
  bounds, returning `CorePage<T>` whose `Truncated` says the cap (500 rows, or `limit`) cut the answer. Pass the last row read as `after` to continue. The plain methods
  are unchanged. The members added after `2.0.0-alpha.306` are default interface members that throw `NotSupportedException`, so anything else that implements the
  interfaces still compiles; callers built against alpha.306 are binary compatible.
- `TextMasking.Text(value, maxLength)` (`Juice.Observability.Extensibility`) is the core's one text masking: control characters to spaces, URL credentials, JWTs, bearer and
  basic tokens, tokens of common services, `password=x` assignments and `--password x` flags masked as `[redacted]`, and the text cut to the length (never inside a surrogate
  pair). The core's change, incident and merge text goes through it (`ChangeSanitizer.Text` calls it), so a module that stores or sends text derived from telemetry calls it
  instead of copying the patterns. It catches common shapes, not every secret.
- `ICoreCorrelationReads` (scoped; a separate interface, so `ICoreDirectory` keeps its shape for any implementer) is what correlation needs beyond that. Every member is the platform
  tenant's, read-only and bounded (at most 500 ids, pairs or rows; `ArgumentException` or `ArgumentOutOfRangeException` beyond), and another tenant's id answers as an unknown one:
  - `PlacementsAsync(pairs)`: the host resources the active instances of each (service, environment) pair run on (`CorePlacement`); instances with no host and retired ones are left out, at most 500 rows.
  - `RecentChangesAsync(serviceIds, resourceIds, from, to, limit)`: change events on those services or resources in the window (at most 31 days), newest first, at most `limit`
    (1 to 500), as `CoreChange` (kind, summary, at, source, service and/or resource id, environment key).
  - `ServiceNamesAsync(serviceIds)` (the name, without the namespace) and `ResourceNamesAsync(resourceIds)` (the display name): by id, unknown ids left out.
  - `ResourceHealthAsync(resourceIds)`: the host snapshots (`CoreResourceHealth`), the counterpart of `ServiceHealthAsync`. Other resources have none.
- `ICoreIncidents` (keyed): `MergeAsync` opens an incident for two alerts or joins the unresolved one either is in, under the page's locks (the alerts'
  membership advisory locks in key order, then the incident's row) and limits (100 alerts). It needs the module's own request (`IModuleMutations.Begin`: the
  incident's actor is that request's caller) and its open transaction (`BeginTransactionAsync`), stages everything on the core's context and leaves the
  commit to `IModuleMutation.SaveAsync`: the incident, its events, the module's rows, the audit record and the module's notifications are one commit or none.
  A merge that makes or joins an incident flushes it (with its alerts and events) inside the open transaction before it returns, so the incident's id exists and a row of the
  module's that references it by a foreign key saves in the same request; a later failure rolls the incident back with that row. A refused merge flushes nothing.
  `IncidentMerge.Refused` is `not_found`, `incident_resolved`, `incident_full` or `in_incidents` (both alerts are in unresolved incidents); nothing is written.
- `ITelemetryScopes` (keyed; its queries carry `log_comment = juice:<module>`): `ServiceAsync` (null for a service that isn't the platform tenant's) and
  `EnvironmentAsync` give a `TelemetryScope`. The core builds the tenant, window and service predicate (`Where(timeColumn)`); the module writes its own SELECT
  and puts that predicate and `LIMIT {limit:UInt32}` in it. `QueryAsync` refuses SQL without a predicate the scope made, without the limit, with a comment or
  with an OR outside parentheses. `TelemetrySql` holds the fragments the capacity read uses (the core's own `/telemetry/capacity` is gone, so each is pinned by a test to its text: a change is a change of a module's figures).
  `QueryAsync` is a worker's read (tagged `juice:<module>`, no API limits). A read that answers a request of the module's own API goes through
  `QueryInteractiveAsync`: same SQL checks, but it is an API caller (`api:/modules/<module>`), so it takes one of the core's API query slots
  (`ClickHouse:Api:MaxConcurrent`, waiting at most `QueueTimeout`) and runs with the API's `max_execution_time` and `max_threads`, as the core's telemetry
  endpoints do. It throws `ScopedQueryBusyException` (with `RetryAfter`) when no slot frees, ClickHouse answers a busy code (159, 202, 241) or the client
  times out; `ex.ToResult()` is the core's own 503 "Busy, try again" with `Retry-After`, and one the module lets through is mapped the same by the host.
- `IPlatformSnapshot` (singleton, read-only, no tenant data): the last sample of the stores and the workers' status.

## Notifications

- `AddEscalationSelector<T>()`: one `IAlertEscalationSelector` per host; it returns only a policy key, and the core checks the pipeline has that policy
  (`IPipelineEscalationPolicies`) and sets the `escalationPolicy` label. A key the pipeline lacks, or a selector that throws, sends the alert unescalated and logs.
  With no module, nothing escalates. Registering the selector also brings the pipeline's Escalation policies admin page back (see below).
- `AddMovedChannels(register, "slack", "teams")` claims the chat channels (`CoreMovedChannels`): exactly one module per channel, and its providers serve only what it claimed. `AddAlertChannelTemplates(channel, byType)` adds that channel's templates to `observability.alert.firing` or
  `.resolved` and nothing else; a refused module's templates go back with it.
- `IModuleNotifications` (keyed): `Enqueue` queues a request of a type the module declared or claimed (`AddNotificationTypes`); it is sent when the module saves
  (`IModuleSystemWrites.SaveAsync` or `IModuleMutation.SaveAsync`), in that transaction. A refusal by the pipeline rolls the save back.
  `EnqueueOptional` (A6, after alpha.317; a default body throws `NotSupportedException` for other implementers) queues a send that is dropped instead when the pipeline refuses its
  recipients (`recipient_not_allowed`: the inbox is off, or the `signed-in` resolver is disabled, on this replica): it is logged and counted as
  `juice.observability.notifications.refused{call=send,code=inbox_off}`, and the module's other sends and rows still commit. Every other refusal of it, and every refusal of `Enqueue`, still fails the save.
- `AddInboxDecisions<T>()`: the core keeps the one inbox handler and its check of the token and the tenant (403 before any module is called); it passes a decision
  only to the module that declared the type. A type nobody decides (the approval with no agents module) answers `interaction_unhandled`.

### The pipeline's admin pages and optional channels (D3)

The host gives the pipeline's embedded options (`Juice.Notifications` 0.2) two things for a core-only site:

- `AdminPages` starts as `AdminPages.Embedded` less `EscalationPolicies`. The endpoints of a page that isn't offered are not mapped (404), and `GET /notifications/api/v1/access`
  lists only the offered pages. `AddEscalationSelector<T>()` adds the page back, in menu order, and a module refused after it takes it back. The Console builds its menu once,
  at nav-menu init, so a Console build passes the same page list as `pages` to `notificationsAdminMenus` (the core's Console omits `escalation-policies`; a build that carries the escalation library
  passes `NOTIFICATIONS_ADMIN_PAGES.embedded`).
- `OptionalChannels` lists `slack` and `teams`. A provisioning file may name an integration of one with no provider installed: it is kept, reads `available: false`
  ("provider not installed"), and the pipeline starts. Targets of those integrations belong in `addressRef` (a secret reference), never `address`; they are validated when
  a provider is installed, at send time.

## Listeners

`AddListener(spec, configureTls, map)`: a module's own port with TLS required (checked at composition, with the module's own TLS settings), its endpoints mapped only
for that port under `/<module>/` or the moved prefix `/agent/`, claimed once, and with none of the core's tenant filter or roles: authentication there is the
module's own trusted code. A host calls `UseObservabilityModuleListeners()` early in its pipeline: a prefix answers 404 on every other port, and everything but the
prefix on the module's. The listener is opened only when `<section>:Enabled` is true.

## Verified actors, outcomes, resolves and evaluation times (core 2.0 M5, A5)

Four additions for the agents module, all binary-compatible with the latest alpha: default interface members (a core-only implementer throws `NotSupportedException`), init
properties and new records.

- **Writing as the request's actor.** `IModuleSystemWrites.ForRequest(http)` and `ForAgent(http)` return an `IModuleActor` (`Audit(outcome, operation, targetType, targetId, metadata)`,
  `Change(summary, attributes)`) that stages records in the same save as the module's other writes. The actor is never a parameter:
  - `ForRequest` takes the caller of a request the core authenticated for the module: the core records the exact `HttpContext` object and the module it was handed to, after the
    token and tenant checks, for an inbox decision it passes on (and adds `via=inbox` to each record) and for a request to the module's own tenant endpoint (from the core's tenant filter). The endpoint metadata and the tenant item are public, so they prove nothing:
    a context the module built or dressed itself, or one the core vouched for to another module, is refused. The actor is the token's
    name as the core's own audit names it, and the record carries the request's correlation id. An `HttpContext` the module made up, another module's endpoint, an unauthenticated
    caller, and a caller whose name is one the platform writes itself (`platform`, `system...`, `agent:...`, `inbox...`) are refused with `InvalidOperationException`, so a person can't pass for the platform or an agent.
  - `ForAgent` is for the module's own listener: the request must carry the listener's endpoint metadata for this module on its port. The core takes the agent id from the principal the
    module's listener set when it authenticated the agent (`ClaimTypes.NameIdentifier`, `[A-Za-z0-9._-]`, up to 64) and writes `agent:<id>`. The module's authentication code is trusted (W-15); what
    the core guarantees is the namespace and that no string actor is accepted.
  - Approver is not the requester, expiry, the row lock and the `agents.` operation prefix stay in the module's decision path. Operations are still `<module>.<x>`.
- **Outcomes.** `IModuleSystemWrites.Audit(ModuleAuditOutcome, operation, ...)` (actor `platform`) and `IModuleActor.Audit(outcome, ...)` write Succeeded, Denied or Failed, as the core's audit does.
- **Change events with the caller.** `IModuleMutation.RecordChange(summary, attributes)` is the core's agent revocation: a Configuration event from the platform, actor the verified caller,
  the attribute `module` set by the core (saved by the mutation's save). `IModuleActor.Change` does the same for an inbox decision or a listener request.
- **Resolve.** `IModuleNotifications.ResolveAsync(correlationKey, outcome, ct)` queues the resolve of a correlation the module's own notifications made, sent in the save's transaction in order with
  its sends (the approval item `approval:{id}` and the `action:{id}` correlation are closed the same way the core's producer closes them). The module never names a type: the core reads the pipeline's
  requests under that key for the deployment's tenant and refuses (`InvalidOperationException`) when any is of a type the module didn't declare or claim, so another module's items and the core's alerts are out of reach.
  The check runs when the module asks and again when the save sends the resolve. A key with no item, or closed already, is no failure. At most 100 queued calls (sends and resolves) per scope.
- **Evaluation times.** `CoreAlert.NoData` and `LastEvaluatedAt`; `CoreHost`, `CoreServiceHealth` and `CoreResourceHealth` carry `EvaluatedAt` and `LastEvidenceAt`; new
  `ICoreDirectory.InstanceHealthAsync` and `ApplicationHealthAsync` return `CoreSubjectHealth` (subject, environment or null, state, `EvaluatedAt`, `LastEvidenceAt`), at most 500 ids. A host with no
  snapshot has health `Unknown` and `EvaluatedAt` null, so it is told apart from a host the engine evaluated as Unknown. A module refuses `stale_evidence` as the core does: `NoData` or
  `now - LastEvaluatedAt > staleAfter` for an alert, no snapshot or `now - EvaluatedAt > staleAfter` for the target, and for verification healthy with `LastEvidenceAt` and `EvaluatedAt` after the action ended.

**Release note (breaking only for equality).** The new init properties (`CoreAlert.NoData` and `LastEvaluatedAt`, `EvaluatedAt` and `LastEvidenceAt` on `CoreHost`, `CoreServiceHealth` and
`CoreResourceHealth`) change record equality: a value built without them no longer equals one the core returns with them. Compare the fields you need, not whole records. Constructors and deconstruction are unchanged.
