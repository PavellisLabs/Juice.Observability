#!/usr/bin/env bash
# `npm publish --tag <dist-tag>` in the current package folder, published again after 30 s and then 90 s if npm fails it with
# TLOG_CREATE_ENTRY_ERROR. Any other failure fails at once; a version already on npm is not published again.
#
# Why: when Rekor is slow, npm's provenance upload times out after landing, and its retry gets a 409 that npm treats as fatal
# (sigstore/sigstore-js #1708, #1709). npm signs before it uploads, so nothing reached npm and the same version can go again.
set -uo pipefail

tag=$1
name=$(node -p "require('./package.json').name")
version=$(node -p "require('./package.json').version")
log=$(mktemp); trap 'rm -f "$log"' EXIT

for wait in ${PUBLISH_RETRY_WAITS:-30 90} -; do
  npm publish --tag "$tag" 2>&1 | tee "$log"
  status=${PIPESTATUS[0]}
  [ "$status" -eq 0 ] && exit 0
  [ "$wait" != - ] && grep -q TLOG_CREATE_ENTRY_ERROR "$log" || exit "$status"
  echo "::warning::$name@$version: npm could not record provenance (TLOG_CREATE_ENTRY_ERROR); publishing it again in ${wait}s"
  sleep "$wait"
  if [ -n "$(npm view "$name@$version" version 2>/dev/null)" ]; then echo "$name@$version is on npm"; exit 0; fi
done
