#!/usr/bin/env bash
# The journeys a run-all.sh summary shows as passed, as a parity list for parity-union.sh: "journey:<name><TAB><repo>".
#   tools/gate/journeys-to-parity.sh <summary.txt> <repo>
# Only a line "<name> exit=0 (...)" counts; exit=skipped, exit=missing or any other code does not.
set -euo pipefail
[[ -f "${1:-}" && -n "${2:-}" ]] || { echo "usage: journeys-to-parity.sh <summary.txt> <repo>" >&2; exit 2; }
tr -d '\r' < "$1" | awk -v repo="$2" '$2 == "exit=0" && $1 ~ /^[A-Za-z0-9._/-]+$/ && $1 != "verify.sh" { printf "journey:%s\t%s\n", $1, repo }'
