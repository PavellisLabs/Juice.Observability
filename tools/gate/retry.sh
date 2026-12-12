#!/usr/bin/env bash
# Runs a command up to three times, 30 s then 60 s apart, and fails only when all three do: a sigstore or registry hiccup (a Fulcio/Rekor 502)
# is not a failed release. tools/gate/retry.sh <command> [args...]. Exits with the last attempt's status. RETRY_SLEEP (default 30) scales the waits.
set -u
for i in 1 2 3; do
  "$@" && exit 0
  status=$?
  (( i < 3 )) || break
  wait=$(( i * ${RETRY_SLEEP:-30} ))
  echo "::warning::$1 failed (exit $status, attempt $i of 3); trying again in ${wait}s" >&2
  sleep "$wait"
done
exit "$status"
