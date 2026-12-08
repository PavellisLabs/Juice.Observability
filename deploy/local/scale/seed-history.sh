#!/usr/bin/env bash
# Baseline history for the baseline rules scenario (#290): a baseline rule fires only after 7 days of history, and a fresh scale stack has none.
# On a running scale stack, before seed-baselines.mjs:
#   1. steady load (generate.mjs --steady 1, no failure cycle) for 6 minutes, at 1×;
#   2. its last 5 minutes copied back into every 5-minute window of the last HISTORY_DAYS days (default 8): the shop's server spans, every one for
#      payments and shipping (the failure cycle's services, so their rules of every kind learn real values, the count included) and a fresh 5 % sample
#      per window for the other services (above the rules' MinimumSamples; their ThroughputAbsent learns the lower count, so it doesn't fire on live load),
#      and the hosts' CPU utilization points, all of them (the load sends no system.cpu.time).
#   scale/seed-history.sh        from deploy/local; SCALE_PROJECT and SCALE_PORT_OFFSET as for the other scripts
set -euo pipefail
cd "$(dirname "$0")/.."
source scale/lib.sh
preflight
config=${1:-../../build/scale/baselines-config}
[[ -f $config/rules.json ]] || { echo "no $config/rules.json: node scale/config.mjs --baselines --out $config" >&2; exit 2; }
days=${HISTORY_DAYS:-8}
windows=$(( days * 288 ))
# The copy runs longer than ch()'s 20 s.
chl() { docker compose -p "$SCALE_PROJECT" "${SCALE_FILES[@]}" --profile platform exec -T clickhouse clickhouse client --user admin --password "$CLICKHOUSE_ADMIN_PASSWORD" -q "$1" </dev/null; }

echo "steady load for 360 s"
load=$(date +%s)
# Spans the generator skipped while the host was busy only thin the slice, so they don't stop the seed; failed or refused requests do.
node scale/generate.mjs --multiplier 1 --duration 360 --steady 1 --endpoint "$OTLP_URL" > ../../build/scale/seed-history-generator.log 2>&1 ||
  grep -q " 0 requests failed, 0 refused, .* 0 workers crashed" ../../build/scale/seed-history-generator.log ||
  { tail -3 ../../build/scale/seed-history-generator.log >&2; exit 1; }
sleep 30   # the Collector's batches reach ClickHouse
# 5 minutes from inside the load, past its first 45 s. Off the 5-minute grid is fine: each grid window then gets two consecutive copies' parts, 300 s in all.
from=$(( load + 45 )); to=$(( from + 300 ))
# Each source row goes to the windows it is copied to (o = 1..N windows back): all of them for payments and shipping, its own 5 % sample of them
# otherwise (at 1× about 60 server spans a service a window, above MinimumSamples 20; at 1 % a window held about 12 and was stored as no data).
started=$SECONDS
# The slice is chosen in a subquery: ClickHouse lets WHERE see a SELECT alias, so beside REPLACE (... AS Timestamp) it would filter on the shifted time.
chl "INSERT INTO otel.otel_traces SELECT * REPLACE (Timestamp - toIntervalSecond(300 * o) AS Timestamp)
     FROM (SELECT * FROM otel.otel_traces WHERE ResourceAttributes['service.namespace'] = 'shop' AND SpanKind IN ('Server', 'Consumer')
       AND Timestamp >= toDateTime($from) AND Timestamp < toDateTime($to))
     ARRAY JOIN arrayFilter(o -> ServiceName IN ('payments', 'shipping') OR cityHash64(SpanId, o) % 100 < 5, range(1, $windows + 1)) AS o"
chl "INSERT INTO otel.otel_metrics_gauge SELECT * REPLACE (TimeUnix - toIntervalSecond(300 * o) AS TimeUnix)
     FROM (SELECT * FROM otel.otel_metrics_gauge WHERE startsWith(ResourceAttributes['host.name'], 'host-') AND MetricName = 'system.cpu.utilization'
       AND TimeUnix >= toDateTime($from) AND TimeUnix < toDateTime($to))
     ARRAY JOIN range(1, $windows + 1) AS o"
copied=$(ch "SELECT count() FROM otel.otel_traces WHERE ResourceAttributes['service.namespace'] = 'shop' AND Timestamp < toDateTime($load) - 300")
(( ${copied:-0} > 0 )) || { echo "no spans were copied back before the load" >&2; exit 1; }
echo "seeded $days days ($windows windows) in $(( SECONDS - started )) s: $copied spans before the load"

# Then the 100 baseline rules, and the wait until each has learned its history (every cursor caught up, every rule with a learned day count of at
# least 7). Their first pass backfills 14 days a rule (4,032 windows): start the stack with Baselines__WindowsPerPass=500000 (SCALE_OVERRIDE), or it
# takes hours at 2,000 windows a pass. The steady pass samples one window a rule either way.
node scale/seed-baselines.mjs "$config"
started=$SECONDS; deadline=$(( SECONDS + ${LEARN_TIMEOUT:-10800} ))
learned() { pg "SELECT count(*) FILTER (WHERE c.sampled_to >= now() - interval '15 minutes' AND b.days >= 7) FROM rule_baseline_cursors c
                LEFT JOIN (SELECT rule_id, max(learned_days) AS days FROM rule_baselines GROUP BY rule_id) b ON b.rule_id = c.rule_id"; }
until [[ "$(learned)" == 100 ]]; do
  (( SECONDS < deadline )) || { echo "after $(( SECONDS - started )) s, $(learned) of 100 baseline rules have learned their history" >&2; exit 1; }
  sleep 30
done
echo "100 baseline rules learned their history in $(( SECONDS - started )) s"
