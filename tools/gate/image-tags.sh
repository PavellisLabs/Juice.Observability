#!/usr/bin/env bash
# The tags of a core image (W-34), from the version being released and the stable versions already on ghcr:
#   tools/gate/image-tags.sh <version> [<stable versions on ghcr>...]
# A prerelease (2.0.0-rc.1) gets only its exact version. A stable version gets X.Y.Z, and also:
#   X.Y     unless a newer stable version of the same X.Y exists;
#   X       unless a newer stable version of the same X exists;
#   latest  unless a newer stable version exists at all.
# so a rerun of an old release, or a patch to an older line, can never move a tag back. The versions on ghcr may be one argument per
# version, or one argument holding several separated by spaces or newlines (what a registry listing gives). Prerelease entries and an
# empty list are fine; a malformed entry stops the script (a listing that can't be read must not mean "nothing newer").
# Prints the tags on one line, space separated. Exit 2 for a version that is not a canonical X.Y.Z[-pre]: no "v", no prefix, no build
# metadata, no surrounding space, no leading zeros.
set -euo pipefail
set -f   # no globbing of the version list
LC_ALL=C
export LC_ALL

# Canonical SemVer 2 without build metadata (the release workflow's tag rule, with leading zeros refused too).
num='(0|[1-9][0-9]*)'
pre='(-([0-9A-Za-z-]+)(\.[0-9A-Za-z-]+)*)?'
semver="^${num}\\.${num}\\.${num}${pre}\$"

version=${1-}
[[ -n "$version" ]] || { echo "usage: image-tags.sh <version> [stable versions on ghcr...]" >&2; exit 2; }
shift
# $'...' keeps a trailing newline or CR in the match: the regex refuses it.
if ! [[ "$version" =~ $semver ]] || [[ "$version" == *$'\n'* ]]; then
  echo "image-tags: '$version' is not a version of the form X.Y.Z or X.Y.Z-label (no v, no prefix, no +metadata, no spaces)" >&2; exit 2
fi
if [[ "$version" == *-* ]]; then echo "$version"; exit 0; fi

IFS='.' read -r maj min pat <<< "$version"
newer_in() {   # newer_in <prefix>: is there a stable version on ghcr starting with <prefix> that is above this one?
  local v
  for v in "${stable[@]}"; do
    [[ "$v" == "$1"* ]] || continue
    [[ "$v" == "$version" ]] && continue
    [[ "$(printf '%s\n%s\n' "$v" "$version" | sort -V | tail -1)" == "$v" ]] && return 0
  done
  return 1
}

stable=()
for arg in "$@"; do
  for v in $arg; do
    [[ "$v" =~ $semver ]] || { echo "image-tags: '$v' in the list of versions on ghcr is not a version" >&2; exit 2; }
    [[ "$v" == *-* ]] || stable+=("$v")
  done
done

tags=("$version")
newer_in "$maj.$min." || tags+=("$maj.$min")
newer_in "$maj." || tags+=("$maj")
newer_in "" || tags+=(latest)
echo "${tags[*]}"
