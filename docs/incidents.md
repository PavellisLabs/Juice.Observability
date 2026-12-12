# Incidents: assignee, notices and the Timeline

An incident is a person's statement that something is wrong and being handled (it groups alerts, and neither drives the other). Since hardening H1
(security record W-30) an incident has an **assignee**, the core sends **notices** when it opens, is assigned and is resolved, and the **Timeline**
shows its life. All of it is in the core: no Pro module is needed.

## Assigning

`PUT /api/v1/tenants/{tenantId}/incidents/{id}/assignee` with `{ "subject": "<sign-in subject>" | "me" | null }`. `null` unassigns; `me` is the caller.

- **Who may assign:** `operator` or `admin`, judged from the caller's **current token** (W-21), never from what the inbox recorded for them. A viewer, or
  an admin demoted since their token was issued, gets 403, and the refusal is audited (`incident.assign`, denied).
- **Who can be named:** the caller, or a person the embedded inbox recorded for this deployment's tenant with the `operator` or `admin` role seen
  within the last 30 days (W-17). Those recorded roles only decide who can be named. With the inbox off (`Notifications:Inbox:Enabled`), only
  the caller can be: `GET /incidents/assignees` is then empty, and "Assign to me" still works. Anyone else is 400 (audited, `not_assignable`).
- **Resolved incidents:** 409. Reopen it first.
- **The same assignee again:** 200 with no new event. Every real change writes one audit record, one `assigned` event on the incident's own record
  (its text is the assignee's name; none when unassigned) and an `IncidentChangedEvent` (`assigned`) for modules, in one transaction.
- **Stored:** the subject and a display name, and when. No email address or other contact data.
- **Concurrency:** every write to an incident (state, note, alert, assignment) starts by locking the incident's row (`SELECT … FOR UPDATE`), so two
  changes run one after the other and retention's purge leaves a row being changed alone. An incident that is gone meanwhile is a 404, never a 500.

`GET /incidents/assignees` (operator or admin) lists `[{ subject, name }]`. `GET /incidents?assignee=me|none|<subject>` filters the list. The incident's
summary carries `assignee { subject, name }` and `assignedAt`.

The assignee gets **no personal inbox item** yet: it needs Juice.Notifications' `signed-in` resolver to accept `user:` recipients. Until then an
assignment is told through the `observability.incident.assigned` notice, which reaches the routes and the configured roles like any other (follow-up).

## Notices

The leased `incident-notices` worker (one replica) reads the incidents' own append-only events and sends:

| Type | When |
|---|---|
| `observability.incident.opened` | an incident is opened, or reopened (Resolved to Investigating) |
| `observability.incident.assigned` | someone is assigned (unassigning sends nothing) |
| `observability.incident.resolved` | an incident is resolved |

- They go to the routes and, with the inbox on, to the configured roles (`Notifications:Inbox:Roles`, `signed-in` resolver). A refusal of the roles
  only (the inbox is off on another replica) is sent again to the routes alone.
- **Idempotent:** keyed `incident-event:<event id>` and correlated `incident:<id>`. An event is marked noticed in the transaction that sends it, so a
  retry, a crash or a second replica makes at most one notice per event.
- **Dropped when stale:** an assignment that isn't the assignee any more, a resolve of an incident reopened since, an opened notice of one resolved since.
  Counted `dropped`. An event older than `Incidents:Notifications:MaxAge` (24 h) is given up and counted `failed`.
- **What they hold:** the incident's title, severity and state, the assignee's **name**, the actor and a link (`Notifications:ConsoleUrl`). Never a
  note's or a comment's text, and never the assignee's subject.
- **No actions, no escalation:** the types are send-only (no `escalate` step, no policy label) and declare no actions, so nothing in the bell can change an
  incident (W-21). **Escalating an incident is a Pro feature** and has its own security record.
- **Upgrade:** the H1 migration marks every existing event noticed, so an upgrade sends nothing for history.
- **Pipeline not started:** the worker doesn't start (it is gated with the pipeline's services); the events wait, unnoticed, and are sent once it does,
  within `MaxAge`.

Settings (`Incidents:Notifications`): `Enabled` (true; off, the worker marks events noticed and sends nothing), `PollInterval` (5 s, 1 s to 1 h),
`MaxAge` (24 h, 1 minute to 30 days), `Batch` (100, 1 to 1000). Out of range refuses the host's start, naming the key.

Metric: `juice_incident_notices_total{type,outcome}` (`type` is `opened`, `assigned` or `resolved`; `outcome` is `sent`, `dropped`, `failed` or
`disabled`). See [platform-metrics.md](platform-metrics.md).

## Timeline

`GET /timeline` shows an incident's events as entries of `type` `incident`: opened, moved (state) and assigned, each linking to the incident (`id`). With
`serviceId` or `environment` only the incidents that hold an alert of that service or environment are shown. Titles hold the incident's title and the
assignee's name, never a note's text.

## Pinned evidence

An operator or admin pins a trace, a span or a log record to an incident, so its review doesn't depend on telemetry that has aged out
(W-90). The server reads the record and keeps a snapshot of it: the client sends only what to pin.

`POST /api/v1/tenants/{tenantId}/incidents/{incidentId}/evidence`, body `{ kind, id, finding?, note? }`:

- `kind` is `trace`, `span` or `log`, and `id` its canonical reference (see [extensibility-evidence.md](extensibility-evidence.md#references-core-21)).
- `finding` is a trace finding kind (`error-origin`, `time`, …), with `kind` `span` only. The server recomputes the trace's findings and
  needs one of that kind whose evidence is that span.
- `note` is the person's text, masked as notes are, at most 2000 characters.
- An `Idempotency-Key` header replays the first answer.

| Answer | When |
|---|---|
| 201 + pin | pinned |
| 200 + pin | that item is already pinned to the incident: the existing pin, unchanged, and no new event |
| 400 | a bad `kind`, `id` or `finding`, or a `finding` on a trace or a log |
| 403 | a viewer (audited) |
| 404 | no such incident, or the item isn't in the tenant (another tenant's and one past the telemetry TTL read the same) |
| 409 `code: finding_not_present` | the trace has no finding of that kind on that span |
| 409 `code: evidence_limit` | the incident has 100 pins |
| 503 | the telemetry store is down; nothing is written |

A pin is `{ id, kind, refId, finding, at, label, value, link, note, pinnedBy, pinnedAt, snapshotVersion }`:
- `at`, `label` (≤ 200) and `value` (≤ 512) are the server's snapshot: the finding text, status and duration, or the masked log text.
- `link` is `{ route, query }` (for example `traces/<id>` with `span`), or null.

`DELETE …/incidents/{incidentId}/evidence/{evidenceId}` unpins: 204, and 404 when it isn't there. Pins are allowed on resolved incidents,
as notes are. `GET …/incidents/{incidentId}` serves them in `evidence`, oldest first (`[]` when none).

Each pin or unpin runs under the incident's row lock and writes an audit record (`incident.evidence.pin` or `incident.evidence.unpin`, with
`kind` and `ref`; never the note or the snapshot) and an incident event (`evidence_pinned` or `evidence_unpinned`, its text the label). No
notice is sent. Pins are kept as long as their incident, beyond the telemetry TTL, and go with it.

## The incident's timeline

`GET …/incidents/{incidentId}/timeline` (any role) answers `{ from, to, entries, truncated }`, the shape of `/timeline`, oldest first:

| `type` | What | `title` / `detail` |
|---|---|---|
| `incident` | opened, a state change, assigned, an alert added or removed | as on `/timeline` / `by <actor>` |
| `note` | a note | `Note` / the note's text |
| `evidence` | a pin or an unpin (`state` `pinned` or `unpinned`) | `Pinned: <label>` or `Unpinned: <label>` / `by <actor>` |
| `alert` | a transition of one of its alerts | as on `/timeline` |
| `change` | a change of a (service, environment) of its alerts, matched as `/timeline` matches them | as on `/timeline` |

The window runs from its earliest breach (or its opening) minus 2 hours to its resolution, or now. Only the first 7 days and the earliest
500 entries are kept; then `truncated` is true. Another tenant's incident is a 403, as for every tenant route; an unknown one is a 404.
Text is shown as text.

## Console

The incident page has an **Assignee** card (the picker lists the people the API returns; "Assign to me" is always there); the list has an **Assignee**
column and a **Mine** filter; Timeline rows of an incident link to it. Names and titles are shown as text.
