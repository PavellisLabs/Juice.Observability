#!/usr/bin/env bash
# The TLS group each hop the API opens negotiates (W-74): a report, not a gate. Runs OpenSSL's client from the API's own image in the API
# container's network (the names it resolves), with its default offer (X25519MLKEM768 first in OpenSSL 3.5), so a hop reads as the API's own would.
#   tools/tls-groups.sh <compose project> [host:port[:starttls protocol]]...   (default: postgres:5432:postgres clickhouse:8443 keycloak:8443)
set -euo pipefail
project=${1:?usage: tools/tls-groups.sh <compose project> [host:port[:starttls]]...}; shift
api=$(docker ps -q -f "label=com.docker.compose.project=$project" -f "label=com.docker.compose.service=platform-api" | head -1)
[ -n "$api" ] || { echo "no running platform-api in project $project" >&2; exit 1; }
image=$(docker inspect -f '{{.Config.Image}}' "$api")
[ $# -gt 0 ] || set -- postgres:5432:postgres clickhouse:8443 keycloak:8443

# The image has the library, not the CLI: add it in a throwaway container.
docker run --rm -i --network "container:$api" --user root --entrypoint sh "$image" -s "$@" <<'EOF'
apk add -q openssl >/dev/null
for hop; do
  IFS=: read -r host port starttls <<HOP
$hop
HOP
  out=$(echo | timeout 10 openssl s_client -connect "$host:$port" ${starttls:+-starttls "$starttls"} 2>&1 || true)
  group=$(echo "$out" | sed -n 's/^Negotiated TLS1.3 group: //p; s/^Peer Temp Key: \(ECDH, \)\{0,1\}\([^,]*\),.*/\2/p' | head -1)
  echo "$host:$port ${group:-no TLS 1.3 handshake}"
done
EOF
