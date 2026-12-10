#!/usr/bin/env bash
# Integration checks for the local stack (roadmap Phase 1 Track A gate, requirements §4 step 7).
#   tests/verify.sh            ingestion security, tenant stamping, redaction, Grafana (when running)
#   tests/verify.sh --outage   also stops ClickHouse, sends while it is down, and checks the queued data lands after restart
#   tests/verify.sh --rum      also the Browser RUM storage and Collector (W-83; the stack is up with --profile rum)
# Needs: a running stack (docker compose --profile test up -d --wait), curl, openssl.
# What it sends goes through the test Collector, the main one's configuration with the integration tests' tenant Id, so its services
# stay out of the tenant the running API works on. The main Collector gets only requests it refuses.
set -uo pipefail
cd "${JUICE_STACK_DEPLOY:-$(dirname "$0")/..}" || exit 1
export MSYS_NO_PATHCONV=1
source .env

# A stack brought up before init.sh made the integration token file leaves Docker's empty directory in its place, and the Collector (so app ingest too) won't start.
if [[ -d secrets/integration-otlp-tokens ]]; then
  echo "secrets/integration-otlp-tokens is a directory (the stack came up before init): docker compose down; scripts/integration-token.sh init; docker compose up -d"
  exit 1
fi

docker compose --profile test ps --status running --services 2>/dev/null | grep -qx otel-collector-test \
  || { echo "the test Collector is not running: docker compose --profile test up -d --wait"; exit 1; }

# Where the stack is: the shared stack's addresses by default. deploy/local/e2e/run-all.sh sets all of these (and JUICE_STACK_DEPLOY, the
# folder holding the stack's .env and secrets/) for its isolated stack, so a run there never touches the shared one's ports.
HOST=${JUICE_STACK_HOST:-localhost}
TEST_COLLECTOR_PORT=${JUICE_STACK_TEST_COLLECTOR_PORT:-14318}
TEST_COLLECTOR_METRICS_PORT=${JUICE_STACK_TEST_COLLECTOR_METRICS_PORT:-18888}
COLLECTOR_PORT=${JUICE_STACK_COLLECTOR_PORT:-4318}
PLATFORM_OTLP_PORT=${JUICE_STACK_PLATFORM_OTLP_PORT:-4319}
INTEGRATIONS_PORT=${JUICE_STACK_INTEGRATIONS_PORT:-4320}
API_PORT=${JUICE_STACK_API_PORT:-5180}
GRAFANA_PORT=${JUICE_STACK_GRAFANA_PORT:-3000}
OTLP=https://$HOST:$TEST_COLLECTOR_PORT
TENANT=0193f0aa-0000-7000-8000-0000000000f1   # the integration tests' tenant Id (the test Collector stamps it)
METRICS=http://$HOST:$TEST_COLLECTOR_METRICS_PORT/metrics
# Grafana's sign-in sets its cookie on the address it is called by and returns to PUBLIC_HOST, so both must be the same.
PUBLIC=${PUBLIC_HOST:-localhost}
GRAFANA=http://$PUBLIC:$GRAFANA_PORT
KEYCLOAK=${JUICE_STACK_KEYCLOAK:-http://$PUBLIC:8080}
CA=secrets/tls/ca.crt
TOKEN=$(head -n1 secrets/otlp-tokens | cut -d' ' -f1)
RUN=$(openssl rand -hex 8)
failures=0

pass() { echo "  ok    $1"; }
fail() { echo "  FAIL  $1"; failures=$((failures + 1)); }
check() { if [[ "$2" == "$3" ]]; then pass "$1"; else fail "$1 (expected '$3', got '$2')"; fi; }

# stdin is /dev/null: for an INSERT, clickhouse client reads more data from a non-terminal stdin and would wait forever.
ch() { docker compose exec -T clickhouse clickhouse client --user admin --password "$CLICKHOUSE_ADMIN_PASSWORD" -q "$1" </dev/null; }

# post <signal> <json> [curl args...] → HTTP status
post() {
  local signal=$1 body=$2; shift 2
  curl -s -m 30 -o /dev/null -w '%{http_code}' --ssl-no-revoke --cacert "$CA" -H 'Content-Type: application/json' "$@" \
    -d "$body" "$OTLP/v1/$signal"
}

forged='{"key":"juice.platform_tenant_id","value":{"stringValue":"forged"}},{"key":"platform.tenant.id","value":{"stringValue":"forged"}}'
resource='{"attributes":[{"key":"service.name","value":{"stringValue":"verify-'$RUN'"}},'$forged']}'
scope='{"name":"verify","attributes":['$forged']}'
now=$(date +%s)000000000
trace_id=$(openssl rand -hex 16)
# A token under an ordinary name (#265): an unsigned, harmless JWT shape.
jwt='eyJhbGciOiJub25lIn0.eyJzdWIiOiJ2ZXJpZnkifQ.c2ln'

traces='{"resourceSpans":[{"resource":'$resource',"scopeSpans":[{"scope":'$scope',"spans":[{
  "traceId":"'$trace_id'","spanId":"'$(openssl rand -hex 8)'","name":"verify","kind":1,
  "startTimeUnixNano":"'$now'","endTimeUnixNano":"'$now'",
  "attributes":['$forged',{"key":"db.password","value":{"stringValue":"hunter2"}},{"key":"verify.run","value":{"stringValue":"'$RUN'"}},{"key":"header","value":{"stringValue":"Bearer '$jwt'"}}],
  "events":[{"name":"e","timeUnixNano":"'$now'","attributes":['$forged']}]}]}]}]}'
metrics='{"resourceMetrics":[{"resource":'$resource',"scopeMetrics":[{"scope":'$scope',"metrics":[{
  "name":"verify.count","sum":{"aggregationTemporality":2,"isMonotonic":true,"dataPoints":[{
  "asInt":"1","startTimeUnixNano":"'$now'","timeUnixNano":"'$now'","attributes":['$forged']}]}}]}]}]}'
logs='{"resourceLogs":[{"resource":'$resource',"scopeLogs":[{"scope":{"name":"Juice.Verify","attributes":['$forged']},"logRecords":[{
  "timeUnixNano":"'$now'","severityNumber":9,"severityText":"Information","body":{"stringValue":"verify '$RUN'"},
  "attributes":['$forged',{"key":"Payload","value":{"stringValue":"{\"card\":\"4111\"}"}},{"key":"api_key","value":{"stringValue":"k"}},{"key":"auth","value":{"stringValue":"Bearer '$jwt'"}}]}]}]}]}'

echo "Ingestion security"
check "plain HTTP is refused" "$(curl -s -m 30 -d '{}' http://$HOST:$TEST_COLLECTOR_PORT/v1/traces | grep -c 'HTTP request to an HTTPS server')" "1"
check "no token → 401" "$(post traces "$traces")" "401"
check "wrong token → 401" "$(post traces "$traces" -H 'Authorization: Bearer not-a-token')" "401"
check "untrusted certificate is refused" \
  "$(curl -s -m 30 -o /dev/null -w '%{http_code}' -H "Authorization: Bearer $TOKEN" -d '{}' $OTLP/v1/traces)" "000"

echo "Authenticated ingestion (run $RUN)"
sent_ms=$(date +%s%3N)
for s in traces metrics logs; do
  body=${!s}
  check "$s accepted" "$(post $s "$body" -H "Authorization: Bearer $TOKEN")" "200"
done

# Exporter batches flush after 1s; poll until the last signal sent is queryable. The elapsed time is this run's ingestion
# freshness (send → queryable in ClickHouse), an upper bound at the polling resolution (~0.2 s plus the query time).
freshness_ms=
for _ in $(seq 1 100); do
  if [[ "$(ch "SELECT count() FROM otel.otel_logs WHERE ServiceName = 'verify-$RUN'")" == "1" ]]; then
    freshness_ms=$(( $(date +%s%3N) - sent_ms )); break
  fi
  sleep 0.2
done
echo "  info  ingestion freshness ${freshness_ms:-timeout} ms (send → queryable)"

svc="ServiceName = 'verify-$RUN'"
echo "Tenant stamping (stored records carry only the trusted tenant)"
for t in otel_traces otel_metrics_sum otel_logs; do
  scope_check=true; [[ $t == otel_traces ]] && scope_check=false   # the traces table stores no scope attributes
  check "$t: one record" "$(ch "SELECT count() FROM otel.$t WHERE $svc")" "1"
  check "$t: resource tenant = $TENANT" \
    "$(ch "SELECT ResourceAttributes['juice.platform_tenant_id'] FROM otel.$t WHERE $svc")" "$TENANT"
  check "$t: no platform.tenant.id on resource" \
    "$(ch "SELECT mapContains(ResourceAttributes, 'platform.tenant.id') FROM otel.$t WHERE $svc")" "0"
  $scope_check && check "$t: no tenant on scope" \
    "$(ch "SELECT length(mapFilter((k, v) -> k LIKE '%tenant%', ScopeAttributes)) FROM otel.$t WHERE $svc")" "0"
done
check "span: no tenant on record" \
  "$(ch "SELECT length(mapFilter((k, v) -> k LIKE '%tenant%', SpanAttributes)) FROM otel.otel_traces WHERE $svc")" "0"
check "span event: no tenant" \
  "$(ch "SELECT length(mapFilter((k, v) -> k LIKE '%tenant%', \`Events.Attributes\`[1])) FROM otel.otel_traces WHERE $svc")" "0"
check "datapoint: no tenant" \
  "$(ch "SELECT length(mapFilter((k, v) -> k LIKE '%tenant%', Attributes)) FROM otel.otel_metrics_sum WHERE $svc")" "0"
check "log: no tenant on record" \
  "$(ch "SELECT length(mapFilter((k, v) -> k LIKE '%tenant%', LogAttributes)) FROM otel.otel_logs WHERE $svc")" "0"

echo "Redaction"
check "span: credential attribute removed" \
  "$(ch "SELECT mapContains(SpanAttributes, 'db.password') FROM otel.otel_traces WHERE $svc")" "0"
check "span: other attributes kept" \
  "$(ch "SELECT SpanAttributes['verify.run'] FROM otel.otel_traces WHERE $svc")" "$RUN"
check "log: Juice payload removed" \
  "$(ch "SELECT mapContains(LogAttributes, 'Payload') FROM otel.otel_logs WHERE $svc")" "0"
check "log: credential attribute removed" \
  "$(ch "SELECT mapContains(LogAttributes, 'api_key') FROM otel.otel_logs WHERE $svc")" "0"

check "span: a token under an ordinary name masked (#265)" \
  "$(ch "SELECT SpanAttributes['header'] FROM otel.otel_traces WHERE $svc")" "Bearer ***"
check "log: a token under an ordinary name masked (#265)" \
  "$(ch "SELECT LogAttributes['auth'] FROM otel.otel_logs WHERE $svc")" "Bearer ***"

echo "Storage and access"
check "traces TTL set" "$(ch "SELECT count() FROM system.tables WHERE database='otel' AND name='otel_traces' AND create_table_query LIKE '%TTL%'")" "1"
check "grafana_reader cannot write" \
  "$(docker compose exec -T clickhouse clickhouse client --user grafana_reader --password "$CLICKHOUSE_GRAFANA_PASSWORD" \
      -q "INSERT INTO otel.otel_logs (Body) VALUES ('x')" </dev/null >/dev/null 2>&1 && echo written || echo denied)" "denied"
check "grafana_reader cannot read system users" \
  "$(docker compose exec -T clickhouse clickhouse client --user grafana_reader --password "$CLICKHOUSE_GRAFANA_PASSWORD" \
      -q "SELECT count() FROM system.users" </dev/null >/dev/null 2>&1 && echo readable || echo denied)" "denied"

# Grafana's queries don't filter by tenant, so ClickHouse does (row policy grafana_tenant, clickhouse/init-users.sh). This
# run's records went in as $TENANT, beside the deployment's tenant: stored, but out of Grafana's sight.
echo "Grafana reads only the deployment's tenant ($JUICE_PLATFORM_TENANT_ID)"
gr() { docker compose exec -T clickhouse clickhouse client --user grafana_reader --password "$CLICKHOUSE_GRAFANA_PASSWORD" -q "$1" </dev/null 2>&1; }
# The last hour only: a whole-table scan as grafana_reader can outrun its 60 s cap on a stack with millions of rows, and the
# hour holds this run's records and whatever else was sent lately.
for t in otel_traces:Timestamp otel_metrics_sum:TimeUnix otel_logs:Timestamp; do
  table=${t%%:*} at=${t#*:}
  check "$table: this run's $TENANT record hidden from grafana_reader" "$(gr "SELECT count() FROM otel.$table WHERE $svc")" "0"
  check "$table: grafana_reader sees no other tenant in the last hour" \
    "$(gr "SELECT countIf(ResourceAttributes['juice.platform_tenant_id'] != '$JUICE_PLATFORM_TENANT_ID') FROM otel.$table WHERE $at > now() - INTERVAL 1 HOUR")" "0"
done
# The answer below is the uncovered tables, so the expected value is empty: stderr is captured, or a failed query would pass.
# This first check makes sure the query works at all (it sees stamped tables) before an empty answer counts; which tables
# there are is init-users.sh's stamped list, checked by the two lines after it.
check "otel tables carrying the tenant stamp are found" \
  "$(ch "SELECT count() > 0 FROM system.columns WHERE database = 'otel' AND name = 'ResourceAttributes'" 2>&1)" "1"
for policy in grafana_tenant all_tenants; do
  check "every otel table with the tenant stamp has policy $policy" \
    "$(ch "SELECT arrayStringConcat(arraySort(groupArray(table)), ' ') FROM system.columns WHERE database = 'otel' AND name = 'ResourceAttributes'
           AND table NOT IN (SELECT table FROM system.row_policies WHERE database = 'otel' AND short_name = '$policy')" 2>&1)" ""
done
# What each policy says and whom it applies to: a wrong filter (a typo in the tenant, USING 0) or the wrong user would hide
# everything from Grafana, which the checks above can't tell from hiding the right rows. The answer is the policies that differ.
check "grafana_tenant filters on $JUICE_PLATFORM_TENANT_ID for grafana_reader only, all_tenants lets every row through for the others" \
  "$(ch "SELECT arrayStringConcat(arraySort(groupArray(concat(short_name, ' on ', table))), ' ') FROM system.row_policies WHERE database = 'otel'
         AND NOT (short_name = 'grafana_tenant' AND select_filter = 'JuiceTenant = ''$JUICE_PLATFORM_TENANT_ID'''
                  AND apply_to_list = ['grafana_reader'] AND NOT apply_to_all
              OR short_name = 'all_tenants' AND select_filter = '1' AND arraySort(apply_to_list) = ['admin', 'otel_writer', 'platform_reader'] AND NOT apply_to_all)" 2>&1)" ""
# The resource columns that the platform's queries and grafana_tenant read (clickhouse/resource-columns.sh): on every table with the
# stamp, each column present, LowCardinality(String), materialised from its key. The answer is what's missing or different.
resource_columns=$(sed -n '/^columns="/,/"$/p' clickhouse/resource-columns.sh | tr -d '"' | sed 's/^columns=//' \
  | awk '{printf "%s(%s, %s)", (NR > 1 ? ", " : ""), "\x27" $2 "\x27", "\x27ResourceAttributes[\x27\x27" $1 "\x27\x27]\x27"}')
check "every otel table with the tenant stamp has the 12 resource columns, materialised from their keys" \
  "$(ch "SELECT arrayStringConcat(arraySort(groupArray(concat(t, '.', c.1))), ' ') FROM
           (SELECT DISTINCT table AS t FROM system.columns WHERE database = 'otel' AND name = 'ResourceAttributes') AS tables
           CROSS JOIN (SELECT arrayJoin([$resource_columns]) AS c) AS expected
         WHERE length([$resource_columns]) != 12
           OR (t, c.1, 'MATERIALIZED', c.2, 'LowCardinality(String)') NOT IN
               (SELECT table, name, default_kind, default_expression, type FROM system.columns WHERE database = 'otel')" 2>&1)" ""
# And that Grafana still sees this tenant's rows: the same count as admin, over a window that ended 5 minutes ago (so no insert
# lands between the two reads). The platform's own telemetry is always arriving on this stack, so 0 from admin fails too:
# a quiet stack would prove nothing.
until=$(( $(date +%s) - 300 ))
window="Timestamp > toDateTime($until) - INTERVAL 1 HOUR AND Timestamp < toDateTime($until)"
own="ResourceAttributes['juice.platform_tenant_id'] = '$JUICE_PLATFORM_TENANT_ID'"
check "spans of $JUICE_PLATFORM_TENANT_ID arrived in the last hour (so the next check can tell)" \
  "$(ch "SELECT count() > 0 FROM otel.otel_traces WHERE $own AND $window" 2>&1)" "1"
check "grafana_reader sees every span of $JUICE_PLATFORM_TENANT_ID in the last hour" \
  "$(gr "SELECT count() FROM otel.otel_traces WHERE $window")" "$(ch "SELECT count() FROM otel.otel_traces WHERE $own AND $window" 2>&1)"
check "platform_reader still reads every tenant (it filters per query)" \
  "$(docker compose exec -T clickhouse clickhouse client --user platform_reader --password "$CLICKHOUSE_PLATFORM_PASSWORD" \
      -q "SELECT count() FROM otel.otel_logs WHERE $svc" </dev/null 2>&1)" "1"

echo "The platform's own telemetry (Phase 11, docs/platform-metrics.md)"
mon() { docker compose exec -T clickhouse clickhouse client --user platform_monitor --password "$CLICKHOUSE_MONITOR_PASSWORD" -q "$1" </dev/null 2>&1; }
check "clickhouse/init-users.sh refuses the reserved tenant juice-platform (before connecting)" \
  "$(docker compose exec -T -e JUICE_PLATFORM_TENANT_ID=juice-platform -e CLICKHOUSE_HOST=nowhere.invalid clickhouse bash /docker-entrypoint-initdb.d/init-users.sh </dev/null 2>&1 | grep -c 'is reserved')" "1"
check "platform_monitor cannot read telemetry" "$(mon "SELECT count() FROM otel.otel_logs" | grep -c ACCESS_DENIED)" "1"
check "platform_monitor cannot write" "$(mon "CREATE TABLE otel.verify_$RUN (x UInt8) ENGINE = Memory" | grep -cE 'ACCESS_DENIED|READONLY')" "1"
check "platform_monitor sizes the otel tables" "$(mon "SELECT count() > 0 FROM system.parts WHERE active AND database = 'otel'")" "1"
PLATFORM_TOKEN=$(head -1 secrets/platform-otlp-token)
platform_post() {
  curl -s -m 30 -o /dev/null -w '%{http_code}' --ssl-no-revoke --cacert "$CA" -H 'Content-Type: application/json' "$@" \
    -d '{"resourceMetrics":[]}' https://$HOST:$PLATFORM_OTLP_PORT/v1/metrics
}
check "platform receiver: no token → 401" "$(platform_post)" "401"
check "platform receiver: an application token → 401" "$(platform_post -H "Authorization: Bearer $TOKEN")" "401"
check "platform receiver: the platform token → 200" "$(platform_post -H "Authorization: Bearer $PLATFORM_TOKEN")" "200"
integration_post() { # the integration receiver (4320): its own token file; the identity comes from the token (docs/integrations-ingest.md)
  curl -s -m 30 -o /dev/null -w '%{http_code}' --ssl-no-revoke --cacert "$CA" -H 'Content-Type: application/json' "$@" \
    -d '{"resourceSpans":[]}' https://$HOST:$INTEGRATIONS_PORT/v1/traces
}
PLACEHOLDER=$(head -1 secrets/integration-otlp-tokens | cut -d' ' -f1)
check "integration token file: the placeholder is this deployment's own, not the old fixed string" "$(grep -c '^no-integration-token-has-been-issued' secrets/integration-otlp-tokens)" "0"
check "integration receiver: no token → 401" "$(integration_post)" "401"
check "integration receiver: an application token → 401" "$(integration_post -H "Authorization: Bearer $TOKEN")" "401"
check "integration receiver: the platform token → 401" "$(integration_post -H "Authorization: Bearer $PLATFORM_TOKEN")" "401"
check "application receiver: the integration file's placeholder → 401" "$(post traces "$traces" -H "Authorization: Bearer $PLACEHOLDER")" "401"
recent="TimeUnix > now() - INTERVAL 5 MINUTE"
platform="ResourceAttributes['juice.platform_tenant_id'] = 'juice-platform'"
check "the Collector's own metrics arrive under juice-platform" \
  "$(ch "SELECT count() > 0 FROM otel.otel_metrics_sum WHERE $platform AND ServiceName = 'otelcol-contrib' AND $recent")" "1"
if docker compose ps --status running --services 2>/dev/null | grep -qx platform-api; then
  check "the platform's metrics arrive under juice-platform" \
    "$(ch "SELECT count() > 0 FROM otel.otel_metrics_gauge WHERE $platform AND ServiceName = 'juice-observability-platform' AND MetricName = 'juice.observability.process.uptime' AND $recent")" "1"
  # Every instrument that reports without anything happening (gauges, and each pass) is in ClickHouse within two export intervals (30 s);
  # the event-driven ones (transitions, escalations, attempts...) are driven through the exporter by PlatformMetricsTests.
  always="juice.observability.process.uptime juice.observability.worker.passes juice.observability.worker.pass.duration
    juice.observability.worker.pass.age juice.observability.worker.since_last_pass juice.observability.worker.lease
    juice.observability.rules.busy juice.observability.rules.waiting juice.observability.rules.slots
    juice.observability.discovery.watermark_lag juice.observability.outbox.backlog juice.observability.outbox.oldest_age
    juice.observability.postgres.up
    juice.observability.postgres.sample.duration juice.observability.postgres.size juice.observability.clickhouse.up
    juice.observability.clickhouse.cpu juice.observability.clickhouse.memory juice.observability.clickhouse.running_queries
    juice.observability.clickhouse.server.queries juice.observability.clickhouse.disk.free juice.observability.clickhouse.disk.total
    juice.observability.clickhouse.table.size juice.observability.clickhouse.table.rows juice.observability.clickhouse.query.duration
    juice.observability.discovery.runs juice.observability.health.evaluations
    juice.observability.clickhouse.server.query.p95 juice.observability.clickhouse.query.read_rows juice.observability.clickhouse.query.read_bytes
    juice.observability.discovery.duration juice.observability.discovery.created juice.observability.health.duration
    juice.observability.health.evidence_age juice.observability.rules.duration
    juice.observability.rules.lag juice.observability.rules.evaluations
    http.server.request.duration dotnet.process.cpu.time db.client.connection.count"
  # Up to a minute for what's missing: right after an API restart (run-all's oidc-portability restore), clickhouse.cpu has no rate until
  # the sampler's second reading, 15 s later (#235).
  for (( i = 0; i < 12; i++ )); do
    seen=$(ch "SELECT arrayStringConcat(groupUniqArray(MetricName), ' ') FROM merge('otel', '^otel_metrics_') WHERE $platform AND ServiceName = 'juice-observability-platform' AND TimeUnix > now() - INTERVAL 60 SECOND")
    missing=""
    for name in $always; do [[ " $seen " == *" $name "* ]] || missing+="$name "; done
    [[ -z "$missing" ]] && break
    sleep 5
  done
  check "every always-reporting platform instrument arrived in the last minute" "$missing" ""
  check "none of the platform's metrics under $JUICE_PLATFORM_TENANT_ID" \
    "$(ch "SELECT count() FROM merge('otel', '^otel_metrics_') WHERE ServiceName IN ('juice-observability-platform', 'otelcol-contrib') AND ResourceAttributes['juice.platform_tenant_id'] != 'juice-platform' AND $recent")" "0"
  # The incident-notice counter alone may carry "type" (PlatformTelemetry's View adds it for juice.incident.notices only), so that one
  # key is dropped for that one metric before the allowlist; on any other metric "type" still fails the check.
  check "only allowlisted attribute keys on the platform's metrics" \
    "$(ch "SELECT arrayStringConcat(arraySort(groupUniqArrayArray(arrayFilter(k -> NOT (k = 'type' AND MetricName = 'juice.incident.notices'), mapKeys(Attributes)))), ',') FROM merge('otel', '^otel_metrics_') WHERE $platform AND ServiceName = 'juice-observability-platform' AND $recent" \
      | tr ',' '\n' | grep -vxE 'worker|caller|outcome|kind|state|user|disk|table|subject_type|template|queued|reason|http\.request\.method|http\.response\.status_code|http\.route|error\.type|gc\.heap\.generation|cpu\.mode|db\.client\.connection\.state|' | tr '\n' ' ')" ""
  check "discovery doesn't list the platform or the Collector as the tenant's services" \
    "$(docker compose exec -T postgres psql -U juice -d juice_observability -tAc "SELECT count(*) FROM services WHERE name IN ('juice-observability-platform', 'otelcol-contrib')" </dev/null)" "0"
fi
if docker compose ps --status running --services 2>/dev/null | grep -qx platform-api; then
  check "/health/platform answers the status alone, ok" "$(curl -s -m 30 http://$HOST:$API_PORT/health/platform)" '{"status":"ok"}'
  check "/api/v1/platform/status needs a sign-in" "$(curl -s -m 30 -o /dev/null -w '%{http_code}' http://$HOST:$API_PORT/api/v1/platform/status)" "401"
  check "every worker is enabled on a live replica" \
    "$(docker compose exec -T postgres psql -U juice -d juice_observability -tAc "SELECT string_agg(w, ' ' ORDER BY w) FROM unnest(ARRAY['discovery','health','notifications-holds','notifications-release','rules','sampler']) w WHERE NOT EXISTS (SELECT 1 FROM worker_heartbeats h WHERE h.worker = w AND h.enabled AND h.seen_at > now() - interval '30 seconds')" </dev/null)" ""
fi
check "grafana_reader sees none of the platform's telemetry" "$(gr "SELECT count() FROM otel.otel_metrics_gauge WHERE $platform AND $recent")" "0"

echo "Main Collector (nothing is stored: the requests have no token)"
for address in "$HOST" "$PUBLIC"; do
  check "$address:$COLLECTOR_PORT: certificate trusted, no token → 401" \
    "$(curl -s -m 30 -o /dev/null -w '%{http_code}' --ssl-no-revoke --cacert "$CA" -H 'Content-Type: application/json' -d '{}' "https://$address:$COLLECTOR_PORT/v1/traces")" "401"
done

# Grafana is optional (compose profile "grafana"): its checks run only when it is up.
if docker compose ps --status running --services 2>/dev/null | grep -qx grafana; then
  grafana_health=$(curl -s -m 30 -u "admin:$GRAFANA_ADMIN_PASSWORD" $GRAFANA/api/datasources/uid/juice-clickhouse/health)
  check "Grafana ClickHouse data source healthy" "$(echo "$grafana_health" | grep -o '"status":"[A-Z]*"')" '"status":"OK"'
  check "Grafana anonymous access disabled" "$(curl -s -m 30 -o /dev/null -w '%{http_code}' $GRAFANA/api/search)" "401"

  echo "Grafana sign-in (OIDC, Keycloak realm juice)"
  # oidc_login <user> <password> → prints "<grafana login> <org role>", or "refused"
  oidc_login() {
    local jar form action back
    jar=$(mktemp)
    # Grafana → Keycloak authorization endpoint (with state and PKCE challenge)
    form=$(curl -s -m 30 -L -c "$jar" -b "$jar" $GRAFANA/login/generic_oauth)
    action=$(echo "$form" | grep -o 'action="[^"]*login-actions/authenticate[^"]*"' | head -1 | sed 's/^action="//; s/"$//; s/&amp;/\&/g')
    [[ -z "$action" ]] && { echo "no-login-form"; rm -f "$jar"; return; }
    # Submit credentials; Keycloak redirects back to Grafana with the code; Grafana exchanges it and sets its session.
    back=$(curl -s -m 30 -o /dev/null -w '%{redirect_url}' -c "$jar" -b "$jar" --data-urlencode "username=$1" \
      --data-urlencode "password=$2" --data-urlencode "credentialId=" "$action")
    # A failed login re-renders the Keycloak form instead of redirecting.
    [[ -z "$back" ]] && { echo "refused"; rm -f "$jar"; return; }
    curl -s -m 30 -o /dev/null -c "$jar" -b "$jar" "$back"
    local user orgs
    user=$(curl -s -m 30 -b "$jar" $GRAFANA/api/user)
    if ! echo "$user" | grep -q '"login"'; then echo "refused"; rm -f "$jar"; return; fi
    orgs=$(curl -s -m 30 -b "$jar" $GRAFANA/api/user/orgs)
    echo "$(echo "$user" | grep -o '"login":"[^"]*"' | cut -d'"' -f4) $(echo "$orgs" | grep -o '"role":"[^"]*"' | head -1 | cut -d'"' -f4)"
    rm -f "$jar"
  }
  check "password sign-in refused (OIDC only)" \
    "$(curl -s -m 30 -H 'Content-Type: application/json' -d "{\"user\":\"admin\",\"password\":\"$GRAFANA_ADMIN_PASSWORD\"}" \
        $GRAFANA/login | grep -o 'auth.client.notConfigured')" "auth.client.notConfigured"
  check "alice (client role admin) → Admin" "$(oidc_login alice "$KEYCLOAK_DEMO_PASSWORD")" "alice Admin"
  check "erin (editor) → Editor" "$(oidc_login erin "$KEYCLOAK_DEMO_PASSWORD")" "erin Editor"
  check "victor (viewer) → Viewer" "$(oidc_login victor "$KEYCLOAK_DEMO_PASSWORD")" "victor Viewer"
  check "nora (no Grafana role) refused" "$(oidc_login nora "$KEYCLOAK_DEMO_PASSWORD")" "refused"
  check "wrong password refused" "$(oidc_login alice not-the-password)" "refused"
  check "OIDC admin is not Grafana server admin" \
    "$(curl -s -m 30 -u "admin:$GRAFANA_ADMIN_PASSWORD" "$GRAFANA/api/users/lookup?loginOrEmail=alice" | grep -o '"isGrafanaAdmin":[a-z]*')" '"isGrafanaAdmin":false'
else
  echo "Grafana not running (optional, profile grafana): Grafana checks skipped"
fi

# A Grafana token must never be a platform API token: the realm limits each client's tokens to its own roles, so the
# audience-resolve mapper does not add juice-platform (fullScopeAllowed=false and clientScopeMappings).
grafana_token_claims() {
  local jar verifier challenge form action back code
  jar=$(mktemp)
  verifier=$(openssl rand -hex 32)
  challenge=$(printf %s "$verifier" | openssl dgst -sha256 -binary | openssl base64 -A | tr '+/' '-_' | tr -d '=')
  form=$(curl -s -m 30 -c "$jar" -b "$jar" "$KEYCLOAK/realms/juice/protocol/openid-connect/auth?client_id=grafana&response_type=code&scope=openid%20email%20profile&redirect_uri=http%3A%2F%2F$PUBLIC%3A$GRAFANA_PORT%2Flogin%2Fgeneric_oauth&state=verify&code_challenge=$challenge&code_challenge_method=S256")
  action=$(echo "$form" | grep -o 'action="[^"]*login-actions/authenticate[^"]*"' | head -1 | sed 's/^action="//; s/"$//; s/&amp;/\&/g')
  back=$(curl -s -m 30 -o /dev/null -w '%{redirect_url}' -c "$jar" -b "$jar" --data-urlencode "username=$1" \
    --data-urlencode "password=$KEYCLOAK_DEMO_PASSWORD" --data-urlencode "credentialId=" "$action")
  code=$(echo "$back" | grep -o 'code=[^&]*' | cut -d= -f2)
  rm -f "$jar"
  curl -s -m 30 -d grant_type=authorization_code -d client_id=grafana -d "client_secret=$GRAFANA_OIDC_CLIENT_SECRET" \
    -d "code=$code" -d "redirect_uri=$GRAFANA/login/generic_oauth" -d "code_verifier=$verifier" \
    "$KEYCLOAK/realms/juice/protocol/openid-connect/token" \
    | node -e "let s='';process.stdin.on('data',d=>s+=d).on('end',()=>{const p=JSON.parse(Buffer.from(JSON.parse(s).access_token.split('.')[1],'base64url'));console.log(JSON.stringify({aud:p.aud??null,clients:Object.keys(p.resource_access??{})}))})"
}
check "Grafana token has no platform audience or roles (alice holds both)" "$(grafana_token_claims alice)" '{"aud":null,"clients":["grafana"]}'

if [[ "${1:-}" == "--outage" ]]; then
  echo "Backend outage (bounded queue and retry)"
  docker compose stop clickhouse >/dev/null 2>&1
  out_run=$(openssl rand -hex 8)
  out_logs=${logs//verify-$RUN/verify-$out_run}
  check "accepted while ClickHouse is down" "$(post logs "$out_logs" -H "Authorization: Bearer $TOKEN")" "200"
  sleep 3
  queued=$(curl -s -m 30 "$METRICS" | grep -E '^otelcol_exporter_queue_size\{.*clickhouse/logs' | awk '{print $2}')
  check "record waits in the exporter queue" "$([[ "${queued:-0}" != "0" ]] && echo queued || echo empty)" "queued"
  docker compose start clickhouse >/dev/null 2>&1
  docker compose up -d --wait clickhouse >/dev/null 2>&1
  landed=0
  for _ in $(seq 1 60); do
    landed=$(ch "SELECT count() FROM otel.otel_logs WHERE ServiceName = 'verify-$out_run'" 2>/dev/null || echo 0)
    [[ "$landed" == "1" ]] && break
    sleep 1
  done
  check "queued record lands after ClickHouse returns" "$landed" "1"
fi

if [[ "${1:-}" == "--rum" ]]; then
  echo "Browser RUM (W-83: its own Collector, token file, database and user)"
  rc() { docker compose --profile rum "$@"; }
  as() { docker compose exec -T clickhouse clickhouse client --user "$1" --password "$2" -q "$3" </dev/null 2>&1; }
  RUM_OTLP=https://$HOST:${JUICE_STACK_RUM_COLLECTOR_PORT:-4321}
  RUM_TOKEN=$(rc exec -T rum-tokens-init head -n1 /rum-collector-tokens/rum-gateway-tokens </dev/null)
  rum_post() {
    curl -s -m 30 -o /dev/null -w '%{http_code}' --ssl-no-revoke --cacert "$CA" -H 'Content-Type: application/json' "${@:2}" -d "$1" "$RUM_OTLP/v1/logs"
  }
  empty='{"resourceLogs":[]}'
  check "rum receiver: no token → 401" "$(rum_post "$empty")" "401"
  check "rum_receiver_refuses_backend_source_token" "$(rum_post "$empty" -H "Authorization: Bearer $TOKEN")" "401"
  check "rum receiver: the Gateway token file's line → 200" "$(rum_post "$empty" -H "Authorization: Bearer $RUM_TOKEN")" "200"
  check "backend_receiver_refuses_gateway_token" "$(post logs "$logs" -H "Authorization: Bearer $RUM_TOKEN")" "401"

  # What the Gateway stamps is kept, a caller's tenant is not, and a resource without a 32-hex source is dropped.
  # Bodies in words under 24 characters: redact_rum masks any longer run of [A-Za-z0-9_-] as a token.
  sid=$(openssl rand -hex 16)
  rum_log() { echo '{"resource":{"attributes":[{"key":"juice.source.id","value":{"stringValue":"'$1'"}},{"key":"juice.platform_tenant_id","value":{"stringValue":"forged"}}]},"scopeLogs":[{"logRecords":[{"timeUnixNano":"'$now'","body":{"stringValue":"verify '$RUN' '$2'"}}]}]}'; }
  check "rum receiver: logs accepted" "$(rum_post '{"resourceLogs":['"$(rum_log "$sid" source),$(rum_log not-hex nosource)"']}' -H "Authorization: Bearer $RUM_TOKEN")" "200"
  for _ in $(seq 1 60); do
    [[ "$(ch "SELECT count() FROM rum.rum_logs WHERE Body = 'verify $RUN source'")" == 1 ]] && break
    sleep 1
  done
  check "rum log stored with the Gateway's source and this deployment's tenant" \
    "$(ch "SELECT JuiceSourceId, JuiceTenant FROM rum.rum_logs WHERE Body = 'verify $RUN source' FORMAT TSV")" "$sid	$JUICE_PLATFORM_TENANT_ID"
  check "rum log without a 32-hex juice.source.id dropped" "$(ch "SELECT count() FROM rum.rum_logs WHERE Body = 'verify $RUN nosource'")" "0"

  echo "RUM storage access"
  check "rum_writer_cannot_insert_or_select_otel" \
    "$(as rum_writer "$CLICKHOUSE_RUM_PASSWORD" "SELECT count() FROM otel.otel_logs" | grep -c ACCESS_DENIED) $(as rum_writer "$CLICKHOUSE_RUM_PASSWORD" "INSERT INTO otel.otel_logs (Body) VALUES ('x')" | grep -c ACCESS_DENIED)" "1 1"
  check "rum_writer has no grant outside rum" "$(ch "SELECT count() FROM system.grants WHERE user_name = 'rum_writer' AND (database IS NULL OR database != 'rum')")" "0"
  check "grafana_reader_cannot_select_rum" "$(gr "SELECT count() FROM rum.rum_logs" | grep -c ACCESS_DENIED)" "1"
  check "one row policy on rum: all_tenants for admin, platform_reader, rum_writer" \
    "$(ch "SELECT short_name, select_filter, arraySort(apply_to_list), apply_to_all FROM system.row_policies WHERE database = 'rum' FORMAT TSV")" \
    "all_tenants	1	['admin','platform_reader','rum_writer']	0"
  ch "INSERT INTO rum.rum_logs (Timestamp, ResourceAttributes, Body, SeverityNumber) VALUES
      (now(), map('juice.platform_tenant_id', 'tenant-a'), 'verify-$RUN-tenants', 1), (now(), map('juice.platform_tenant_id', 'tenant-b'), 'verify-$RUN-tenants', 2),
      (now(), map(), 'verify-$RUN-ttl', 1), (now(), map('juice.rum.retention_days', '0'), 'verify-$RUN-ttl', 2),
      (now(), map('juice.rum.retention_days', '999'), 'verify-$RUN-ttl', 3), (now(), map('juice.rum.retention_days', 'abc'), 'verify-$RUN-ttl', 4)"
  check "platform_reader_reads_rum_all_tenants" \
    "$(as platform_reader "$CLICKHOUSE_PLATFORM_PASSWORD" "SELECT count() FROM rum.rum_logs WHERE Body = 'verify-$RUN-tenants'")" "2"
  check "raw_ttl_follows_retention_attribute (absent 7, 0 1, 999 90, abc 7)" \
    "$(ch "SELECT arrayStringConcat(arrayMap(x -> toString(x.2), arraySort(groupArray((SeverityNumber, JuiceRumRetentionDays)))), ' ') FROM rum.rum_logs WHERE Body = 'verify-$RUN-ttl'")" "7 1 90 7"
  check "rum_traces and rum_logs expire by their retention column" \
    "$(ch "SELECT count() FROM system.tables WHERE database = 'rum' AND name IN ('rum_traces', 'rum_logs') AND create_table_query LIKE '%TTL toDateTime(Timestamp) + toIntervalDay(JuiceRumRetentionDays)%'")" "2"
  check "rollup_has_no_forbidden_columns (exactly the §3.5 columns)" \
    "$(ch "SELECT arrayStringConcat(groupArray(name), ' ') FROM (SELECT name FROM system.columns WHERE database = 'rum' AND table = 'rum_rollup_1m' ORDER BY position)")" \
    "Minute JuiceTenant JuiceSourceId ServiceNamespace ServiceName Environment RouteTemplate RouteOverflow Metric Target BrowserFamily DeviceType ConnectionType Count Errors Good NeedsImprovement Poor Value"

  rum_tables() { rc exec -T clickhouse-rum bash /rum-tables.sh </dev/null >/dev/null 2>&1; }
  rum_tables & first=$!
  rum_tables & second=$!
  wait $first; a=$?; wait $second; b=$?
  rum_tables; c=$?
  check "rum_tables_script_is_idempotent_twice_and_concurrently" "$a $b $c" "0 0 0"

  echo "RUM Gateway (W-79, W-84; AC-51, AC-52, AC-53)"
  GATEWAY=https://$HOST:${JUICE_STACK_RUM_GATEWAY_PORT:-4330}
  ORIGIN=https://verify-$RUN.example.com
  js() { node -e "let s='';process.stdin.on('data',d=>s+=d).on('end',()=>{const r=JSON.parse(s);console.log($1)})"; }
  # gw_post <key> <signal> <json> [curl args...] → HTTP status
  gw_post() {
    curl -s -m 30 -o /dev/null -w '%{http_code}' --ssl-no-revoke --cacert "$CA" -H 'Content-Type: text/plain;charset=UTF-8' -H "Origin: $ORIGIN" \
      -A 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36' "${@:4}" -d "$3" "$GATEWAY/v1/rum/$1/$2"
  }
  for container in rum-collector rum-gateway; do
    check "$container mounts no backend token volume (no otlp-tokens)" \
      "$(docker inspect "$(rc ps -q $container)" --format '{{range .Mounts}}{{.Name}}{{.Source}} {{end}}' | grep -c 'source-tokens')" "0"
  done
  check "the Gateway's container holds no otlp-tokens" "$(rc exec -T rum-gateway sh -c 'find /rum /tls /app -name otlp-tokens | wc -l' </dev/null | tr -d ' \r')" "0"
  admin=$(curl -s -m 30 -d grant_type=password -d client_id=juice-platform-cli -d username=alice --data-urlencode "password=$KEYCLOAK_DEMO_PASSWORD" \
    "$KEYCLOAK/realms/juice/protocol/openid-connect/token" | js 'r.access_token')
  API=http://$HOST:$API_PORT/api/v1
  tenant=$(curl -s -m 30 -H "Authorization: Bearer $admin" "$API/tenants" | KEY=$JUICE_PLATFORM_TENANT_ID js 'r.items.find(t => t.key === process.env.KEY)?.id')
  registration=$(curl -s -m 30 -H "Authorization: Bearer $admin" -H 'Content-Type: application/json' "$API/tenants/$tenant/rum/registrations" \
    -d '{"serviceNamespace":"verify","serviceName":"web-'$RUN'","environment":"verify","profile":"internal","allowedOrigins":["'$ORIGIN'"],"queryAllowlist":["page"]}')
  key=$(js 'r.keys[0].key' <<<"$registration")
  source_id=$(js 'r.sourceId.replaceAll("-", "")' <<<"$registration")
  check "registration created with one app key" "$([[ $key =~ ^jrk_[0-9a-f]{32}$ ]] && echo yes)" "yes"
  check "/rum files are 0640 and the non-root Gateway reads them through its group" \
    "$(rc exec -T rum-gateway sh -c 'for f in /rum/snapshot.json /rum/gateway-token; do [ "$(stat -c %a $f)" = 640 ] && [ "$(stat -c %g $f)" = "$(id -g)" ] && head -c1 $f >/dev/null && echo ok; done; id -u' </dev/null | tr -d '\r' | tr '\n' ' ')" "ok ok 1654 "
  # The other way round from rum_receiver_refuses_backend_source_token: the token the Gateway itself sends.
  gw_token=$(rc exec -T rum-gateway head -n1 /rum/gateway-token </dev/null | tr -d '\r')
  check "the Gateway's own token → 401 at the backend collector, 200 at rum-collector" \
    "$(post logs "$logs" -H "Authorization: Bearer $gw_token") $(rum_post "$empty" -H "Authorization: Bearer $gw_token")" "401 200"

  # A caller's identity at every level, a canary of everything AC-53 forbids, and the raw user agent: none of it is stored.
  forged_attrs='{"key":"service.name","value":{"stringValue":"forged"}},{"key":"juice.source.id","value":{"stringValue":"0123456789abcdef0123456789abcdef"}},{"key":"juice.platform_tenant_id","value":{"stringValue":"forged"}},{"key":"deployment.environment.name","value":{"stringValue":"forged"}}'
  span='{"resourceSpans":[{"resource":{"attributes":['$forged_attrs']},"scopeSpans":[{"scope":{"name":"verify","attributes":['$forged_attrs']},"spans":[{"traceId":"'$(openssl rand -hex 16)'","spanId":"'$(openssl rand -hex 8)'","name":"verify-'$RUN'","kind":3,"startTimeUnixNano":"'$now'","endTimeUnixNano":"'$now'","attributes":['$forged_attrs',{"key":"juice.rum.route","value":{"stringValue":"/users/jane@example.com/orders/42"}}]}]}]}]}'
  canary="password=hunter2 jane.doe@example.com Bearer abcdefgh12345678 https://app.example.com/a.js?token=s3cr3t 4111 1111 1111 1111"
  error='{"resourceLogs":[{"scopeLogs":[{"logRecords":[{"timeUnixNano":"'$now'","eventName":"juice.rum.error","body":{"stringValue":"'$canary'"},"attributes":[{"key":"exception.type","value":{"stringValue":"Canary_'$RUN'"}},{"key":"exception.message","value":{"stringValue":"'$canary'"}},{"key":"exception.stacktrace","value":{"stringValue":"at x ('$canary')"}},{"key":"user_agent.original","value":{"stringValue":"Mozilla/5.0 canary"}},{"key":"password","value":{"stringValue":"hunter2"}}]}]}]}]}'
  status=
  for _ in $(seq 1 30); do   # the Gateway polls the snapshot every 5 s
    status=$(gw_post "$key" traces "$span")
    [[ $status == 202 ]] && break
    sleep 1
  done
  check "Gateway: the registered key from its origin → 202" "$status" "202"
  check "Gateway: canary error → 202" "$(gw_post "$key" logs "$error")" "202"
  timed() { echo '{"traceId":"'$(openssl rand -hex 16)'","spanId":"'$(openssl rand -hex 8)'","name":"verify-'$RUN'-'$1'","kind":3,"startTimeUnixNano":"'$2'","endTimeUnixNano":"'$2'"}'; }
  check "Gateway: spans dated now, 1970 and 2100 in one request → 202" \
    "$(gw_post "$key" traces '{"resourceSpans":[{"scopeSpans":[{"spans":['"$(timed now "$now"),$(timed 1970 1000000000),$(timed 2100 4102444800000000000)"']}]}]}')" "202"
  check "Gateway: an unknown key and a stranger's origin → the same 403" \
    "$(gw_post jrk_$(openssl rand -hex 16) traces "$span") $(gw_post "$key" traces "$span" -H 'Origin: https://evil.example.com')" "403 403"
  for _ in $(seq 1 60); do
    [[ "$(ch "SELECT count() FROM rum.rum_logs WHERE LogAttributes['exception.type'] = 'Canary_$RUN'")" == 1 ]] && break
    sleep 1
  done
  check "spoofed identity stored with the registration's (AC-51)" \
    "$(ch "SELECT ResourceAttributes['service.name'], JuiceSourceId, JuiceTenant, ResourceAttributes['deployment.environment.name'], mapContains(SpanAttributes, 'service.name')
           FROM rum.rum_traces WHERE SpanName = 'verify-$RUN' FORMAT TSV")" "web-$RUN	$source_id	$JUICE_PLATFORM_TENANT_ID	verify	0"
  check "route stored as a template" "$(ch "SELECT SpanAttributes['juice.rum.route'] FROM rum.rum_traces WHERE SpanName = 'verify-$RUN'")" "/users/:email/orders/:id"
  check "canary stored once, with none of it (AC-53)" \
    "$(ch "SELECT count(), countIf(multiSearchAnyCaseInsensitive(concat(Body, toString(LogAttributes), toString(ResourceAttributes)),
           ['hunter2', 'jane.doe', 'abcdefgh12345678', 's3cr3t', '4111 1111', 'Mozilla'])) FROM rum.rum_logs WHERE LogAttributes['exception.type'] = 'Canary_$RUN' FORMAT TSV")" "1	0"
  for _ in $(seq 1 60); do
    [[ "$(ch "SELECT count() FROM rum.rum_traces WHERE SpanName = 'verify-$RUN-now'")" == 1 ]] && break
    sleep 1
  done
  check "spans dated 1970 and 2100 dropped, nothing stored (the one dated now is)" \
    "$(ch "SELECT countIf(SpanName = 'verify-$RUN-now'), countIf(SpanName IN ('verify-$RUN-1970', 'verify-$RUN-2100')) FROM rum.rum_traces FORMAT TSV")" "1	0"
  refused=0
  for _ in $(seq 1 60); do   # the Gateway exports every 15 s
    refused=$(ch "SELECT count() > 0 FROM rum.gateway_metrics_sum WHERE MetricName = 'juice.security.refusals' AND Attributes['reason'] = 'unknown_key' AND TimeUnix > now() - INTERVAL 5 MINUTE")
    [[ $refused == 1 ]] && break
    sleep 2
  done
  check "the Gateway's refusals are in rum.gateway_metrics_sum" "$refused" "1"
  big=$(head -c 10485760 /dev/zero | tr '\0' ' ' | curl -s -m 30 -o /dev/null -w '%{http_code} %{time_total}' --http1.1 --ssl-no-revoke --cacert "$CA" -X POST -T - \
    -H 'Content-Type: text/plain' -H "Origin: $ORIGIN" "$GATEWAY/v1/rum/$key/traces")
  echo "  info  10 MB chunked post: $big"
  check "a 10 MB chunked post → 413 within 5 s" "$(read -r code secs <<<"$big"; [[ $code == 413 ]] && awk "BEGIN { exit !($secs < 5) }" && echo yes)" "yes"

  # AC-52: a flood on one key (one sender per core, 20 s) is refused at the Gateway, and backend ingest stays fresh.
  flood_run=$(openssl rand -hex 8)
  flood_log=$(mktemp)
  senders=()
  for _ in $(seq 1 "$(nproc)"); do
    # One write per answer: separate writes from parallel senders interleave in the shared file.
    (end=$((SECONDS + 20)); while ((SECONDS < end)); do echo "$(gw_post "$key" traces "$span")"; done >>"$flood_log") &
    senders+=($!)
  done
  trap 'kill "${senders[@]}" 2>/dev/null' EXIT
  sleep 5
  # The host's requests all reach the Gateway from Docker's one NAT address, so that is the flooding client; the second client is the
  # Gateway's own loopback (busybox wget). Over its own limit, the flooder spends none of the key's tokens, and a forged hop can't free it.
  gw_inside() {
    rc exec -T rum-gateway wget -q -S -O /dev/null --no-check-certificate -U Mozilla/5.0 --header "Origin: $ORIGIN" --header 'Content-Type: text/plain' \
      --post-data "$span" "https://127.0.0.1:4330/v1/rum/$key/traces" </dev/null 2>&1 | grep -o 'HTTP/1\.1 [0-9]*' | tail -1 | cut -d' ' -f2
  }
  other=
  for _ in 1 2 3; do other=$(gw_inside); [[ $other == 202 ]] && break; sleep 1; done
  check "while one client floods a key, another client of it is admitted" "$other" "202"
  xff=
  for _ in 1 2 3; do xff=$(gw_post "$key" traces "$span" -H 'X-Forwarded-For: 203.0.113.9'); [[ $xff == 429 ]] && break; sleep 1; done
  check "a spoofed X-Forwarded-For is ignored with no KnownProxies (the flooder stays limited)" "$xff" "429"
  sent_ms=$(date +%s%3N)
  post logs "${logs//verify-$RUN/verify-$flood_run}" -H "Authorization: Bearer $TOKEN" >/dev/null
  flood_ms=
  for _ in $(seq 1 100); do
    [[ "$(ch "SELECT count() FROM otel.otel_logs WHERE ServiceName = 'verify-$flood_run'")" == 1 ]] && { flood_ms=$(( $(date +%s%3N) - sent_ms )); break; }
    sleep 0.2
  done
  wait "${senders[@]}"
  trap - EXIT
  echo "  info  backend freshness during the flood ${flood_ms:-timeout} ms (before: ${freshness_ms:-timeout} ms); Gateway answers: $(sort "$flood_log" | uniq -c | tr '\n' ' ')"
  check "backend ingest fresh (< 10 s) during a RUM flood" "$([[ -n $flood_ms && $flood_ms -lt 10000 ]] && echo yes)" "yes"
  check "the flood was rate-limited (429s)" "$(grep -qx 429 "$flood_log" && echo yes)" "yes"
  rm -f "$flood_log"

  # Fail closed: no snapshot, nothing admitted; the API's worker writes it again on its next pass (60 s).
  rc exec -T platform-api rm -f /rum/snapshot.json </dev/null
  status=
  for _ in $(seq 1 15); do status=$(gw_post "$key" traces "$span"); [[ $status == 503 ]] && break; sleep 1; done
  check "snapshot deleted → 503" "$status" "503"
  for _ in $(seq 1 90); do status=$(gw_post "$key" traces "$span"); [[ $status == 503 ]] || break; sleep 1; done
  check "snapshot rewritten by the worker → admitted again" "$([[ $status == 202 || $status == 429 ]] && echo yes)" "yes"

  echo "RUM Collector down"
  rc stop rum-collector >/dev/null 2>&1
  sleep $((61 - 10#$(date +%S)))   # into a new minute: the per-client limit the flood used up starts again
  check "rum-collector stopped: the Gateway answers 503" "$(gw_post "$key" traces "$span")" "503"
  down_run=$(openssl rand -hex 8)
  check "rum_collector_down_backend_ingest_unaffected: accepted" "$(post logs "${logs//verify-$RUN/verify-$down_run}" -H "Authorization: Bearer $TOKEN")" "200"
  for _ in $(seq 1 60); do
    [[ "$(ch "SELECT count() FROM otel.otel_logs WHERE ServiceName = 'verify-$down_run'")" == 1 ]] && break
    sleep 1
  done
  check "rum_collector_down_backend_ingest_unaffected: stored" "$(ch "SELECT count() FROM otel.otel_logs WHERE ServiceName = 'verify-$down_run'")" "1"
  # Destructive (a RUM table is dropped, and made again by the Collector): on an isolated stack only (deploy/local/e2e/run-all.sh).
  if [[ -n "${JUICE_STACK_DEPLOY:-}" ]]; then
    ch "DROP TABLE IF EXISTS rum.rum_logs SYNC"
    out=$(rc exec -T -e RUM_TABLES_WAIT_SECONDS=4 clickhouse-rum bash /rum-tables.sh tables </dev/null 2>&1); code=$?
    check "clickhouse_rum_fails_clearly_when_rum_collector_never_starts" "$code $(grep -c 'rum.rum_logs did not appear in 4 s: is rum-collector running' <<<"$out")" "1 1"
  fi
  rc start rum-collector >/dev/null 2>&1
  check "rum tables complete again once the RUM Collector is back" "$(rum_tables; echo $?)" "0"
fi

echo
if (( failures )); then echo "$failures check(s) failed"; exit 1; fi
echo "all checks passed"
