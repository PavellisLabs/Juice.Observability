#!/bin/bash
# Browser RUM storage (W-79, W-83): database rum, its writer, its rollup table and the columns of the RUM Collector's tables. Run by the
# clickhouse-rum service (compose profile rum) each time it starts; every statement is idempotent, and two runs at once are safe.
#   rum-tables.sh users    the database, rum_writer and the grants, the row policy and the rollup table: before the RUM Collector starts
#   rum-tables.sh tables   waits for the Collector's tables (create_schema), then adds the resource columns and the retention TTL
#   rum-tables.sh          both
# rum_writer has nothing on otel.*, and grafana_reader nothing on rum.* (Grafana gets no path to browser data, W-80).
set -euo pipefail
: "${CLICKHOUSE_RUM_PASSWORD:?run scripts/init.sh}"
host=${CLICKHOUSE_HOST:-localhost}
client=(clickhouse client --host "$host" --user "$CLICKHOUSE_USER" --password "$CLICKHOUSE_PASSWORD")

ttl=${JUICE_RUM_ROLLUP_TTL:-2160h}
[[ $ttl =~ ^([0-9]+)([hms])$ ]] || { echo "JUICE_RUM_ROLLUP_TTL must be a whole number of hours, minutes or seconds (such as 2160h), not '$ttl'" >&2; exit 1; }
declare -A unit=([h]=3600 [m]=60 [s]=1)
rollup_ttl="Minute + toIntervalSecond($((BASH_REMATCH[1] * ${unit[${BASH_REMATCH[2]}]})))"

users() {
  # The row policy is created if missing, then ALTERed in place, as init-users.sh does. Every user it doesn't name sees no rows
  # (clickhouse/access.xml); the platform filters by tenant in every RUM query.
  "${client[@]}" --multiquery <<SQL
CREATE DATABASE IF NOT EXISTS rum;

CREATE USER IF NOT EXISTS rum_writer IDENTIFIED WITH sha256_password BY '${CLICKHOUSE_RUM_PASSWORD}';
ALTER USER rum_writer IDENTIFIED WITH sha256_password BY '${CLICKHOUSE_RUM_PASSWORD}';
-- CREATE DATABASE on rum only: the exporter's create_schema runs CREATE DATABASE IF NOT EXISTS rum.
GRANT CREATE TABLE, CREATE DATABASE, ALTER TABLE, INSERT, SELECT ON rum.* TO rum_writer;
GRANT SELECT ON rum.* TO platform_reader;

CREATE ROW POLICY IF NOT EXISTS all_tenants ON rum.* USING 1 TO rum_writer, platform_reader, ${CLICKHOUSE_USER};
ALTER ROW POLICY all_tenants ON rum.* USING 1 TO rum_writer, platform_reader, ${CLICKHOUSE_USER};

-- Its writer (a materialized view from the raw tables) is RUM-2's. No session, user, IP, full URL, user agent or message column (AC-56).
-- ServiceNamespace and ServiceName follow from JuiceSourceId, RouteOverflow from RouteTemplate: outside the key on purpose (the setting).
CREATE TABLE IF NOT EXISTS rum.rum_rollup_1m (
  Minute DateTime CODEC(Delta, ZSTD), JuiceTenant LowCardinality(String), JuiceSourceId LowCardinality(String),
  ServiceNamespace LowCardinality(String), ServiceName LowCardinality(String), Environment LowCardinality(String),
  RouteTemplate LowCardinality(String), RouteOverflow UInt8,
  Metric LowCardinality(String), Target LowCardinality(String),
  BrowserFamily LowCardinality(String), DeviceType LowCardinality(String), ConnectionType LowCardinality(String),
  Count SimpleAggregateFunction(sum, UInt64), Errors SimpleAggregateFunction(sum, UInt64),
  Good SimpleAggregateFunction(sum, UInt64), NeedsImprovement SimpleAggregateFunction(sum, UInt64), Poor SimpleAggregateFunction(sum, UInt64),
  Value AggregateFunction(quantileTDigest, Float64))
ENGINE = AggregatingMergeTree PARTITION BY toYYYYMM(Minute)
ORDER BY (JuiceTenant, JuiceSourceId, Environment, Metric, RouteTemplate, Target, BrowserFamily, DeviceType, ConnectionType, Minute)
TTL ${rollup_ttl}
SETTINGS allow_dimensions_outside_sorting_key = 1;
ALTER TABLE rum.rum_rollup_1m MODIFY TTL ${rollup_ttl} SETTINGS materialize_ttl_after_modify = 0;
SQL
  echo "rum: database, rum_writer, grants, row policy and rum_rollup_1m (TTL $ttl) present"
}

tables() {
  local wait=${RUM_TABLES_WAIT_SECONDS:-180} t attempt
  for t in rum_traces rum_logs; do
    for (( attempt = 0; ; attempt += 2 )); do
      [[ $("${client[@]}" -q "EXISTS TABLE rum.$t" 2>/dev/null) == 1 ]] && break
      (( attempt >= wait )) && { echo "rum.$t did not appear in $wait s: is rum-collector running and able to write as rum_writer?" >&2; exit 1; }
      sleep 2
    done
    # The retention a registration chose, stamped by the Gateway: 7 days when absent or not a number, within 1..90.
    "${client[@]}" -q "ALTER TABLE rum.$t
      ADD COLUMN IF NOT EXISTS JuiceTenant LowCardinality(String) MATERIALIZED ResourceAttributes['juice.platform_tenant_id'],
      ADD COLUMN IF NOT EXISTS JuiceServiceNamespace LowCardinality(String) MATERIALIZED ResourceAttributes['service.namespace'],
      ADD COLUMN IF NOT EXISTS JuiceEnvironment LowCardinality(String) MATERIALIZED ResourceAttributes['deployment.environment.name'],
      ADD COLUMN IF NOT EXISTS JuiceSourceId LowCardinality(String) MATERIALIZED ResourceAttributes['juice.source.id'],
      ADD COLUMN IF NOT EXISTS JuiceRumRetentionDays UInt16 MATERIALIZED
        least(greatest(toUInt16OrDefault(ResourceAttributes['juice.rum.retention_days'], toUInt16(7)), 1), 90)"
    "${client[@]}" --materialize_ttl_after_modify=0 -q "ALTER TABLE rum.$t MODIFY TTL toDateTime(Timestamp) + toIntervalDay(JuiceRumRetentionDays)"
  done
  echo "rum: resource columns and per-row retention on rum_traces, rum_logs"
}

case "${1:-}" in
  users) users ;;
  tables) tables ;;
  "") users; tables ;;
  *) echo "usage: rum-tables.sh [users | tables]" >&2; exit 2 ;;
esac
