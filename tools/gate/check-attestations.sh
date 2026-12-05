#!/usr/bin/env bash
# The SBOM (SPDX) and the provenance (SLSA) that buildx attached to an image in a registry are there and are not empty (W-34):
#   tools/gate/check-attestations.sh <image reference, best by digest>
# Used by release.yml's image job (ghcr) and by its dry run (a throwaway local registry; nothing signed). Needs docker buildx.
# Exit 0 both present; 1 one is missing or empty; 2 bad input.
set -uo pipefail
ref=${1:-}
[[ -n "$ref" ]] || { echo "usage: check-attestations.sh <image reference>" >&2; exit 2; }
sbom=$(docker buildx imagetools inspect "$ref" --format '{{ json .SBOM }}') || { echo "can't inspect $ref" >&2; exit 1; }
prov=$(docker buildx imagetools inspect "$ref" --format '{{ json .Provenance }}') || { echo "can't inspect $ref" >&2; exit 1; }
# On stdin, not in the environment: a real SBOM is larger than one environment string may be (Linux: 128 KiB, "Argument list too long").
printf '{"sbom":%s,"prov":%s}' "$sbom" "$prov" | node -e '
const input = (() => { try { return JSON.parse(require("fs").readFileSync(0, "utf8")); } catch { console.error("SBOM or provenance: not JSON"); process.exit(1); } })();
const sbom = input.sbom, prov = input.prov;
const entries = o => (o && typeof o === "object" ? (o.SPDX || o.SLSA ? [o] : Object.values(o)) : []);
const spdx = entries(sbom).map(e => e?.SPDX).filter(Boolean);
if (!spdx.some(d => /^SPDX-/.test(d.spdxVersion ?? "") && (d.packages ?? []).length > 0)) { console.error("no SPDX SBOM with packages is attached"); process.exit(1); }
const slsa = entries(prov).map(e => e?.SLSA).filter(Boolean);
if (!slsa.some(p => p && (p.buildDefinition || p.buildType || p.predicate || p.invocation || p.builder || p.runDetails))) { console.error("no SLSA provenance is attached"); process.exit(1); }
console.log(`SBOM: ${spdx[0].spdxVersion}, ${spdx[0].packages.length} packages; provenance attached`);'
