#!/usr/bin/env bash
# The upgrade drill (docs/phase-10-plan.md milestone 4, docs/phase-11-plan.md R17): a stack installed at a released version, given telemetry
# at the reference load, then upgraded in place to this commit as an operator would: the new code checked out over the old (its .env,
# secrets and volumes kept), scripts/init.sh, compose up, scripts/apply-clickhouse-access.sh. Then: nothing lost, every migration applied,
# the new pieces working on the old data (the resource columns on parts written before them, the row policies, platform_monitor, the
# platform pipeline, the heartbeats), and telemetry still flowing.
#   tests/upgrade-drill.sh [--keep]            FROM=api-1.2.0 (a release tag, any ref or a commit), MINUTES=10 (of 1× load before the upgrade)
# Hooks (core 2.0 M6; all optional, unset is the drill above):
#   TO_IMAGE=<image>        upgrade to this image (the core image, or a distribution image built from it) instead of `up --build` at HEAD. It must
#                           exist locally: checked, with the other hooks' files, before anything is removed or started. The rest of the stack
#                           (compose file, scripts) is still this checkout's.
#   TO_OVERLAY=<file>       a compose file laid over the upgraded stack (listener ports, TLS secrets, module settings); must exist.
#   SEED_HOOK=<script>      run once at FROM after the load, before the "before" counts: a bash script, with DRILL_API_URL, DRILL_TOKEN (an admin's),
#                           DRILL_TENANT_ID, DRILL_PSQL (a script that runs psql in the stack's database, arguments passed on), DRILL_FROM, DRILL_DIR
#                           and DRILL_OUT in its environment. It must exit 0, or the drill stops before the upgrade.
#   EXPECT_MODULES="a b"    after the upgrade /api/v1/modules lists exactly these external modules (set and empty: core only).
#   EXPECT_UNCLAIMED="x y"  after the upgrade its unclaimed list is exactly these (the core-only path).
#   EXPECT_WORKERS=N        the workers passing after the upgrade: 10 (the core's, from 2.2: SourceTokenWorker, G2), or more with modules that run their own.
# From 2.0 (gate 5 of docs/acceptance-2.1.md): FROM=api-2.0.0. The table sums then allow only tests/upgrade-changed-tables-2.0.txt, and every
# migration 2.1 adds must be applied (Phase3aAssessments, and RuleBaselines with Phase 2a, which also adds the baselines worker: EXPECT_WORKERS=9).
# The tenant: 2.0 refuses a tenant name, so FROM is installed with the tenant's Id: the one the shared Keycloak's tokens name (the upgraded stack
# signs in there). DRILL_MOVE_TENANT=1 installs FROM with the name upgrade-drill instead and moves it to that Id as docs/deployment.md "Moving to
# a tenant Id" says, as the new code starts.
# Either way, after the upgrade every read of the data from before it (old_reads in drill-lib.sh) goes in a table in result.md; with the move, also
# what each read finds through Platform:PreviousTenantKey alone, before rekey-tenant.sh (a measurement, not a check).
# Always: an md5 of every platform table (ordered by its primary key; sums_sql in drill-lib.sh) before and after the upgrade, taken with the API stopped. Any
# difference fails unless the table is in tests/upgrade-changed-tables.txt ("<schema>.<table>  <reason>"); a table that disappears fails unless it
# had no rows and is listed there.
# Runs as its own compose project (juice-upgrade), from a git worktree under build/upgrade-drill, on the stack's usual ports (or all moved
# by DRILL_API_PORT - 5180): the working stack (and anything else on those ports) must be stopped first. The drill's own stack and volumes are removed at the end unless --keep.
# Writes build/upgrade-drill-<time>/: drill.log, before.tsv and after.tsv (rows and records), result.md, and on a failure containers.log and
# containers-state.txt (platform-api's log, every container's exit code, OOM, restarts and health). Exit 0 when every check passed.
set -uo pipefail
START_DIR=$(pwd)
cd "$(dirname "$0")/.."
here=$(pwd)
root=$(cd ../.. && pwd)
keep=false; [[ "${1:-}" == "--keep" ]] && keep=true
from=${FROM:-api-1.2.0}
to=$(git -C "$root" rev-parse HEAD)
minutes=${MINUTES:-10}
# Discovery reads metrics every 5 min (Discovery:MetricsInterval): a shorter load can end before the old release's first metrics pass, and the
# new one's then creates what the old one would have, such as the host-only telemetry's environment (#417).
(( minutes >= 5 )) || { echo "MINUTES=$minutes: at least 5, discovery's metrics interval (#417)" >&2; exit 2; }
stamp=$(date -u +%Y%m%dT%H%M)
out="$root/build/upgrade-drill-$stamp"; mkdir -p "$out"
tree="$root/build/upgrade-drill"
# Every compose call (this script's and the stack's own scripts') on the drill's project, never the working stack's.
export COMPOSE_PROJECT_NAME=juice-upgrade
log="$out/drill.log"
source tests/drill-lib.sh

# The hooks' inputs, checked first: a missing image or file is refused here, before the stack of an earlier run is removed or anything starts.
to_image=${TO_IMAGE:-}; to_overlay=${TO_OVERLAY:-}; seed_hook=${SEED_HOOK:-}
if [[ -n "${TO_IMAGE+x}" ]]; then require_image "$to_image"; fi
if [[ -n "$to_overlay" ]]; then to_overlay=$(abs_path "$to_overlay"); require_file TO_OVERLAY "$to_overlay"; fi
if [[ -n "$seed_hook" ]]; then seed_hook=$(abs_path "$seed_hook"); require_file SEED_HOOK "$seed_hook"; fi
# The upgraded stack signs in on the shared Keycloak (dev-infra: 2.0's compose has no Keycloak of its own), whose tokens name dev-infra's tenant: a
# different tenant would have the drill's reads refused, so the drill installs that one. Read from a token, with dev-infra's demo password (the drill's .env gets a random one).
infra=$root; until [[ -f "$infra/dev-infra/.env" || "$infra" == / ]]; do infra=$(dirname "$infra"); done
demo_password=$(env_of KEYCLOAK_DEMO_PASSWORD "$infra/dev-infra/.env" 2>/dev/null)
tenant_key=$(node -e 'console.log(JSON.parse(Buffer.from(process.argv[1].split(".")[1], "base64url")).platform_tenant ?? "")' "$(viewer_token "$demo_password")" 2>/dev/null)
[[ -n "$tenant_key" ]] || { say "no token naming a tenant from the shared Keycloak (localhost:8080, with dev-infra/.env's demo password): start dev-infra first"; exit 2; }
move=false; [[ "${DRILL_MOVE_TENANT:-}" == 1 ]] && move=true
from_tenant=$tenant_key; $move && from_tenant=upgrade-drill

cleanup() {
  local code=$?
  # A failed drill keeps the API's log and every container's state (#338), as run-all.sh's teardown does (the same format): the stack is removed
  # below, and these with it. A restarted container's log holds only its latest run; its state says how the one before ended.
  if (( code != 0 )) && [[ -d "$tree/deploy/local" ]]; then
    (cd "$tree/deploy/local" && docker compose --profile platform logs --no-color --timestamps platform-api > "$out/containers.log" 2>&1)
    docker inspect --format '{{.Name}} exit={{.State.ExitCode}} oom={{.State.OOMKilled}} restarts={{.RestartCount}} started={{.State.StartedAt}} finished={{.State.FinishedAt}} health={{json .State.Health}}' \
      $(docker ps -aq --filter "label=com.docker.compose.project=juice-upgrade") > "$out/containers-state.txt" 2>&1
  fi
  if ! $keep && [[ -d "$tree/deploy/local" ]]; then
    (cd "$tree/deploy/local" && docker compose --profile platform down -v --remove-orphans >> "$log" 2>&1)
    remove_tree
  fi
}
# Every port the stack publishes (read from the compose file, the release this checkout is) must be free, whoever holds it (a local API
# on 5180, say): checked first, before anything is removed. An earlier drill's stack holding them doesn't count: it goes next, with its
# volumes (interrupted, or --keep), for a fresh install at $from with this run's secrets.
off=$(( ${DRILL_API_PORT:-5180} - 5180 ))
require_free_ports "$(for p in $(stack_ports --profile platform); do echo $((p + off)); done)" juice-upgrade
remove_project juice-upgrade

trap cleanup EXIT

say "upgrade drill: $from → $to (${minutes} min of 1× load first)"
git -C "$root" worktree remove --force "$tree" >/dev/null 2>&1
git -C "$root" worktree add --detach "$tree" "$from" >> "$log" 2>&1 || { say "no worktree at $from"; exit 1; }
# Everything below runs in the drill's own checkout, never the working one: stop if it isn't there.
cd "$tree/deploy/local" 2>/dev/null && [[ "$(pwd -P)" != "$(cd "$here" && pwd -P)" ]] || { say "$from has no deploy/local in $tree"; exit 1; }
JUICE_PLATFORM_TENANT_ID=$from_tenant bash scripts/init.sh >> "$log" 2>&1 || { say "init.sh at $from failed"; exit 1; }
# The exported COMPOSE_PROJECT_NAME already wins over .env; the drill's .env says so too, for anyone running compose in its directory.
sed -i 's/^COMPOSE_PROJECT_NAME=.*/COMPOSE_PROJECT_NAME=juice-upgrade/' .env
dc() { docker compose --profile platform "$@"; }
# DRILL_API_PORT moves every published port by the same offset, with a compose override as the e2e stack does (e2e/compose.e2e.yml).
# Written for each checkout's compose file: the release at $from and this commit publish different ports.
shift_ports() {
  (( off )) || return 0
  dc config --format json | OFF=$off json 'c => "services:\n" + Object.entries(c.services).filter(([, s]) => s.ports?.length).map(([n, s]) =>
    `  ${n}:\n    ports: !override\n` + s.ports.map(p => `      - "${p.host_ip ? p.host_ip + ":" : ""}${+p.published + +process.env.OFF}:${p.target}"`).join("\n")).join("\n")' > docker-compose.override.yml
}
shift_ports
ch() { dc exec -T clickhouse clickhouse client --user admin --password "$(env_of CLICKHOUSE_ADMIN_PASSWORD)" -q "$1" </dev/null; }
psql_() { dc exec -T postgres psql -U juice -d juice_observability -At "$@" </dev/null; }
pg() { psql_ -c "$1"; }

say "starting $from"
# 1.2.0's API can crash as it starts (exit 139: Npgsql's GSS encryption probe, fixed in 1.3.0, docs/scale-tests.md, Phase 11 fixes §1),
# and its compose file has no restart policy for it: started again, up to three times, each crash logged with the API's last lines.
# Only that crash is retried; any other failure (a build, a port, a service never healthy) stops the drill at once.
for attempt in 1 2 3; do
  dc up -d --build --wait >> "$log" 2>&1 && break
  code=$(docker inspect -f '{{.State.ExitCode}}' "$(dc ps -aq platform-api)" 2>/dev/null)
  dc logs --tail 40 platform-api >> "$log" 2>&1
  [[ "$code" == 139 && $attempt -lt 3 ]] || { say "$from didn't start (the API's exit code: ${code:-none}): see $log"; exit 1; }
  say "$from's API crashed as it started (exit 139, attempt $attempt): starting it again"
done
say "sending ${minutes} min of 1× load"
load_from=$(date -u +%Y-%m-%dT%H:%M:%SZ)
JUICE_LOCAL_DIR="$tree/deploy/local/" node "$here/scale/generate.mjs" --multiplier 1 --duration $((minutes * 60)) --endpoint "https://localhost:$((4318 + off))" --out "$out/before-load" >> "$log" 2>&1 \
  || { say "the load before the upgrade failed: see $log"; exit 1; }
load_to=$(date -u +%Y-%m-%dT%H:%M:%SZ)
sleep 90   # discovery, health and rules catch up on the load's last minute
seen_to=$(date -u +%Y-%m-%dT%H:%M:%SZ)

# What there is: every telemetry table's rows, and every platform table's (as tests/restore-drill.sh counts them). Tables whose rows
# come and go by design are left out: the outbox's (delivered messages are removed), expiring idempotency keys, and the leases' and
# heartbeats' (live state).
transient='^(outbox|idempotency_records|worker_heartbeats|worker_leases|__ef_migrations_history)'
snapshot() {
  ch "SELECT table, sum(rows) FROM system.parts WHERE active AND database = 'otel' AND table LIKE 'otel_%' AND table NOT LIKE '%_mv' GROUP BY table ORDER BY table FORMAT TSV"
  # One psql call: the counting query built from pg_tables, then run. If it fails, each table on its own, and a count that fails there
  # leaves its line empty, which the comparison counts as lost: a table never drops out of it unseen.
  local names query
  names=$(pg "SELECT tablename FROM pg_tables WHERE schemaname = 'public' AND tablename !~ '$transient' ORDER BY 1")
  query=$(pg "SELECT string_agg(format('SELECT %L, count(*) FROM %I', 'pg.' || tablename, tablename), ' UNION ALL ' ORDER BY tablename)
    FROM pg_tables WHERE schemaname = 'public' AND tablename !~ '$transient'")
  [[ -n "$names" ]] || echo -e "pg.tables\t"   # not even the list: an empty count, so the comparison fails
  if ! psql_ -F $'\t' -c "$query"; then
    for t in $names; do echo -e "pg.$t\t$(pg "SELECT count(*) FROM \"$t\"" 2>/dev/null)"; done
  fi
  echo -e "pg.migrations\t$(pg 'SELECT count(*) FROM __ef_migrations_history')"
}
if [[ -n "$seed_hook" ]]; then
  # The seed (what the 1.x APIs at FROM are given before the upgrade: SLOs, agents...) goes in before anything is counted, so the counts and sums include it.
  printf '#!/usr/bin/env bash\ncd "%s" && COMPOSE_PROJECT_NAME=juice-upgrade docker compose --profile platform exec -T postgres psql -U juice -d juice_observability "$@"\n' "$tree/deploy/local" > "$out/psql.sh"
  seed_token=$(admin_token "$(env_of KEYCLOAK_DEMO_PASSWORD)" $((8080 + off)))
  seed_tenant=$(tenant_id "$seed_token" "$from_tenant")
  say "seed hook: $seed_hook"
  run_seed_hook "$seed_hook" "$seed_token" "$seed_tenant" || { say "the seed hook failed (exit $?): the drill stops before the upgrade"; exit 1; }
fi
snapshot > "$out/before.tsv"
# The sums of every platform table, with the API stopped so that nothing writes while they are taken (the upgrade starts it again).
dc stop platform-api >> "$log" 2>&1 || { say "could not stop platform-api to take the table sums"; exit 1; }
table_sums "$out/sums-before.tsv" || { say "the table sums before the upgrade could not be taken"; exit 1; }
say "table sums before: $(wc -l < "$out/sums-before.tsv") tables"
spans_before=$(awk -F'\t' '$1 == "otel_traces" { print $2 + 0 }' "$out/before.tsv")
(( spans_before > 0 )) || { say "no spans stored before the upgrade: the drill would test nothing"; exit 1; }
old_trace=$(ch "SELECT TraceId FROM otel.otel_traces WHERE ResourceAttributes['juice.platform_tenant_id'] = '$from_tenant' LIMIT 1")
say "before: $(tr '\t\n' '= ' < "$out/before.tsv")"

say "upgrading in place to $to"
git -C "$tree" checkout --detach "$to" >> "$log" 2>&1 || { say "checkout of $to failed"; exit 1; }
bash scripts/init.sh >> "$log" 2>&1 || { say "init.sh at $to failed"; exit 1; }
sed -i 's/^COMPOSE_PROJECT_NAME=.*/COMPOSE_PROJECT_NAME=juice-upgrade/' .env
if $move; then
  # The move, as docs/deployment.md "Moving to a tenant Id" says, once the new code is checked out. 1, the backups: skipped, the drill's stack is
  # thrown away and its table sums are the record. 2, .env (FROM's has no JUICE_PLATFORM_PREVIOUS_TENANT_ID line):
  sed -i -E '/^JUICE_PLATFORM_(PREVIOUS_)?TENANT_ID=/d' .env
  printf 'JUICE_PLATFORM_TENANT_ID=%s\nJUICE_PLATFORM_PREVIOUS_TENANT_ID=%s\n' "$tenant_key" "$from_tenant" >> .env
  # 3, Keycloak: the upgraded stack's realm is the shared one, which already names $tenant_key (checked at the start) and isn't changed: the
  # working stack signs in there too. 4, the restart, is the compose up below, and 5, rekey-tenant.sh, follows it. 6 and 7 (agents, older
  # backups) don't apply.
fi
shift_ports
if [[ -n "${TO_IMAGE+x}" || -n "$to_overlay" ]]; then
  # The stack is this checkout's compose file with the image given in place of its build, and the overlay on top. Exported, so the stack's own scripts see it too.
  files=(docker-compose.yml); (( off )) && files+=(docker-compose.override.yml)
  if [[ -n "${TO_IMAGE+x}" ]]; then
    printf 'services:\n  platform-api:\n    image: %s\n    build: !reset null\n  platform-migrate:\n    image: %s\n    build: !reset null\n' "$to_image" "$to_image" \
      > docker-compose.to-image.yml
    files+=(docker-compose.to-image.yml)
  fi
  [[ -n "$to_overlay" ]] && files+=("$to_overlay")
  COMPOSE_FILE=$(for f in "${files[@]}"; do case "$f" in /* | [A-Za-z]:*) echo "$f" ;; *) echo "$(pwd -W 2>/dev/null || pwd)/$f" ;; esac; done | paste -sd,)
  export COMPOSE_FILE COMPOSE_PATH_SEPARATOR=,
  say "upgraded stack from: $COMPOSE_FILE"
fi
started=$(date +%s)
dc up -d --build --wait --remove-orphans >> "$log" 2>&1 || { say "$to didn't start: see $log"; exit 1; }
up_in=$(( $(date +%s) - started ))
check "scripts/apply-clickhouse-access.sh ran (step 5 of the runbook)" 'bash scripts/apply-clickhouse-access.sh >> "$log" 2>&1'
say "compose up to the stack up again: $up_in s"
if $move; then
  token=$(viewer_token "$demo_password")
  tenant=$(tenant_id "$token" "$tenant_key")
  old_reads > "$out/reads-previous.tsv"   # the old telemetry still stamped $from_tenant: what Platform:PreviousTenantKey alone shows
  check "scripts/rekey-tenant.sh $from_tenant $tenant_key ran (step 5 of the move)" 'bash scripts/rekey-tenant.sh "$from_tenant" "$tenant_key" >> "$log" 2>&1'
  rekeyed=$(pg "SELECT count(*) FROM audit_records WHERE operation = 'tenant.rekey' AND metadata->>'from' = '$from_tenant' AND metadata->>'to' = '$tenant_key'")
  check "the API renamed the tenant at start, recorded as tenant.rekey ($rekeyed records)" '[[ "$rekeyed" == 1 ]]'
fi
# The sums again, API stopped (the migrations are done: it migrates as it starts), then the API back.
dc stop platform-api >> "$log" 2>&1 || { say "could not stop platform-api to take the table sums"; exit 1; }
table_sums "$out/sums-after.tsv" || { say "the table sums after the upgrade could not be taken"; exit 1; }
dc up -d --no-deps --wait platform-api >> "$log" 2>&1 || { say "platform-api didn't start again after the sums: see $log"; exit 1; }
# The changes a release may make depend on where it starts: 1.x (the default list) or 2.0 (its own, stricter one).
case $from in api-2.*) changes_file="$here/tests/upgrade-changed-tables-2.0.txt" ;; *) changes_file="$here/tests/upgrade-changed-tables.txt" ;; esac
# The move's own changes ("move:" lines) count only with the move.
if $move; then sed 's/^move://' "$changes_file" > "$out/changed-tables.txt"; changes_file=$out/changed-tables.txt; fi
sums_diff "$out/sums-before.tsv" "$out/sums-after.tsv" "$changes_file" > "$out/sums-diff.tsv"
sums_fails=$(grep -c '^FAIL' "$out/sums-diff.tsv")
check "every platform table the same row for row after the upgrade, or allowed with a reason ($(wc -l < "$out/sums-after.tsv") tables, $sums_fails failing: $(grep '^FAIL' "$out/sums-diff.tsv" | cut -f2,3 | tr '\t\n' ': ' | head -c 600))" '[[ "$sums_fails" == 0 ]]'

say "sending 2 min of 1× load through the upgraded stack"
check "the load after the upgrade sent" 'JUICE_LOCAL_DIR="$tree/deploy/local/" node "$here/scale/generate.mjs" --multiplier 1 --duration 120 --endpoint "https://localhost:$((4318 + off))" --out "$out/after-load" >> "$log" 2>&1'
sleep 60
snapshot > "$out/after.tsv"
say "after: $(tr '\t\n' '= ' < "$out/after.tsv")"

# ─── the checks ───
# Every count before against after: one missing after (a table dropped, a count that failed) is lost too, but a dropped table that had no rows
# (the table sums above hold it to the allow file).
lost=$(LC_ALL=C join -t $'\t' -a1 -e MISSING -o 0,1.2,2.2 <(keyed "$out/before.tsv") <(keyed "$out/after.tsv") \
  | awk -F'\t' '$2 == "0" && $3 == "MISSING" { next } $2 !~ /^[0-9]+$/ || $3 !~ /^[0-9]+$/ || $3 + 0 < $2 + 0 { print $1 }' | tr '\n' ' ')
check "nothing lost: every table and record count at least what it was (${lost:-all kept})" '[[ -z "$lost" ]]'
grew=$(LC_ALL=C join -t $'\t' <(keyed "$out/before.tsv") <(keyed "$out/after.tsv") | awk -F'\t' '$1 == "otel_traces" && $3 > $2 { print "yes" }')
check "telemetry still flows: more spans after the upgrade's load" '[[ "$grew" == yes ]]'
applied=$(pg 'SELECT count(*) FROM __ef_migrations_history')
shipped=$(ls "$tree/src/Juice.Observability.Data/Migrations" | grep -cE '^[0-9]{14}_[A-Za-z0-9]+\.cs$')
check "every migration the release has applied ($applied of $shipped)" '[[ "$applied" == "$shipped" ]]'
columns=$(ch "SELECT count() FROM system.columns WHERE database = 'otel' AND name LIKE 'Juice%' AND default_kind = 'MATERIALIZED'")
check "the resource columns on all seven tables ($columns of 84)" '[[ "$columns" == 84 ]]'
# The platform reads the old data, the telemetry through the new columns (its tenant filter is JuiceTenant now, on parts written before the
# column existed) and the platform's rows of the tenant.
token=$(viewer_token "$demo_password")
tenant=$(tenant_id "$token" "$tenant_key")
old_reads > "$out/reads-after.tsv"
unread=$(awk -F'\t' '$3 ~ /^FAIL/ { print $1 }' "$out/reads-after.tsv" | paste -sd, -)
check "the data from before the upgrade read through the upgraded API (each read in result.md; failing: ${unread:-none})" '[[ -z "$unread" ]]'
policy=$(ch "SELECT select_filter FROM system.row_policies WHERE short_name = 'grafana_tenant' LIMIT 1")
check "Grafana's row policy on the tenant column ($policy)" '[[ "$policy" == *JuiceTenant* ]]'
monitor=$(dc exec -T clickhouse clickhouse client --user platform_monitor --password "$(env_of CLICKHOUSE_MONITOR_PASSWORD)" -q "SELECT count() FROM system.disks" </dev/null)
check "platform_monitor exists and reads the system tables" '[[ "$monitor" -ge 1 ]]'
platform=""
for _ in $(seq 1 12); do
  platform=$(ch "SELECT count() FROM otel.otel_metrics_gauge WHERE JuiceTenant = 'juice-platform' AND TimeUnix > now() - INTERVAL 2 MINUTE")
  [[ "$platform" -gt 0 ]] && break; sleep 10
done
check "the platform's own metrics arrive under the reserved tenant ($platform points in 2 min)" '[[ "$platform" -gt 0 ]]'
# The drill's stack enables every worker the platform has (WorkerPulse.KnownWorkers, 8), and each must be passing: every live row that
# should pass (the lease holder's, or every replica's for a worker without a lease) has a pass that ended within its threshold (three
# intervals, at least 60 s) and succeeded. One replica's good row doesn't hide another's failing one.
live="enabled AND seen_at > now() - interval '1 minute' AND (held OR NOT leased)"
workers=$(pg "SELECT count(DISTINCT worker) FROM worker_heartbeats WHERE $live")
failing=$(pg "SELECT count(*) FROM worker_heartbeats WHERE $live AND NOT (coalesce(last_outcome IN ('success', 'partial'), false)
  AND coalesce(last_ended_at > now() - greatest(interval_seconds * 3, 60) * interval '1 second', false))")
expect_workers=${EXPECT_WORKERS:-10}
check "every worker running and passing since the upgrade ($workers of $expect_workers, $failing rows failing)" '[[ "$workers" == "$expect_workers" && "$failing" == 0 ]]'
status=""
for _ in $(seq 1 24); do
  status=$(curl -s -o /dev/null -w '%{http_code}' "$drill_api/health/platform"); [[ "$status" == 200 ]] && break; sleep 5
done
check "/health/platform ok (HTTP $status)" '[[ "$status" == 200 ]]'
# What the upgraded stack runs (core 2.0 M6): the external modules, and the moved features whose data has no module (unclaimed, null until the start check has answered).
if [[ -n "${EXPECT_MODULES+x}" || -n "${EXPECT_UNCLAIMED+x}" ]]; then
  modules_json=""; unclaimed=null
  for _ in $(seq 1 24); do
    modules_json=$(modules_fetch "$drill_api" "$token")
    unclaimed=null; [[ -n "$modules_json" ]] && unclaimed=$(echo "$modules_json" | json 'm => m.unclaimed == null ? "null" : [...m.unclaimed].sort().join(" ")')
    [[ -n "$modules_json" && "$unclaimed" != null ]] && break; sleep 5
  done
  # An answer that isn't 200 with an items list (a 401, a login page) must fail the drill, not read as "no modules"/"nothing unclaimed".
  check "/api/v1/modules answered with an items list" '[[ -n "$modules_json" ]]'
  if [[ -n "${EXPECT_MODULES+x}" ]]; then
    have=$(echo "$modules_json" | json 'm => m.items.filter(i => i.kind === "module").map(i => i.name).sort().join(" ")')
    want=$(tr ' ' '\n' <<< "$EXPECT_MODULES" | sed '/^$/d' | LC_ALL=C sort | paste -sd' ')
    check "/api/v1/modules lists exactly the expected modules (${have:-none}; expected ${want:-none})" '[[ -n "$modules_json" && "$have" == "$want" ]]'
  fi
  if [[ -n "${EXPECT_UNCLAIMED+x}" ]]; then
    want=$(tr ' ' '\n' <<< "$EXPECT_UNCLAIMED" | sed '/^$/d' | LC_ALL=C sort | paste -sd' ')
    check "unclaimed is exactly the expected moved features (${unclaimed/null/not answered}; expected ${want:-none})" '[[ -n "$modules_json" && "$unclaimed" == "$want" ]]'
  fi
fi
# The API reports as service.name juice-observability-platform (PlatformTelemetry.ServiceName), the Collector's self-scrape as otel-collector.
leaked=$(pg "SELECT count(*) FROM services WHERE name LIKE 'juice-observability%' OR name LIKE 'otel%' OR namespace LIKE 'juice%'")
check "the platform's own telemetry isn't in the tenant's inventory ($leaked services)" '[[ "$leaked" == 0 ]]'

{
  echo "# Upgrade drill $from → ${to:0:7}, $stamp UTC"
  echo
  echo "${minutes} min of 1× load at $from, then upgraded in place (init.sh, compose up, apply-clickhouse-access.sh), then 2 min more."
  echo "Compose up to the stack up again: $up_in s."
  echo "Tenant $tenant_key$($move && echo ", moved from $from_tenant as the new code started (docs/deployment.md, \"Moving to a tenant Id\")")."
  echo
  echo "| Count | Before | After |"; echo "|---|--:|--:|"
  LC_ALL=C join -t $'\t' -a1 -a2 -e - -o 0,1.2,2.2 <(keyed "$out/before.tsv") <(keyed "$out/after.tsv") | awk -F'\t' '{ printf "| %s | %s | %s |\n", $1, $2, $3 }'
  echo
  echo "| Read of the data from before the upgrade | Rows before | After the upgrade |$($move && echo ' Through PreviousTenantKey alone, before rekey-tenant.sh |')"
  echo "|---|--:|---|$($move && echo '---|')"
  if $move; then paste "$out/reads-after.tsv" <(cut -f3 "$out/reads-previous.tsv"); else cat "$out/reads-after.tsv"; fi \
    | awk 'BEGIN { FS = "\t"; OFS = " | " } { $1 = $1; print "| " $0 " |" }'
  echo
  grep -E ' (ok|FAILED): ' "$log" | sed 's/^[0-9:]* /- /'
} > "$out/result.md"
say "result: $out/result.md"
if (( ${#failures[@]} )); then say "${#failures[@]} check(s) failed"; exit 1; fi
say "every check passed"
