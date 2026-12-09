# Sourced by the scale scripts, from deploy/local: the scale stack's compose command and quick ClickHouse and PostgreSQL queries.
export MSYS_NO_PATHCONV=1
# Sourcing stays free of refusals (scale/*.test.mjs source this file with no .env): preflight refuses.
[[ -f .env ]] && source .env
# What a fresh checkout lacks (#290 dry run 8; README, "The scale steps, in a fresh checkout"), refused before a stack starts: .env, Keycloak's CA file (#343), console's packages
# (the query mix signs in through console/e2e/lib.mjs) and dev-infra's demo password, which every demo user of the shared Keycloak shares (init.sh
# writes a random one). One sign-in, as alice, checks it.
preflight() {
  [[ -f .env ]] || { echo "no .env: run scripts/init.sh, then put dev-infra's KEYCLOAK_DEMO_PASSWORD (../../../dev-infra/.env) in it" >&2; exit 2; }
  local ca=${KEYCLOAK_CA_FILE:-../../../dev-infra/secrets/tls/ca.crt}
  [[ -f $ca ]] || { echo "Keycloak's CA $ca is missing or a directory (Docker makes one for a missing path; remove it): run scripts/init.sh, which sets KEYCLOAK_CA_FILE in .env (#343)" >&2; exit 2; }
  [[ -d ../../console/node_modules/playwright-core ]] || { echo "console/ has no packages: run npm ci in console/" >&2; exit 2; }
  local code token_url="${KEYCLOAK:-http://localhost:8080}/realms/juice/protocol/openid-connect/token"
  # The status is the last line (no -o /dev/null: with MSYS_NO_PATHCONV set, a Windows curl can't open that path); a refused connection prints 000.
  code=$(printf %s "${KEYCLOAK_DEMO_PASSWORD:-}" | curl -s -w "\n%{http_code}" --max-time 10 \
    -d grant_type=password -d client_id=juice-platform-cli -d username=alice --data-urlencode password@- "$token_url" | tail -n 1) || true
  [[ $code != 000 ]] || { echo "the shared Keycloak doesn't answer at $token_url" >&2; exit 2; }
  [[ $code == 200 ]] || { echo "alice can't sign in to the shared Keycloak (HTTP $code): .env needs dev-infra's KEYCLOAK_DEMO_PASSWORD (../../../dev-infra/.env), not init.sh's" >&2; exit 2; }
}
SCALE_PROJECT=${SCALE_PROJECT:-juice-scale}
# CEILING=ingest|search|workers adds that ceiling's overlay (scale/compose.ceiling-<name>.yml: which workers are off, or for workers the
# rule files), for docs/phase-11-plan.md R19.
SCALE_FILES=(-f docker-compose.yml -f scale/compose.scale.yml)
[[ -n "${CEILING:-}" ]] && SCALE_FILES+=(-f "scale/compose.ceiling-$CEILING.yml")
# SCALE_OVERRIDE=<file> adds one more compose file last, for a one-off (crash dumps, a setting tried before it's committed).
[[ -n "${SCALE_OVERRIDE:-}" ]] && SCALE_FILES+=(-f "$SCALE_OVERRIDE")
# Hooks for a stack that carries more than the core (core 2.0 M6; generic, all optional, unset is today's behaviour). A relative path is relative to deploy/local.
#   API_IMAGE=<ref>             platform-api runs this image and nothing is built for it; refused (exit 2) unless the image exists locally
#   SCALE_OVERLAY=<file>        one more compose file (a distribution's listener ports, module settings); refused unless it exists
#   SCALE_EXTRA_CONFIG=<script> run after config.mjs, and after a stack start (a .mjs or .js by node, anything else by bash); must exist; it fails the start if it exits non-zero
#   SCALE_EXTRA_LAGS=<json>     more lag lines for the report (scale/extra-lags.mjs); refused unless valid
# Checked here, so every script that sources this refuses before it starts, stops or builds anything.
if [[ -n "${API_IMAGE+x}" ]]; then
  [[ -n "$API_IMAGE" ]] && docker image inspect "$API_IMAGE" >/dev/null 2>&1 || { echo "API_IMAGE '${API_IMAGE}' is not an image on this machine: build or pull it first" >&2; exit 2; }
  mkdir -p ../../build/scale
  printf 'services:\n  platform-api:\n    image: %s\n    build: !reset null\n  platform-migrate:\n    image: %s\n    build: !reset null\n' "$API_IMAGE" "$API_IMAGE" \
    > "../../build/scale/api-image-$SCALE_PROJECT.yml"
  SCALE_FILES+=(-f "../../build/scale/api-image-$SCALE_PROJECT.yml")
fi
if [[ -n "${SCALE_OVERLAY+x}" ]]; then
  [[ -n "$SCALE_OVERLAY" && -f "$SCALE_OVERLAY" ]] || { echo "SCALE_OVERLAY '${SCALE_OVERLAY}' does not exist" >&2; exit 2; }
  SCALE_FILES+=(-f "$SCALE_OVERLAY")
fi
if [[ -n "${SCALE_EXTRA_CONFIG+x}" ]]; then
  [[ -n "$SCALE_EXTRA_CONFIG" && -f "$SCALE_EXTRA_CONFIG" ]] || { echo "SCALE_EXTRA_CONFIG '${SCALE_EXTRA_CONFIG}' does not exist" >&2; exit 2; }
fi
if [[ -n "${SCALE_EXTRA_LAGS+x}" ]]; then
  [[ -n "$SCALE_EXTRA_LAGS" && -f "$SCALE_EXTRA_LAGS" ]] || { echo "SCALE_EXTRA_LAGS '${SCALE_EXTRA_LAGS}' does not exist" >&2; exit 2; }
  node scale/extra-lags.mjs "$SCALE_EXTRA_LAGS" >/dev/null || exit 2
fi
# run_extra_config [<config dir>]: SCALE_EXTRA_CONFIG, with SCALE_PROJECT and SCALE_CONFIG_DIR (the workers ceiling's rules folder, when there is one) set.
run_extra_config() {
  [[ -n "${SCALE_EXTRA_CONFIG:-}" ]] || return 0
  case "$SCALE_EXTRA_CONFIG" in
    *.mjs | *.js) SCALE_PROJECT="$SCALE_PROJECT" SCALE_CONFIG_DIR="${1:-}" node "$SCALE_EXTRA_CONFIG" ;;
    *) SCALE_PROJECT="$SCALE_PROJECT" SCALE_CONFIG_DIR="${1:-}" bash "$SCALE_EXTRA_CONFIG" ;;
  esac
}
# SCALE_PORT_OFFSET=<n> publishes every port n higher, as the upgrade drill's DRILL_API_PORT does, so the scale stack runs beside the working stack, which stays up. The API
# (BASE), the Collector's OTLP port and ClickHouse that the scripts reach are shifted with it.
SCALE_PORT_OFFSET=${SCALE_PORT_OFFSET:-0}
export BASE=${BASE:-http://localhost:$((5180 + SCALE_PORT_OFFSET))} OTLP_URL=https://localhost:$((4318 + SCALE_PORT_OFFSET)) CLICKHOUSE_URL=https://localhost:$((8443 + SCALE_PORT_OFFSET))
# ClickHouse takes TLS only (G1): Node's fetch (scale/components.mjs) trusts the local CA with this.
export NODE_EXTRA_CA_CERTS="$(pwd -W 2>/dev/null || pwd)/secrets/tls/ca.crt"
if (( SCALE_PORT_OFFSET )); then
  mkdir -p ../../build/scale
  ports_file=../../build/scale/ports-$SCALE_PROJECT.yml
  docker compose -p "$SCALE_PROJECT" "${SCALE_FILES[@]}" --profile platform config --format json | OFF=$SCALE_PORT_OFFSET node -e '
    let s = ""; process.stdin.on("data", d => s += d).on("end", () => { const c = JSON.parse(s), o = +process.env.OFF;
      console.log("services:\n" + Object.entries(c.services).filter(([, v]) => v.ports?.length).map(([n, v]) => `  ${n}:\n    ports: !override\n` +
        v.ports.map(p => `      - "${p.host_ip ? p.host_ip + ":" : ""}${+p.published + o}:${p.target}"`).join("\n")).join("\n")); })' > "$ports_file" \
    || { echo "SCALE_PORT_OFFSET: could not read the stack's ports from its compose files" >&2; exit 2; }
  SCALE_FILES+=(-f "$ports_file")
fi
# The workers overlay mounts these; a missing file would be mounted as an empty directory.
WORKERS_CONFIG=../../build/scale/workers-config
if [[ "${CEILING:-}" == workers && ! -f $WORKERS_CONFIG/rules.json ]]; then node scale/config.mjs --factor 1 --out "$WORKERS_CONFIG" >/dev/null; run_extra_config "$WORKERS_CONFIG" || exit 1; fi
dc() { docker compose -p "$SCALE_PROJECT" "${SCALE_FILES[@]}" --profile platform "$@"; }
# Each query gives up after 20 s: a stalled stack leaves a missing sample, which the report judges, rather than a hung run.
ch() { timeout 20 docker compose -p "$SCALE_PROJECT" "${SCALE_FILES[@]}" --profile platform exec -T clickhouse clickhouse client --user admin --password "$CLICKHOUSE_ADMIN_PASSWORD" -q "$1" </dev/null; }
pg() { timeout 20 docker compose -p "$SCALE_PROJECT" "${SCALE_FILES[@]}" --profile platform exec -T postgres psql -U juice -d juice_observability -AtF, -c "$1" </dev/null; }
# The main Collector's self-metrics at time $1, summed over label sets, as CSV lines: time,metric,value.
collector() {
  curl -s -m 5 "http://localhost:$((8888 + SCALE_PORT_OFFSET))/metrics" | awk -v t="$1" '
    /^otelcol_(receiver_accepted|receiver_refused|exporter_sent|exporter_send_failed|exporter_enqueue_failed)_(spans|metric_points|log_records)/ ||
    /^otelcol_exporter_queue_size/ { name = $1; sub(/\{.*/, "", name); if (name ~ /queue_size/) { q[name] += $NF } else { s[name] += $NF } }
    END { for (k in s) printf "%s,%s,%.0f\n", t, k, s[k]; for (k in q) printf "%s,%s,%.0f\n", t, k, q[k] }'
}
