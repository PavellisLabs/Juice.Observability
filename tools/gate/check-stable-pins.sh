#!/usr/bin/env bash
# A stable release carries no prerelease (W-34; core 2.0 M6). Fails a stable api-/console- tag when anything the release is built from is a
# prerelease or can't be read as a plain version:
#   tools/gate/check-stable-pins.sh <tag> [repo root]
# Checked: every Version / VersionOverride in a props, targets or csproj file, a $(Property) by every value the repo gives it (a value set
# only for builds without CI is not shipped; a label-free float 1.* or 1.2.* passes, W-34); every @juice-js/* dependency in the package.json files under console/ (exact, ^ or ~ of a
# plain X.Y.Z only, each side of a || alike; a dist-tag, a range with a label, or a url spec fails); and the resolved
# @juice-js/* versions in console/package-lock.json. A prerelease tag (api-2.0.0-rc.1) passes unchecked.
# Exit 0 clean, 1 a pin is not stable (each named), 2 a tag that is not api-X.Y.Z[-label] or console-X.Y.Z[-label].
exec node "$(dirname "$0")/check-stable-pins.mjs" "$@"
