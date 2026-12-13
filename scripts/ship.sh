#!/usr/bin/env bash
#
# ship.sh - End-to-end local release: build -> sign -> notarize -> GitHub Release -> appcast
#           -> Homebrew cask -> Windows app attached to the same release -> Microsoft Store step.
#
# Run this AFTER the version-bump commit (project.yml + CHANGELOG.md) is pushed to main.
# It chains the release scripts in six steps with no interactive prompts.
# Before building it requires: branch main, HEAD == origin/main (only pushed commits ship),
# a clean tree of tracked files, gh authenticated, a `## [X.Y.Z]` CHANGELOG.md section,
# no existing tag vX.Y.Z, push rights on the Homebrew tap (TAP_REPO) and the Windows release
# channel set up (release.sh --preflight).
#
# Windows builder: by default scripts/windows-leg.sh start builds the Windows app locally in the Windows
# VM, in the background while macOS builds (step 1), and step 5 signs it there. With --remote, or as the
# automatic fallback (VM not ready, or a local failure before any Windows asset was uploaded), GitHub
# Actions builds it at step 5: windows-release.yml runs only on a dispatch from release.sh --attach,
# never on the tag push. When ship.sh stops early, an EXIT trap ends a local build still running and cleans and
# shuts down the VM when windows-leg.sh started it.
#
# Steps:
#   1. scripts/build-and-notarize.sh - macOS zip + DMG (the local Windows build runs meanwhile)
#   2. scripts/publish-release.sh --yes - tag vX.Y.Z + GitHub Release (macOS assets)
#   3. scripts/publish-appcast.sh - appcast on main; macOS is fully shipped here
#   4. scripts/publish-cask.sh - the Homebrew cask in the tap Coprimal/homebrew-tap; a failure here
#      is reported at the end but does not stop the Windows steps
#   5. scripts/windows-leg.sh finish vX.Y.Z <sha> - wait for the local build and sign it (or fall back
#      to GitHub Actions), then windows/scripts/release.sh --attach vX.Y.Z --yes - the local files, or
#      the dispatched CI run once approved: attach them to the release, commit the feed
#   6. windows/scripts/release.sh --store vX.Y.Z --yes - the same run's Microsoft Store bundle: approve its
#      store-publish job when CI publishes, check the bundle, else print the Partner Center upload steps
#      ("manual Store upload pending"; "Store not set up yet" without the WINDOWS_STORE_* variables;
#      "no Store bundle for this tag" when the run predates them)
# Step 5 can take ~30-60 min on GitHub Actions (CI build + approval): callers should run ship.sh in the
# background. When step 4 fails, re-run scripts/publish-cask.sh X.Y.Z; when step 5 fails, re-run
# windows/scripts/release.sh --attach vX.Y.Z --yes (or /cf-ship Resume) to finish Windows; when step 6
# fails, re-run step 6.
#
# Windows install:
#   Docs : https://echodiar.coprimal.dev/docs.html#install-windows
#   Feed : https://echodiar.coprimal.dev/windows/EchoDiar.appinstaller
#
# Prereqs (one-time - docs/RELEASING.md):
#   - "Developer ID Application" cert in the login Keychain
#   - notarytool credential profile (default "echodiar-notary")
#   - Sparkle EdDSA key (generate_keys --account EchoDiar) + SUPublicEDKey in Info.plist
#   - Xcode 27+ selected (required for the Icon Composer .icon) and xcodegen installed
#   - gh CLI authenticated
#   - Windows release channel: the windows-release-signing environment, its secrets,
#     WINDOWS_PUBLIC_PUBLISHER and windows/packaging/release-cert.sha256 (RELEASING §3.0)
#   - Microsoft Store (optional until set up): the WINDOWS_STORE_* variables, and for CI publishing
#     the windows-store-publish environment and its secrets (RELEASING §3.3)
#
# Usage:
#   scripts/ship.sh
#   scripts/ship.sh --remote        # build Windows on GitHub Actions, not in the Windows VM
#   ECHODIAR_NOTARY_PROFILE=my-profile scripts/ship.sh
#
set -euo pipefail

remote=""
for arg in "$@"; do
  case "$arg" in
    --remote) remote=1 ;;
    *) echo "usage: scripts/ship.sh [--remote]" >&2; exit 64 ;;
  esac
done

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

BRANCH="$(git rev-parse --abbrev-ref HEAD)"
[[ "$BRANCH" == "main" ]] \
  || { echo "error: releases ship from 'main' (you are on '$BRANCH')." >&2; exit 1; }

# Only what is already on origin/main ships: the release commit is pushed before this runs, and
# publish-appcast.sh later pushes on top of HEAD (a stale HEAD would fail after the Release exists).
git fetch -q origin main || { echo "error: git fetch origin main failed" >&2; exit 1; }
if [[ "$(git rev-parse HEAD)" != "$(git rev-parse origin/main)" ]]; then
  echo "error: HEAD ($(git rev-parse --short HEAD)) is not origin/main ($(git rev-parse --short origin/main))." >&2
  echo "       push the release commit (or fast-forward to origin/main), then re-run." >&2
  exit 1
fi

gh auth status >/dev/null 2>&1 || { echo "error: gh is not authenticated - run 'gh auth login'." >&2; exit 1; }

# Step 4 (publish-cask.sh) commits to the Homebrew tap: check push rights now, not after the release is public.
TAP_REPO="${TAP_REPO:-Coprimal/homebrew-tap}"
export TAP_REPO
[[ "$(gh api "repos/$TAP_REPO" --jq .permissions.push 2>/dev/null)" == "true" ]] \
  || { echo "error: gh has no push rights on the Homebrew tap $TAP_REPO (set TAP_REPO, or use an account that can push)." >&2; exit 1; }

# Tracked files only: untracked files are ignored.
if [[ -n "$(git status --porcelain --untracked-files=no)" ]]; then
  echo "error: commit or discard changes to tracked files before building a release" >&2
  exit 1
fi
release_sha="$(git rev-parse HEAD)"

# Version from the committed project.yml (tree is clean, so HEAD == working copy).
VERSION="$(git show HEAD:project.yml \
  | sed -nE 's/^[[:space:]]*MARKETING_VERSION:[[:space:]]*"?([0-9]+\.[0-9]+\.[0-9]+)"?.*/\1/p' \
  | head -1)"
[[ -n "$VERSION" ]] || { echo "error: no MARKETING_VERSION found in project.yml" >&2; exit 1; }

# publish-release.sh needs the release notes: check now, not after a notarization.
grep -qE "^## \[$(sed 's/\./\\./g' <<<"$VERSION")\]" CHANGELOG.md 2>/dev/null \
  || { echo "error: no '## [$VERSION]' section in CHANGELOG.md - add the release notes first." >&2; exit 1; }

# Refuse before building: a re-run must never overwrite release/export/ or spend a notarization.
TAG="v$VERSION"
if git rev-parse -q --verify "refs/tags/$TAG" >/dev/null \
   || git ls-remote --exit-code --tags origin "refs/tags/$TAG" >/dev/null 2>&1; then
  echo "error: tag $TAG already exists; resume with /cf-ship (Resume) or see docs/RELEASING.md (rollback)" >&2
  exit 1
fi

# Step 5 needs the Windows release channel: check it now, not after macOS shipped (read-only).
windows/scripts/release.sh --preflight

# The Windows leg: a local build in the Windows VM from now on, in the background (GitHub Actions with --remote or
# as the fallback). .leg is data: read with awk, never sourced.
LEG="release/windows/$TAG.leg"
leg_value() { awk -v k="$1" 'index($0, k "=") == 1 { print substr($0, length(k) + 2); exit }' "$LEG" 2>/dev/null || true; }

# EXIT trap until step 5's finish: a local build still running is ended (SIGTERM to its process group, never -9;
# this also ends its vmpal exec; only while .leg's pid is still that build, leading that group, not ship.sh's own),
# and the VM is cleaned and shut down when windows-leg.sh started it, whatever the builder (also when the build had
# already ended, or start fell back after booting the VM).
stop_windows_build() {
  local rc=$? pgid pid got own
  [[ -f "$LEG" ]] || exit "$rc"
  if [[ "$(leg_value builder)" == local && ! -f "$LEG.status" ]]; then
    pgid="$(leg_value pgid)"
    pid="$(leg_value pid)"
    echo >&2
    if [[ "$pgid" =~ ^[1-9][0-9]*$ && "$pgid" != 1 && "$pid" =~ ^[1-9][0-9]*$ ]]; then
      got="$(ps -o pgid= -p "$pid" 2>/dev/null | tr -d ' ' || true)"
      own="$(ps -o pgid= -p $$ 2>/dev/null | tr -d ' ' || true)"
      if [[ -z "$got" ]]; then
        :
      elif [[ "$got" == "$pgid" && "$pgid" != "$own" \
            && "$(ps -ww -o command= -p "$pid" 2>/dev/null || true)" == *"windows-leg.sh _build $TAG "* ]]; then
        echo "warning: ending the local Windows build of $TAG (log: release/windows/$TAG.local-build.log)" >&2
        kill -TERM -- "-$pgid" 2>/dev/null || true
        # Up to 10 s for the group to go: clean --stop-vm refuses while a build runs in the VM.
        for _ in 1 2 3 4 5 6 7 8 9 10; do
          kill -0 -- "-$pgid" 2>/dev/null || break
          sleep 1
        done
      else
        echo "warning: pid $pid is not the local Windows build of $TAG (group $pgid): not ending it; check by hand (log: release/windows/$TAG.local-build.log)" >&2
      fi
    else
      echo "warning: no valid pid/pgid in $LEG: end the local Windows build by hand (log: release/windows/$TAG.local-build.log)" >&2
    fi
  fi
  if [[ "$(leg_value started_vm)" == 1 ]]; then
    windows/scripts/vm-release.sh clean "$TAG" --stop-vm \
      || echo "warning: VM cleanup failed: run windows/scripts/vm-release.sh clean $TAG --stop-vm" >&2
  fi
  exit "$rc"
}

scripts/windows-leg.sh start "$TAG" "$release_sha" ${remote:+--remote}
trap stop_windows_build EXIT

ZIP="release/export/EchoDiar-$VERSION.zip"

echo "========================================"
echo "  Shipping EchoDiar v$VERSION"
echo "========================================"
echo

# Step 1 - Build, sign, notarize, DMG (Keychain prompt -> Always Allow)
echo "==> Step 1/6: build + notarize"
mac_start=$SECONDS
scripts/build-and-notarize.sh
mac_secs=$((SECONDS - mac_start))

if [[ "$(git rev-parse HEAD)" != "$release_sha" || -n "$(git status --porcelain --untracked-files=no)" ]]; then
  echo "error: source changed during build; release was not published" >&2
  exit 1
fi

# Step 2 - Tag + GitHub Release (zip + DMG uploaded)
echo "==> Step 2/6: tag + GitHub Release"
scripts/publish-release.sh --yes "$ZIP"

# Step 3 - Generate + commit + push the appcast
echo "==> Step 3/6: appcast"
scripts/publish-appcast.sh "$ZIP"

# Step 4 - Homebrew cask in the tap. macOS is shipped: a failure is reported at the end, Windows still runs.
echo "==> Step 4/6: Homebrew cask"
cask_failed=0
if ! GH_REPO=Coprimal/EchoDiar scripts/publish-cask.sh "$VERSION"; then
  cask_failed=1
  echo "warning: the Homebrew cask was not updated; the Windows steps still run." >&2
fi

# Step 5 - Finish the Windows leg (wait + sign the local build, or fall back to CI), then attach its files to the
# release (a CI run is dispatched and approved first) and commit the feed
case "$(leg_value builder)" in
  local) echo "==> Step 5/6: Windows (local build in the Windows VM + signing)" ;;
  remote) echo "==> Step 5/6: Windows (GitHub Actions --remote: CI build + approval, ~30-60 min)" ;;
  *) echo "==> Step 5/6: Windows (GitHub Actions fallback: CI build + approval, ~30-60 min)" ;;
esac
# finish's output is shown live and kept, to repeat its builder line (and the key warning) at the end.
win_out="$(mktemp)"
win_rc=0
scripts/windows-leg.sh finish "$TAG" "$release_sha" > >(tee -a "$win_out") 2> >(tee -a "$win_out" >&2) || win_rc=$?
# 0 and 2: finish handled the local build (ended, signed or cleaned up): the trap has nothing left to stop.
if [[ "$win_rc" == 0 || "$win_rc" == 2 ]]; then trap - EXIT; fi
if [[ "$win_rc" != 0 ]] || ! windows/scripts/release.sh --attach "$TAG" --yes; then
  echo >&2
  echo "error: the Windows step failed. macOS v$VERSION is fully shipped (release + appcast)." >&2
  echo "       finish Windows by re-running: windows/scripts/release.sh --attach $TAG --yes" >&2
  echo "       (or /cf-ship Resume); troubleshooting: docs/RELEASING.md §3.2" >&2
  [[ "$cask_failed" == 1 ]] && echo "       also update the Homebrew cask: GH_REPO=Coprimal/EchoDiar scripts/publish-cask.sh $VERSION" >&2
  rm -f "$win_out"
  exit 1
fi

# Step 6 - The Microsoft Store: approve the run's store-publish job, check the Store bundle, or print the manual upload
echo "==> Step 6/6: Microsoft Store"
if ! windows/scripts/release.sh --store "$TAG" --yes; then
  echo >&2
  echo "error: the Microsoft Store step failed. macOS v$VERSION and the self-signed Windows release are shipped." >&2
  echo "       finish the Store step by re-running: windows/scripts/release.sh --store $TAG --yes" >&2
  echo "       (or /cf-ship Resume); troubleshooting: docs/RELEASING.md §3.3" >&2
  [[ "$cask_failed" == 1 ]] && echo "       also update the Homebrew cask: GH_REPO=Coprimal/EchoDiar scripts/publish-cask.sh $VERSION" >&2
  rm -f "$win_out"
  exit 1
fi

echo
echo "========================================"
echo "  EchoDiar v$VERSION shipped!"
echo "  GitHub : https://github.com/Coprimal/EchoDiar/releases/tag/v$VERSION"
echo "  Appcast: https://echodiar.coprimal.dev/appcast.xml (live in ~1 min)"
echo "  Docs   : https://echodiar.coprimal.dev/docs.html#install-windows"
echo "  Feed   : https://echodiar.coprimal.dev/windows/EchoDiar.appinstaller (live in a few min)"
echo "  Store  : see step 6 (submitted by CI, manual Store upload pending, Store not set up yet, or no Store bundle for this tag)"
if [[ "$cask_failed" == 1 ]]; then echo "  Brew   : not updated (see the error below)"; else echo "  Brew   : brew install --cask coprimal/tap/echodiar"; fi
echo "  macOS build: $((mac_secs / 60)) min $((mac_secs % 60)) s"
echo "  $(grep '^Windows builder: ' "$win_out" | tail -n 1)"
echo "========================================"
if grep -qxF "error: release key may remain in the Windows VM" "$win_out"; then
  echo "error: release key may remain in the Windows VM" >&2
fi
rm -f "$win_out"
if [[ "$cask_failed" == 1 ]]; then
  echo "error: the Homebrew cask was not updated (step 4). Fix the cause, then run:" >&2
  echo "         GH_REPO=Coprimal/EchoDiar scripts/publish-cask.sh $VERSION" >&2
  exit 1
fi
