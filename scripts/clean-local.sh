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
# Windows legs (release/windows/vA.B.C.local-build markers and vA.B.C.leg files, also --remote and
# fallback ones): when the Windows VM passes vm-release.sh's light clean check, frees each older such tag
# and vX.Y.Z in the VM (vm-release.sh clean: its trees and the variant bin/obj; the NuGet cache stays),
# and deletes an older tag's .local-build, .local-build.log, .leg and .leg.status only after its clean
# succeeded (vX.Y.Z's stay). When the VM part is skipped (says why) or a tag's clean fails, that tag's
# files stay, so the next run retries it.
# ECHODIAR_SKIP_VM_CLEAN=<reason> skips the VM part (e.g. another session holds the Windows VM).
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

# vA.B.C as one number, to order tags (each part at most 65535, as vm-release.sh checks).
tag_num() {
  [[ "$1" =~ ^v([0-9]{1,5})\.([0-9]{1,5})\.([0-9]{1,5})$ ]] || return 1
  echo $(( (10#${BASH_REMATCH[1]} * 65536 + 10#${BASH_REMATCH[2]}) * 65536 + 10#${BASH_REMATCH[3]} ))
}
release_num="$(tag_num "$TAG")"
older=()
shopt -s nullglob
for m in release/windows/v*.local-build release/windows/v*.leg; do
  t="${m#release/windows/}"
  t="${t%.local-build}"
  t="${t%.leg}"
  n="$(tag_num "$t")" || continue
  (( n < release_num )) || continue
  [[ " ${older[*]-} " == *" $t "* ]] || older+=("$t")
done
shopt -u nullglob
# The light check (no disk or key checks): cleanup still runs when the VM's disk is nearly full.
skipped=""
if [ -n "${ECHODIAR_SKIP_VM_CLEAN:-}" ]; then
  skipped="$ECHODIAR_SKIP_VM_CLEAN"
elif reason="$(windows/scripts/vm-release.sh clean-ready 2>&1 >/dev/null)"; then
  for t in ${older[@]+"${older[@]}"} "$TAG"; do
    if ! windows/scripts/vm-release.sh clean "$t"; then
      echo "warning: VM cleanup of $t failed: kept its release/windows/$t.* files for the next run" >&2
    elif [[ "$t" != "$TAG" ]]; then
      echo "delete release/windows/$t.local-build (and its .local-build.log, .leg, .leg.status)"
      rm -f "release/windows/$t.local-build" "release/windows/$t.local-build.log" "release/windows/$t.leg" \
        "release/windows/$t.leg.status"
    fi
  done
else
  reason="${reason##*not ready: }"
  skipped="${reason:-unknown}"
fi
if [ -n "$skipped" ]; then
  if (( ${#older[@]} > 0 )); then
    echo "VM cleanup skipped: $skipped (kept the release/windows/ files of ${older[*]} for the next run)"
  else
    echo "VM cleanup skipped: $skipped"
  fi
fi
