# Core 2.1 acceptance

The gate for releasing core 2.1, built like [core 2.0's](core-2.0-acceptance.md). Each gate names its evidence source and its status: **open**
(no result on the final head yet), **done** (with a link to the result), or **n/a** (with the reason). A gate passes only on the final head,
the commit the `api-2.1.0` and `console-2.1.0` tags will go on. A change merged after a gate ran reruns the gates it touches.

| Field | Value |
|---|---|
| Final head | not yet: 2.1 closes when the items [pending in the release notes](release-notes-2.1.md#pending) merge |
| Written | 7 December 2026, on `release/2.0` at `d72c674f` |
| Scope | [Release notes 2.1](release-notes-2.1.md): layout 3, Phase 3a, Phase 2a (baselines and their Console), the rule-editor fixes, and the UX fixes |

## The gate

Runs are serial, one full suite at a time on the local stack. The scale run counts only in a quiet window.

| # | Gate | Evidence from | Pass when | Status |
|---|---|---|---|---|
| 1 | Unit and stack suites | `dotnet test` (with the local stack up, skips counted) and the Console's unit specs, on the final head | 0 failed; every skip is named with its reason | **Open.** Per-PR runs (for example #189: 1293 .NET and 470 Console, 0 failed) don't count for the final head |
| 2 | Every journey on the final head | `deploy/local/e2e`, the core journeys including the 2a journeys ([#231](https://github.com/PavellisLabs/Juice.Observability/pull/231)) and the notifications-admin pages | all pass on one run of the final head's image | **Open.** #231 is a draft, waiting on the 2a Console |
| 3 | UX re-audit | the 2.0 audit's status for 2.1 (`.handoff/reports/ux-audit-2.1-status.md`, lead's folder), then a re-audit of the last open groups on the final head | every finding fixed, or filed and deferred by the lead with a reason | **Open.** Findings 8, 9, 14, 15 and 19 are in open PRs ([#202](https://github.com/PavellisLabs/Juice.Observability/pull/202), [#201](https://github.com/PavellisLabs/Juice.Observability/pull/201), [#200](https://github.com/PavellisLabs/Juice.Observability/pull/200)); 10 to 13 and 24 are merged for Notifications 0.4.0, not yet tagged (Notifications [#69](https://github.com/PavellisLabs/Juice.Notifications/pull/69), [#70](https://github.com/PavellisLabs/Juice.Notifications/pull/70)). The core pin to 0.4.0 is not merged yet |
| 4 | The 1× scale step, with the baseline scenario | `deploy/local/scale/steps.sh --through 1`, plus 2a's baseline scenario: 100 baseline rules and about 4 days of backfill ([#186](https://github.com/PavellisLabs/Juice.Observability/pull/186)); compared with [scale tests](scale-tests.md) | every line of the requirements §9 met, as in 2.0's gate 4, and the scenario's own targets from #186 | **Open.** #186 is a draft, after 2a slices A and B. The harness defect from 2.0 ([#180](https://github.com/PavellisLabs/Juice.Observability/issues/180): `steps.sh` exits 1 when the query mix can't open the Console) is still open: fix it first, or record the exit as in 2.0 |
| 5 | Upgrade drill 2.0 → 2.1 | `deploy/local/tests/upgrade-drill.sh` from `api-2.0.0` to the final head, with seeded 2.0 data ([drills](drills.md)) | exit 0; every 2.0 read passes after the upgrade; the migrations `Phase3aAssessments` (merged) and `RuleBaselines` (2a slice A, [#190](https://github.com/PavellisLabs/Juice.Observability/pull/190)) apply on start; table sums are equal except the new tables | **Open.** The drill runs from 1.x today: it needs a 2.0 start point. `RuleBaselines` is not on `release/2.0` yet |
| 6 | Pro and Agent on 2.1 | Pro and Agent each pin `@juice-js/observability` 2.1 and layout 3, move their pages to `[juiceCard]` and `[juiceTable]` (draft patches in `.handoff/reports/pro-agent-2.1/`), and pass their own suites and journeys | both repositories green on the 2.1 pins; no page left on the `jc-card` / `jc-table` fallback that 2.2 removes | **Open.** No 2.1 PR in either repository yet; the patches are not built |
| 7 | Docs link check | `node tools/docs/check-doc-links.mjs` and `node --test tools/docs/check-doc-links.test.mjs` (the `docs` job of `build.yml`) | exit 0 on the final head | **Open.** It passes on `d72c674f` (56 files); rerun on the final head |
| 8 | Leak check | the `leak-check` job of `build.yml` (`.github/private-names.txt`) | green on the final head | **Open.** Green on every merged 2.1 PR so far; rerun on the final head |

## Not gates for 2.1

| 2.0 gate | Why n/a |
|---|---|
| 2.0's gate 1 (the public build with no secret) | Still required: it runs on every push, and on the release tag through `release.yml`. It isn't a separate 2.1 check |
| 2.0's gate 5 (moved residue) | Nothing moved between the core and the modules in 2.1. The residue check still runs in CI |
| 2.0's 1.x parity union | 2.1 changes nothing against the 1.x baseline; gate 1's full suite covers it |

## Before the 2.1.0 tag

| # | Condition | Done |
|---|---|---|
| 1 | Every pending item in the release notes is merged or moved to 2.2, and the notes are final | No |
| 2 | Gates 1 to 8 pass on the final head, and this page has their results | No |
| 3 | The core pins stable Notifications (0.4.0) with no prerelease pin left | No |
| 4 | Pro and Agent are ready on 2.1 (gate 6) | No |
| 5 | Stable release: owner decision | No |
