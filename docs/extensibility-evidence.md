# Evidence contributors

A module can add read-only sections of evidence to the alert and service pages. A contributor is a scoped class that implements `IEvidenceContributor` and is added with `AddEvidenceContributor<T>()` in the module's `ConfigureServices` (at most 5 per module). The core's own `core.changes` is added the same way.

```csharp
public sealed class DeploysContributor(MyContext db) : IEvidenceContributor
{
    public string Key => "my-module.deploys";            // "<module>.<name>", unique in the host
    public EvidenceTarget Target => EvidenceTarget.Service;
    public string? Policy => "my-module.read";            // null is platform.read; else a core policy or the module's own

    public async Task<EvidenceSection?> ContributeAsync(EvidenceContext context, CancellationToken ct)
    {
        var rows = await db.Deploys.Where(d => d.ServiceId == context.ServiceId && d.At >= context.From && d.At < context.To).Take(50).ToListAsync(ct);
        return rows.Count == 0 ? null : new EvidenceSection("Deploys", rows.Select(d => new EvidenceItem(d.Name, d.Version, d.At)).ToList());
    }
}
```

## API

Both are under the tenant group and need `platform.read`:

- `GET /api/v1/tenants/{tenantId}/alerts/{alertId}/evidence-sections`. The window is from two hours before the alert fired to its resolution (or now).
- `GET /api/v1/tenants/{tenantId}/resources/{resourceId}/evidence-sections?environmentId=&from=&to=`. The window is at most 7 days (default the last hour). A resource that isn't a service runs the contributors whose target is `EvidenceTarget.Resource` (`context.ServiceId` is null and `context.SubjectId` is the resource); with none that has something to show it returns `items: []`. An unknown `environmentId` is a 404 for a service only.

The answer is `{ items: [{ key, module, state, title, note, truncated, items }] }`, the core's sections first, then each module's in the order it was composed. `state` is `ok`, `failed`, `timeout` or `invalid`. A section that isn't `ok` has no title, note or items, and never a message: the reason is in the host's log.

## What the core guarantees

- **Tenant and subject.** The tenant is the route's tenant after the core's tenant filter (another tenant's id and an unknown one get the same 403). The alert or service is looked up in that tenant first: a subject outside it is a 404 and no contributor runs. `EvidenceContext` carries only values the core read.
- **Read-only.** The contributors of a request run one after another, each in a scope and on a database connection of its own (its platform context and its module contexts, `AddModuleData`, share that connection, never the request's). The session is set read-only first (`SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY`), then a read-only transaction begins and is never committed, so a write fails, and a contributor that commits still can't write afterwards. A contributor that fails, or swallows a database error, can't affect the next: the next has a connection of its own. This guards the honest path: a contributor is trusted in-process code, and hostile SQL could change the session setting. A context a module opens on its own connection isn't covered: don't.
- **No mutations.** The endpoint has no module metadata, so `IModuleMutations.Begin` throws inside a contributor.
- **Policy.** Each contributor has its own. A caller it denies gets no section and no hint of one. A contributor's policy is checked when the host starts: it must be `platform.read`, `platform.operate` or one of the contributor's own module's policies, or the start is refused (as is a key outside `<module>.`, or one used twice).
- **Time.** `Evidence:ContributorTimeout` (default 2 s, 0.5 to 10 s) bounds one contributor and `Evidence:Budget` (default 5 s, 1 to 60 s) the whole request. Once the budget is spent the rest read `timeout` without being called. On an overrun (or when the client leaves) the contributor's token is cancelled and its running statement is cancelled from another connection (`pg_cancel_backend`); if it still runs after a grace period of half a second, its backend is terminated (`pg_terminate_backend`). A contributor that gets stuck marks only itself `timeout`: the request doesn't wait for it, its connection is cleaned up in the background, and the contributors after it still run.
- **Text and size.** Titles and labels are cut at 64 characters, values and notes at 512, and a section at 50 items; a cut sets `truncated`. Control, line-separator and bidirectional characters (and unpaired surrogates) make the section `invalid`: it is dropped whole, never repaired. A severity is `info`, `warning` or `critical`. Text is rendered as text.
- **Links.** `EvidenceLink.Route` must be a concrete relative path that matches a route of the contributor's own module's Console manifest (`sample/:id` matches `sample/abc`; the core's contributors may point at core routes only, never at another module's), with at most 8 short plain query entries. Any other link is dropped and its item kept.

## `core.changes`

The changes of an alert's related items, from the same query as `/alerts/{id}/related` without its health items. The alert page keeps its own change block, and doesn't draw the `core` sections a second time.

## `core.example-traces`

Up to 5 example requests of an alert's breach (target `Alert`, `platform.read`, W-91), read from the traces of the alert's service in its
environment, between the breach start minus the rule window (the alert's `window` evidence, else 5 minutes) and its resolution or now, at
most 24 hours. The spans are picked with the predicate the rule counted.

- **Error rate:** the 20 earliest failing traces, grouped by error origin, most traces first. Each item is `service · span`, the trace
  page's error-origin finding and "N of the first 20 failing requests", severity `critical`, linked to the trace with the origin span selected,
  with a `span` reference. Title "Failing requests in this breach".
- **Latency p95:** the 5 slowest traces over the threshold. Each item is `root · 1,840 ms` and the first line of the trace's `time` finding,
  severity `warning`, linked to that span, with a `span` reference. Title "Slowest requests in this breach".
- **Traffic stopped, service down, or no data:** no items, and the note "No requests reached the service in this breach, so there are no
  example traces."
- Any other alert gets no section. No attribute value is shown. A trace read in part sets the note "some traces were read in part".

## `integrations.service-refs` and `integrations.resource-refs`

The integrations module adds two contributors with the default policy. They show the external references that plugins mapped to a service and its instances (target `Service`), or to a resource that isn't a service (target `Resource`): at most 50 items, newest `last_seen` first, superseded mappings left out, read through the module's own context and always filtered by tenant. Each item's label is `kind · display name` and its link is `integrations/<instanceId>/refs/<refId>`. The value is the basis (`identifier`, `declared`, `rule`); an Inferred mapping always reads `inferred, confidence 62 %: <evidence>`. A reference past its stale time reads `…; stale since <date>` with severity `warning`. The note is "Reported by integrations; external text, not verified." All of it is plugin text: it is cleaned to plain text again before it leaves, and the console shows it as text only. With nothing mapped there is no section.

Plugin edges also appear in `GET …/topology` as a separate optional `integration` member (`{ edges, truncated }`, at most 2000, confidence always `declared`, `evidenceSource` `integration:<instanceId>`). It is left out when there are none, so the response is otherwise unchanged. The edges never enter `edges` or the `dependencies` table.

## References (core 2.1)
An item may carry `Ref`: a stable reference `{ kind, id }` to the record behind it, served as `"ref"` (`null` when there is none). Kinds: `alert`, `change`, `incident`, `health-transition`, `release`, `metric-window`. Core 2.3 adds the telemetry kinds:

| Kind | Id |
|---|---|
| `trace` | 32 lower-case hex, not all zeros (`EvidenceRef.Trace`) |
| `span` | `<trace 32 hex>|<span 16 hex>` (`EvidenceRef.Span`) |
| `log` | `<unix nanos>|<tie>`, both decimal with no sign or leading zero; `tie` is the logs cursor's tie (`EvidenceRef.Log`). `/telemetry/logs` items carry it as `ref`. |

Upper-case hex is answered in lower case. A telemetry reference outside the tenant or past the TTL is a 404, never a 410: a trace id holds
no time. An id is a GUID in lower case, except a metric window: `<metric>|<subject>|<from>|<to>|<step>` with times as `yyyy-MM-ddTHH:mm:ssZ`, `to - from` up to 7 days and a step of 1 to 86400 seconds, from `EvidenceRef.MetricWindow`. A reference that isn't in exactly that form is dropped and its item kept. `core.changes` gives each change its `change` reference.

`GET /api/v1/tenants/{tenantId}/evidence/{kind}/{**id}` returns `{ kind, id, at, label, value, link }` for one reference, read in the route tenant:
- 200 with the canonical id (an upper-case GUID is answered in lower case; `%7C` and `|` are the same);
- 404 for anything else: another spelling (another offset, fractional seconds, a trailing slash, a control character, an upper-case kind), another tenant's record and an unknown one, all with the same body;
- 410 for an incident the retention pass has purged (the id was made before `Retention:IncidentsDays` ago and `Retention:Enabled` is on), and for a metric window that ended before the gauge table's TTL. An unknown TTL never gives 410. A health transition deleted with its service is a 404.

`EvidenceTarget.Incident` and `EvidenceTarget.Change` are targets of assessments only: a contributor that names one refuses the start, since there is no section route for them yet.
