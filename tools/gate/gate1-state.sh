#!/usr/bin/env bash
# Where Gate 1 (the build with no secret, W-34) stands: prints "ready" when every pin is stable (so the no-secret restore can reach everything), or
# "pending" when a prerelease pin remains (today: the Juice.Notifications alphas on GitHub Packages, owner item O1). Always exits 0; the reasons go to stderr.
#   tools/gate/gate1-state.sh [repo root]
# build.yml's public-build job passes with a warning while it is pending and does the real build once it is ready; release.yml refuses a stable
# api tag unless it is ready and the build passes. Decided by check-stable-pins, so the two can't disagree.
here="$(cd "$(dirname "$0")" && pwd)"
if reasons=$(bash "$here/check-stable-pins.sh" api-0.0.0 "${1:-.}" 2>&1 >/dev/null); then
  echo ready
else
  grep -v '^::error::' <<< "$reasons" >&2
  echo pending
fi
