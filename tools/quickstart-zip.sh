#!/usr/bin/env bash
# Builds and checks the quickstart bundle as observability-quickstart-<version>.zip and its .sha256, in the current directory:
#   bash tools/quickstart-zip.sh <version> [<source-checkout>]
# Used by release.yml (the checkout is the tag's) and quickstart-asset.yml (the checkout of the tag is src), which attest the zip and attach both files.
set -euo pipefail
version="${1:?usage: quickstart-zip.sh <version> [<source-checkout>]}"; from="${2:-.}"
bash tools/quickstart-bundle.test.sh "$from"
bash tools/quickstart-bundle.sh "$version" bundle "$from"
zip="observability-quickstart-$version.zip"
(cd bundle && zip -qr "../$zip" .)
sha256sum "$zip" > "$zip.sha256"
