#!/usr/bin/env bash
# Writes the standalone quickstart (the PavellisLabs/observability-quickstart repository's content) from this repository:
#   bash tools/quickstart-bundle.sh <version> <empty-or-new-dir> [<source-checkout>]
# quickstart/compose.yaml with its `extends` flattened, every file it mounts, the API image pinned to <version> instead of built, a README and the LICENSE.
# tools/quickstart-bundle.test.sh checks the result stands alone.
set -euo pipefail
version="${1:?usage: quickstart-bundle.sh <version> <dir>}"; out="${2:?usage: quickstart-bundle.sh <version> <dir>}"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "version must be a stable X.Y.Z, not '$version'" >&2; exit 2; }
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# The files the bundle is made of come from <source> (a checkout of a release tag), the README template from here.
from="$(cd "${3:-$root}" && pwd)"
[[ ! -e "$out" || -z "$(ls -A "$out")" ]] || { echo "$out is not empty" >&2; exit 2; }
mkdir -p "$out"; out="$(cd "$out" && pwd)"
cd "$from/quickstart"

# The two API services run the published image; the demo app (a Python image built from deploy/local) runs from a stock image with its files mounted.
# The tag and its digest (resolved now from the registry): a tag pushed again later cannot change what an existing clone runs.
repo=pavellislabs/juice-observability
token="$(curl -fsS "https://ghcr.io/token?service=ghcr.io&scope=repository:$repo:pull" | sed -E 's/.*"token":"([^"]+)".*/\1/')"
digest="$(curl -fsSI -H "Authorization: Bearer $token" -H 'Accept: application/vnd.oci.image.index.v1+json, application/vnd.docker.distribution.manifest.list.v2+json, application/vnd.oci.image.manifest.v1+json, application/vnd.docker.distribution.manifest.v2+json' \
  "https://ghcr.io/v2/$repo/manifests/$version" | tr -d '\r' | sed -n 's/^[Dd]ocker-[Cc]ontent-[Dd]igest: //p')"
[[ "$digest" =~ ^sha256:[0-9a-f]{64}$ ]] || { echo "no digest for ghcr.io/$repo:$version" >&2; exit 1; }
image="ghcr.io/$repo:$version@$digest"
# The override is made in this folder: a docker for Windows cannot open a /tmp path.
override="$(mktemp ./override.XXXXXX)"; trap 'rm -f "$override"' EXIT
cat > "$override" <<YAML
services:
  platform-api: { build: !reset null, image: $image }
  sample-service:
    build: !reset null
    image: python:3.13-slim
    working_dir: /app
    # Installs its libraries on start (the one step that needs the internet besides the pulls).
    entrypoint: ["sh", "-c", "pip install -q --no-cache-dir --root-user-action=ignore -r requirements.txt && exec sh entrypoint.sh"]
    volumes: !override
      - ./demo-otlp-token:/run/otlp-token:ro
      - ../deploy/local/tests/sample-service:/app:ro
YAML
# Not every release line has the migrator: naming it in the override would add a service to the line without one.
services="$(docker compose config --services)"
if grep -qx platform-migrate <<< "$services"; then echo "  platform-migrate: { build: !reset null, image: $image }" >> "$override"; fi

# --no-path-resolution keeps the paths as written in quickstart/compose.yaml (all relative to it); --no-interpolate keeps ${...} for .env.
config="$(docker compose -f compose.yaml -f "$override" config --no-interpolate --no-path-resolution)"
# What compose writes for the project's own names is dropped: they would pin the project name (-p) into the volumes and configs.
config="$(sed -E '/^ +name: juice-quickstart_/d' <<< "$config")"
# A docker for Windows writes some of the paths with backslashes.
config="$(sed -E '/^ +source: /s#\\#/#g' <<< "$config")"

while IFS= read -r src; do
  [[ "$src" != ../* || "$src" == ../deploy/local/* ]] || { echo "a service mounts $src, outside deploy/local: the bundle would not hold it" >&2; exit 1; }
  dest="${src#./}"; dest="${dest/#..\/deploy\/local\//deploy/}"
  mkdir -p "$out/$(dirname "$dest")"; cp -r "$src" "$out/$dest"
  config="${config//"source: $src"/"source: ./$dest"}"
done < <(sed -n -E 's/^ +source: (\.\.?\/.*)$/\1/p' <<< "$config" | sort -u)

{ echo "# DEMO ONLY quickstart $version, generated from PavellisLabs/Juice.Observability by tools/quickstart-bundle.sh: do not edit here."; echo "# Compose 2.24 or later. Every port binds to 127.0.0.1; never change that (the demo credentials in .env are public)."
  echo "$config"; } > "$out/compose.yaml"
# Without what only the source repository's tests or an extended service needed.
sed -E -e '/^GRAFANA_/d' -e '/^# Grafana is not part/d' -e 's/^# The Console login .*/# The Console login password./' .env > "$out/.env"
cp "$from/LICENSE" "$out/LICENSE"
# The sync into observability-quickstart deletes every root file but .git and .github, so the bundle carries its own LF rule.
cp "$root/.gitattributes" "$out/.gitattributes"
sed -e "s/@VERSION@/$version/g" -e "s#@BRANCH@#release/${version%.*}#g" "$root/tools/quickstart-bundle/README.md" > "$out/README.md"
