#!/usr/bin/env bash
#
# clean-local.sh - After a release, delete this Mac's orphan EchoDiar builds.
#
# Refuses unless vX.Y.Z is the latest v* tag and fully shipped: the GitHub Release is published
# (not a draft) with the four Windows assets, and the appcast on origin/main has the vX.Y.Z item.
# Until then a rerun (Resume in the /cf-ship guide) may still need the files. Then it deletes:
#   - release/windows/v*/ folders other than release/windows/vX.Y.Z/ (older releases' Windows
#     downloads; Resume only ever looks at the latest tag)
#   - release/appcast-archives/ and release/download/ (publish-appcast.sh's working copies)
# It keeps the *.store-submitted markers, release/windows/screenshots/, the windows-v*-dev
# folders, the whole release/windows/vX.Y.Z/ (its store/ bundle may still be uploaded by hand),
# release/export/, release/DerivedData-x86_64/ and the xcarchives.
#
# Usage:
#   scripts/clean-local.sh X.Y.Z
#
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"
GH_REPO="Coprimal/EchoDiar"

VERSION="${1:-}"
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "usage: scripts/clean-local.sh X.Y.Z" >&2; exit 1; }
TAG="v$VERSION"

[[ "$(gh release view "$TAG" --repo "$GH_REPO" --json isDraft --jq .isDraft 2>/dev/null)" == false ]] \
  || { echo "error: $TAG is not published on GitHub yet: its builds may still be needed" >&2; exit 1; }
git fetch -q origin main
[[ "$(git describe --tags --abbrev=0 --match 'v[0-9]*' origin/main)" == "$TAG" ]] \
  || { echo "error: $TAG is not the latest release tag: a newer release's builds may still be needed" >&2; exit 1; }
git show origin/main:appcast.xml 2>/dev/null | grep -qF "/$TAG/" \
  || { echo "error: the appcast on origin/main has no $TAG item yet: its builds may still be needed" >&2; exit 1; }
ASSETS="$(gh release view "$TAG" --repo "$GH_REPO" --json assets --jq '.assets[].name')"
[[ "$(grep -cxF -e "EchoDiar_$VERSION.0.msixbundle" -e EchoDiar.appinstaller -e EchoDiar.cer \
  -e SHA256SUMS-windows.txt <<<"$ASSETS" || true)" == 4 ]] \
  || { echo "error: $TAG lacks Windows assets: finish Windows first (its download may still be needed)" >&2; exit 1; }

before="$(du -sk release 2>/dev/null | cut -f1)"
shopt -s nullglob
for d in release/windows/v*/ release/appcast-archives/ release/download/; do
  d="${d%/}"
  [[ -d "$d" && "$d" != "release/windows/$TAG" ]] || continue
  echo "delete $d ($(du -sh "$d" | cut -f1))"
  rm -rf "$d"
done
shopt -u nullglob
echo "release: $((${before:-0} / 1024)) MB -> $(($(du -sk release | cut -f1) / 1024)) MB (kept release/windows/$TAG, release/export)"
