# Core 2.0 acceptance

The gate for releasing core 2.0 (plan item c2-g1). This page holds the structure, the commands and the pass criteria. The **Result** column is empty
until the gate runs on the release candidate's commit; the lead fills it, with the date, the commit, the counts and the evidence, and a gate without a
result has not passed. Nothing here is a claim that a gate passed.

| Field | Value |
|---|---|
| Release candidate | `TBD` (tag and commit) |
| Run date | `TBD` |
| Core image digest | `TBD` |
| Distribution image digest | `TBD` |

## The gate

Gate items 1 to 5 of the plan. Runs are serial, one full suite at a time on the local stack. The scale run counts only in a quiet window (nothing else
on the stack, at least 12 GB free).

| # | Gate | Where | Command | Pass when | Result |
|---|---|---|---|---|---|
| 1 | The public core builds, tests and releases with no access to any private repository | core CI | the `public-build` job on the release candidate's commit, then `release.yml` for the `api-2.0.0-rc.*` tag | green with no secret except the publishing identity; the packages appear on nuget.org as a prerelease; the core image is signed and `cosign verify` succeeds ([deployment: Images](deployment.md#images)) | |
| 2 | A distribution of the core plus every module passes the full 1.x tests and journeys (parity) | local, quiet stack | in each repository a full `dotnet test` with the stack up and skips counted as misses; the parity union over every repository's results against the 1.x baseline; the distribution's journeys run against one image | every baseline test name passes, or is retired with a stated reason; every journey passes on the distribution image; the core's own end-to-end run passes on the core image | |
| 3 | A 1.x installation upgrades to 2.0 and keeps its data, with and without the modules | local | the upgrade drill (`deploy/local/tests/upgrade-drill.sh`) from the 1.x release to the core image, then to the distribution image, with seeded moved-feature data | both exit 0; checksums of every moved table are equal on both paths; a core-only host with `Agents:Enabled=true` refuses to start and names the fix; on the distribution the seeded agent reconnects with the same identity and its pending request is decided or expires once | |
| 4 | The 1× scale step with every module meets the targets | local, quiet window | the scale harness (`deploy/local/scale/steps.sh --through 1`) against the distribution image | the report exits 0 on every line of the requirements §9: throughput at least 98 % with nothing lost, ingest freshness p95 within 30 s, API reads p95 within 500 ms, health freshness p95 within 60 s, breach-to-alert within 2 minutes after `ForDuration`, first webhook dispatch within 30 s, and each queue's lag, the modules' workers included, within 60 s past its delay | |
| 5 | No moved feature's code is left in this repository | core CI | the moved-residue check, the private-name leak check of `build.yml`, and the test `No_moved_types_in_core_assemblies` | zero hits outside the allowlist, and every allowlist entry still matches a file | |

Gate 3 starts from `TBD (owner)` (the 1.x release to drill from; see [the release notes](release-notes-2.0.md#open-decisions)). The 1× result is
recorded against the 17 November 2026 row of [scale tests](scale-tests.md), which is not like for like (a fresh stack).

## Before the 2.0.0 tag

| # | Condition | Done |
|---|---|---|
| 1 | Juice.Notifications is stable on nuget.org and npm and pinned in the core, with no prerelease pin left (0.2.1 on both; `gate1-state.sh` prints `ready`) | Yes |
| 2 | The integration track is closed for 2.0 (owner) | |
| 3 | Gates 1 to 5 passed on the release candidate's commit, and this page is filled in | |
| 4 | The milestone review is clean | |
| 5 | The UX audit is done | |
| 6 | Trusted publishing names `PavellisLabs` and the release candidate proved it | |
| 7 | Licences are set (`TBD (owner)`) | |
| 8 | The stable tag goes on the release candidate's commit, unchanged: any change is a new candidate and a rerun of the gates it touches | |

## Documentation checks

| Check | Command | Pass when |
|---|---|---|
| Every relative link and anchor in the Markdown files resolves, and every feature in the README is named in [what's in the public core](public-core.md) | `node tools/docs/check-doc-links.mjs` | exit 0 |
| The checker's own tests | `node --test tools/docs/check-doc-links.test.mjs` | all pass |
| No private package or namespace name in any tracked file | the `leak-check` job of `build.yml` | green |

## Evidence

Fill after the gate: the trx and report locations, the scale report, the drill's checksum output and the signed image's `cosign verify` output.

| Gate | Evidence |
|---|---|
| 1 | |
| 2 | |
| 3 | |
| 4 | |
| 5 | |
