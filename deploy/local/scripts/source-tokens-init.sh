#!/bin/sh
# Prepares the app token volume (ZT-1 G2, docs/telemetry-sources.md), run by the source-tokens-init service each time it starts.
# The platform API (JUICE_UID) writes the file; the Collectors (group 10001) read it, through the folder's group (setgid).
# It keeps the per-source tokens already there and copies in secrets/otlp-tokens while shared tokens are allowed, so a Collector started
# without the API still accepts them. The API rewrites the file within a minute of starting.
set -e
d=/source-tokens
f=$d/otlp-tokens
chown "$JUICE_UID:10001" $d
chmod 2750 $d
{
  grep -E '^jot_' $f 2>/dev/null || true
  if [ "$ALLOW_LEGACY" = true ]; then cat /legacy/otlp-tokens; fi
} > $d/.init
# Never empty: an empty file isn't an empty list to the Collector. One random line nobody knows.
[ -s $d/.init ] || od -An -N32 -tx1 /dev/urandom | tr -d ' \n' > $d/.init
chown "$JUICE_UID:10001" $d/.init
chmod 640 $d/.init
# In place when it exists, so a Collector already running keeps watching the same file (#334).
if [ -f $f ]; then cat $d/.init > $f && rm $d/.init; else mv $d/.init $f; fi
