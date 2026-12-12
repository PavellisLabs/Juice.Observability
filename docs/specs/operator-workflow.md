# Operator workflow: production runs smoothly (2.3)

Owner, 13 Dec: "We should have a good workflow to people work on our system, and also need to verify it works correctly." And,
on the public page's three jobs: "We should have a workflow like this, and user can do it quickly, effectively."

This document has two parts. The first describes the workflow people follow in the Console when production goes wrong, organised
in four stages, with speed targets and what works today. The second describes how a scenario suite on a real stack proves the
workflow works. The user manual will be written from this document and the system, so step text uses the Console's on-screen names.
Code references are in the last column.

**Roles:**

| Role | Can do |
|---|---|
| **On-call operator** | Acknowledge, open and move incidents, pin evidence (`operator` role) |
| **Team lead** | Reviews and decides, with the same rights as the on-call operator |
| **Admin** | Rules and Forget service (`admin` role) |
| **Vendor developer** | Later only: receives the incident package. Has no step here. |

**Stages:**

| Stage | Question |
|---|---|
| **1 Detect** | Which services have a problem? |
| **2 Impact** | What else does it affect? |
| **3 Investigate** | From the symptom to the probable cause |
| **4 Act** | Incident, pin, mitigate, resolve |

Each stage ends with a direct link into the next one.

**Status:** ✅ works today · ◐ partly · ✗ missing. Each ◐ and ✗ step names the milestone that closes it (see
[Milestones](#milestones)).

**A click** is one action that loads a page or a tab, or submits: a link, a button, a tab, or a form's submit. Typing doesn't count.

## 1. Journeys

### (a) An alert fires: from the first notice to a resolved incident

| Stage | # | Role | Screen and action | Decision | Evidence needed there | Status | Code |
|---|---|---|---|---|---|---|---|
| 1 Detect | 1 | On-call operator | The bell or a notification opens the **Alert** page. Or: **Overview** › **Needs your attention** › **Open** | Is this real, and is it mine? | Rule, severity, subject, value against threshold | ✅ | overview-text.ts attentionRows |
| 1 Detect | 2 | On-call operator | **Alert** page: **Acknowledge** | I'm on it | — | ✅ | AlertEndpoints `acknowledgement` |
| 1 → 2 | | | **Hand-off:** the service name on the **Alert** page | | | ◐ The name is text, so **Investigate** is the only way to the service. **M1** | alert.page.ts:39 |
| 2 Impact | 3 | On-call operator | Service page › **Dependencies** tab: **Calls and uses**, **Called by** | Who else is hurt, and is the cause upstream? | Each dependency's health and errors now; the callers affected | ◐ The lists show names and spans seen, but no health or errors, and the **Alert** page shows no affected callers. **M6** | service.page.ts:204 |
| 2 → 3 | | | **Hand-off:** an affected dependency › its failing request with the finding | | | ◐ **traces** opens a list filtered by the dependency, not its failing requests. **M6** | service.page.ts `tab: 'traces', dependency` |
| 3 Investigate | 4 | On-call operator | **Alert** page: example requests, and **Around this alert** | What failed, where did it start, and did something change? | The failing requests of this breach with their error origin; deploys and changes in the 2 hours before | ✗ Example requests come with **M1**. **Around this alert** works today. | `core.example-traces`, ChangeEndpoints related |
| 3 Investigate | 5 | On-call operator | Example request › **Trace** page with the span selected: **Findings**, **Related logs**, **Service logs around** | Is this the cause? | Error origin, slow path, the span's logs | ✅ trace page. ✗ the link from the alert: **M1** | trace.page.ts |
| 3 Investigate | 6 | On-call operator | **Alert** page: **Logs around the breach** | What did the service log? | Warnings and errors in the breach window | ✗ **M1** | logs.page.ts |
| 3 Investigate | 7 | On-call operator | **Trace** page › changes around this request | Did a change cause it? | Changes of the service around the trace | ✗ The trace page has no link to changes; today it means going back to the **Alert** page. **M3** | trace.page.ts |
| 3 → 4 | | | **Hand-off:** **Open an incident** on the **Alert** page; **Pin to incident** on the **Trace** page | | | ✅ **Open an incident**. ✗ **Pin to incident**: **M1** | alert.page.ts:59 |
| 4 Act | 8 | On-call operator | **Open an incident** › **New incident** › **Open incident** | Does this need coordinated work? | The alert, prefilled | ✅ | incidents.page.ts |
| 4 Act | 9 | On-call operator | **Incident** page: under the alert's evidence, **Pin** on the example request; add a note | Save what proves the cause | The example request and its finding | ✗ **M1**. As specced, M1 pins only from the **Trace** and **Logs** pages; see target T3. | incident_evidence |
| 4 Act | 10 | On-call operator | **Incident** page: **Start investigating**, **Mark mitigated**, **Comment or note**, **Add note** | What did we do? | — | ✅ (the fix itself happens outside Pavellis) | incident.page.ts |
| 4 Act | 11 | Team lead | **Incident** page: affected services, evidence by alert, **Timeline**, pinned evidence, **Alerts** | Is the story complete, and has it recovered? | One timeline of alerts, changes, notes and pins; the alerts still open | ◐ The alerts and their recovery show today; the rest comes with **M1** | `/incidents/{id}/timeline` |
| 4 Act | 12 | On-call operator or team lead | **Mark resolved** with a comment | Close it, with what happened | Cause, fix, cited evidence | ◐ A free-text comment only. **M4** | IncidentLifecycle.NeedsComment |

### (b) A deploy makes things worse

| Stage | # | Role | Screen and action | Decision | Evidence needed there | Status | Code |
|---|---|---|---|---|---|---|---|
| 1 Detect | 1 | Team lead | Service › **Releases** tab › the release: **Rollout**, **Before and after**. Or the alert, as in (a) | Is the rollout healthy? | Instances per version; error rate, latency and throughput before and after | ✅ | release.page.ts, release-comparison |
| 1 → 3 | | | **Hand-off:** a worse row in **Before and after** › its failing requests after the deploy | | | ✗ **M3** | — |
| 2 Impact | 2 | Team lead | **Changes and alerts since** (the timeline) | What has this release set off? | Alerts and changes since the release | ✅ | release.page.ts:44 |
| 3 Investigate | 3 | On-call operator | **Alert** page › **Around this alert** lists the deploy › the release page | Did this deploy cause it? | The deploy, its version, and how close it was | ◐ The row is there, but doesn't link to the release. **M3** | alert.page.ts:107 |
| 3 → 4 | | | **Hand-off:** **Open an incident** on the release page | | | ✗ Only from an alert. **M3** | — |
| 4 Act | 4 | On-call operator | Roll back outside Pavellis, then pin the release to the incident | Cite the deploy as the cause | The release and its comparison | ◐ The rollback shows as the next version change (✅). Pinning a release or change: **M3** | EvidenceRef `release`, `change` |
| 4 Act | 5 | — | Then steps (a) 10 to 12 | | | | |

### (c) A service stops sending

| # | Role | Screen | Decision | Evidence needed there | Next | Status | Code |
|---|---|---|---|---|---|---|---|
| 1 | On-call operator | **Alert** page: **Service traffic stopped**, later **Service down** | Is it down, or was it retired or moved? | Last seen, the health **Offline**, instances, changes just before | The service | ◐ The alert explains itself, and example requests say "No requests in this breach" (**M1**). The last request before it stopped is missing. **M5** | ThroughputAbsent, ServiceDown |
| 2 | On-call operator | Service page **Instances**: **Last seen**, **Version** | Did it scale to zero, move, or crash? | Each instance's last seen time, and the **Around this alert** changes | — | ✅ | service.page.ts |
| 3a | On-call operator | Down: **Open an incident** | — | — | Journey (a), step 8 | ✅ | |
| 3b | On-call operator | Retired on purpose: **Silence this** | Stop the alert noise now | — | — | ◐ There's no way to say "retired on purpose" before 7 days. **M5** | silences |
| 4 | Admin | Service page: **Forget service** | Remove it for good | No telemetry for 7 days | **Services** | ✅ It resolves its no-data alerts | ServiceRetirement.UnusedAfter |

### Speed targets

The clock starts when the Alert page is opened from a notification, or when Overview is opened. "Probable cause shown" means the
error-origin finding, plus the change if there is one, is on screen.

| Target | From the Alert page | From Overview | Today | With M1 as specced |
|---|---|---|---|---|
| **T1 Probable cause shown** | ≤ 1 click | ≤ 2 | 3 clicks (**Error traces**, a trace, back for the changes), and the trace is a guess from the service's window | ✅ 0 clicks: both are on the Alert page |
| **T2 Impact understood** (affected callers and dependencies with their health) | ≤ 2 | ≤ 3 | 2 clicks to see the names (**Investigate**, **Dependencies**), then one more per caller to see its health | ✗ until **M6** |
| **T3 Incident opened with evidence pinned** | ≤ 4 | ≤ 5 | Not possible | ✗ 7 (open the incident: 2; back to the trace: 2; **Pin to incident**, choose, save: 3) |
| **T1 for (b)**, from the release page | ≤ 2 | — | 4 or more, through the service's charts and the traces list, and not limited to after the deploy | ✗ until **M3** |
| **T3 for (b)** | ≤ 4 | — | Not possible | ✗ until **M3** |

**Why these numbers.**
- **T1 ≤ 1:** the first question should be answered on the page the notice opens, with one click to confirm it in the trace.
  Each extra page costs an on-call person roughly 5 to 15 s and some context.
- **T2 ≤ 2:** the impact is one view: the service's dependencies, with health.
- **T3 ≤ 4:** open the incident (2 clicks), then pin and save (2 clicks).

**To meet T3 in M1**, slice B needs two additions; the M1 spec doesn't have them yet:
- a **Pin** button on each example request under the incident's evidence by alert;
- the newest alert's evidence block expanded when the incident opens.

### Milestones

| Milestone | Closes | Spec |
|---|---|---|
| **M1. Alert and incident evidence** (2.3) | (a) 1→2, 4, 5, 6, 3→4 pin, 9 and 11; (c) 1, the example section; T1 and T3 for (a). T3 needs the slice B addition above. | [alert-incident-evidence.md](alert-incident-evidence.md) |
| **M2. Workflow scenarios** (2.3) | Part 2 below: proves the journeys and the speed targets | to write after M1 merges |
| **M3. Deploy evidence** (2.3) | (a) 7; (b) 1→3, 3, 3→4, 4: change rows link to their release; failing requests after the deploy on the release page; **Open an incident** from a release; pins for changes and releases; T1 and T3 for (b) | to write |
| **M4. Incident summary and package** (2.4) | (a) 12: cause, fix and cited pins on resolve; export for the vendor developer | to write; needs the owner's package decisions |
| **M5. Planned retirement** | (c) 1, the last request; (c) 3b: mark a service retired on purpose | to write; owner decision |
| **M6. Impact view** (2.3) | (a) 3 and 2→3; T2: health and errors on dependency rows; affected callers on the Alert page; a dependency's failing request with its finding | to write |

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
- **Journey.** `console/e2e/workflow.mjs` is new. It runs the four scenarios at once.
- **It drives the Console as a user would.** After the start page (Overview, or the alert link from the notification) it only
  clicks the hand-off links: no deep URLs. A `click()` helper counts clicks and records the path, for example
  `Overview › Open › Alert › example › Trace`.
- **It reports** each scenario's path and click count in the summary, and fails when a count is over its target.

### Scenarios and assertions

| Scenario | Fault | Assertions (API and Console) |
|---|---|---|
| **S1. Bad deploy** | `checkout` 1.0 runs healthy for 3 min, then 1.1 rolls out. Its call to `payments` fails, and the error starts in `payments · POST /charge`. After the incident is opened, the journey rolls back to 1.0. | The release 1.0 → 1.1 is recorded, and the timeline shows the change. The error-rate alert fires on `checkout` (right service and environment) within 3 min of the rollout. Example requests contain the failing span, and their finding names `payments · POST /charge`. **Around this alert** lists the deploy. **Open an incident** works, and the span and its finding pin with a note. After the rollback the alert resolves within 3 min. **Mark resolved** works. The incident **Timeline** has, in order: fired, deploy, pins, note, mitigated, alert resolved, incident resolved. **Clicks:** T1 ≤ 1 and T3 ≤ 4 from the Alert page; T1 ≤ 2 from Overview; once M3 lands, T1 for (b) ≤ 2 from the release page. |
| **S2. Slow dependency** | `orders` calls `inventory`, which takes 1.5 s | The latency alert fires on `orders`, not on `inventory`'s own rules. In the slowest examples, the span with the most self time is the `inventory` call. Recovery resolves the alert. **Clicks:** T1 ≤ 1; once M6 lands, T2 ≤ 2, reaching `inventory` with its health. |
| **S3. Dependency down** | `shipping` calls `carrier-api` (a host that sends no telemetry): connection refused | The error-rate alert fires on `shipping`. The error origin is the client call to `carrier-api`, and the trace's Findings show it as opaque. **Clicks:** T1 ≤ 1. |
| **S4. Service stops** | `reports` sends for 3 min, then stops | The traffic-stopped alert fires. Example requests say "No requests in this breach". Health turns **Offline**, and **Service down** fires after the grace. **Silence this** stops new notices. Overview's **Needs your attention** lists "reports stopped reporting", and **Open** leads to the service. (Forget service stays covered by `service-forget.mjs`, which needs 7 days of silence.) |
| **All** | — | A viewer reads every page but sees no **Pin**, **Unpin** or moves, and the API answers 403. Example requests never show another scenario's service. The browser shows no console errors (NG0201). Until M3 and M6 land, their targets are reported but don't fail the run. |

### How it runs

| Question | Answer |
|---|---|
| Command | `ONLY="workflow" deploy/local/e2e/run-all.sh`, on a stack of its own (`JUICE_STACK_DEPLOY`), under the e2e lock |
| Duration | About 20 min after the stack starts: the scenarios run in parallel and S4 is the longest (3 min of traffic, then the Offline grace). The first run measures it; the budget is 30 min. |
| Gate | Every stable release gate from 2.3. Also every PR that touches rules, evidence, incidents, discovery, the Collector config or migrations, matching the full-suite scope. Alphas don't need it. |
| Flakes | None tolerated. A failure is fixed at its cause and proved under bounded load before the gate counts the suite again. |

### What can't be automated: the HD pilot

The suite proves the system tells the truth, and that the path is short. It can't prove that people find the cause faster; the HD
pilot measures that. Each measure is the time from the alert firing to the end of a stage, read once per incident. The records the
platform already keeps cover most of them.

| Stage | Ends when | Source |
|---|---|---|
| 1 Detect | breach started → alert fired; fired → **Acknowledge** | alert, acknowledgement |
| 2 Impact understood | fired → first view of the service's **Dependencies**, or of the incident's affected services | the Console's own RUM, only if the pilot turns it on; else the team lead's review sheet |
| 3 Cause identified | fired → the first pin the team lead marks as the cause at review | incident pins and review sheet |
| 4 Acted | fired → **Mark mitigated**, then → **Mark resolved** | incident events |

The pilot also measures:

| Measure | What | Source |
|---|---|---|
| Evidence was right | share of incidents whose cause pin came from the alert's example requests or **Around this alert** | review sheet |
| Noise | alerts resolved with no acknowledgement and no incident | alerts |
| Path length | clicks between opening the alert and the first pin, compared with T1 and T3 | RUM, if on |
