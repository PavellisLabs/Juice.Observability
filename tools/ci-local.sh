#!/usr/bin/env bash
# Everything GitHub CI runs on a PR (every job of .github/workflows/build.yml that publishes nothing), run locally, so CI is confirmation only.
# KEEP THIS FILE IN STEP WITH .github/workflows/build.yml: a job added or changed there is added or changed here in the same PR.
#
#   bash tools/ci-local.sh --clone            the normal way: a fresh `git clone --no-local` of this repository at HEAD, run there, removed after
#   bash tools/ci-local.sh --clone --only docs  one job (leak-check, workflow-lint, public-build, gate-tools, docs, dotnet, console, browser-rum)
#   bash tools/ci-local.sh                    in this working tree (refused while deploy/local/.env or deploy/local/secrets exists)
#
# Why a clone: the stack tests call LocalStack.RequireAvailable() and run when they find the shared stack, which is what a working tree (and a git
# worktree, through the main checkout's .env) has and the CI runner has not. A clone has none, so the tests skip exactly as on CI.
# Needs: bash, git, dotnet 10, node 24, npm and docker (running). No credentials: the restore reads nuget.org only. Nothing is pushed or published.
set -uo pipefail

only=""; clone=false
while (( $# )); do
  case "$1" in
    --clone) clone=true ;;
    --only) only="${2:?--only needs a job name}"; shift ;;
    -h|--help) sed -n '2,13p' "$0"; exit 0 ;;
    *) echo "unknown argument: $1 (see --help)" >&2; exit 2 ;;
  esac
  shift
done

here="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

if $clone; then
  sha="$(git -C "$here" rev-parse HEAD)"
  if [[ -n "$(git -C "$here" status --porcelain --untracked-files=no)" ]]; then
    echo "WARNING: uncommitted changes in $here are not in the clone: only the commit $sha is checked."
  fi
  tmp="$(mktemp -d "${TMPDIR:-/tmp}/ci-local.XXXXXX")"
  trap 'rm -rf "$tmp"' EXIT
  git clone --no-local --quiet "$here" "$tmp/repo" && git -C "$tmp/repo" checkout --quiet --detach "$sha" || { echo "clone failed" >&2; exit 2; }
  args=(); [[ -n "$only" ]] && args=(--only "$only")
  bash "$tmp/repo/tools/ci-local.sh" "${args[@]}"
  exit $?
fi

cd "$here"
if [[ -e deploy/local/.env || -e deploy/local/secrets ]]; then
  echo "REFUSED: deploy/local/.env or deploy/local/secrets exists in $here, so the stack tests would find the shared stack and run (CI has none)." >&2
  echo "Run in a fresh clone instead:  bash tools/ci-local.sh --clone" >&2
  exit 2
fi

export MSBUILDDISABLENODEREUSE=1 DOTNET_NOLOGO=true DOTNET_CLI_TELEMETRY_OPTOUT=true
# The runner has no stack settings; a stray JUICE_* setting (JUICE_LOCAL_DEPLOY, JUICE_STACK_*) in this shell would point the tests at that stack (or, with JUICE_STACK_ALLOW_SHARED, the shared one).
for v in $(compgen -e | grep -E '^JUICE_'); do unset "$v"; done

# ---- jobs (each mirrors the job of the same name in build.yml) ----

job_leak_check() {
  # "No private names, and the check finds one that is planted" (step copied from build.yml)
  patterns="$(mktemp)"
  grep -vE '^\s*(#|$)' .github/private-names.txt | sed -e 's/[].[\\*^$+?(){}|]/\\&/g' -e 's/^/(^|[^A-Za-z0-9_])/' -e 's/$/($|[^A-Za-z0-9_])/' > "$patterns"
  scan() { grep -rIniE -f "$patterns" --exclude-dir=node_modules --exclude-dir=bin --exclude-dir=obj --exclude-dir=dist --exclude-dir=.angular --exclude=private-names.txt -- "$@"; }
  fixtures="$(mktemp -d)"
  first="$(grep -vE '^\s*(#|$)' .github/private-names.txt | head -n 1)"
  echo "using ${first,,}.slos;" > "$fixtures/lower-case.cs"
  echo "using ${first}filing;" > "$fixtures/longer-name.cs"
  found="$(scan "$fixtures" | cut -d: -f1 | xargs -r -n1 basename | sort -u | tr '\n' ' ')"
  if [[ "$found" != "lower-case.cs " ]]; then echo "the leak check must find the lower case name and not the longer one; it found: $found"; return 1; fi
  hits="$(git ls-files -z -- . ':!.github/private-names.txt' | xargs -0 -r grep -IniE -f "$patterns" -- || true)"
  if [[ -n "$hits" ]]; then echo "$hits"; echo "a private package or namespace name is in this repository (see .github/private-names.txt)"; return 1; fi
  echo "No private names in the tracked tree."
}

job_workflow_lint() {
  # The run that failed at startup (#100, "workflow file issue") was an org rename: lint when actionlint is there, and always check what a startup needs.
  if command -v actionlint >/dev/null 2>&1; then
    actionlint || return 1
  else
    echo "NOTICE: actionlint is not installed, so the workflow syntax is not linted (install it for the full check; nothing is installed here)."
  fi
  if grep -rn 'creatorflow-io' .github/workflows; then echo "a workflow names the old organization creatorflow-io"; return 1; fi
  if command -v gh >/dev/null 2>&1 && gh auth status >/dev/null 2>&1; then
    local bad=0 ref
    while read -r ref; do
      [[ -z "$ref" ]] && continue
      repo="$(cut -d/ -f1,2 <<< "${ref%@*}")"; path="$(cut -d/ -f3- <<< "${ref%@*}")"; rev="${ref#*@}"
      if ! gh api "repos/$repo/contents/$path?ref=$rev" --silent 2>/dev/null; then echo "reusable workflow not found: $ref"; bad=1; fi
    done < <(grep -rhoE 'uses:\s*[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+/\.github/workflows/[^ ]+@[^ ]+' .github/workflows | sed -E 's/uses:\s*//' | sort -u)
    (( bad == 0 )) || return 1
  else
    echo "NOTICE: gh is not available or not signed in: reusable workflow references are not resolved."
  fi
}

job_public_build() {
  state="$(bash tools/gate/gate1-state.sh . 2>/dev/null | tail -n 1)"
  echo "Gate 1 state: $state"
  if [[ "$state" == pending ]]; then
    echo "Gate 1 pending: CI passes this job with a warning and builds nothing."
    return 0
  fi
  [[ "$state" == ready ]] || { echo "unexpected Gate 1 state: '$state'"; return 1; }
  bash tools/gate/check-public-build.sh . || return 1
  dotnet restore || return 1
  dotnet build --no-restore -c Release -warnaserror || return 1
  dotnet test --no-build -c Release || return 1
  dotnet pack --no-build -c Release || return 1
  (cd console && npm ci && npm run build:lib && npm run build) || return 1
  docker build -t juice-observability:public-build . || return 1   # no --secret, as on CI
}

job_gate_tools() {
  bash tools/gate/selftest.sh || return 1
  docker pull -q postgres:17.10-alpine || { echo "docker must be running: the table sums are tried on a throwaway server"; return 1; }
  node --test deploy/local/scale/*.test.mjs deploy/local/tests/*.test.mjs deploy/local/e2e/*.test.mjs || return 1
  docker compose -f quickstart/compose.yaml config -q || return 1
  bash tools/quickstart-bundle.test.sh || return 1
  bash tools/npm-publish-retry.test.sh
}

job_docs() {
  node --test tools/docs/check-doc-links.test.mjs || return 1
  node tools/docs/check-doc-links.mjs
}

job_dotnet() {
  # PavellisLabs/shared-workflows shared-build.yml@net8, with -warnaserror (the rule for every push); the version suffix is the CI one with a local run number.
  dotnet restore || return 1
  dotnet build --no-restore --configuration Release --version-suffix alpha.0 -warnaserror || return 1
  dotnet test --no-build --verbosity normal --configuration Release
}

job_console() {
  (cd console && npm ci && npm run build:lib && npm run build && npm test -- --watch=false)
}

job_browser_rum() {
  (cd sdk/browser-rum && npm ci && npm run lint && npm test && npm run build && npm pack --dry-run >/dev/null)
}

jobs=(leak-check workflow-lint public-build gate-tools docs dotnet console browser-rum)

# ---- runner ----
if [[ -n "$only" ]]; then
  [[ " ${jobs[*]} " == *" $only "* ]] || { echo "unknown job '$only'; jobs: ${jobs[*]}" >&2; exit 2; }
fi
summary=(); failed=0; t0=$SECONDS
for job in "${jobs[@]}"; do
  [[ -n "$only" && "$job" != "$only" ]] && continue
  echo; echo "===== $job ====="
  s=$SECONDS
  ( set -euo pipefail; "job_${job//-/_}" )
  rc=$?
  line="$(printf '%-4s %-14s %4ss' "$([[ $rc == 0 ]] && echo PASS || echo FAIL)" "$job" $((SECONDS - s)))"
  echo "$line"; summary+=("$line")
  (( rc == 0 )) || failed=$((failed + 1))
done
echo; echo "===== summary ($((SECONDS - t0))s) ====="
printf '%s\n' "${summary[@]}"
if (( failed )); then echo "FAILED: $failed job(s). Do not push."; exit 1; fi
echo "All PASS."
