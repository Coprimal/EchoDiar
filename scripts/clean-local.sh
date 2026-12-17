#!/usr/bin/env bash
#
# clean-local.sh - After a release, delete this Mac's orphan EchoDiar builds.
#
# Refuses unless vX.Y.Z is the latest v* tag and fully shipped: the GitHub Release is published
# (not a draft) with the five Linux assets, the appcast on origin/main has the vX.Y.Z item, and the marker
# release/windows/vX.Y.Z.checked (written by windows/scripts/release.sh --attach) names the tag's commit. The
# Linux assets don't count when the tag has no Linux app (no scripts/linux-leg.sh in it) or was shipped with
# --no-linux (release/linux/vX.Y.Z.no-linux); the marker, when it has no Windows app. Windows ships through
# the Microsoft Store: the release has no Windows asset.
# Until then a rerun (Resume in the /cf-ship guide) may still need the files. Then it deletes:
#   - release/windows/v*/ folders other than release/windows/vX.Y.Z/ (older releases' Windows
#     downloads; Resume only ever looks at the latest tag)
#   - release/appcast-archives/ and release/download/ (publish-appcast.sh's working copies)
# It keeps the *.store-submitted and *.checked markers, release/windows/screenshots/, the windows-v*-dev
# folders, the whole release/windows/vX.Y.Z/ (its store/ bundle may still be uploaded by hand),
# release/export/, release/DerivedData-x86_64/ and the xcarchives.
# Windows legs (release/windows/vA.B.C.local-build markers and vA.B.C.leg files, also --remote and
# fallback ones): when the Windows VM passes vm-release.sh's light clean check, frees each older such tag
# and vX.Y.Z in the VM (vm-release.sh clean: its trees and the variant bin/obj; the NuGet cache stays),
# and deletes an older tag's .local-build, .local-build.log, .leg and .leg.status only after its clean
# succeeded (vX.Y.Z's stay). When the VM part is skipped (says why) or a tag's clean fails, that tag's
# files stay, so the next run retries it.
# ECHODIAR_SKIP_VM_CLEAN=<reason> skips the VM part (e.g. another session holds the Windows VM).
# Linux: takes the Linux lock (session clean-vX.Y.Z) and releases it at the end, also on a failure. Under it:
#   - deletes the older tags' release/linux/vA.B.C.leg* and .packages, build logs ($OUT/logs/vA.B.C.build.log) and packages
#     ($OUT/release/vA.B.C/), and the published apps ($OUT/publish/linux-*/; $OUT: buildvm.sh's folder on the SSD)
#   - empties the build output in both Linux build VMs (buildvm.sh <arch> clean; its caches stay)
# It keeps vX.Y.Z's files, every *.no-linux marker and the test builds ($OUT/release/test-*). When another
# session holds the lock it may use these files, so the whole Linux part is skipped (says so).
# ECHODIAR_SKIP_LINUX_VM_CLEAN=1 skips the Linux build VMs only. ECHODIAR_LINUX_LEG_OUT overrides $OUT (for
# tests, as in linux-leg.sh).
#
# Usage:
#   scripts/clean-local.sh X.Y.Z
#
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"
GH_REPO="Coprimal/EchoDiar"
OUT="${ECHODIAR_LINUX_LEG_OUT:-/Volumes/Thi2TB/vmpal-build/EchoDiar}" # keep equal to buildvm.sh

VERSION="${1:-}"
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "usage: scripts/clean-local.sh X.Y.Z" >&2; exit 1; }
TAG="v$VERSION"
# Files below $OUT are deleted: an absolute folder on a mounted disk, or anywhere for the override.
[[ "$OUT" == /?* && "/$OUT/" != */../* && ( "$OUT" == /Volumes/?*/?* || -n "${ECHODIAR_LINUX_LEG_OUT:-}" ) ]] \
  || { echo "error: refusing to clean the Linux build folder '$OUT'" >&2; exit 1; }

[[ "$(gh release view "$TAG" --repo "$GH_REPO" --json isDraft --jq .isDraft 2>/dev/null)" == false ]] \
  || { echo "error: $TAG is not published on GitHub yet: its builds may still be needed" >&2; exit 1; }
git fetch -q origin main
[[ "$(git describe --tags --abbrev=0 --match 'v[0-9]*' origin/main)" == "$TAG" ]] \
  || { echo "error: $TAG is not the latest release tag: a newer release's builds may still be needed" >&2; exit 1; }
git show origin/main:appcast.xml 2>/dev/null | grep -qF "/$TAG/" \
  || { echo "error: the appcast on origin/main has no $TAG item yet: its builds may still be needed" >&2; exit 1; }
if git cat-file -e "$TAG:windows/src/EchoDiar.App/EchoDiar.App.csproj" 2>/dev/null; then
  tag_sha="$(git rev-parse -q --verify "refs/tags/$TAG^{commit}" || true)"
  [[ -n "$tag_sha" && "$(head -n 1 "release/windows/$TAG.checked" 2>/dev/null || true)" == "$tag_sha" ]] \
    || { echo "error: the Windows build of $TAG is not checked: finish Windows first (windows/scripts/release.sh --attach $TAG --yes)" >&2; exit 1; }
fi
ASSETS="$(gh release view "$TAG" --repo "$GH_REPO" --json assets --jq '.assets[].name')"
if git cat-file -e "$TAG:scripts/linux-leg.sh" 2>/dev/null && [[ ! -f "release/linux/$TAG.no-linux" ]]; then
  [[ "$(grep -cxF -e "EchoDiar-$VERSION-x86_64.AppImage" -e "EchoDiar-$VERSION-aarch64.AppImage" \
    -e "echodiar_${VERSION}_amd64.deb" -e "echodiar_${VERSION}_arm64.deb" -e SHA256SUMS-linux.txt \
    <<<"$ASSETS" || true)" == 5 ]] \
    || { echo "error: $TAG lacks Linux assets: finish Linux first (linux/scripts/release.sh --attach $TAG --yes)" >&2; exit 1; }
fi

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

# Linux. The lock comes first: another session may be building into $OUT, or testing a build from it.
export ECHODIAR_SESSION="clean-$TAG"
if [ ! -d "$OUT" ]; then
  echo "Linux build VMs: not cleaned (no $OUT: is the SSD mounted?)"
elif ! lock="$(linux/scripts/vmlock.sh acquire "clean-local $TAG" 2>&1)"; then
  echo "Linux build VMs: not cleaned (${lock/#linux lock held: /lock held by })"
  echo "  kept for the next run: the older tags' files in release/linux/ and $OUT, and $OUT/publish/linux-*"
else
  trap 'linux/scripts/vmlock.sh release || echo "warning: vmlock.sh release failed (see above)" >&2' EXIT
  trap 'exit 130' INT
  trap 'exit 143' HUP TERM
  shopt -s nullglob
  for f in release/linux/v*.leg* release/linux/v*.packages "$OUT"/logs/v*.build.log "$OUT"/release/v* "$OUT"/publish/linux-*; do
    if [[ "$f" != "$OUT"/publish/* ]]; then
      t="${f##*/}"
      t="${t%%.leg*}"
      t="${t%.packages}"
      n="$(tag_num "${t%.build.log}")" || continue
      (( n < release_num )) || continue
    fi
    echo "delete $f ($(du -sh "$f" | cut -f1))"
    rm -rf "${f:?}"
  done
  shopt -u nullglob
  if [ -n "${ECHODIAR_SKIP_LINUX_VM_CLEAN:-}" ]; then
    echo "Linux build VMs: not cleaned (ECHODIAR_SKIP_LINUX_VM_CLEAN is set)"
  else
    for arch in arm64 amd64; do
      linux/scripts/buildvm.sh "$arch" clean || echo "warning: Linux build VM ($arch) not cleaned" >&2
    done
  fi
fi
