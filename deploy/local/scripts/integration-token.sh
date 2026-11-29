#!/usr/bin/env bash
# Issues and revokes the OTLP tokens of integration instances (E12, W-27). The Collector's integration receiver (port 4320) accepts only
# the tokens in secrets/integration-otlp-tokens and takes the instance and kind of every record from the token it was sent with.
#   scripts/integration-token.sh issue <pluginKey> <instanceId>   print a new token once and add it to the file
#   scripts/integration-token.sh revoke <instanceId>              remove every token of the instance
#   scripts/integration-token.sh list                             the instances that hold a token (never the tokens)
# Token format: jit_<pluginKey>_<instanceId>_<64 hex>. The plugin key (e.g. sample.jobs) has no underscore, so the parts split
# unambiguously; the instance Id is the 32 hex digits of the instance's Id (no hyphens), as the Console shows it.
# A change takes effect after the Collector restarts: docker compose restart otel-collector (and otel-collector-test with --profile test).
# Rotate: issue a new token, restart the Collector, move the plugin's host to it, then delete the old line by hand (revoke removes every
# token of the instance, so revoke and issue again if a short gap is fine).
set -euo pipefail
cd "$(dirname "$0")/.."
export MSYS_NO_PATHCONV=1

file=secrets/integration-otlp-tokens
key_pattern='^[a-z][a-z0-9.-]{0,62}$'
id_pattern='^[0-9a-f]{32}$'

usage() { echo "usage: scripts/integration-token.sh issue <pluginKey> <instanceId> | revoke <instanceId> | list | init" >&2; exit 1; }
[[ $# -ge 1 ]] || usage

# The file's first line is a placeholder with no token's shape, so it is never empty. The Collector's authenticator accepts every line as a credential,
# so the placeholder must be a secret of this deployment (random, never a fixed public string): anyone who knew it could get past authentication on the
# integration receiver. It yields no identity, so its records are dropped.
placeholder() { echo "placeholder-$(openssl rand -hex 32) (no integration token yet; scripts/integration-token.sh issue adds real ones)"; }
old_placeholder='^no-integration-token-has-been-issued'

if [[ "$1" == init ]]; then
  # Called by init.sh (safe to repeat). Creates the file, or replaces the fixed placeholder an earlier version wrote, in place (cat, not mv), so the
  # container's bind mount keeps seeing it. Issued tokens are kept.
  mkdir -p "$(dirname "$file")"
  # Docker makes an empty directory of a missing bind-mount file when a stack comes up before init ran: replaced by the file (never with content in it).
  if [[ -d $file ]]; then
    rmdir "$file" 2>/dev/null || { echo "$file is a directory with content: remove it, then run this again" >&2; exit 1; }
    echo "removed the empty directory Docker made at $file"
  fi
  if [[ ! -f $file ]]; then
    placeholder > "$file"
    echo "wrote $file"
  elif grep -q "$old_placeholder" "$file"; then
    next=$(mktemp)
    { placeholder; grep -v "$old_placeholder" "$file" || true; } > "$next"
    cat "$next" > "$file"
    rm -f "$next"
    echo "replaced the fixed placeholder in $file (restart the Collector)"
  fi
  exit 0
fi

[[ -f $file ]] || { echo "$file is missing: run scripts/init.sh" >&2; exit 1; }

case "$1" in
  issue)
    [[ $# -eq 3 ]] || usage
    plugin=$2
    instance=${3//-/}
    instance=$(echo "$instance" | tr 'A-F' 'a-f')
    [[ "$plugin" =~ $key_pattern ]] || { echo "invalid plugin key: $plugin" >&2; exit 1; }
    [[ "$instance" =~ $id_pattern ]] || { echo "invalid instance Id (32 hex digits expected)" >&2; exit 1; }
    token="jit_${plugin}_${instance}_$(openssl rand -hex 32)"
    # A hand-edited file may lack its last newline: end the line first, so two tokens don't share one.
    [[ -n "$(tail -c1 "$file")" ]] && echo >> "$file"
    # Appended in place, so the container's bind mount (one inode) sees it.
    echo "$token integration:$plugin:$instance" >> "$file"
    echo "$token"
    echo "issued for $plugin $instance; restart the Collector to apply (this token is not shown again)" >&2
    ;;
  revoke)
    [[ $# -eq 2 ]] || usage
    instance=$(echo "${2//-/}" | tr 'A-F' 'a-f')
    [[ "$instance" =~ $id_pattern ]] || { echo "invalid instance Id (32 hex digits expected)" >&2; exit 1; }
    kept=$(mktemp)
    trap 'rm -f "$kept"' EXIT
    # Lines whose token names the instance are removed; everything else, comments and the placeholder included, is kept.
    grep -Ev "^jit_[a-z][a-z0-9.-]*_${instance}_[0-9a-f]{64}( |$)" "$file" > "$kept" || true
    removed=$(( $(wc -l < "$file") - $(wc -l < "$kept") ))
    # Rewritten in place (cat, not mv): a replaced file would leave the container's bind mount on the old one.
    cat "$kept" > "$file"
    echo "revoked $removed token(s) of $instance; restart the Collector to apply" >&2
    ;;
  list)
    # The instance and plugin only: never the secret part.
    sed -nE 's/^jit_([a-z][a-z0-9.-]*)_([0-9a-f]{32})_[0-9a-f]{64}.*/\1 \2/p' "$file"
    ;;
  *) usage ;;
esac
