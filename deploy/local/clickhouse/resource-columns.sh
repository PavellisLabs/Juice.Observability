#!/bin/bash
# The resource attributes the platform reads, as columns of their own on the Collector's tables (Phase 11 R12, docs/scale-tests.md,
# Phase 11 fixes §8). Looking a key up in the ResourceAttributes map row by row was most of what the workers' queries cost; reading a
# LowCardinality column of the same value cut their ClickHouse CPU by about 72 %, for about 0.07 cores at insert and in merges at 1×.
# Each column is MATERIALIZED from the map: ClickHouse fills it on insert, so the Collector doesn't change, and a part written before
# the column existed computes it from the map when read (no rewrite of old data, the same answers). The platform's queries and
# Grafana's row policy (init-users.sh) read the columns, so they must exist before the platform or Grafana starts.
#
# The exporter creates its tables when the Collector starts (create_schema), after clickhouse-access has made its user, so this runs
# after it: the clickhouse-columns service in docker-compose.yml, once the Collector has started, waits for the tables, then adds what
# is missing. Every statement is idempotent (ADD COLUMN IF NOT EXISTS is a metadata change, quick on any amount of data).
# The same list is ResourceColumns in src/Juice.Observability.Discovery; a test fails if they differ. tests/verify.sh checks the tables.
#
# Then each table's retention is brought to JUICE_*_TTL (#315): the exporter writes the TTL only when it creates a table, so a value
# changed in .env would otherwise never reach a table that exists. The new TTL is a metadata change (materialize_ttl_after_modify=0):
# ClickHouse's own TTL merges then drop what is past it, as they do every day; nothing is rewritten now.
set -euo pipefail

host=${CLICKHOUSE_HOST:-localhost}
client=(clickhouse client --host "$host" --user "$CLICKHOUSE_USER" --password "$CLICKHOUSE_PASSWORD")

# key column: the column holds ResourceAttributes['key'].
columns="juice.platform_tenant_id JuiceTenant
service.namespace JuiceServiceNamespace
deployment.environment.name JuiceEnvironment
service.instance.id JuiceServiceInstance
service.version JuiceServiceVersion
host.name JuiceHostName
host.id JuiceHostId
process.pid JuiceProcessPid
container.id JuiceContainerId
k8s.pod.uid JuicePodUid
k8s.namespace.name JuicePodNamespace
k8s.pod.name JuicePodName"

# The tables that carry resource attributes: the same list as init-users.sh's row policies.
tables="otel_traces otel_logs otel_metrics_gauge otel_metrics_sum otel_metrics_histogram otel_metrics_exponential_histogram otel_metrics_summary"

for table in $tables otel_traces_trace_id_ts; do
  for attempt in $(seq 1 90); do
    [[ $("${client[@]}" -q "EXISTS TABLE otel.$table" 2>/dev/null) == 1 ]] && break
    (( attempt == 90 )) && { echo "otel.$table did not appear in 180 s: is the Collector running and able to write?" >&2; exit 1; }
    sleep 2
  done
done

alter=""
while read -r key column; do
  alter+="ADD COLUMN IF NOT EXISTS $column LowCardinality(String) MATERIALIZED ResourceAttributes['$key'],"
done <<< "$columns"
for table in $tables; do
  "${client[@]}" -q "ALTER TABLE otel.$table ${alter%,}"
done
echo "resource columns present on ${tables// /, }"

# A Go duration (720h, 4m, 1h30m; 0 is none) in seconds, as the exporter reads JUICE_*_TTL.
seconds_of() {
  local d=$1 s=0
  [[ $d == 0 ]] && { echo 0; return; }
  while [[ $d =~ ^([0-9]+)([hms])(.*)$ ]]; do
    case ${BASH_REMATCH[2]} in h) s=$((s + BASH_REMATCH[1] * 3600)) ;; m) s=$((s + BASH_REMATCH[1] * 60)) ;; s) s=$((s + BASH_REMATCH[1])) ;; esac
    d=${BASH_REMATCH[3]}
  done
  [[ -z $d && -n $1 ]] || { echo "not a duration ClickHouse retention can take: '$1' (such as 720h)" >&2; return 1; }
  echo $s
}
# The interval the exporter writes for those seconds: the largest whole unit.
interval_of() {
  local s=$1
  if (( s % 86400 == 0 )); then echo "toIntervalDay($((s / 86400)))"; elif (( s % 3600 == 0 )); then echo "toIntervalHour($((s / 3600)))"
  elif (( s % 60 == 0 )); then echo "toIntervalMinute($((s / 60)))"; else echo "toIntervalSecond($s)"; fi
}
declare -A unit=([Second]=1 [Minute]=60 [Hour]=3600 [Day]=86400)
while read -r ttl column names; do
  want=$(seconds_of "$ttl")
  for table in $names; do
    current=$("${client[@]}" -q "SELECT extract(engine_full, ' TTL (.*?) SETTINGS ') FROM system.tables WHERE database = 'otel' AND name = '$table'" </dev/null)
    have=0
    [[ $current =~ toInterval(Second|Minute|Hour|Day)\(([0-9]+)\) ]] && have=$((BASH_REMATCH[2] * ${unit[${BASH_REMATCH[1]}]}))
    (( have == want )) && continue
    if (( want == 0 )); then
      "${client[@]}" -q "ALTER TABLE otel.$table REMOVE TTL" </dev/null
    else
      "${client[@]}" --materialize_ttl_after_modify=0 -q "ALTER TABLE otel.$table MODIFY TTL toDateTime($column) + $(interval_of "$want")" </dev/null
    fi
    echo "otel.$table retention: ${current:-none} -> ${ttl}"
  done
done <<EOF
${JUICE_TRACES_TTL:?} Timestamp otel_traces
${JUICE_TRACES_TTL} Start otel_traces_trace_id_ts
${JUICE_LOGS_TTL:?} Timestamp otel_logs
${JUICE_METRICS_TTL:?} TimeUnix otel_metrics_gauge otel_metrics_sum otel_metrics_histogram otel_metrics_exponential_histogram otel_metrics_summary
EOF
echo "retention as .env sets it: traces $JUICE_TRACES_TTL, logs $JUICE_LOGS_TTL, metrics $JUICE_METRICS_TTL"
