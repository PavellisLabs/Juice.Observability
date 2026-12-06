# Shared by the drills (tests/upgrade-drill.sh, tests/dr-drill.sh, tests/retention-drill.sh; docs/drills.md): logging and checks, the
# stack's ports, the drill's project and worktree, JSON answers, the viewer's token. Sourced after the drill sets root, tree and log.

failures=()
# The API the upgrade drill talks to: DRILL_API_PORT (default 5180) moves it and every other published port (upgrade-drill.sh).
drill_api=http://localhost:${DRILL_API_PORT:-5180}
say() { echo "$(date -u +%H:%M:%S) $*" | tee -a "$log"; }
# check "<what>" '<test>': the test is evaluated; a failure is recorded, and the drill exits 1 at its end.
check() { if eval "$2"; then say "ok: $1"; else say "FAILED: $1"; failures+=("$1"); fi; }
# A setting from the .env in the current directory (the stack's), or from the file given.
env_of() { sed -n "s/^$1=//p" "${2:-.env}"; }
# A count read from a store: a number, or the drill can't judge it (a failed query prints nothing, which must never read as 0).
is_count() { [[ "$1" =~ ^[0-9]+$ ]]; }
# A tab-separated file sorted on its first column, as join wants it, whatever the locale.
keyed() { LC_ALL=C sort -t $'\t' -k1,1 "$1"; }

# json '<JavaScript function of the parsed input>': what it returns, from JSON on stdin; nothing when the input isn't JSON or it throws.
json() {
  node -e 'let j=""; process.stdin.on("data", d => j += d).on("end", () => {
    try { const v = eval(process.argv[1])(JSON.parse(j)); console.log(v ?? ""); } catch { console.log(""); } })' "$1"
}

# modules_fetch <base url> <token>: the body of GET /api/v1/modules, or nothing unless it answered 200 with JSON holding an items array. A 401/403, an HTML
# page, an empty answer, a refused connection or a server that never answers (curl gives up after 15 s) are "no answer", never an empty module list: the callers must not read an expectation of none from them.
modules_fetch() {
  local out code body
  out=$(curl -s --connect-timeout 5 --max-time "${MODULES_MAX_TIME:-15}" -w $'\n%{http_code}' -H "Authorization: Bearer $2" "$1/api/v1/modules") || return 0
  code=${out##*$'\n'}; body=${out%$'\n'*}
  [[ "$code" == 200 ]] || return 0
  [[ "$(json 'm => Array.isArray(m.items) ? "ok" : ""' <<< "$body")" == ok ]] && printf '%s\n' "$body"
  return 0
}

# The host ports the stack publishes, from the compose file in the current directory (with the profiles given).
stack_ports() {
  docker compose "$@" config --format json 2>/dev/null \
    | json 'c => [...new Set(Object.values(c.services).flatMap(s => (s.ports || []).map(p => p.published)).filter(Boolean))].join(" ")'
}

# require_free_ports "<ports>" [project...]: every port free, but those held by the named compose projects' containers (the drill stops or
# removes those next). Exits 2 when something else holds one, before the drill changes anything.
require_free_ports() {
  local ports=$1 port p held; shift
  [[ -n "$ports" ]] || { say "can't read the stack's ports from docker-compose.yml"; exit 1; }
  for port in $ports; do
    held=false
    for p in "$@"; do [[ -n "$(docker ps -q --filter "label=com.docker.compose.project=$p" --filter "publish=$port")" ]] && held=true; done
    $held && continue
    if timeout 1 bash -c "exec 3<>/dev/tcp/127.0.0.1/$port" 2>/dev/null; then say "port $port is in use by something else: stop it first"; exit 2; fi
  done
}

# The drill's project and its volumes gone (an earlier run's, interrupted or kept): every profile's containers, then any volume left.
remove_project() {
  docker compose -p "$1" --profile platform --profile test --profile grafana down -v --remove-orphans >> "$log" 2>&1
  docker volume ls -q --filter "label=com.docker.compose.project=$1" | xargs -r docker volume rm >> "$log" 2>&1
}

# The worktree removed from outside it (a directory in use can't be removed on Windows); says so only once it is gone.
remove_tree() {
  cd "$root" || return
  git -C "$root" worktree remove --force "$tree" >> "$log" 2>&1
  if [[ -e "$tree" ]]; then say "the worktree $tree is left: remove it, then git worktree prune"; else say "the drill's project, volumes and worktree removed"; fi
}

# The demo viewer's token from the stack's IdP (the password given), and the id of the tenant with the key given (the deployment's).
viewer_token() {
  curl -s http://localhost:8080/realms/juice/protocol/openid-connect/token -d grant_type=password -d client_id=juice-platform-cli \
    -d username=victor --data-urlencode "password=$1" | json 'r => r.access_token'
}
tenant_id() {
  curl -s -H "Authorization: Bearer $1" "$drill_api/api/v1/tenants" | KEY=$2 json 'p => p.items.find(t => t.key === process.env.KEY)?.id'
}
# How many items an API page holds (0 when it isn't one).
page_items() { local n; n=$(json 'p => p.items.length'); echo "${n:-0}"; }
# An admin's token (the demo user alice), for a seed hook that writes: from the Keycloak on <port> (8080, or the stack's own when DRILL_API_PORT moved it).
admin_token() {
  curl -s http://localhost:${2:-8080}/realms/juice/protocol/openid-connect/token -d grant_type=password -d client_id=juice-platform-cli \
    -d username=alice --data-urlencode "password=$1" | json 'r => r.access_token'
}

# ── Hooks of the upgrade drill (core 2.0 M6) ──

# require_image <ref>: the image exists locally, or exit 2 with the reason. Called before the drill removes or starts anything.
require_image() {
  [[ -n "$1" ]] || { say "TO_IMAGE is empty"; exit 2; }
  docker image inspect "$1" >/dev/null 2>&1 || { say "TO_IMAGE $1 is not an image on this machine (docker image inspect failed): build or pull it first"; exit 2; }
}
# require_file <what> <path>: a regular file, or exit 2.
require_file() { [[ -f "$2" ]] || { say "$1 $2 does not exist"; exit 2; }; }
# A path made absolute against the directory the drill was started from (the drill changes directory).
abs_path() { case "$1" in /* | [A-Za-z]:*) echo "$1" ;; *) echo "$START_DIR/$1" ;; esac; }

# The SQL that gives, for every table of every non-system schema of the platform database (but the transient ones, whose rows come and go by design),
# one line "<schema>.<table> TAB <rows> TAB <md5>": the md5 of the md5s of every row's text, ordered by the primary key (the row's own md5 when a table
# has none), or "empty" for a table with no rows (an empty sum stays what sums_diff reads as a failed query). Row text is the whole row as PostgreSQL
# writes it, so a NULL, an empty string and a bytea each read differently; names are quoted (%I / %L), so a mixed-case table is its own. Run it with
# psql -At -F tab; psql prints its result, the drill runs that.
sums_sql() {
  local transient=${1:-'^(outbox|idempotency_records|worker_heartbeats|worker_leases|__ef_migrations_history)'}
  cat <<SQL
SELECT string_agg(format('SELECT %L AS t, count(*)::text AS n, coalesce(md5(string_agg(md5(r::text), %L ORDER BY %s)), %L) AS m FROM %I.%I r',
         n.nspname || '.' || c.relname, ',', coalesce(
           (SELECT string_agg(format('r.%I', a.attname), ', ' ORDER BY k.ord)
              FROM pg_index i CROSS JOIN LATERAL unnest(i.indkey) WITH ORDINALITY AS k(attnum, ord)
              JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum
             WHERE i.indrelid = c.oid AND i.indisprimary), 'md5(r::text)'),
         'empty', n.nspname, c.relname), ' UNION ALL ' ORDER BY n.nspname, c.relname)
  FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
 WHERE c.relkind IN ('r', 'p') AND n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'pg\_toast%' AND c.relname !~ '$transient'
SQL
}

# table_sums <out.tsv>: sums_sql run in the drill's database (psql_ of the drill). Fails when nothing came back: a missing sum is never "equal".
table_sums() {
  local q
  q=$(psql_ -c "$(sums_sql)") && [[ -n "$q" ]] || return 1
  psql_ -F $'\t' -c "$q" > "$1" && [[ -s "$1" ]]
}

# run_seed_hook <script> <admin token> <tenant id>: the SEED_HOOK, with the stack's address and credentials in its environment (see upgrade-drill.sh).
# Its exit code is the result; the drill stops before the upgrade when it is not 0.
run_seed_hook() {
  DRILL_API_URL=$drill_api DRILL_TOKEN="$2" DRILL_TENANT_ID="$3" DRILL_PSQL="${out:-.}/psql.sh" DRILL_FROM="${from:-}" \
    DRILL_DIR="${tree:-.}/deploy/local" DRILL_OUT="${out:-.}" bash "$1" >> "$log" 2>&1
}

# old_reads: the data from before the upgrade read through the upgraded API, as the viewer ($token) of the tenant ($tenant, its id), one line each:
# "<read> TAB <rows before> TAB <verdict>". The rows before are the read's count in $out/before.tsv; the verdict is PASS (n) when the read found
# items, FAIL (n) when it found none, n/a when there was nothing to find. A failed or refused answer counts none. Uses the drill's $old_trace (a
# trace id stored before the upgrade), $load_from and $load_to (the load before it) and $seen_to (when its workers had caught up).
old_reads() {
  local read name path expr key before n
  for read in \
    "Services list|resources?type=service&limit=10|p => p.items.length|pg.services" \
    "A trace by id|telemetry/traces/$old_trace|t => t.spans.length|otel_traces" \
    "Trace search over the load|telemetry/traces?from=$load_from&to=$load_to&limit=10|p => p.items.length|otel_traces" \
    "Logs query over the load|telemetry/logs?from=$load_from&to=$load_to&limit=10|p => p.items.length|otel_logs" \
    "Metrics query over the load|telemetry/metrics?from=$load_from&to=$load_to|p => p.items.length|otel_metrics_sum" \
    "Health now|health?limit=10|p => p.items.length|pg.health_snapshots" \
    "Health history (timeline)|timeline?from=$load_from&to=$seen_to|t => t.entries.filter(e => e.type === 'health').length|pg.health_transitions" \
    "Rules|rules?limit=10|p => p.items.length|pg.rules" \
    "Alerts|alerts?limit=10|p => p.items.length|pg.alerts" \
    "Silences, cancelled and ended too|silences?all=true&limit=10|p => p.items.length|pg.silences" \
    "Incidents|incidents?limit=10|p => p.items.length|pg.incidents"; do
    IFS='|' read -r name path expr key <<< "$read"
    before=$(awk -F'\t' -v k="$key" '$1 == k { print $2 + 0 }' "$out/before.tsv")
    n=$(curl -s -H "Authorization: Bearer $token" "$drill_api/api/v1/tenants/$tenant/$path" | json "$expr")
    n=${n:-0}
    if (( ${before:-0} == 0 )); then n=n/a; elif (( n > 0 )); then n="PASS ($n)"; else n="FAIL ($n)"; fi
    printf '%s\t%s\t%s\n' "$name" "${before:-0}" "$n"
  done
}

# sums_diff <before.tsv> <after.tsv> <allow file>: compares the two files made from sums_sql and prints one line per table that differs:
#   FAIL<TAB>DROPPED<TAB>t     a table of before is not in after: a failure, unless it held no rows and is allowed (below); one that held rows always fails
#   FAIL<TAB>CHANGED<TAB>t     rows or checksum differ and the table is not allowed
#   FAIL<TAB>UNREADABLE<TAB>t  a sum that is empty on either side (a failed query is not "equal")
#   OK<TAB>ALLOWED<TAB>t<TAB>reason   differs, or is gone with no rows, allowed by a line "<schema>.<table>  <reason>" (reason required) of the allow file
#   OK<TAB>NEW<TAB>t           only in after
# Returns 1 when any line is a FAIL. Names are compared exactly (case included); CRLF and trailing spaces in any file are ignored.
sums_diff() {
  awk -F'\t' '
    function clean(s) { sub(/\r$/, "", s); sub(/[ \t]+$/, "", s); return s }
    FILENAME == ARGV[3] {
      line = clean($0); if (line == "" || line ~ /^#/) next
      if (match(line, /[ \t]+/) == 0) { print "FAIL\tNOREASON\t" line; bad = 1; next }
      name = substr(line, 1, RSTART - 1); why = substr(line, RSTART + RLENGTH)
      allow[name] = why; next
    }
    { $0 = clean($0); if ($0 == "") next }
    FILENAME == ARGV[1] { rows[$1] = $2; sum[$1] = $3; order[++n] = $1; next }
    FILENAME == ARGV[2] { arows[$1] = $2; asum[$1] = $3; seen[$1] = 1; aorder[++m] = $1 }
    END {
      for (i = 1; i <= n; i++) {
        t = order[i]
        if (!(t in seen)) {
          if (rows[t] == "0" && t in allow) print "OK\tALLOWED\t" t "\t" allow[t]; else { print "FAIL\tDROPPED\t" t; bad = 1 }
          continue
        }
        if (sum[t] == "" || asum[t] == "") { print "FAIL\tUNREADABLE\t" t; bad = 1; continue }
        if (rows[t] != arows[t] || sum[t] != asum[t]) {
          if (t in allow) print "OK\tALLOWED\t" t "\t" allow[t]; else { print "FAIL\tCHANGED\t" t; bad = 1 }
        }
      }
      for (i = 1; i <= m; i++) if (!(aorder[i] in rows)) print "OK\tNEW\t" aorder[i]
      exit bad
    }' "$1" "$2" "$3"
}
