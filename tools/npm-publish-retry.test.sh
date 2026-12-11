#!/usr/bin/env bash
# npm-publish-retry.sh against a fake npm: TLOG_CREATE_ENTRY_ERROR publishes again (at most twice more), other failures fail at
# once, and a version already on npm is not published again.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
dir="$(mktemp -d)"; trap 'rm -rf "$dir"' EXIT
mkdir -p "$dir/bin" "$dir/pkg"
printf '{"name":"@juice-js/observability","version":"2.2.0-alpha.900"}\n' > "$dir/pkg/package.json"
# FAKE_PUBLISH: the publish outcomes in order (ok, tlog, other); FAKE_ON_NPM=1: npm view finds the version. Calls go to calls.
cat > "$dir/bin/npm" <<'EOF'
#!/usr/bin/env bash
echo "$1" >> "$FAKE_DIR/calls"
if [ "$1" = view ]; then [ "${FAKE_ON_NPM:-}" = 1 ] && echo 2.2.0-alpha.900; exit 0; fi
n=$(grep -c publish "$FAKE_DIR/calls"); outcome=$(echo "$FAKE_PUBLISH" | cut -d' ' -f"$n")
case "$outcome" in ok) exit 0 ;; tlog) echo "npm ERR! code TLOG_CREATE_ENTRY_ERROR"; exit 1 ;; *) echo "npm ERR! code E403"; exit 1 ;; esac
EOF
chmod +x "$dir/bin/npm"

# case <name> <expected status> <expected calls> <FAKE_PUBLISH> [FAKE_ON_NPM]
case_() {
  rm -f "$dir/calls"
  status=0
  (cd "$dir/pkg" && PATH="$dir/bin:$PATH" FAKE_DIR="$dir" FAKE_PUBLISH="$4" FAKE_ON_NPM="${5:-}" PUBLISH_RETRY_WAITS="0 0" \
    bash "$root/tools/npm-publish-retry.sh" alpha > /dev/null) || status=$?
  calls=$(tr '\n' ' ' < "$dir/calls" | sed 's/ $//')
  [ "$status" = "$2" ] && [ "$calls" = "$3" ] || { echo "FAIL $1: status $status, calls '$calls'" >&2; exit 1; }
  echo "ok $1"
}
case_ 'success is not retried'                 0 'publish'                                 'ok'
case_ 'another failure fails at once'          1 'publish'                                 'other'
case_ 'TLOG publishes again'                   0 'publish view publish'                    'tlog ok'
case_ 'a version already on npm is skipped'    0 'publish view'                            'tlog' 1
case_ 'gives up after two more attempts'       1 'publish view publish view publish'       'tlog tlog tlog'
case_ 'a later non-TLOG failure stops'         1 'publish view publish'                    'tlog other'
