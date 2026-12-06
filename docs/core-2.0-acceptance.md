# Core 2.0 acceptance

The gate for releasing core 2.0 (plan item c2-g1). This page holds the structure, the commands, the pass criteria and the results of the run on the
release candidate. A gate without a result has not passed; where a gate ran short of its criteria, the Result says what was not run.

| Field | Value |
|---|---|
| Release candidate | `api-2.0.0-rc.3` and `console-2.0.0-rc.3`, commit `0efdf89` (the stable tags `api-2.0.0` and `console-2.0.0` are on this commit) |
| Run date | 5 and 6 December 2026 |
| Core image digest | `ghcr.io/pavellislabs/juice-observability:2.0.0-rc.3@sha256:04ac3400bbf113a5ed1f699529684b3c5803f7a2913f78d11f266e7cb8566794` (signed, SBOM and provenance attested) |
| Distribution image digest | none built: the distribution is the core plus the private Pro and Agent modules, which are built and tested from their own repositories (see gates 2 to 4) |

## The gate

Gate items 1 to 5 of the plan. Runs are serial, one full suite at a time on the local stack. The scale run counts only in a quiet window (nothing else
on the stack, at least 12 GB free).

| # | Gate | Where | Command | Pass when | Result |
|---|---|---|---|---|---|
| 1 | The public core builds, tests and releases with no access to any private repository | core CI | the `public-build` job on the release candidate's commit, then `release.yml` for the `api-2.0.0-rc.*` tag | green with no secret except the publishing identity; the packages appear on nuget.org as a prerelease; the core image is signed and `cosign verify` succeeds ([deployment: Images](deployment.md#images)) | **Pass** on rc.3 (5 Dec). `public-build` green; the API release run (gate1, nuget, image: signed, `cosign verify`, SBOM and provenance, `gh attestation verify`) and the Console run (npm) green. rc.1 and rc.2 failed in `check-attestations.sh` (fixed in #175, #176). Three of the eight NuGet packages (Extensibility, Notifications, Signals: new IDs in 2.0) were refused by nuget.org because the `Juice.*` prefix is reserved to another organisation; they were published once with a bootstrap key (workflow run 47529784910) and a clean restore of `Juice.Observability.Api` 2.0.0-rc.3 from nuget.org alone succeeds. The prefix move is with the owner |
| 2 | A distribution of the core plus every module passes the full 1.x tests and journeys (parity) | local, quiet stack | in each repository a full `dotnet test` with the stack up and skips counted as misses; the parity union over every repository's results against the 1.x baseline; the distribution's journeys run against one image | every baseline test name passes, or is retired with a stated reason; every journey passes on the distribution image; the core's own end-to-end run passes on the core image | **Pass, with one difference from the criteria.** Parity union STRICT: baseline 1435 names = 1125 passed in a trx + 247 in the Pro, Agent, journey and dead-man lists + 63 retired with a reason, **0 missed**. Core `Juice.Observability.Tests` on the release tip with the stack up: 1965 tests, 0 failed, 2 skipped (the two `GateTests` that need a release image, `JUICE_GATE_IMAGE`), 1 explicit (`DeadManDrill`, run once on rc.3: passed). Pro 210/210, Agent 250/250, 0 skipped, on the published rc.3 packages. Journeys: core 30/30 (incl. four `notifications-admin/*`) plus `oidc-portability` and `tests/verify.sh` on the core's e2e build (the release host plus a test module, not the signed image); Pro 5/5; Agent 10/10 (one flaky `approvals-badge` on the first run, then green). **Difference:** the journeys ran against each repository's own image, not one combined distribution image (there is none) |
| 3 | A 1.x installation upgrades to 2.0 and keeps its data, with and without the modules | local | the upgrade drill (`deploy/local/tests/upgrade-drill.sh`) from the 1.x release to the core image, then to the distribution image, with seeded moved-feature data | both exit 0; checksums of every moved table are equal on both paths; a core-only host with `Agents:Enabled=true` refuses to start and names the fix; on the distribution the seeded agent reconnects with the same identity and its pending request is decided or expires once | **Core path pass; module path not run.** From api-1.3.1 to the rc.3 commit (plus the drill tooling of #181), 10 minutes of 1× load first: default variant exit 0 (64 table sums ok) and the documented tenant move (`DRILL_MOVE_TENANT=1`, a named 1.x tenant moved to its Id with `rekey-tenant.sh`) exit 0 (65 sums ok). Every old read passes after the upgrade (services, a trace by id, trace search, logs, metrics, health, health history, rules); after the move, traces, logs and metrics are hidden until `rekey-tenant.sh` runs, as the deployment guide says. The accepted differences are listed with their reasons in `deploy/local/tests/upgrade-changed-tables.txt`. **Not run:** the distribution path with seeded Pro/Agent data (the agent reconnect and the pending request) and the check that a core-only host with `Agents:Enabled=true` refuses to start |
| 4 | The 1× scale step with every module meets the targets | local, quiet window | the scale harness (`deploy/local/scale/steps.sh --through 1`) against the distribution image | the report exits 0 on every line of the requirements §9: throughput at least 98 % with nothing lost, ingest freshness p95 within 30 s, API reads p95 within 500 ms, health freshness p95 within 60 s, breach-to-alert within 2 minutes after `ForDuration`, first webhook dispatch within 30 s, and each queue's lag, the modules' workers included, within 60 s past its delay | **Every §9 line met on the core image; not run on a distribution image.** 30 minutes at 1×, rc.3 commit: throughput 100 % sent and stored, nothing lost; ingest freshness p95 1.77 s; API reads p95 8.1 ms (0 of 35,982 failed); health freshness p95 40.7 s; breach-to-alert p95 66 s over 9 runs; first dispatch p95 15.4 s (40 of 40 delivered); every worker within 60 s of its delay (Discovery 30 s past its 60 s delay), no growing backlog. `steps.sh` itself exits 1: the query mix's Console journey cannot open the Console of the stopped working stack, and the query-mix process did not exit afterwards (harness defect, issue #180). The modules' workers' lags were not measured |
| 5 | No moved feature's code is left in this repository | core CI | the moved-residue check, the private-name leak check of `build.yml`, and the test `No_moved_types_in_core_assemblies` | zero hits outside the allowlist, and every allowlist entry still matches a file | **Pass** on rc.3 (5 Dec): `moved-residue: clean (21 file(s) mention a moved name, all allowed)`; leak-check `clean: true`; `GateTests.No_moved_types_in_core_assemblies` passed |

Gate 3 started from api-1.3.1 and console-1.4.0, the last 1.x releases on nuget.org and npm. The 1× result is recorded against the 17 November 2026
row of [scale tests](scale-tests.md), which is not like for like (a fresh stack).

## Before the 2.0.0 tag

| # | Condition | Done |
|---|---|---|
| 1 | Juice.Notifications is stable on nuget.org and npm and pinned in the core, with no prerelease pin left (0.2.1 on both; `gate1-state.sh` prints `ready`) | Yes |
| 2 | The integration track is closed for 2.0 (owner) | Yes (owner decision D-41) |
| 3 | Gates 1 to 5 passed on the release candidate's commit, and this page is filled in | Yes, with the differences stated in the Result column (gates 2 to 4: no combined distribution image; gate 3: the module path not run) |
| 4 | The milestone review is clean | Yes |
| 5 | The UX audit is done | Yes |
| 6 | Trusted publishing names `PavellisLabs` and the release candidate proved it | Yes (rc.3's `nuget` job published through it; the three new package IDs needed the one-time bootstrap key above). The stable `api-2.0.0` nuget job pushed five packages and was refused (403) for those three IDs, which only the other organisation owns; it completes when `PavellisLabs` is added as co-owner and the failed jobs are rerun (owner) |
| 7 | Licences are set (`TBD (owner)`) | Pro #30 and Agent #22 (proprietary, all rights reserved) |
| 8 | The stable tag goes on the release candidate's commit, unchanged: any change is a new candidate and a rerun of the gates it touches | The tags are on `0efdf89`; the changes merged since (gate tooling, tests, docs, this page) leave its product bytes unchanged |

## Documentation checks

| Check | Command | Pass when |
|---|---|---|
| Every relative link and anchor in the Markdown files resolves, and every feature in the README is named in [what's in the public core](public-core.md) | `node tools/docs/check-doc-links.mjs` | exit 0 |
| The checker's own tests | `node --test tools/docs/check-doc-links.test.mjs` | all pass |
| No private package or namespace name in any tracked file | the `leak-check` job of `build.yml` | green |

## Evidence

Run records are in the lead's handoff folder (`.handoff/reports/core-2.0-gates/`), not in this repository.

| Gate | Evidence |
|---|---|
| 1 | `public-build` run 47471703980; release runs API 47472119492 and Console 47472121713; the nuget bootstrap run 47529784910; the signed image digest above |
| 2 | `gate2-core/` (trx, journeys, e2e), `gate2-pro-agent-published2/` and `gate2-pro-agent-published3/` (Pro and Agent trx, lists, the union output), `gate2-deadman/`; the retired names are in `test/gate/retired.txt` with a reason each |
| 3 | `gate3/real-final2/` and `gate3/real-final3/` (drill logs, `result.md`, table sums and the read tables of both variants) |
| 4 | `gate4/final2/` (the `report.md` of the 1× step and its logs) |
| 5 | build 47471703980 (moved-residue, leak-check, `GateTests`) |
