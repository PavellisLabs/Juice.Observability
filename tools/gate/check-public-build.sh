#!/usr/bin/env bash
# Gate 1's precondition (W-34): the core builds with no secret, so it may read nuget.org only and pin no prerelease. First step of build.yml's
# public-build job, so a build that could never restore says why instead of failing on a 401 from a feed it should not use:
#   tools/gate/check-public-build.sh [repo root]
# Exit 0 clean; 1 with a message naming each source and pin that needs a token (today: the Juice.Notifications alphas on GitHub Packages,
# until Notifications 0.2.0 is stable and the pin PR lands: owner action O1); 2 bad input.
set -uo pipefail
root=${1:-.}
[[ -f "$root/nuget.config" ]] || { echo "no nuget.config in $root" >&2; exit 2; }
problems=0
# Every package source (not a mapping): the value of each <add key=".." value="..">, whatever the case and the line breaks.
sources=$(tr -d '\r' < "$root/nuget.config" | tr '\n' ' ' | grep -oiE '<add[^>]*value="https?://[^"]*"' | sed -E 's/.*value="([^"]*)".*/\1/')
while IFS= read -r s; do
  [[ -z "$s" ]] && continue
  if [[ "${s,,}" != https://api.nuget.org/* ]]; then echo "nuget.config lists $s: a source that needs a token" >&2; problems=$((problems + 1)); fi
done <<< "$sources"
here="$(cd "$(dirname "$0")" && pwd)"
if ! bash "$here/check-stable-pins.sh" api-0.0.0 "$root" 2> >(sed 's/^/pin: /' >&2) >/dev/null; then problems=$((problems + 1)); fi
if (( problems )); then
  echo "::error::public-build can't pass yet: the core pins prerelease packages (the Juice.Notifications alphas) that only GitHub Packages serves. It needs Juice.Notifications 0.2.0 stable on nuget.org and npm (owner action O1), then the pin PR that sets the stable versions and removes the github source from nuget.config." >&2
  exit 1
fi
echo "public-build precondition met: nuget.org only, every pin stable"
