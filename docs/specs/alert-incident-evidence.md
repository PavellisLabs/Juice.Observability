# Alert and incident evidence (2.3, milestone 1 of the operator workflow)

Owner, 13 Dec: "Incident and alert page lack the link to the service, trace, evidence." First milestone of
[operator-workflow.md](operator-workflow.md). Built on `release/2.0` after the 2.2 tag; it changes nothing in the 2.2 gate.

## 1. Goal

The alert page shows the requests that caused the breach: each with its error origin, linked to the trace with that span
selected. It also links the service, the environment and the logs of the breach. The incident page shows its services, each
alert's evidence, one merged timeline, and the evidence people pinned to it. A pin is a reference plus a small snapshot, so the
later incident package (export, Pavellis-to-Pavellis, Cloud) and AI analysis can read pins as they are stored.

## 2. Constraints

- **Public core.** Everything here is MIT core. AI, package export and exchange are later and private. This milestone only keeps the
  pin record serialisable.
- **Reuse.** Use the existing pieces: the `IEvidenceContributor` seam, `EvidenceRef` and `IEvidenceResolver`, `TraceFindings.Analyze`,
  the rule templates' span predicate, `Mutation` (role, audit, replay), the incident row lock and `jc-evidence-sections`. Add no new
  options, settings or wrappers.
- **Additive API.** Fields and kinds are added. `skipCore` on `jc-evidence-sections` keeps its name, but its meaning narrows (see B).
- **Security records, added by the lead the day this spec is accepted:**
  - W-90 *Incident evidence pins*. The server builds the snapshot; the client never sends it. A snapshot of up to 512 masked
    characters is kept for as long as its incident, beyond the telemetry TTL (decided, §7). Pins on resolved incidents are allowed.
    Who may pin and unpin, and what is audited.
  - W-91 *Example traces*. A core contributor reads ClickHouse under the evidence seam. Tenant, service and environment come from the
    verified alert. Reads are bounded, and no attribute values are shown.

## 3. Contracts

### Evidence references (Extensibility + Api/Evidence)

| Kind | Canonical id | Resolved from |
|---|---|---|
| `trace` | 32 lower-case hex, not all zero | the trace-id index, then its root span |
| `span` | `<trace 32 hex>\|<span 16 hex>` | that span |
| `log` | `<unix nanos>\|<tie>`, both decimal with no sign or leading zero. `tie` is the logs cursor's `cityHash64` tie | the record with that timestamp and tie |

- `EvidenceRef.Trace(string)`, `EvidenceRef.Span(string, string)` and `EvidenceRef.Log(long, ulong)` are added.
- Upper-case hex is answered in lower case, as for GUIDs today. Every other spelling is a 404.
- A telemetry ref past the TTL is a 404, never a 410: a trace id holds no time.
- Every read filters on the Collector-stamped tenant key of the route tenant.
- `LogDto` gets `string? Ref`, the log ref id.

### `core.example-traces` (new core contributor, Target `Alert`, policy `platform.read`)

The window runs from `BreachStartedAt − rule window` to `ResolvedAt ?? now`, at most 24 h.
- The rule window is the alert's `evidence["window"]`, else 5 min.
- The scope is the alert's service (`SubjectId`) and environment (`EnvironmentId` → key): the same conditions as trace search.
- Candidate spans use the same predicate the rule counted, shared from `RuleTemplates` and never copied.

| Alert | Spans picked | Items (≤ 5) | Title |
|---|---|---|---|
| `ErrorRate` | counted spans with `StatusCode='Error'`, the 20 earliest traces | grouped by error origin (service + span name), most traces first, one item per group. Label `service · span` (64 chars), value = the error-origin finding text + "N of the first 20 failing requests", severity `critical`, link `traces/<id>?span=<origin>`, ref `span` | Failing requests in this breach |
| `LatencyP95` | counted spans with `Duration ≥ threshold` (evidence `threshold`, else none), the 5 slowest, one per trace | label `root · 1,840 ms`, value = the first line of the trace's `time` finding (most self time), severity `warning`, link to that span, ref `span` | Slowest requests in this breach |
| `ThroughputAbsent`, `ServiceDown`, or `NoData` on any of these | none | no items; note "No requests reached the service in this breach, so there are no example traces." | No requests in this breach |
| any other template, or no `SubjectId` | — | `null` (no section) | — |

- Spans of the chosen traces are read in one query, capped at 10,000 rows.
- Findings use `TraceFindings.Analyze(..., FindingBaselines.None, ...)`, so the text matches the trace page's Findings. A cut sets the
  note "some traces were read in part".
- Item text goes through `EvidenceSanitizer.Clean` per item, as `core.changes` does.
- The contributor runs under the existing timeout and budget. When ClickHouse is down the state is `failed`.

### Incident evidence (Data + Api/Endpoints)

```csharp
public sealed class IncidentEvidence            // table incident_evidence, FK incident ON DELETE CASCADE, Tenant(e)
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid TenantId { get; init; }
    public Guid IncidentId { get; init; }
    public required string Kind { get; init; }        // trace | span | log (20)
    public required string RefId { get; init; }       // canonical EvidenceRef id (80)
    public string? Finding { get; init; }             // a trace finding kind it was pinned from; only with Kind = span (20)
    public DateTimeOffset At { get; init; }           // when the item happened (snapshot)
    public required string Label { get; init; }       // snapshot, ≤ 200
    public string? Value { get; init; }               // snapshot, ≤ 512: finding text, status and duration, or masked log text
    public string? Note { get; init; }                // person's note, ChangeSanitizer.Text, ≤ 2000
    public required string PinnedBy { get; init; }    // actor from the token
    public DateTimeOffset PinnedAt { get; init; }
    public int SnapshotVersion { get; init; } = 1;
}   // unique (incident_id, kind, ref_id); index (incident_id, pinned_at)
public static class IncidentEventTypes { public const string EvidencePinned = "evidence_pinned", EvidenceUnpinned = "evidence_unpinned"; } // Text = Label

public sealed record PinEvidenceRequest(string? Kind, string? Id, string? Finding, string? Note);
public sealed record IncidentEvidenceDto(Guid Id, string Kind, string RefId, string? Finding, DateTimeOffset At, string Label, string? Value,
    EvidenceLink? Link, string? Note, string PinnedBy, DateTimeOffset PinnedAt, int SnapshotVersion);
// IncidentDetailDto gains: IReadOnlyList<IncidentEvidenceDto>? Evidence = null   (always served, [] when none)
```

| Route (tenant group) | Who | Answer |
|---|---|---|
| `POST /incidents/{id}/evidence` | operator, admin | 201 + dto. An existing (kind, ref) answers 200 with the existing pin, unchanged and with no new event. 400 for a bad kind, id or finding. 404 when the ref isn't in the tenant. 409 `finding_not_present`, or `evidence_limit` (100 per incident). 503 when the store is down, with nothing written. Pins on resolved incidents are allowed, like notes. |
| `DELETE /incidents/{id}/evidence/{evidenceId}` | operator, admin | 204, and 404 when it isn't there |
| `GET /incidents/{id}/timeline` | `platform.read` | `TimelineDto`. Entries: the incident's events, including note text and pins; its alerts' transitions; and the changes of each (service, environment) pair of its alerts, matched as `/timeline` does. Window: from (earliest breach or created) − 2 h to `ResolvedAt ?? now`, keeping the first 7 days and the earliest 500 entries, with `truncated` set. |

- **Snapshot.** The server builds it from `IEvidenceResolver` (label, value, at, link).
- **Findings.** With `Finding`, the server recomputes the trace's findings and needs one of that kind whose evidence is that span.
- **Each write:**
  - It runs in one transaction, under the incident row lock (`LockRowAsync`), with `ReplayAsync` for an idempotency key.
  - It writes an audit record: `incident.evidence.pin` or `incident.evidence.unpin`, with metadata `kind` and `ref`. The record never
    holds the note or the snapshot.
  - It writes an `IncidentEvent`, and an `IncidentChangedEvent` with the change `evidence`.
- **No notice** is sent for evidence events.

## 4. Slices

| Slice | Owns | Done when |
|---|---|---|
| **A. API and data** (risk: high) | `src/Juice.Observability.Extensibility/EvidenceRef.cs`; `src/Juice.Observability.Api/Evidence/**`; `src/Juice.Observability.Api/Endpoints/{IncidentEndpoints.cs, IncidentEvidenceEndpoints.cs (new), ChangeEndpoints.cs, TelemetryEndpoints.Logs.cs, TelemetryDtos.cs}`; `src/Juice.Observability.Rules/RuleTemplates.cs` (shared predicate only); `src/Juice.Observability.Data/{IncidentEntities.cs, PlatformDbContext.cs, Migrations/<new>}`; `docs/{extensibility-evidence.md, incidents.md}`; `test/Juice.Observability.Tests/{Evidence,Incidents}/**` | §3 is served and documented, and the tests in §5 A pass. |
| **B. Console** (risk: medium) | `console/projects/juice-js/observability/src/lib/{pages/alert.page.ts, pages/incident.page.ts, pages/trace.page.ts, pages/logs.page.ts, shared/evidence-sections.ts, shared/trace-findings.ts, shared/pin-to-incident.ts (new), core/api.service.ts, core/models.ts}`; `console/src/app/{alert-evidence,incident-evidence,pin-to-incident}.spec.ts` (new); `console/e2e/incident-evidence.mjs` (new) | The pages below render against slice A's contracts (mocked in specs), and the journeys pass on a stack with A merged. |

**Slice B in detail:**
- **Alert page.** The subject becomes a link to `services/:id?env=`. The environment links to `services?env=`.
- **Logs around the breach** is a new button. It opens Logs at `service`, `env`, `severity=13`, with `from` = breach − rule window and
  `to` = resolved or now.
- **`skipCore`** now skips only `core.changes`, so `core.example-traces` is drawn by the shared component.
- **Error traces** stays as it is.
- **Incident page:**
  - **Affected services**, derived from its alerts, link to the service with its environment.
  - **Evidence by alert**: one block per alert, newest first. The newest alert's block is open when the page loads; the others load
    their sections when expanded.
  - **Pin** on each evidence item whose `ref` is a `trace`, `span` or `log` (operators and admins only):
    - one click opens an optional note, and **Save** pins the item to this incident: no picker;
    - a `critical` item of `core.example-traces` is pinned with `finding: error-origin`, and any other item without a finding;
    - an item already pinned shows **Pinned**, not **Pin**.
  - **Path, T3 of [operator-workflow.md](operator-workflow.md):** **Alert** page › **Open an incident** (1) › **Open incident** (2)
    › **Pin** on an example request (3) › **Save** (4).
  - **Timeline** shows `GET /incidents/{id}/timeline`.
  - **Pinned evidence** shows the snapshot, note, who and when, and the link. Operators also see **Unpin**.
- **Pin to incident** is on the trace page (the trace, the selected span, and each Finding whose evidence is a span) and on each Logs
  row. The picker lists the newest 50 incidents, unresolved first. A viewer doesn't see it. All text is rendered as text.

**Tests:**
- A: `MSBUILDDISABLENODEREUSE=1 dotnet test test/Juice.Observability.Tests --filter "FullyQualifiedName~Evidence|FullyQualifiedName~Incident|FullyQualifiedName~TraceFindings|FullyQualifiedName~MigrationTests"`
- B: `cd console && npx ng test --watch=false`. Then, under the e2e lock:
  `ONLY="incident-evidence ux2-alerts incidents span-related-logs" deploy/local/e2e/run-all.sh`
- B's PR is stacked on A's.

## 5. Acceptance tests (write first)

Integration tests marked (L) are guarded by `LocalStack.RequireAvailable()`.

**A. API and data**
- `ExampleTraces_ErrorRate_GroupsByErrorOrigin_TextMatchesTraceFindings` (L)
- `ExampleTraces_PicksOnlySpansTheRuleCounted`: client and internal error spans are left out. (L)
- `ExampleTraces_Latency_FiveSlowestAboveThreshold_LinkSelectsMostSelfTimeSpan` (L)
- `ExampleTraces_TrafficStopped_And_NoData_SayNoRequests_NoItems`
- `ExampleTraces_OtherTemplate_Or_NoSubjectId_NoSection`
- `ExampleTraces_ScopedToAlertEnvironment`: the same service name in `staging` is left out. (L)
- `ExampleTraces_OtherTenantsTraces_NeverShown`: two tenants with the same service name. (L)
- `ExampleTraces_ClickHouseDown_SectionFailed_CoreChangesStillOk`
- `ExampleTraces_Timeout_MarksOnlyItself`
- `ExampleTraces_MissingOrMalformedWindowEvidence_Uses5Min`
- `ExampleTraces_HostileSpanNames_Markup_Bidi_Newlines_CleanedPerItem_SectionKept`
- `ExampleTraces_LabelOver64_Cut_Truncated`
- `EvidenceRefs_TraceSpanLog_Canonical`: upper-case hex gives the lower-case id; `%7C` equals `|`.
- `EvidenceRefs_NonCanonical_404`: lengths 31 and 33, all zeros, a trailing slash, spaces, a control character, nanos `+1` or `01`,
  a tie over `ulong.MaxValue`, and an upper-case kind.
- `Resolve_TraceSpanLog_OtherTenant_SameBodyAs_Unknown` (L)
- `LogsSearch_RefRoundTripsThroughResolver` (L)
- `Pin_Span_SnapshotFromServer_BodyLabelIgnored`
- `Pin_Finding_Recomputed_409WhenAbsent`
- `Pin_Finding_OnTraceOrLog_400`
- `Pin_Viewer_403_Audited`
- `Pin_AdminDemotedSinceToken_UsesCurrentToken`
- `Pin_SameRefTwice_Concurrent_OneRowOneEvent`
- `Pin_IdempotencyKeyReplay_SameAnswer`
- `Pin_101st_409`
- `Pin_OnResolvedIncident_Allowed`
- `Pin_ClickHouseDown_503_NothingWritten`
- `Pin_IncidentPurgedMeanwhile_404_Not500`
- `Pin_OtherTenantsTraceId_404_NothingWritten`
- `Pin_Note2000Ok_2001Cut_Masked_ControlCharsRemoved`
- `Pin_AuditHoldsKindAndRef_NeverNoteOrSnapshot`
- `Unpin_EventKeepsLabel_RowGone`
- `Unpin_Viewer_403`
- `EvidenceEvents_SendNoIncidentNotice`
- `IncidentTimeline_MergesEventsAlertsChanges_InOrder`
- `IncidentTimeline_ChangesOnlyOfItsServiceEnvironmentPairs`
- `IncidentTimeline_Caps_KeepsEarliest_Truncated`
- `IncidentTimeline_OtherTenant_403_Unknown_404`
- `Migration_OnDbWithIncidents_DetailHasEmptyEvidence` (L)
- `Migration_RuntimeRoleCanWriteIncidentEvidence`: runs as `juice_app` after `runtime-role.sh`. (L)
- `Retention_PurgeDeletesPins` (L)

**B. Console**
- `alert_subject_and_environment_are_links`
- `alert_logs_around_breach_link_carries_window_service_env_severity`
- `example_traces_section_drawn_core_changes_not_drawn_twice`
- `example_item_links_trace_with_span`
- `incident_affected_services_deduplicated_per_environment`
- `incident_newest_alert_block_open_on_load_others_load_on_expand`
- `incident_evidence_item_pin_saves_to_this_incident_without_picker`
- `incident_evidence_item_pin_error_item_sends_error_origin_finding_other_items_none`
- `incident_evidence_item_without_pinnable_ref_has_no_pin`
- `incident_evidence_item_already_pinned_shows_pinned`
- `incident_evidence_item_pin_hidden_for_viewer`
- `incident_timeline_renders_markup_as_text`
- `pin_button_hidden_for_viewer`
- `pin_picker_unresolved_first`
- `pin_409_finding_not_present_says_so`
- `unpin_confirms_and_refreshes`
- Journey `incident-evidence.mjs` (1440 and 390 px, light and dark):
  - The on-call operator opens a demo error-rate alert and sees example traces naming the error origin.
  - Following an example opens the trace with that span selected.
  - **Open an incident**, then pin the span and its finding with a note.
  - **Click count (T3):** starting from the alert page, with no deep URLs, the journey reaches an open incident with an example
    request pinned in at most 4 clicks (**Open an incident**, **Open incident**, **Pin**, **Save**). It prints the path and the count,
    and fails above 4.
  - The incident page shows the service, the pin, and the merged timeline in order.
  - A viewer sees no **Pin** and no **Unpin**.

## 6. Review focus

1. **Tenancy and environment scope** in the new ClickHouse reads (contributor, resolver, finding recompute). Every query uses the route
   tenant's key and the alert's environment, and no attribute map leaves the server.
2. **Snapshot integrity.** Snapshot text comes only from the server's read: no client field reaches `Label` or `Value`.
3. **Concurrency** of pin and unpin against the row lock, the unique index, idempotency replay and the retention purge.
4. **Contributor cost.** Two bounded ClickHouse queries within the 2 s timeout under demo load. The predicate is shared with the rule,
   not copied.
5. **`skipCore` narrowing.** Check the module sections and the alert page's own change block for duplicates or gaps (ux2-alerts).

## 7. Decided (owner, 13 Dec)

1. **Logs around the breach** is a link to Logs for the breach window in this milestone (slice B), with no inline list. An inline list of
   the top messages can follow once the message fold is a core read.
2. **Pins on resolved incidents** are allowed, as notes are, for post-incident review.
3. **Pin snapshots outlive telemetry retention.** Up to 512 masked characters per pin are kept for as long as the incident is kept
   (365 days by default). Recorded in W-90.

## 8. Follow-ups

(empty)
