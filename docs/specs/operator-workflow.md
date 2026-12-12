# Operator workflow: production runs smoothly (2.3)

Owner, 13 Dec: "We should have a good workflow to people work on our system, and also need to verify it works correctly."

This document has two parts. The first describes the workflow people follow in the Console when production goes wrong, step by
step, with what works today. The second describes how a scenario suite on a real stack proves the workflow works. The user
manual will be written from this document and the system, so step text uses the Console's on-screen names. Code references are in
the last column.

**Roles:**

| Role | Can do |
|---|---|
| **On-call operator** | Acknowledge, open and move incidents, pin evidence (`operator` role) |
| **Team lead** | Reviews and decides, with the same rights as the on-call operator |
| **Admin** | Rules and Forget service (`admin` role) |
| **Vendor developer** | Later only: receives the incident package. Has no step here. |

**Status:** ✅ works today · ◐ partly · ✗ missing. Each ◐ and ✗ step names the milestone that closes it (see
[Milestones](#milestones)).

## 1. Journeys

### (a) An alert fires: from the first notice to a resolved incident

| # | Role | Screen | Decision | Evidence needed there | Next | Status | Code |
|---|---|---|---|---|---|---|---|
| 1 | On-call operator | Bell or notification, then **Alerts** | Is this real, and is it mine? | Rule, severity, subject, value, when it fired | Opens the alert | ✅ | alerts.page.ts, incident notices |
| 2 | On-call operator | **Alert** page: **Evidence**, **Subject health** | What is wrong, and how badly? | Value against threshold over its window; the service's health | The service by name | ◐ The service and environment show as text, not links. **M1** | alert.page.ts:39 |
| 3 | On-call operator | **Alert** page: **Acknowledge** | I'm on it | — | — | ✅ | AlertEndpoints `acknowledgement` |
| 4 | On-call operator | **Alert** page: example requests | Which requests failed, and where did the error start? | The failing requests in this breach, each with its error origin | The trace, with the failing span selected | ✗ **Error traces** opens a list of all error traces, not the ones behind the alert. **M1** | `core.example-traces` |
| 5 | On-call operator | **Trace** page: **Findings**, the span, **Related logs** | Is this the cause? | Error origin, slow path, the span's logs | **Service logs around** | ✅ | trace.page.ts, trace-findings |
| 6 | On-call operator | **Alert** page: **Logs around the breach** | What did the service log? | Warnings and errors of the service in the breach window | Logs | ◐ Logs exist, but the alert page has no link to them. **M1** | logs.page.ts |
| 7 | On-call operator | **Alert** page: **Around this alert** | Did something change just before? | Deploys and changes in the 2 hours before, with why each is related | **Open the timeline** | ✅ (a deploy row doesn't link to its release: **M3**) | ChangeEndpoints related |
| 8 | On-call operator | **Alert** page: **Open an incident**, then **New incident** and **Open incident** | Does this need coordinated work? | The alert, prefilled | The incident | ✅ | incidents.page.ts |
| 9 | On-call operator | **Trace** or **Logs**: **Pin to incident** | Save what proves the cause | The span, finding or log line, with a note | The incident | ✗ **M1** | incident_evidence |
| 10 | On-call operator | **Incident** page: **Start investigating**, **Mark mitigated**, **Comment or note**, **Add note** | What did we do? | — | — | ✅ (the fix itself, such as a rollback, happens outside Pavellis) | incident.page.ts |
| 11 | On-call operator | **Incident** page: **Alerts** | Has it recovered? | Each alert's state; how many are still open | — | ✅ The alert resolves by its rule's recovery | AlertLifecycle |
| 12 | Team lead | **Incident** page: affected services, evidence by alert, **Timeline**, pinned evidence | Is the story complete and right? | One timeline of alerts, changes, notes and pins | — | ✗ The page links only to its alerts. **M1** | `/incidents/{id}/timeline` |
| 13 | On-call operator or team lead | **Incident** page: **Mark resolved** with a comment | Close it, with what happened | Cause, fix, cited evidence | (Later: the package to the vendor developer) | ◐ A free-text comment is required; there is no summary of cause, fix and evidence. **M4** | IncidentLifecycle.NeedsComment |

### (b) A deploy makes things worse

| # | Role | Screen | Decision | Evidence needed there | Next | Status | Code |
|---|---|---|---|---|---|---|---|
| 1 | Team lead | **Services**, then the service's **Releases** tab, then the release | Is the rollout healthy? | **Rollout** (instances per version); **Before and after** (error rate, latency, throughput) | **Changes and alerts since** | ✅ | release.page.ts, release-comparison |
| 2 | Team lead | Release page, **Before and after** | Which requests got worse? | Example failing or slow requests after the deploy | The trace | ✗ **M3** | — |
| 3 | On-call operator | **Alert** page: **Around this alert** lists the deploy | Did this deploy cause the alert? | The deploy, its version, and how close it was | The release page | ◐ The row is there, but has no link. **M3** | alert.page.ts:107 |
| 4 | Team lead | Outside Pavellis: roll back | Roll back or fix forward | Steps a(4) to a(6) | — | ✅ The rollback shows as the next version change | discovery releases |
| 5 | On-call operator | **Incident** page: pin the release or change | Cite the deploy as the cause | The release and the comparison | — | ✗ Pins for changes and releases come with **M3** (M1 pins traces, spans and logs) | EvidenceRef `release`, `change` |
| 6 | — | Then steps a(11) to a(13) | | | | | |

### (c) A service stops sending

| # | Role | Screen | Decision | Evidence needed there | Next | Status | Code |
|---|---|---|---|---|---|---|---|
| 1 | On-call operator | **Alert** page: **Service traffic stopped**, later **Service down** | Is it down, or was it retired or moved? | Last seen, the health **Offline**, instances, changes just before | The service | ◐ The alert explains itself, and example requests say "No requests in this breach" (**M1**). The last request before it stopped is missing. **M5** | ThroughputAbsent, ServiceDown |
| 2 | On-call operator | Service page **Instances**: **Last seen**, **Version** | Did it scale to zero, move, or crash? | Each instance's last seen time, and the **Around this alert** changes | — | ✅ | service.page.ts |
| 3a | On-call operator | Down: **Open an incident** | — | — | Journey (a), step 8 | ✅ | |
| 3b | On-call operator | Retired on purpose: **Silence this** | Stop the alert noise now | — | — | ◐ There's no way to say "retired on purpose" before 7 days. **M5** | silences |
| 4 | Admin | Service page: **Forget service** | Remove it for good | No telemetry for 7 days | **Services** | ✅ It resolves its no-data alerts | ServiceRetirement.UnusedAfter |

### Milestones

| Milestone | Closes | Spec |
|---|---|---|
| **M1. Alert and incident evidence** (2.3) | a2, a4, a6, a9, a12, c1 (no requests) | [alert-incident-evidence.md](alert-incident-evidence.md) |
| **M2. Workflow scenarios** (2.3) | Part 2 below: proves journeys a to c | to write after M1 merges |
| **M3. Deploy evidence** (2.3) | b2, b3, b5, a7 (link): change rows link to their release; example requests before and after on the release page; pins for changes and releases | to write |
| **M4. Incident summary and package** (2.4) | a13: cause, fix and cited pins on resolve; export for the vendor developer | to write; needs the owner's package decisions |
| **M5. Planned retirement** | c1 (last request), c3b: mark a service retired on purpose | to write; owner decision |

## 2. Verification: scenarios on a real stack (M2)

The suite proves whole journeys, not single screens. It runs on a stack of its own built by `deploy/local/e2e/run-all.sh`, under
the e2e lock. Its telemetry is synthetic OTLP, like `console/e2e/demo-traffic.mjs`, `deploy/local/e2e/demo-orders.mjs`,
`console/e2e/service-down.mjs` and `console/e2e/releases-2a.mjs`. The suite needs no new demo apps, because an injected fault must
behave the same on every run.

**How the suite is built:**
- **Driver.** `deploy/local/e2e/scenarios.mjs` is new. Each scenario sends traffic in phases (healthy, then the fault, then
  recovery) for services named `scn-<scenario>-<run>` in `production`, so runs never collide.
- **Rules.** The journey creates rules scoped to its services through the API, with short windows: a 1 min hold and a 1 min recovery.
  It disables them at the end, as `service-down.mjs` does.
- **Journey.** `console/e2e/workflow.mjs` is new. It runs the four scenarios at once and walks each through the API and the browser
  as the on-call operator, plus the viewer checks.

### Scenarios and assertions

| Scenario | Fault | Assertions (API and Console) |
|---|---|---|
| **S1. Bad deploy** | `checkout` 1.0 runs healthy for 3 min, then 1.1 rolls out. Its call to `payments` fails, and the error starts in `payments · POST /charge`. After the incident is opened, the journey rolls back to 1.0. | The release 1.0 → 1.1 is recorded, and the timeline shows the change. The error-rate alert fires on `checkout` (right service and environment) within 3 min of the rollout. Example requests contain the failing span, and their finding names `payments · POST /charge`. **Around this alert** lists the deploy. **Open an incident** works, and the span and its finding pin with a note. After the rollback the alert resolves within 3 min. **Mark resolved** works. The incident **Timeline** has, in order: fired, deploy, pins, note, mitigated, alert resolved, incident resolved. |
| **S2. Slow dependency** | `orders` calls `inventory`, which takes 1.5 s | The latency alert fires on `orders`, not on `inventory`'s own rules. In the slowest examples, the span with the most self time is the `inventory` call. Recovery resolves the alert. |
| **S3. Dependency down** | `shipping` calls `carrier-api` (a host that sends no telemetry): connection refused | The error-rate alert fires on `shipping`. The error origin is the client call to `carrier-api`, and the trace's Findings show it as opaque. |
| **S4. Service stops** | `reports` sends for 3 min, then stops | The traffic-stopped alert fires. Example requests say "No requests in this breach". Health turns **Offline**, and **Service down** fires after the grace. **Silence this** stops new notices. (Forget service stays covered by `service-forget.mjs`, which needs 7 days of silence.) |
| **All** | — | A viewer reads every page but sees no **Pin**, **Unpin** or moves, and the API answers 403. Example requests never show another scenario's service. The browser shows no console errors (NG0201). |

### How it runs

| Question | Answer |
|---|---|
| Command | `ONLY="workflow" deploy/local/e2e/run-all.sh`, on a stack of its own (`JUICE_STACK_DEPLOY`), under the e2e lock |
| Duration | About 20 min after the stack starts: the scenarios run in parallel and S4 is the longest (3 min of traffic, then the Offline grace). The first run measures it; the budget is 30 min. |
| Gate | Every stable release gate from 2.3. Also every PR that touches rules, evidence, incidents, discovery, the Collector config or migrations, matching the full-suite scope. Alphas don't need it. |
| Flakes | None tolerated. A failure is fixed at its cause and proved under bounded load before the gate counts the suite again. |

### What can't be automated: the HD pilot

The suite proves the system tells the truth. It can't prove that people find the cause faster; the HD pilot measures that. Every
number comes from records the platform already keeps (alert transitions, acknowledgements, incident events and pins), read once per
incident in the pilot.

| Measure | From → to | Source |
|---|---|---|
| Time to detect | breach started → alert fired | alert |
| Time to acknowledge | fired → **Acknowledge** | alert acknowledgement |
| Time to identify the cause | fired → the first pin the team lead marks as the cause at review | incident pins and review sheet |
| Time to mitigate / resolve | fired → **Mark mitigated** / **Mark resolved** | incident events |
| Evidence was right | share of incidents whose cause pin came from the alert's example requests or **Around this alert** | review sheet |
| Noise | alerts resolved with no acknowledgement and no incident | alerts |
| Digging | pages visited between opening the alert and the first pin | the Console's own RUM, only if the pilot turns it on |
