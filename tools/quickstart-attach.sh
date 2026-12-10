#!/usr/bin/env bash
# Builds the quickstart bundle for a published release and attaches observability-quickstart-<version>.zip and its .sha256 to it (GH_TOKEN needed):
#   bash tools/quickstart-attach.sh <version> <tag> [<source-checkout>]
# Used by release.yml (the checkout is the tag's) and quickstart-asset.yml (the checkout of the tag is src).
set -euo pipefail
version="${1:?usage: quickstart-attach.sh <version> <tag> [<source-checkout>]}"; tag="${2:?}"; from="${3:-.}"
bash tools/quickstart-bundle.test.sh "$from"
bash tools/quickstart-bundle.sh "$version" bundle "$from"
zip="observability-quickstart-$version.zip"
(cd bundle && zip -qr "../$zip" .)
sha256sum "$zip" > "$zip.sha256"
gh release upload "$tag" "$zip" "$zip.sha256" --clobber --repo "$GITHUB_REPOSITORY"
