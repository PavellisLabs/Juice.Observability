#!/usr/bin/env bash
# Whether the image job may reuse an exact-version image that is already on ghcr (a rerun of the same tag), or must build (W-34):
#   tools/gate/image-reuse.sh <image> <digest of <image>:<version>, or empty if there is none>
# Prints "build" for no digest. For a digest it prints "reuse" only if the digest ALREADY verifies, keyless, against this workflow's identity and this run's
# commit (cosign --certificate-github-workflow-sha), and its GitHub provenance attestation verifies too. Anything else exits 1 and signs nothing:
# a tag that exists without that proof (pushed by another workflow, a dev branch run or by hand, with whatever labels it likes) is never blessed,
# overwritten or given the other tags. This script never signs. To recover from a failed first run, the owner deletes the version on ghcr.
# env: GITHUB_SHA, OIDC_ISSUER, IDENTITY_REGEX (the job's), REPO (default PavellisLabs/Juice.Observability), COSIGN and GH (the tools, for the tests)
set -uo pipefail
image=${1:-}; digest=${2:-}
[[ -n "$image" ]] || { echo "usage: image-reuse.sh <image> <digest>" >&2; exit 2; }
if [[ -z "$digest" ]]; then echo build; exit 0; fi
[[ "$digest" =~ ^sha256:[0-9a-f]{64}$ ]] || { echo "image-reuse: '$digest' is not a digest" >&2; exit 2; }
: "${GITHUB_SHA:?}" "${OIDC_ISSUER:?}" "${IDENTITY_REGEX:?}"
cosign=${COSIGN:-cosign}; gh=${GH:-gh}; repo=${REPO:-PavellisLabs/Juice.Observability}
refuse() { echo "::error::$image@$digest exists but was not signed by this workflow at commit $GITHUB_SHA ($1). It is not blessed, signed or retagged; if it is yours to discard, delete that version on ghcr and run again." >&2; exit 1; }
"$cosign" verify "$image@$digest" --certificate-oidc-issuer "$OIDC_ISSUER" --certificate-identity-regexp "$IDENTITY_REGEX" \
  --certificate-github-workflow-sha "$GITHUB_SHA" >/dev/null 2>&1 || refuse "no valid signature for this identity and commit"
"$gh" attestation verify "oci://$image@$digest" --repo "$repo" --signer-workflow "$repo/.github/workflows/release.yml" >/dev/null 2>&1 \
  || refuse "no valid provenance attestation"
echo reuse
