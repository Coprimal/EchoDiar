#!/usr/bin/env bash
#
# ship.sh - End-to-end local release: build -> sign -> notarize -> GitHub Release -> appcast
#           -> Homebrew cask -> Windows app attached to the same release -> Microsoft Store step
#           -> Linux app attached to the same release.
#
# Run this AFTER the version-bump commit (project.yml + CHANGELOG.md) is pushed to main.
# It chains the release scripts in seven steps with no interactive prompts.
# Before building it requires: branch main, HEAD == origin/main (only pushed commits ship),
# a clean tree of tracked files, gh authenticated, a `## [X.Y.Z]` CHANGELOG.md section,
# no existing tag vX.Y.Z, push rights on the Homebrew tap (TAP_REPO), the Windows release
# channel set up (release.sh --preflight) and, without --no-linux, a Linux leg that starts (below).
#
# Windows builder: by default scripts/windows-leg.sh start builds the Windows app locally in the Windows
# VM, in the background while macOS builds (step 1), and step 5 signs it there. With --remote, or as the
# automatic fallback (VM not ready, or a local failure before any Windows asset was uploaded), GitHub
# Actions builds it at step 5: windows-release.yml runs only on a dispatch from release.sh --attach,
# never on the tag push.
#
# Linux: scripts/linux-leg.sh start takes the Linux lock and builds the packages in the Linux build VMs, in the
# background, before the Windows leg starts. When it can't (75: another session holds the lock, 76: a Linux VM runs
# without it, 1: not ready; untracked files count), ship.sh stops there with that exit code: nothing is built or
# tagged. With --no-linux the release has no Linux app: every Linux step and check is skipped and the marker
# release/linux/vX.Y.Z.no-linux (gitignored; one line: date and reason) says so.
#
# When ship.sh stops early (also on Ctrl-C or SIGTERM), its EXIT trap ends a local Windows build still running, and
# cleans and shuts down the VM when windows-leg.sh started it. The Linux build is ended and its lock released before
# the tag exists; after that it is waited for instead and its packages are kept, to be attached later.
# Ctrl-C (or a signal to the process group) acts at once; a SIGTERM to ship.sh's pid alone, once the running step ends.
#
# Steps:
#   1. scripts/build-and-notarize.sh - macOS zip + DMG (the local Windows build runs meanwhile)
#   2. scripts/publish-release.sh --yes - tag vX.Y.Z + GitHub Release (macOS assets)
#   3. scripts/publish-appcast.sh - appcast on main; macOS is fully shipped here
#   4. scripts/publish-cask.sh - the Homebrew cask in the tap Coprimal/homebrew-tap; a failure here
#      is reported at the end but does not stop the later steps
#   5. scripts/windows-leg.sh finish vX.Y.Z <sha> - wait for the local build and sign it (or fall back
#      to GitHub Actions), then windows/scripts/release.sh --attach vX.Y.Z --yes - the local files, or
#      the dispatched CI run once approved: attach them to the release, commit the feed; a failure here skips
#      step 6, not step 7
#   6. windows/scripts/release.sh --store vX.Y.Z --yes - the same run's Microsoft Store bundle: approve its
#      store-publish job when CI publishes, check the bundle, else print the Partner Center upload steps
#      ("manual Store upload pending"; "Store not set up yet" without the WINDOWS_STORE_* variables;
#      "no Store bundle for this tag" when the run predates them); a failure here does not stop step 7
#   7. scripts/linux-leg.sh finish vX.Y.Z <sha> - wait for the packages (AppImage + .deb, x64 + arm64), attach them to
#      the release, sign and commit the Linux feed, release the Linux lock
# Step 5 can take ~30-60 min on GitHub Actions (CI build + approval): callers should run ship.sh in the
# background. When step 4 fails, re-run scripts/publish-cask.sh X.Y.Z; when step 5 fails, re-run
# windows/scripts/release.sh --attach vX.Y.Z --yes (or /cf-ship Resume) to finish Windows; when step 6
# fails, re-run step 6; when step 7 fails, re-run linux/scripts/release.sh --attach vX.Y.Z --yes, or without packages
# scripts/linux-leg.sh start and finish. Every failed step's command is printed at the end (exit 1).
#
# Windows install:
#   Docs : https://echodiar.coprimal.dev/docs.html#install-windows
#   Feed : https://echodiar.coprimal.dev/windows/EchoDiar.appinstaller
# Linux install:
#   Docs : https://echodiar.coprimal.dev/docs.html#install-linux
#   Feed : https://echodiar.coprimal.dev/linux/update-feed.json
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
#   - Linux: the SSD, the build VMs' registry and the feed key in the Keychain (scripts/linux-leg.sh preflight)
#
# Usage:
#   scripts/ship.sh
#   scripts/ship.sh --remote        # build Windows on GitHub Actions, not in the Windows VM
#   scripts/ship.sh --no-linux      # no Linux app in this release; also with --remote
#   ECHODIAR_NOTARY_PROFILE=my-profile scripts/ship.sh
#
set -euo pipefail

remote="" no_linux=""
for arg in "$@"; do
  case "$arg" in
    --remote) remote=1 ;;
    --no-linux) no_linux=1 ;;
    *) echo "usage: scripts/ship.sh [--remote] [--no-linux]" >&2; exit 64 ;;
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

# A local build of this tag from an earlier ship.sh that was killed (kill -9): not this run's to end, and a second one
# must not start beside it.
pid="$(leg_value pid)"
if [[ "$pid" =~ ^[1-9][0-9]*$ && ! -f "$LEG.status" \
      && "$(ps -ww -o command= -p "$pid" 2>/dev/null || true)" == *"windows-leg.sh _build $TAG "* ]]; then
  echo "error: a local Windows build of $TAG from an earlier run still runs (pid $pid, log: release/windows/$TAG.local-build.log)." >&2
  echo "       wait until it ends, or end it (kill -TERM -- -$pid), then re-run." >&2
  exit 1
fi

# Called by on_exit until step 5's finish: a local build still running is ended (SIGTERM to its process group, never -9;
# this also ends its vmpal exec; only while .leg's pid is still that build, leading that group, not ship.sh's own),
# and the VM is cleaned and shut down when windows-leg.sh started it, whatever the builder (also when the build had
# already ended, or start fell back after booting the VM).
stop_windows_build() {
  local pgid pid got own
  [[ -f "$LEG" ]] || return 0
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
    # Interrupted while the VM boots: the clean needs it up, so wait for that, at most 2 min.
    if [[ "$(leg_value reason)" == "interrupted while the VM started" ]]; then
      echo "==> waiting for the Windows VM to finish starting, to shut it down" >&2
      for _ in 1 2 3 4 5 6 7 8 9 10 11 12; do
        windows/scripts/vm-release.sh clean-ready >/dev/null 2>&1 && break
        sleep 10 || break
      done
    fi
    windows/scripts/vm-release.sh clean "$TAG" --stop-vm \
      || echo "warning: VM cleanup failed: run windows/scripts/vm-release.sh clean $TAG --stop-vm" >&2
  fi
  return 0
}

# Called by on_exit until step 7's finish. Before the tag: end the build, release the lock. Once the tag exists its
# packages are never thrown away: wait for them, keep them for a later attach, release the lock. The local tag decides,
# not only $tagged: publish-release.sh creates it before its push, and can fail after that.
stop_linux_build() {
  echo >&2
  if [[ "$tagged" == 0 ]] && ! git rev-parse -q --verify "refs/tags/$TAG" >/dev/null; then
    scripts/linux-leg.sh abort "$TAG" >&2 \
      || echo "warning: Linux cleanup failed: run scripts/linux-leg.sh abort $TAG" >&2
    return 0
  fi
  echo "==> $TAG exists: waiting for its Linux packages, to keep them (Ctrl-C leaves the build running)" >&2
  if scripts/linux-leg.sh finish "$TAG" "$release_sha" --no-attach >&2; then
    echo "       once $TAG is published, attach them: linux/scripts/release.sh --attach $TAG --yes (or /cf-ship Resume)" >&2
  fi
}

# The one EXIT handler: ends what still runs, and keeps the exit status.
win_pending=0 linux_pending=0 tagged=0
leg_out=""
on_exit() {
  local rc=$?
  # Another signal ends the running cleanup command only, not the rest of the cleanup.
  trap : HUP INT TERM
  [[ "$win_pending" == 0 ]] || stop_windows_build || true
  [[ "$linux_pending" == 0 ]] || stop_linux_build || true
  [[ -z "$leg_out" ]] || rm -f "$leg_out"
  exit "$rc"
}
trap on_exit EXIT
# Without these, a Ctrl-C that the running script handles itself (it exits 1 or 130) would count as that step's failure
# and the next step would run; and on SIGTERM the handler would see status 0.
trap 'exit 130' INT
trap 'exit 143' HUP TERM

# Linux first: when it can't start, no Windows build exists yet.
NO_LINUX="release/linux/$TAG.no-linux"
if [[ -n "$no_linux" ]]; then
  mkdir -p release/linux
  echo "$(date '+%Y-%m-%d') shipped with scripts/ship.sh --no-linux" >"$NO_LINUX"
  echo "==> Linux: skipped (--no-linux)"
else
  # Pending before it starts: a signal just as it ends must not leave the build and the lock behind. Not after a
  # failure: start then left nothing, and a build of this tag it refused to replace is not ours to end.
  linux_pending=1
  scripts/linux-leg.sh start "$TAG" "$release_sha" || {
    rc=$?
    linux_pending=0
    echo "error: the Linux leg did not start (see above): nothing was built, tagged or published." >&2
    if [[ "$rc" == 1 ]]; then
      echo "       fix it and re-run (untracked files stop it too: git status), or pass --no-linux" >&2
    fi
    exit "$rc"
  }
  rm -f "$NO_LINUX" # from an earlier attempt at this version
fi

# Pending before it starts, like Linux. The .leg of an earlier attempt goes first: its VM is not this run's to stop.
rm -f "$LEG" "$LEG.status"
win_pending=1
scripts/windows-leg.sh start "$TAG" "$release_sha" ${remote:+--remote}

ZIP="release/export/EchoDiar-$VERSION.zip"

echo "========================================"
echo "  Shipping EchoDiar v$VERSION"
echo "========================================"
echo

# Step 1 - Build, sign, notarize, DMG (Keychain prompt -> Always Allow)
echo "==> Step 1/7: build + notarize"
mac_start=$SECONDS
scripts/build-and-notarize.sh
mac_secs=$((SECONDS - mac_start))

if [[ "$(git rev-parse HEAD)" != "$release_sha" || -n "$(git status --porcelain --untracked-files=no)" ]]; then
  echo "error: source changed during build; release was not published" >&2
  exit 1
fi

# Step 2 - Tag + GitHub Release (zip + DMG uploaded)
echo "==> Step 2/7: tag + GitHub Release"
scripts/publish-release.sh --yes "$ZIP"
tagged=1

# Step 3 - Generate + commit + push the appcast
echo "==> Step 3/7: appcast"
scripts/publish-appcast.sh "$ZIP"

# Step 4 - Homebrew cask in the tap. macOS is shipped: a failure is reported at the end, the later steps still run.
echo "==> Step 4/7: Homebrew cask"
cask_failed=0
if ! GH_REPO=Coprimal/EchoDiar scripts/publish-cask.sh "$VERSION"; then
  cask_failed=1
  echo "warning: the Homebrew cask was not updated; the later steps still run." >&2
fi

# Step 5 - Finish the Windows leg (wait + sign the local build, or fall back to CI), then attach its files to the
# release (a CI run is dispatched and approved first) and commit the feed
case "$(leg_value builder)" in
  local) echo "==> Step 5/7: Windows (local build in the Windows VM + signing)" ;;
  remote) echo "==> Step 5/7: Windows (GitHub Actions --remote: CI build + approval, ~30-60 min)" ;;
  *) echo "==> Step 5/7: Windows (GitHub Actions fallback: CI build + approval, ~30-60 min)" ;;
esac
# finish's output is shown live and kept, to repeat its builder line (and the key warning) at the end.
leg_out="$(mktemp)"
win_rc=0 win_failed=0 store_failed=0
scripts/windows-leg.sh finish "$TAG" "$release_sha" > >(tee -a "$leg_out") 2> >(tee -a "$leg_out" >&2) || win_rc=$?
# 0 and 2: finish handled the local build (ended, signed or cleaned up): on_exit has nothing left to stop.
if [[ "$win_rc" == 0 || "$win_rc" == 2 ]]; then win_pending=0; fi
if [[ "$win_rc" != 0 ]] || ! windows/scripts/release.sh --attach "$TAG" --yes; then
  win_failed=1
  echo "warning: the Windows step failed; the Linux step still runs." >&2
fi

# Step 6 - The Microsoft Store: approve the run's store-publish job, check the Store bundle, or print the manual upload
if [[ "$win_failed" == 1 ]]; then
  echo "==> Step 6/7: Microsoft Store (skipped: the Windows step failed)"
else
  echo "==> Step 6/7: Microsoft Store"
  if ! windows/scripts/release.sh --store "$TAG" --yes; then
    store_failed=1
    echo "warning: the Microsoft Store step failed; the Linux step still runs." >&2
  fi
fi

# Step 7 - Finish the Linux leg: wait for the packages, attach them to the release, commit the signed feed
linux_rc=0
if [[ -n "$no_linux" ]]; then
  echo "==> Step 7/7: Linux (skipped: --no-linux)"
  linux_line="Linux: skipped (--no-linux)"
else
  echo "==> Step 7/7: Linux (packages from the Linux build VMs + signed feed)"
  scripts/linux-leg.sh finish "$TAG" "$release_sha" | tee -a "$leg_out" || linux_rc=$?
  # 0, 1 and 2: the build has ended and finish released the lock. Any other code: on_exit does it.
  case "$linux_rc" in 0|1|2) linux_pending=0 ;; esac
  if [[ "$linux_rc" == 0 ]]; then
    linux_line="$(grep '^Linux: ' "$leg_out" | tail -n 1 || true)"
  else
    linux_line="Linux: not attached (see the error below)"
  fi
fi

echo
if [[ "$win_failed" == 0 && "$store_failed" == 0 && "$linux_rc" == 0 ]]; then
  echo "========================================"
  echo "  EchoDiar v$VERSION shipped!"
  echo "  GitHub : https://github.com/Coprimal/EchoDiar/releases/tag/v$VERSION"
  echo "  Appcast: https://echodiar.coprimal.dev/appcast.xml (live in ~1 min)"
  echo "  Docs   : https://echodiar.coprimal.dev/docs.html#install-windows"
  echo "  Feed   : https://echodiar.coprimal.dev/windows/EchoDiar.appinstaller (live in a few min)"
  echo "  Store  : see step 6 (submitted by CI, manual Store upload pending, Store not set up yet, or no Store bundle for this tag)"
  if [[ -z "$no_linux" ]]; then
    echo "  Docs   : https://echodiar.coprimal.dev/docs.html#install-linux"
    echo "  Feed   : https://echodiar.coprimal.dev/linux/update-feed.json (live in a few min)"
  fi
  if [[ "$cask_failed" == 1 ]]; then echo "  Brew   : not updated (see the error below)"; else echo "  Brew   : brew install --cask coprimal/tap/echodiar"; fi
  echo "  macOS build: $((mac_secs / 60)) min $((mac_secs % 60)) s"
  echo "  $(grep '^Windows builder: ' "$leg_out" | tail -n 1)"
  echo "  $linux_line"
  echo "========================================"
else
  echo "$linux_line"
fi
if grep -qxF "error: release key may remain in the Windows VM" "$leg_out"; then
  echo "error: release key may remain in the Windows VM" >&2
fi

# What failed, in the order to fix it.
if [[ "$cask_failed" == 1 ]]; then
  echo "error: the Homebrew cask was not updated (step 4). Fix the cause, then run:" >&2
  echo "         GH_REPO=Coprimal/EchoDiar scripts/publish-cask.sh $VERSION" >&2
fi
if [[ "$win_failed" == 1 ]]; then
  echo "error: the Windows step failed. macOS v$VERSION is fully shipped (release + appcast)." >&2
  echo "       finish Windows by re-running: windows/scripts/release.sh --attach $TAG --yes" >&2
  echo "       (or /cf-ship Resume); troubleshooting: docs/RELEASING.md §3.2" >&2
fi
if [[ "$store_failed" == 1 ]]; then
  echo "error: the Microsoft Store step failed. macOS v$VERSION and the self-signed Windows release are shipped." >&2
  echo "       finish the Store step by re-running: windows/scripts/release.sh --store $TAG --yes" >&2
  echo "       (or /cf-ship Resume); troubleshooting: docs/RELEASING.md §3.3" >&2
fi
if [[ "$linux_rc" == 1 ]]; then
  echo "error: the Linux step failed: $TAG has no Linux packages. What is already attached stays." >&2
  echo "       build and attach them: scripts/linux-leg.sh start $TAG $TAG && scripts/linux-leg.sh finish $TAG $TAG" >&2
  echo "       or leave Linux to the next version: echo \"\$(date +%F) <reason>\" >$NO_LINUX" >&2
elif [[ "$linux_rc" != 0 ]]; then
  echo "error: the Linux step failed: the packages of $TAG are not attached. What is already attached stays." >&2
  echo "       finish Linux by re-running: linux/scripts/release.sh --attach $TAG --yes (or /cf-ship Resume)" >&2
  if [[ "$win_failed" == 1 ]]; then echo "       after Windows: its feed commit, when not pushed yet, blocks this one" >&2; fi
fi
if [[ "$cask_failed" == 1 || "$win_failed" == 1 || "$store_failed" == 1 || "$linux_rc" != 0 ]]; then exit 1; fi
