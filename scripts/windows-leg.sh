#!/usr/bin/env bash
#
# windows-leg.sh - The Windows leg of scripts/ship.sh: build the release in the Windows VM while macOS
#                  builds, sign it at step 5, or hand the tag to GitHub Actions (--remote, or the fallback).
#
# Usage:
#   scripts/windows-leg.sh start <tag> <sha> [--remote]
#   scripts/windows-leg.sh finish <tag> <sha>
#
# start   always writes release/windows/<tag>.leg and exits 0 (64 on a usage error only). --remote gives
#         builder=remote. Else windows/scripts/vm-release.sh ready: "not ready: stopped" starts the VM
#         (vmpal start <vm> --wait, started_vm=1) and asks again; still not ready gives builder=fallback with
#         ready's reason. Ready gives builder=local: the old <tag>.leg.status and <tag>.local-build.log go, then
#         vm-release.sh build <tag> --sha <sha> runs detached in its own process group (stdin /dev/null,
#         output to <tag>.local-build.log); when it ends, its exit code goes to <tag>.leg.status. start never
#         waits for the build, so capturing its output cannot hang. Interrupted (Ctrl-C) while the VM boots, it
#         leaves builder=fallback, reason=interrupted while the VM started, started_vm=1: the VM is to be stopped.
# finish  .leg missing: exit 1. builder=remote|fallback: prints the builder line, exits 0 (release.sh --attach
#         builds on CI). builder=local: waits for <tag>.leg.status (a poll every ECHODIAR_LEG_POLL s, at most
#         ECHODIAR_LEG_TIMEOUT s, then SIGTERM to the build's process group while its pid is still that build),
#         then vm-release.sh sign <tag> --sha <sha> (exit 3: the release key may remain in the Windows VM).
#         On a local failure it counts the
#         release's four Windows assets: none -> release/windows/<tag> and <tag>.local-build are deleted and the
#         builder becomes fallback (one builder per tag); one or more, or gh failed -> exit 2 (never a CI build
#         after a Windows asset was uploaded). When start started the VM, vm-release.sh clean <tag> --stop-vm
#         follows (a failure is a warning). The last stdout line is
#           Windows builder: built locally in the Windows VM | GitHub Actions (--remote)
#                            | GitHub Actions (fallback: <reason>)
#         preceded by "error: release key may remain in the Windows VM" on stderr when sign exited 3.
#
# _build <tag> <sha> is internal: the detached process start runs (the build, then its exit code).
#
# .leg holds key=value lines (data, never sourced): builder=local|remote|fallback, reason=, started_vm=0|1,
# pid=, pgid=, sha=. release/ is gitignored.
#
# Environment:
#   ECHODIAR_LEG_ROOT     the root the release/windows/ paths are under (default: this checkout)
#   ECHODIAR_VM_RELEASE   vm-release.sh (default windows/scripts/vm-release.sh)
#   ECHODIAR_VMPAL        the VMPal CLI, one executable (default vmpal on the PATH, else VMPalMachine --cli)
#   ECHODIAR_WIN_VM       the Windows VM (default WinVM2, as vm-release.sh)
#   ECHODIAR_LEG_TIMEOUT  finish's wait for the build, seconds (default 2400)
#   ECHODIAR_LEG_POLL     finish's poll interval, seconds (default 5; the test uses less)
#   gh on the PATH
#
set -euo pipefail

SELF="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")"
ROOT="${ECHODIAR_LEG_ROOT:-$(git -C "$(dirname "$SELF")" rev-parse --show-toplevel)}"
cd "$ROOT"

VM="${ECHODIAR_WIN_VM:-WinVM2}"
VM_RELEASE="${ECHODIAR_VM_RELEASE:-windows/scripts/vm-release.sh}"
TIMEOUT="${ECHODIAR_LEG_TIMEOUT:-2400}"
POLL="${ECHODIAR_LEG_POLL:-5}"
GH_REPO="Coprimal/EchoDiar"
KEY_WARNING="error: release key may remain in the Windows VM"

USAGE="usage: scripts/windows-leg.sh start <tag> <sha> [--remote]
       scripts/windows-leg.sh finish <tag> <sha>"

usage() { echo "$USAGE" >&2; exit 64; }
die() { echo "error: $*" >&2; exit 1; }

vmpal_cli() {
  if [ -n "${ECHODIAR_VMPAL:-}" ]; then
    "$ECHODIAR_VMPAL" "$@"
  elif command -v vmpal >/dev/null 2>&1; then
    vmpal "$@"
  else
    '/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine' --cli "$@"
  fi
}

# --- Args --------------------------------------------------------------------------------------------------------
(( $# >= 3 )) || usage
CMD="$1"
TAG="$2"
SHA="$3"
shift 3
REMOTE=false
case "$CMD" in
  start)
    (( $# <= 1 )) || usage
    if (( $# == 1 )); then [ "$1" = --remote ] || usage; REMOTE=true; fi
    ;;
  finish|_build) (( $# == 0 )) || usage ;;
  *) usage ;;
esac
[[ "$TAG" =~ ^v[0-9A-Za-z.-]+$ ]] || usage
[[ "$SHA" =~ ^[0-9a-f]{40}$ ]] || usage
[[ "$TIMEOUT" =~ ^[0-9]+$ ]] || die "ECHODIAR_LEG_TIMEOUT must be whole seconds, not '$TIMEOUT'"
[[ "$POLL" =~ ^[0-9]+(\.[0-9]+)?$ ]] || die "ECHODIAR_LEG_POLL must be seconds, not '$POLL'"

DIR="release/windows"
LEG="$DIR/$TAG.leg"
STATUS="$DIR/$TAG.leg.status"
LOG="$DIR/$TAG.local-build.log"

# --- Helpers -----------------------------------------------------------------------------------------------------
# One line: the value of key $1 in .leg (empty when absent).
leg_get() {
  awk -v k="$1" 'index($0, k "=") == 1 { print substr($0, length(k) + 2); exit }' "$LEG"
}

# Writes .leg from the current BUILDER REASON STARTED_VM PID PGID (atomic).
write_leg() {
  mkdir -p "$DIR"
  printf 'builder=%s\nreason=%s\nstarted_vm=%s\npid=%s\npgid=%s\nsha=%s\n' \
    "$BUILDER" "$(printf '%s' "$REASON" | tr '\r\n' '  ')" "$STARTED_VM" "$PID" "$PGID" "$SHA" >"$LEG.tmp"
  mv -f "$LEG.tmp" "$LEG"
}

# vm-release.sh ready: returns its exit code, sets READY_MSG to its "not ready: " reason.
check_ready() {
  local out rc=0
  out="$("$VM_RELEASE" ready 2>&1)" || rc=$?
  READY_MSG="$(printf '%s\n' "$out" | sed -n 's/^not ready: //p' | tail -n 1)"
  [ -n "$READY_MSG" ] || READY_MSG="vm-release.sh ready failed (exit $rc)"
  return "$rc"
}

# SIGTERM to the build's process group (never -9), only while PID still is start's "windows-leg.sh _build <tag>"
# leading the group PGID, and PGID is not this script's own group; else a warning (none when PID is gone).
# Returns 1 when it sent nothing.
signal_build() {
  local own got
  got="$(ps -o pgid= -p "$PID" 2>/dev/null | tr -d ' ' || true)"
  [ -n "$got" ] || return 1
  own="$(ps -o pgid= -p $$ 2>/dev/null | tr -d ' ' || true)"
  if [ "$got" = "$PGID" ] && [ "$PGID" != "$own" ] &&
     [[ "$(ps -ww -o command= -p "$PID" 2>/dev/null || true)" == *"windows-leg.sh _build $TAG "* ]]; then
    kill -TERM -- "-$PGID" 2>/dev/null || true
    return 0
  fi
  echo "warning: pid $PID is not the local Windows build of $TAG (group $PGID): not ending it (log: $LOG)" >&2
  return 1
}

builder_line() {
  case "$BUILDER" in
    local) echo "Windows builder: built locally in the Windows VM" ;;
    remote) echo "Windows builder: GitHub Actions (--remote)" ;;
    *) echo "Windows builder: GitHub Actions (fallback: $REASON)" ;;
  esac
}

# --- _build (internal: the detached build start runs) ------------------------------------------------------------
cmd_build() {
  local rc=0
  "$VM_RELEASE" build "$TAG" --sha "$SHA" || rc=$?
  printf '%s\n' "$rc" >"$STATUS.tmp"
  mv -f "$STATUS.tmp" "$STATUS"
}

# --- start -------------------------------------------------------------------------------------------------------
cmd_start() {
  BUILDER=fallback REASON="" STARTED_VM=0 PID="" PGID=""
  if [ "$REMOTE" = true ]; then
    BUILDER=remote
    write_leg
    echo "==> Windows: GitHub Actions (--remote)"
    return 0
  fi
  local ready=false
  if check_ready; then
    ready=true
  elif [ "$READY_MSG" = stopped ]; then
    echo "==> Windows: starting $VM"
    # Set once tried: a start that fails after the VM booted still leaves it for finish's clean --stop-vm. Written
    # before the boot, so that ship.sh's EXIT handler also finds it after a Ctrl-C (keep the reason equal to its).
    STARTED_VM=1
    REASON="interrupted while the VM started"
    write_leg
    REASON=""
    vmpal_cli start "$VM" --wait || echo "warning: vmpal start $VM --wait failed" >&2
    if check_ready; then ready=true; fi
  fi
  if [ "$ready" = false ]; then
    REASON="$READY_MSG"
    write_leg
    echo "==> Windows: GitHub Actions (fallback: $REASON)"
    return 0
  fi
  if ! command -v perl >/dev/null 2>&1; then
    REASON="perl not found"
    write_leg
    echo "==> Windows: GitHub Actions (fallback: $REASON)"
    return 0
  fi
  # A re-run after a failed earlier ship.sh: its status and log must not count for this build.
  mkdir -p "$DIR"
  rm -f "$STATUS" "$STATUS.tmp" "$LOG"
  # A signal between the launch and .leg must not leave a build nobody finds: caught, so the build does not inherit it
  # as ignored. ship.sh then ends the build.
  trap : HUP INT TERM
  # Own process group (setpgrp, then exec keeps the pid): ship.sh's trap and the timeout end the whole build.
  ECHODIAR_LEG_ROOT="$ROOT" ECHODIAR_VM_RELEASE="$VM_RELEASE" \
    perl -e 'setpgrp(0, 0); exec { $ARGV[0] } @ARGV or die "exec: $!\n"' "$SELF" _build "$TAG" "$SHA" \
    </dev/null >"$LOG" 2>&1 &
  PID=$!
  PGID=$PID
  BUILDER=local
  write_leg
  trap - HUP INT TERM
  echo "==> Windows: building $TAG in $VM in the background (pid $PID, log $LOG)"
}

# --- finish ------------------------------------------------------------------------------------------------------
# Waits for the build's status; on a failure sets REASON and returns 1.
wait_build() {
  local start=$SECONDS ready=no
  [ ! -f "$STATUS" ] || ready=yes
  while [ ! -f "$STATUS" ]; do
    if ! kill -0 "$PID" 2>/dev/null; then
      [ -f "$STATUS" ] || REASON="build process vanished"
      break
    fi
    if (( SECONDS - start >= TIMEOUT )); then
      REASON="build timed out"
      if signal_build; then
        # Up to 10 s for the group to go before anything else runs in the VM (never -9).
        for _ in 1 2 3 4 5 6 7 8 9 10; do
          kill -0 -- "-$PGID" 2>/dev/null || break
          sleep 1
        done
      fi
      break
    fi
    sleep "$POLL"
  done
  echo "==> Windows ready at step 5: $ready, waited $((SECONDS - start)) s"
  [ -z "$REASON" ] || return 1
  local rc
  rc="$(head -n 1 "$STATUS")"
  [ "$rc" = 0 ] || { REASON="build failed (exit $rc, see $LOG)"; return 1; }
}

# Builds and signs locally; on a failure sets REASON (and KEY_LEFT) and returns 1.
run_local() {
  local leg_sha rc=0
  if ! [[ "$PID" =~ ^[0-9]+$ && "$PGID" =~ ^[0-9]+$ ]] || (( PID <= 1 || PGID <= 1 )); then
    REASON="no valid pid/pgid in $LEG"
    return 1
  fi
  leg_sha="$(leg_get sha)"
  if [ "$leg_sha" != "$SHA" ]; then
    signal_build || true
    REASON="start built $leg_sha, not $SHA"
    return 1
  fi
  wait_build || return 1
  echo "==> Windows: signing $TAG in $VM"
  "$VM_RELEASE" sign "$TAG" --sha "$SHA" || rc=$?
  if [ "$rc" = 3 ]; then
    KEY_LEFT=true
    echo "$KEY_WARNING" >&2
  fi
  [ "$rc" = 0 ] || { REASON="sign failed (exit $rc)"; return 1; }
}

# How many of the four Windows assets the release has; fails when gh does.
count_assets() {
  local version="${TAG#v}" names
  names="$(gh release view "$TAG" --repo "$GH_REPO" --json assets --jq '.assets[].name')" || return 1
  grep -cxF -e "EchoDiar_$version.0.msixbundle" -e EchoDiar.appinstaller -e EchoDiar.cer \
    -e SHA256SUMS-windows.txt <<<"$names" || true
}

clean_vm() {
  [ "$STARTED_VM" = 1 ] || return 0
  "$VM_RELEASE" clean "$TAG" --stop-vm ||
    echo "warning: VM cleanup failed: run windows/scripts/vm-release.sh clean $TAG --stop-vm" >&2
}

cmd_finish() {
  local count
  [ -f "$LEG" ] || die "no $LEG: run scripts/windows-leg.sh start $TAG <sha> first"
  BUILDER="$(leg_get builder)"
  REASON="$(leg_get reason)"
  STARTED_VM="$(leg_get started_vm)"
  PID="$(leg_get pid)"
  PGID="$(leg_get pgid)"
  KEY_LEFT=false
  case "$BUILDER" in
    remote|fallback) ;;
    local)
      REASON=""
      if ! run_local; then
        echo "error: the local Windows build of $TAG failed: $REASON" >&2
        if ! count="$(count_assets)"; then
          clean_vm
          echo "error: cannot list the assets of $TAG on GitHub: no GitHub Actions fallback." >&2
          echo "       check the release, then finish Windows: windows/scripts/release.sh --attach $TAG --yes" >&2
          [ "$KEY_LEFT" = false ] || echo "$KEY_WARNING" >&2
          exit 2
        fi
        if [ "$count" != 0 ]; then
          clean_vm
          echo "error: $TAG already has $count Windows asset(s): no GitHub Actions fallback (one builder per tag)." >&2
          echo "       fix the local build (docs/RELEASING.md §3.2), then re-run:" \
            "windows/scripts/release.sh --attach $TAG --yes" >&2
          [ "$KEY_LEFT" = false ] || echo "$KEY_WARNING" >&2
          exit 2
        fi
        rm -rf "${DIR:?}/$TAG" "$DIR/$TAG.partial" "$DIR/$TAG.local-build"
        BUILDER=fallback
        write_leg
      fi
      ;;
    *) die "$LEG has no valid builder ('$BUILDER')" ;;
  esac
  clean_vm
  [ "$KEY_LEFT" = false ] || echo "$KEY_WARNING" >&2
  builder_line
}

case "$CMD" in
  start) cmd_start ;;
  finish) cmd_finish ;;
  _build) cmd_build ;;
esac
