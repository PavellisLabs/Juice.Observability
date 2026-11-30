#!/usr/bin/env bash
# Fixtures for the gate scripts of this folder (check-stable-pins, image-tags, parity-union, moved-residue), plus the checks that need no fixture:
# the real tree passes the residue scan, and the baseline is present and not trimmed. Exit 0 = all good.
set -euo pipefail
cd "$(dirname "$0")/../.."
node --test tools/gate/*.test.mjs
bash tools/gate/moved-residue.sh .
n=$(wc -l < test/gate/baseline-6c235c4p.txt)
(( n >= 1300 )) || { echo "baseline has only $n names: it is made once at 6c235c4^ and never trimmed" >&2; exit 1; }
echo "selftest ok (baseline $n names)"
