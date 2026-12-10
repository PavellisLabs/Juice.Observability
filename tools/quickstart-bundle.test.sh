#!/usr/bin/env bash
# The quickstart bundle stands alone: generated into an empty folder it resolves with `docker compose config` (no daemon needed), builds nothing,
# reaches nothing outside itself, runs no :latest image and keeps every published port on 127.0.0.1.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
from="$(cd "${1:-$root}" && pwd)"  # the checkout to test: this one, or a release tag's
dir="$(mktemp -d)"; trap 'rm -rf "$dir"' EXIT
bash "$root/tools/quickstart-bundle.sh" 2.1.1 "$dir/bundle" "$from"
cd "$dir/bundle"
docker compose config -q
! grep -nE 'build:|\.\.[/\\]|:latest' compose.yaml .env || { echo "the bundle is not standalone" >&2; exit 1; }
# Every file the services mount is in the bundle (compose would otherwise create an empty folder in its place).
while IFS= read -r src; do [[ -e "$src" ]] || { echo "mounted but not in the bundle: $src" >&2; exit 1; }; done < <(sed -n -E 's/^ +source: (\..*)$/\1/p' compose.yaml)
# No TLS key, in a mount or a command: the demo is plaintext (#374).
! grep -n '\.key\b' compose.yaml || { echo "the bundle refers to a TLS key" >&2; exit 1; }
# The LF rule is in the bundle (the sync would otherwise delete it from the public repository).
grep -qx '\* text=auto eol=lf' .gitattributes
grep -qE 'image: ghcr.io/pavellislabs/juice-observability:2.1.1@sha256:[0-9a-f]{64}$' compose.yaml
# The same services as quickstart/compose.yaml: none added, none lost.
diff <(cd "$from/quickstart" && docker compose config --services | sort) <(docker compose config --services | sort)
# Every published port has the host address 127.0.0.1 (a port written without one binds to all addresses).
every_port_on_loopback() { docker compose -f "$1" config | awk '/published:/ {p++} /host_ip: 127\.0\.0\.1$/ {h++} END {exit p != h}'; }
every_port_on_loopback compose.yaml || { echo "a published port is not bound to 127.0.0.1" >&2; exit 1; }
printf 'services:\n  x:\n    image: scratch\n    ports: ["18999:80"]\n' > bad.yaml
! every_port_on_loopback bad.yaml || { echo "the port check passes a port with no host address" >&2; exit 1; }
echo "quickstart bundle ok"
