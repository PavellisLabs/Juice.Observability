#!/usr/bin/env bash
# The whole live end-to-end suite on a stack of its own, next to the shared one (which it never touches):
#   deploy/local/e2e/run-all.sh                 run everything, write a summary, tear the stack down
#   KEEP_STACK=1 deploy/local/e2e/run-all.sh    leave the stack up afterwards (the summary prints how to reach and remove it)
#   ONLY="rule-editor modules" ...              only these journeys (the names of console/e2e/*.mjs; notifications-admin/<name> or notifications-admin for the four of console/e2e/notifications-admin/); SKIP_DOTNET=1 skips the .NET tests
#   E2E_DOTNET_FULL=1 ...                       the whole test project against this stack, not only HostCollector_* and SampleService_*
#   E2E_PROJECT=juice-obs-e2e-2 ...             the compose project name (default juice-obs-e2e; never juice-observability)
#   API_IMAGE=<image> ...                       core 2.0 M6: platform-api runs this image (the core image, or a distribution image built from it) and the
#                                               Dockerfile.e2e build is skipped. Refused, before the stack starts, unless `docker image inspect` finds it.
#                                               Journeys listed in core-host-only.txt need the test module `sample`, which only the e2e build has: they are
#                                               reported "core-host-only" and not run (never counted as passed, and not as failed either).
#   E2E_OVERLAY=<compose file> ...              one more compose file over the stack (listener ports, TLS secrets, module settings); must exist.
#   RUM=1 ...                                   Browser RUM: adds --profile rum and JUICE_RUM_ENABLED=true, runs only the rum-* journeys and modules
#                                               (or ONLY), and tests/verify.sh --rum; project juice-obs-e2e-rum by default. Without it, rum-* journeys
#                                               don't run.
#
# What it does:
#   1. copies deploy/local (without .env and secrets) into build/e2e/<project>/ and runs scripts/init.sh there: the stack's secrets, its CA and its
#      tenant are its own; the shared stack's .env and secrets/ are never read or written;
#   2. picks free ports and starts the stack under its own compose project: its own Keycloak (the dev-infra realm, with redirect URIs for these ports
#      added to this copy only), the API built from Dockerfile.e2e (release host + the test module `sample`, plugin sample.jobs), the host Collector,
#      the sample service, the test Collector and Grafana;
#   3. sends demo traffic to this stack's Collector only, and waits for the demo alerts;
#   4. runs every console/e2e/*.mjs journey and the gated .NET tests (HostCollector_*, SampleService_*) against it, each with its log;
#   5. writes build/e2e/<project>/summary.txt and tears everything down (down -v --rmi local); the logs, the summary and the .NET trx are kept in
#      build/e2e-results/<project>-<timestamp>/ (outside the stack folder, so a failure can be read after the teardown), with, after a failure,
#      the Collector's and the API's container logs (logs/containers.log) and every container's state (logs/containers-state.txt).
# Needs: docker compose 2.24+, node, dotnet, openssl, Edge or Chromium (BROWSER), GITHUB_PACKAGE_USERNAME and GITHUB_PACKAGE_TOKEN (the image build),
# and dev-infra's realm file (JUICE_DEV_INFRA, or a dev-infra folder in a parent of this checkout).
set -uo pipefail
export MSYS_NO_PATHCONV=1

here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../../.." && pwd)"
repo_native="$(cd "$repo" && (pwd -W 2>/dev/null || pwd))"
rum=${RUM:-0}
rum_profile=()
[[ "$rum" == 1 ]] && rum_profile=(--profile rum)
project="${E2E_PROJECT:-juice-obs-e2e$([[ "$rum" == 1 ]] && echo -rum)}"
[[ "$project" =~ ^[a-z0-9][a-z0-9_-]*$ ]] || { echo "bad E2E_PROJECT: $project" >&2; exit 2; }
[[ "$project" != juice-observability && "$project" != juice-dev ]] || { echo "E2E_PROJECT $project is the shared stack's: refusing" >&2; exit 2; }
# The hooks, checked before anything is created or started.
if [[ -n "${API_IMAGE+x}" ]]; then
  [[ -n "$API_IMAGE" ]] && docker image inspect "$API_IMAGE" >/dev/null 2>&1 || { echo "API_IMAGE '${API_IMAGE}' is not an image on this machine (docker image inspect failed): build or pull it first" >&2; exit 2; }
fi
if [[ -n "${E2E_OVERLAY+x}" ]]; then
  [[ -n "$E2E_OVERLAY" && -f "$E2E_OVERLAY" ]] || { echo "E2E_OVERLAY '${E2E_OVERLAY}' does not exist" >&2; exit 2; }
  E2E_OVERLAY="$(cd "$(dirname "$E2E_OVERLAY")" && pwd)/$(basename "$E2E_OVERLAY")"
fi
run="$repo/build/e2e/$project"
run_native="$(mkdir -p "$run" && cd "$run" && (pwd -W 2>/dev/null || pwd))"
logs="$run/logs"
# What outlives the stack: the logs, the summary and the .NET trx are copied here before and after teardown, so a failure can be read once the stack folder is gone.
results="$repo/build/e2e-results/$project-$(date +%Y%m%dT%H%M%S)"
summary="$run/summary.txt"

if [[ -e "$run/.env" ]]; then
  echo "$run already holds a stack ($project): remove it first (cd $run && docker compose down -v --rmi local; rm -rf $run) or choose another E2E_PROJECT" >&2
  exit 2
fi

# dev-infra's realm: the same users, clients and roles as the shared Keycloak.
find_realm() {
  local dir=${JUICE_DEV_INFRA:-}
  if [[ -n "$dir" ]]; then echo "$dir/keycloak/juice-realm.json"; return; fi
  dir="$repo"
  while [[ "$dir" != "/" && "$dir" != "." ]]; do
    [[ -f "$dir/dev-infra/keycloak/juice-realm.json" ]] && { echo "$dir/dev-infra/keycloak/juice-realm.json"; return; }
    dir="$(dirname "$dir")"
  done
}
realm="$(find_realm)"
[[ -f "$realm" ]] || { echo "dev-infra's keycloak/juice-realm.json not found: set JUICE_DEV_INFRA" >&2; exit 2; }
# The image build and the gated .NET tests restore the GitHub Packages feed (until every pin is stable); with API_IMAGE and SKIP_DOTNET=1 neither runs.
if [[ -z "${API_IMAGE+x}" || "${SKIP_DOTNET:-}" != 1 ]]; then
  : "${GITHUB_PACKAGE_USERNAME:?the image build needs GITHUB_PACKAGE_USERNAME and GITHUB_PACKAGE_TOKEN}"
  : "${GITHUB_PACKAGE_TOKEN:?the image build needs GITHUB_PACKAGE_USERNAME and GITHUB_PACKAGE_TOKEN}"
  export GITHUB_PACKAGE_USERNAME GITHUB_PACKAGE_TOKEN
else
  # The compose file names both as secrets of the API build: values the image-only run never reads.
  export GITHUB_PACKAGE_USERNAME=unused GITHUB_PACKAGE_TOKEN=unused
fi

mkdir -p "$logs/dumps"
: > "$summary"
native() { cygpath -m "$1" 2>/dev/null || echo "$1"; }
say() { echo "$@" | tee -a "$summary"; }
stack() { (cd "$run" && docker compose -p "$project" "$@"); }

# Recreates platform-api (compose profile args as $@) and waits up to 300 s for the NEW container to be healthy. Not `up --wait`: compose has been seen
# reporting "unhealthy" 7 s after a recreate, before the new container's first probe, which then passed. Fails early only if the container stops running.
up_api() {
  stack "$@" up -d --no-deps platform-api || return 1
  local id st t
  id=$(stack "$@" ps -q platform-api)
  for ((t = 0; t < 300; t += 2)); do
    st=$(docker inspect -f '{{.State.Running}} {{.State.Health.Status}}' "$id") || return 1
    [[ "$st" == "true healthy" ]] && return 0
    [[ "$st" == false* ]] && { echo "platform-api stopped ($st)"; return 1; }
    sleep 2
  done
  echo "platform-api not healthy after 300 s ($st)"; return 1
}

# Phase 2 (below) recreates platform-api on the second identity provider's settings. This puts it back on Keycloak's and stops the mock; it runs once
# (oidc2_pending), at the end of the phase or, if the run is interrupted (INT, TERM) or fails inside it, from the EXIT trap, so a kept stack (KEEP_STACK=1)
# is never left on the other settings.
oidc2_pending=0
oidc2_profiles=(--profile platform --profile host --profile sample --profile test --profile grafana --profile oidc2)
restore_oidc2() {
  [[ "$oidc2_pending" == 1 ]] || return 0
  oidc2_pending=0
  if up_api "${oidc2_profiles[@]}" >"$logs/oidc2-restore.log" 2>&1; then
    stack "${oidc2_profiles[@]}" rm -sf oidc2 >>"$logs/oidc2-restore.log" 2>&1
  else
    say "restoring platform-api FAILED (see $logs/oidc2-restore.log)"; fails=$((${fails:-0}+1))
  fi
}

# A platform-api crash dump (#338) is named in the summary, so a run that crashed says so.
copy_results() {
  local dump; for dump in "$logs"/dumps/*.dmp; do if [[ -f "$dump" ]]; then echo "crash dump: $dump ($(du -h "$dump" | cut -f1))" | tee -a "$summary"; fi; done
  mkdir -p "$results" && cp -r "$logs" "$results/" 2>/dev/null; cp "$summary" "$results/" 2>/dev/null
}

teardown() {
  local code=$?
  # A failure keeps the Collector's and the API's own logs (#334) and every container's state (#338): the teardown removes the containers, and
  # these with them. A restarted container's log holds only its latest run; its state says how the one before ended.
  if (( ${fails:-0} > 0 || code != 0 )) && [[ -f "$run/.env" ]]; then
    stack --profile platform logs --no-color --timestamps otel-collector platform-api >"$logs/containers.log" 2>&1
    docker inspect --format '{{.Name}} exit={{.State.ExitCode}} oom={{.State.OOMKilled}} restarts={{.RestartCount}} started={{.State.StartedAt}} finished={{.State.FinishedAt}} health={{json .State.Health}}' \
      $(docker ps -aq --filter "label=com.docker.compose.project=$project") >"$logs/containers-state.txt" 2>&1
  fi
  # Only a kept stack matters: otherwise the stack is removed below.
  [[ "${KEEP_STACK:-}" == 1 ]] && restore_oidc2
  copy_results
  [[ -n "${traffic_pid:-}" ]] && kill "$traffic_pid" 2>/dev/null
  [[ -n "${orders_pid:-}" ]] && kill "$orders_pid" 2>/dev/null
  if [[ "${KEEP_STACK:-}" == 1 ]]; then
    echo "stack left up: project $project, console http://localhost:${E2E_API_PORT:-?}, keycloak http://localhost:${E2E_KEYCLOAK_PORT:-?}" | tee -a "$summary"
    echo "remove it: (cd $run && docker compose --profile platform --profile host --profile sample --profile test --profile grafana --profile oidc2 ${rum_profile[*]} down -v --rmi local)" | tee -a "$summary"
  elif [[ -f "$run/.env" ]]; then
    echo "tearing down $project (down -v)" | tee -a "$summary"
    stack --profile platform --profile host --profile sample --profile test --profile grafana --profile oidc2 "${rum_profile[@]}" down -v --remove-orphans --rmi local >"$logs/down.log" 2>&1 \
      || echo "teardown failed, see $logs/down.log" | tee -a "$summary"
  fi
  copy_results
  echo "results kept in $results" >&2
  exit $code
}
trap teardown EXIT

# ── 1. The stack's own folder, secrets and ports ───────────────────────────────────────────────────────────────────────────────────────────────────

echo "== stack folder $run"
(cd "$repo/deploy/local" && tar cf - docker-compose.yml rules.json notifications-provisioning.json clickhouse collector grafana postgres scripts \
  tests/sample-service) | (cd "$run" && tar xf -)
cp "$here/compose.e2e.yml" "$run/docker-compose.override.yml"
cp -r "$repo/deploy/host-collector" "$run/host-collector"
cp -r "$here/oidc2" "$run/oidc2"
cp -r "$here/prom-demo" "$run/prom-demo"
mkdir -p "$run/e2e-keycloak" "$run/secrets" "$run/packages" "$run/backups/clickhouse"

echo "== init.sh (own secrets)"
(cd "$run" && bash scripts/init.sh) >"$logs/init.log" 2>&1 || { cat "$logs/init.log"; exit 1; }
sed -i "s/^COMPOSE_PROJECT_NAME=.*/COMPOSE_PROJECT_NAME=$project/" "$run/.env"
grep -q "^COMPOSE_PROJECT_NAME=$project\$" "$run/.env" || { echo "init.sh did not write COMPOSE_PROJECT_NAME" >&2; exit 1; }

echo "== free ports"
read -r -a ports < <(node -e '
const net = require("net");
const want = 17, got = [], servers = [];
(function next() {
  if (got.length === want) { console.log(got.join(" ")); servers.forEach(s => s.close()); return; }
  const s = net.createServer().listen(0, "127.0.0.1", () => { got.push(s.address().port); servers.push(s); next(); });
})();')
names=(CLICKHOUSE OTLP_GRPC OTLP_HTTP PLATFORM_OTLP COLLECTOR_METRICS COLLECTOR_HEALTH TEST_COLLECTOR TEST_COLLECTOR_METRICS POSTGRES API GRAFANA KEYCLOAK INTEGRATIONS_OTLP TEST_INTEGRATIONS OIDC2 RUM_COLLECTOR RUM_GATEWAY)
# init.sh wrote dev-infra's CA here (#343); the .NET tests' .env loader refuses a key given twice (#348).
sed -i '/^KEYCLOAK_CA_FILE=/d' "$run/.env"
{
  echo ""
  echo "# The isolated e2e stack (deploy/local/e2e/run-all.sh): free ports, the repository the images are built from."
  for i in "${!names[@]}"; do echo "E2E_${names[$i]}_PORT=${ports[$i]}"; done
  echo "E2E_REPO=$repo_native"
  echo "E2E_UNUSED_SECRET=$(openssl rand -hex 16)"
  # Its own Keycloak's certificate is from this stack's CA (init.sh issues keycloak.crt), not dev-infra's.
  echo "KEYCLOAK_CA_FILE=./secrets/tls/ca.crt"
  [[ "$rum" == 1 ]] && echo "JUICE_RUM_ENABLED=true"
} >> "$run/.env"
set -a; source "$run/.env"; set +a

# The realm of this stack's Keycloak: dev-infra's, with this stack's Console and Grafana addresses allowed as redirect URIs (this copy only).
node -e '
const fs = require("fs");
const [, src, dst, api, grafana] = process.argv;
const realm = JSON.parse(fs.readFileSync(src, "utf8"));
const add = (list, value) => { if (!list.includes(value)) list.push(value); };
for (const c of realm.clients) {
  if (c.clientId === "juice-console") {
    add(c.redirectUris, `http://localhost:${api}/*`); add(c.webOrigins, `http://localhost:${api}`);
    const k = "post.logout.redirect.uris"; c.attributes[k] = `${c.attributes[k]}##http://localhost:${api}/*`;
  }
  if (c.clientId === "grafana") {
    add(c.redirectUris, `http://localhost:${grafana}/login/generic_oauth`); add(c.webOrigins, `http://localhost:${grafana}`);
    const k = "post.logout.redirect.uris"; c.attributes[k] = `${c.attributes[k]}##http://localhost:${grafana}/login`;
  }
}
fs.writeFileSync(dst, JSON.stringify(realm, null, 2));' "$(native "$realm")" "$run_native/e2e-keycloak/juice-realm.json" "$E2E_API_PORT" "$E2E_GRAFANA_PORT" || exit 1

# ── 2. Start it ────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

# The hooks as compose files: the stack folder's own pair, then the image in place of the build, then the overlay. COMPOSE_FILE (exported) is what every
# `docker compose` in this run sees, the journeys' and scripts' included; absolute paths, and a separator that can't clash with a drive letter.
if [[ -n "${API_IMAGE+x}" || -n "${E2E_OVERLAY+x}" ]]; then
  compose_files=("$run_native/docker-compose.yml" "$run_native/docker-compose.override.yml")
  if [[ -n "${API_IMAGE+x}" ]]; then
    printf 'services:\n  platform-api:\n    image: %s\n    build: !reset null\n  platform-migrate:\n    image: %s\n    build: !reset null\n' "$API_IMAGE" "$API_IMAGE" \
      > "$run/docker-compose.api-image.yml"
    compose_files+=("$run_native/docker-compose.api-image.yml")
    echo "== platform-api and platform-migrate run $API_IMAGE (no build)"
  fi
  [[ -n "${E2E_OVERLAY+x}" ]] && { compose_files+=("$(native "$E2E_OVERLAY")"); echo "== overlay $E2E_OVERLAY"; }
  export COMPOSE_PATH_SEPARATOR='|' COMPOSE_FILE="$(IFS='|'; echo "${compose_files[*]}")"
fi

echo "== docker compose up (project $project; the first build takes minutes)"
stack --profile platform --profile host --profile sample --profile test --profile grafana "${rum_profile[@]}" up -d --build --wait --wait-timeout 900 >"$logs/up.log" 2>&1
if [[ $? -ne 0 ]]; then
  tail -40 "$logs/up.log"
  stack --profile platform --profile host --profile sample --profile test --profile grafana "${rum_profile[@]}" ps -a >>"$logs/up.log" 2>&1
  say "FAILED: the stack did not come up (see $logs/up.log)"
  exit 1
fi
say "stack $project up: console http://localhost:$E2E_API_PORT, keycloak http://localhost:$E2E_KEYCLOAK_PORT, postgres $E2E_POSTGRES_PORT, clickhouse $E2E_CLICKHOUSE_PORT"

# Everything below talks to this stack only.
export JUICE_STACK_DEPLOY="$run_native"
export JUICE_STACK_HOST=127.0.0.1
export JUICE_STACK_POSTGRES_PORT=$E2E_POSTGRES_PORT JUICE_STACK_CLICKHOUSE_PORT=$E2E_CLICKHOUSE_PORT
export JUICE_STACK_TEST_COLLECTOR_PORT=$E2E_TEST_COLLECTOR_PORT JUICE_STACK_COLLECTOR_PORT=$E2E_OTLP_HTTP_PORT
export JUICE_STACK_INTEGRATIONS_PORT=$E2E_INTEGRATIONS_OTLP_PORT JUICE_STACK_TEST_INTEGRATIONS_PORT=$E2E_TEST_INTEGRATIONS_PORT
export JUICE_STACK_API_PORT=$E2E_API_PORT JUICE_STACK_GRAFANA_PORT=$E2E_GRAFANA_PORT
export JUICE_STACK_TEST_COLLECTOR_METRICS_PORT=$E2E_TEST_COLLECTOR_METRICS_PORT JUICE_STACK_PLATFORM_OTLP_PORT=$E2E_PLATFORM_OTLP_PORT
export JUICE_STACK_RUM_COLLECTOR_PORT=$E2E_RUM_COLLECTOR_PORT JUICE_STACK_RUM_GATEWAY_PORT=$E2E_RUM_GATEWAY_PORT
export JUICE_STACK_KEYCLOAK="http://localhost:$E2E_KEYCLOAK_PORT" KEYCLOAK="http://localhost:$E2E_KEYCLOAK_PORT"
export BASE="http://localhost:$E2E_API_PORT"
export POSTGRES_CONTAINER="$project-postgres-1" COMPOSE_PROJECT_NAME="$project"
export SKIP_BUILD=1

# ── 3. Demo data ────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

cd "$repo/console"
[[ -d node_modules/playwright-core ]] || npm ci --no-audit --no-fund >"$logs/npm-ci.log" 2>&1 || { tail -20 "$logs/npm-ci.log"; exit 1; }

echo "== seed (environment local: logs and error traces for paging-check; the demo shop introduced to discovery first)"
node "$(native "$here")/seed.mjs" >"$logs/seed.log" 2>&1 && say "seeded: $(tail -1 "$logs/seed.log")" || say "seed FAILED (see $logs/seed.log)"

echo "== wait until discovery knows the host and the demo shop (alerts made before are stored without their environment)"
WAIT_MS=600000 node "$(native "$here")/wait-for-demo.mjs" discovery >"$logs/wait-for-discovery.log" 2>&1 && say "discovery: $(tail -1 "$logs/wait-for-discovery.log")" || say "discovery NOT ready: $(tail -1 "$logs/wait-for-discovery.log")"

echo "== demo traffic to this stack's Collector (port $E2E_OTLP_HTTP_PORT)"
node e2e/demo-traffic.mjs 7200 >"$logs/demo-traffic.log" 2>&1 &
traffic_pid=$!
node "$(native "$here")/demo-orders.mjs" 7200 >"$logs/demo-orders.log" 2>&1 &
orders_pid=$!

echo "== wait for the demo shop's alerts, and the host and sample data"
node "$(native "$here")/wait-for-demo.mjs" >"$logs/wait-for-demo.log" 2>&1 && say "demo data ready: $(tail -1 "$logs/wait-for-demo.log")" || say "demo data NOT ready: $(tail -1 "$logs/wait-for-demo.log")"

# ── 4. Journeys and tests ──────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

# The agents module's journeys (agent, agent-custom, agent-update, approvals) run in its own repository, on a stack that carries the module (core 2.0 M5 D2).
journeys=(forms-layout inventory modules paging-check
  platform rule-editor tenant traceparent-check integrations integration-refs journey ip-signin prometheus-source)
# RUM=1: the rum-* journeys and modules only; without it, never the rum-* ones (they need the rum profile).
[[ "$rum" == 1 ]] && journeys=(modules)
# Any journey added to console/e2e later still runs: appended after the ordered ones.
for f in e2e/*.mjs; do
  n="$(basename "$f" .mjs)"
  # oidc-portability needs the API on the second identity provider: it runs in its own phase below, not here.
  case "$n" in lib|stack|demo-traffic|oidc-portability|quickstart) continue ;; esac
  if [[ "$n" == rum-* ]]; then [[ "$rum" == 1 ]] || continue; elif [[ "$rum" == 1 ]]; then continue; fi
  [[ " ${journeys[*]} " == *" $n "* ]] || journeys+=("$n")
done
# The notification pages embedded in the Console (console/e2e/notifications-admin/): named notifications-admin/<journey>.
for f in e2e/notifications-admin/*.mjs; do
  n="$(basename "$f" .mjs)"
  [[ "$n" == lib || "$rum" == 1 ]] && continue
  journeys+=("notifications-admin/$n")
done
run_oidc2=$((rum == 1 ? 0 : 1))
if [[ -n "${ONLY:-}" ]]; then
  all=("${journeys[@]}")
  journeys=()
  run_oidc2=0
  for n in $ONLY; do
    if [[ "$n" == oidc-portability ]]; then run_oidc2=1
    elif [[ "$n" == notifications-admin ]]; then
      for a in "${all[@]}"; do [[ "$a" == notifications-admin/* ]] && journeys+=("$a"); done
    else journeys+=("$n"); fi
  done
fi

fails=0
say ""
say "== journeys (exit code; 0 = pass)"
for j in "${journeys[@]}"; do
  [[ -f "e2e/$j.mjs" ]] || { say "$j exit=missing"; fails=$((fails+1)); continue; }
  # On a given image (API_IMAGE) the test module `sample` isn't there: its journeys are the e2e image's, listed in core-host-only.txt. Said, never counted as a pass.
  if [[ -n "${API_IMAGE+x}" ]] && grep -qxF "$j" <(sed -e 's/[[:space:]]*#.*//' -e 's/[[:space:]]*$//' "$here/core-host-only.txt"); then
    say "$j exit=core-host-only (needs the test module sample, which a given image does not carry)"
    continue
  fi
  started=$SECONDS
  log="$logs/${j//\//-}.log"
  timeout 1500 node "e2e/$j.mjs" >"$log" 2>&1
  code=$?
  # Strict: a journey that "skipped" (exit 0, a line "skipped: ..." in its log) has checked nothing: under the harness that is a failure.
  if [[ $code -eq 0 && "${E2E_STRICT:-1}" == 1 ]] && grep -q "^skipped" "$log"; then code=skipped; fi
  say "$j exit=$code ($((SECONDS-started)) s)"
  [[ $code == 0 ]] || fails=$((fails+1))
done

# Phase 2 (W-31): the platform against a second, non-Keycloak OIDC provider. Only platform-api is recreated, with the second provider's settings
# (compose.e2e.yml reads them from E2E_API_*); the journey runs; then platform-api is recreated again with the Keycloak defaults. A recreate inside
# the run is cheap (one container, the same image and database) and the journeys above have finished, so nothing else sees the other settings.
if [[ "$run_oidc2" == 1 ]]; then
  say ""
  say "== oidc-portability (the API on a second identity provider, then restored)"
  profiles=("${oidc2_profiles[@]}")
  issuer="http://oidc2:$E2E_OIDC2_PORT/juice"
  started=$SECONDS
  code=skipped
  # From here until the restore, an interrupt must end the run through the EXIT trap (which restores a kept stack), not die inside the phase.
  oidc2_pending=1
  trap 'exit 130' INT
  trap 'exit 143' TERM
  if stack "${profiles[@]}" up -d oidc2 >"$logs/oidc2-up.log" 2>&1 \
    && E2E_API_AUTHORITY="$issuer" E2E_API_REQUIRE_HTTPS_METADATA=false E2E_API_ROLE_CLAIM=groups E2E_API_NAME_CLAIM=email \
       up_api "${profiles[@]}" >>"$logs/oidc2-up.log" 2>&1; then
    OIDC2_ISSUER="$issuer" OIDC2_PORT="$E2E_OIDC2_PORT" timeout 900 node e2e/oidc-portability.mjs >"$logs/oidc-portability.log" 2>&1
    code=$?
    if [[ $code -eq 0 && "${E2E_STRICT:-1}" == 1 ]] && grep -q "^skipped" "$logs/oidc-portability.log"; then code=skipped; fi
  else
    tail -20 "$logs/oidc2-up.log"
  fi
  say "oidc-portability exit=$code ($((SECONDS-started)) s)"
  [[ $code == 0 ]] || fails=$((fails+1))
  # Restore Keycloak's settings, and stop the second provider, whatever the journey said.
  restore_oidc2
  trap - INT TERM
fi

# tests/verify.sh (ingestion security, tenant stamping, redaction, Grafana sign-in, platform telemetry) on this stack: it reads its addresses from the
# JUICE_STACK_* variables exported above and its .env and secrets from JUICE_STACK_DEPLOY, so it never reaches the shared stack's ports.
if [[ "${SKIP_VERIFY:-}" != 1 && ( -z "${ONLY:-}" || "$rum" == 1 ) ]]; then
  say ""
  say "== tests/verify.sh (this stack's ports)"
  started=$SECONDS
  bash "$repo/deploy/local/tests/verify.sh" $([[ "$rum" == 1 ]] && echo --rum) >"$logs/verify.log" 2>&1
  code=$?
  say "verify.sh exit=$code ($((SECONDS-started)) s): $(tail -1 "$logs/verify.log")"
  # Strict: a check that "skipped" (Grafana's, when its profile isn't up) checked nothing.
  if [[ $code -eq 0 && "${E2E_STRICT:-1}" == 1 ]] && grep -qi "checks skipped" "$logs/verify.log"; then
    say "verify.sh SKIPPED some checks under E2E_STRICT=1 (see $logs/verify.log)"; code=skipped
  fi
  [[ $code == 0 ]] || fails=$((fails+1))
fi

if [[ "${SKIP_DOTNET:-}" != 1 ]]; then
  say ""
  say "== gated .NET tests"
  cd "$repo"
  dotnet build -c Release -warnaserror >"$logs/dotnet-build.log" 2>&1 || { tail -20 "$logs/dotnet-build.log"; say "dotnet build FAILED"; fails=$((fails+1)); }
  exe="$repo/build/bin/Juice.Observability.Tests/Release/net10.0/Juice.Observability.Tests.exe"
  if [[ "${E2E_DOTNET_FULL:-}" == 1 ]]; then filter=(); else filter=(-method "*.HostCollector_*" -method "*.SampleService_*" -method "*.Prometheus_*" -method "*.Scraped_label_*"); fi
  # The image tests (GateTests, the release image's time zones) check the release image: the one given (API_IMAGE), else one built here
  # from the release Dockerfile. Not the stack's own: that is Dockerfile.e2e's, with the test module.
  release_image=${API_IMAGE:-$project-release}
  if [[ -z "${API_IMAGE:-}" && "${E2E_DOTNET_FULL:-}" == 1 ]]; then
    docker build -t "$release_image" "$(native "$repo")" >"$logs/release-image.log" 2>&1 || { say "release image build FAILED (see $logs/release-image.log)"; fails=$((fails+1)); }
  fi
  export JUICE_GATE_IMAGE=$release_image JUICE_RELEASE_IMAGE=$release_image
  mkdir -p "$results"
  "$exe" "${filter[@]}" -trx "$(native "$results")/dotnet-test.trx" >"$logs/dotnet-test.log" 2>&1
  code=$?
  say "dotnet tests exit=$code: $(grep -E 'Total:' "$logs/dotnet-test.log" | tail -1 | sed 's/^ *//')"
  [[ -n "${API_IMAGE:-}" ]] || docker image rm -f "$release_image" >/dev/null 2>&1
  # Strict: a skipped test checked nothing (the stack-gated tests skip themselves when their profile isn't up). Only the skips listed in
  # expected-skips.txt, each with its reason, are allowed (the benchmark).
  if [[ $code -eq 0 && "${E2E_STRICT:-1}" == 1 ]]; then
    RUM=$rum "$here/check-skips.sh" "$logs/dotnet-test.log" "$here/expected-skips.txt" | tee -a "$summary" \
      || { say "dotnet tests SKIPPED unexpected tests under E2E_STRICT=1 (see $logs/dotnet-test.log; allowlist: e2e/expected-skips.txt)"; code=skipped; }
  fi
  [[ $code == 0 ]] || fails=$((fails+1))
fi

say ""
say "failures: $fails (logs in $logs)"
exit $((fails > 0 ? 1 : 0))
