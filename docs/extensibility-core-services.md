# Core services for a module that takes a feature over (core 2.0 M4)

A feature that leaves the core for a module (SLOs are the first, `slos`) reads and writes the core's records only through seams in the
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

## The temporary switch

`Modules:slos:Internal` (default `true`) keeps the core's own `slos` module. Set to `false`, the core composes no SLO routes, workers, Console
manifest or alert-source claim, and the name `slos` (module name, leased worker `slos`, Console routes `slos` and `slos/:key`, menu key `slos`) is free
for an external module. The switch goes when the SLO code leaves the core.
