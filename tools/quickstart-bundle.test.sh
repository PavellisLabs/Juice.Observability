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
grep -q 'image: ghcr.io/pavellislabs/juice-observability:2.1.1$' compose.yaml
# The same services as quickstart/compose.yaml: none added, none lost.
diff <(cd "$from/quickstart" && docker compose config --services | sort) <(docker compose config --services | sort)
bad="$(docker compose config | grep -E '^ +host_ip:' | grep -v '127.0.0.1' || true)"
[[ -z "$bad" ]] || { echo "a port is not bound to 127.0.0.1: $bad" >&2; exit 1; }
echo "quickstart bundle ok"
