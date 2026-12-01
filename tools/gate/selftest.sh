#!/usr/bin/env bash
# Fixtures for the gate scripts of this folder (check-stable-pins, image-tags, parity-union, moved-residue), plus the checks that need no fixture:
# the real tree passes the residue scan, and the committed baseline equals a fresh make-baseline run. Exit 0 = all good.
set -euo pipefail
cd "$(dirname "$0")/../.."
node --test tools/gate/*.test.mjs
bash tools/gate/moved-residue.sh .
# The committed baseline is exactly what make-baseline.mjs gives at its ref (6c235c4^, the last core before the first move): regenerated and diffed, so a
# hand trim, or a tokenizer that drops names, shows here. It needs that commit, so a shallow clone fails with the reason rather than skipping.
ref='6c235c4^'
git rev-parse --verify -q "$ref^{commit}" > /dev/null || { echo "baseline check: $ref is not in this clone (fetch the full history: git fetch --unshallow)" >&2; exit 1; }
fresh=$(mktemp); trap 'rm -f "$fresh"' EXIT
node tools/gate/make-baseline.mjs "$ref" "$fresh" 2> /dev/null
diff -u test/gate/baseline-6c235c4p.txt "$fresh" > /dev/null || { diff -u test/gate/baseline-6c235c4p.txt "$fresh" | head -40 >&2; echo "the committed baseline differs from make-baseline.mjs at $ref" >&2; exit 1; }
n=$(wc -l < test/gate/baseline-6c235c4p.txt)
(( n >= 1300 )) || { echo "baseline has only $n names" >&2; exit 1; }
echo "selftest ok (baseline $n names, identical to a fresh one from $ref)"
