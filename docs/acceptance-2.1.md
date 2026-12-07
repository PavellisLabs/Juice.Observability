# Core 2.1 acceptance

The gate for releasing core 2.1, built like [core 2.0's](core-2.0-acceptance.md). Each gate names its evidence source and its status: **open**
(no result on the final head yet), **done** (with a link to the result), or **n/a** (with the reason). A gate passes only on the final head,
the commit the `api-2.1.0` and `console-2.1.0` tags will go on. A change merged after a gate ran reruns the gates it touches.

| Field | Value |
|---|---|
| Final head | candidate: `release/2.0` at `645cf0c5`, plus this page's update and the stable Notifications pin (condition 3). Every planned 2.1 item has merged; PRs labelled 2.2 wait for the `api-2.1.0` tag |
| Written | 7 December 2026, on `release/2.0` at `d72c674f` |
| Evidence updated | 7 December 2026, on `release/2.0` at `645cf0c5` |
| Scope | [Release notes 2.1](release-notes-2.1.md): layout 3, Phase 3a, Phase 2a (baselines and their Console), the rule-editor fixes, and the UX fixes |

## The gate

Runs are serial, one full suite at a time on the local stack. The scale run counts only in a quiet window.

| # | Gate | Evidence from | Pass when | Status |
|---|---|---|---|---|
| 1 | Unit and stack suites | `dotnet test` (with the local stack up, skips counted) and the Console's unit specs, on the final head | 0 failed; every skip is named with its reason | **Open.** Booked as a serial run on the final head. CI's `dotnet / build` and `console` jobs are green on `645cf0c5` ([run](https://github.com/PavellisLabs/Juice.Observability/actions/runs/47730913852)), without the stack. `run-all.sh` skips the full .NET project ([#246](https://github.com/PavellisLabs/Juice.Observability/issues/246)), so this gate runs `dotnet test` by hand on the kept stack. Known: `EvidenceResolver` fails on `release/2.0` ([#247](https://github.com/PavellisLabs/Juice.Observability/issues/247)); it must be fixed or explained before this gate passes |
| 2 | Every journey on the final head | `deploy/local/e2e`, the core journeys including the 2a journeys ([#231](https://github.com/PavellisLabs/Juice.Observability/pull/231)) and the notifications-admin pages | all pass on one run of the final head's image | **Passed on `fd204867`** (7 Dec): every journey ran in one run of `run-all.sh` on that head's image (project `juice-obs-g23`). Results: 32 of 32 journeys passed, rule-editor included ([#271](https://github.com/PavellisLabs/Juice.Observability/issues/271) didn't recur), and the gated .NET tests passed 6 of 6. `verify.sh` failed one check, `clickhouse.cpu` missing from the last minute right after the oidc-portability restart. That check is the known [#235](https://github.com/PavellisLabs/Juice.Observability/issues/235); a rerun of `verify.sh` alone on the same stack passed every check |
| 3 | UX re-audit | the 2.0 audit's status for 2.1, then a re-audit of the last open groups on the final head | every finding fixed, or filed and deferred by the lead with a reason | **Re-audited on `fd204867`** (7 Dec), on a stack built from that head with notifications-admin 0.5.0. Every core fix is merged: [#200](https://github.com/PavellisLabs/Juice.Observability/pull/200), [#201](https://github.com/PavellisLabs/Juice.Observability/pull/201), [#202](https://github.com/PavellisLabs/Juice.Observability/pull/202), and [#220](https://github.com/PavellisLabs/Juice.Observability/pull/220) to [#227](https://github.com/PavellisLabs/Juice.Observability/pull/227). Findings 10 to 13, 15 and 24 were fixed in Notifications ([#69](https://github.com/PavellisLabs/Juice.Notifications/pull/69), [#70](https://github.com/PavellisLabs/Juice.Notifications/pull/70)) and arrive with 0.5.0. The re-audit found 10, 12, 13 and 24 fixed. Two are partly fixed: 11, where a channel is still called an "integration" in places ([Notifications #88](https://github.com/PavellisLabs/Juice.Notifications/issues/88)), and 15, where inline confirms and the allowlist form still drop focus ([Notifications #89](https://github.com/PavellisLabs/Juice.Notifications/issues/89)). The new findings are filed too: [Notifications #90](https://github.com/PavellisLabs/Juice.Notifications/issues/90) (channel page and form), [#274](https://github.com/PavellisLabs/Juice.Observability/issues/274) (Mark resolved fails with 400 without a comment), and [juice-layout #97](https://github.com/PavellisLabs/juice-layout/issues/97) (the profile button's serious axe finding). The lead decided (7 Dec): #274, with the rule View focus gap, and juice-layout #97 are fixed in 2.1. Notifications #88, #89 and #90 are deferred to the Notifications 0.5.1 batch. The reason: the refused delete loses no data, and the wording and focus gaps are low, while a Notifications patch needs its own release and 2.1 already pins stable 0.5.0. The gate passes after a targeted check of #274 and #97 on the final head |
| 4 | The 1× scale step, with the baseline scenario | `deploy/local/scale/steps.sh --through 1`, plus 2a's baseline scenario: 100 baseline rules and about 4 days of backfill ([#186](https://github.com/PavellisLabs/Juice.Observability/pull/186)); compared with [scale tests](scale-tests.md) | every line of the requirements §9 met, as in 2.0's gate 4, and the scenario's own targets from #186 | **Open.** #186 merged; the harness fixes for [#180](https://github.com/PavellisLabs/Juice.Observability/issues/180) are merged and the issue is closed. It needs a quiet window: until the harness gets a port offset, it uses the demo's ports (owner decision 53) |
| 5 | Upgrade drill 2.0 → 2.1 | `deploy/local/tests/upgrade-drill.sh` from `api-2.0.0` to the final head, with seeded 2.0 data ([drills](drills.md)) | exit 0; every 2.0 read passes after the upgrade; the migrations `Phase3aAssessments` and `RuleBaselines` apply on start; table sums are equal except the new tables | **Open.** Ready to run: both migrations are on `release/2.0` ([#190](https://github.com/PavellisLabs/Juice.Observability/pull/190) merged), and the drill starts from 2.0 ([#239](https://github.com/PavellisLabs/Juice.Observability/pull/239)). Booked after gate 1 |
| 6 | Pro and Agent on 2.1 | Pro and Agent each pin `@juice-js/observability` 2.1 and layout 3, move their pages to `[juiceCard]` and `[juiceTable]`, and pass their own suites and journeys | both repositories green on the 2.1 pins; no page left on the `jc-card` / `jc-table` fallback that 2.2 removes | **Open.** Pro #33 and Agent #26 (layout 3 and the brand) are open with CI green, and their journeys are booked next. Both repositories are private |
| 7 | Docs link check | `node tools/docs/check-doc-links.mjs` and `node --test tools/docs/check-doc-links.test.mjs` (the `docs` job of `build.yml`) | exit 0 on the final head | **Open.** Green in CI's `docs` job on `645cf0c5` ([run](https://github.com/PavellisLabs/Juice.Observability/actions/runs/47730913852)); rerun on the final head |
| 8 | Leak check | the `leak-check` job of `build.yml` (`.github/private-names.txt`) | green on the final head | **Open.** Green on `645cf0c5` ([run](https://github.com/PavellisLabs/Juice.Observability/actions/runs/47730913852)); rerun on the final head |

## Not gates for 2.1

| 2.0 gate | Why n/a |
|---|---|
| 2.0's gate 1 (the public build with no secret) | Still required: it runs on every push, and on the release tag through `release.yml`. It isn't a separate 2.1 check |
| 2.0's gate 5 (moved residue) | Nothing moved between the core and the modules in 2.1. The residue check still runs in CI |
| 2.0's 1.x parity union | 2.1 changes nothing against the 1.x baseline; gate 1's full suite covers it |

## Before the 2.1.0 tag

| # | Condition | Done |
|---|---|---|
| 1 | Every pending item in the release notes is merged or moved to 2.2, and the notes are final | All merged (7 Dec); the notes become final once the gates pass |
| 2 | Gates 1 to 8 pass on the final head, and this page has their results | No |
| 3 | The core pins stable Notifications (0.5.0) with no prerelease pin left | Yes ([#270](https://github.com/PavellisLabs/Juice.Observability/pull/270)): npm `@juice-js/notifications-admin` 0.5.0 and NuGet `Juice.Notifications.*` 0.2.1. The `@juice-js` layout packages are `3.0.0-alpha.36` (with juice-layout #97); they aren't Notifications |
| 4 | Pro and Agent are ready on 2.1 (gate 6) | No |
| 5 | Stable release: the lead decides once gates 1 to 8 pass (owner, 7 Dec: the lead decides stable releases) | No |
