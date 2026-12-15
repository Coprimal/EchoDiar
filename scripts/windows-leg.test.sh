#!/usr/bin/env bash
#
# windows-leg.test.sh - Tests scripts/windows-leg.sh's decisions with stub tools, in a temp dir.
#
# Stubs vm-release.sh, vmpal and gh (first on the PATH, and named in ECHODIAR_VM_RELEASE / ECHODIAR_VMPAL)
# log their calls; nothing real runs (no VM, no GitHub). Each case runs start and finish as two invocations,
# with the fake tag v0.0.0-legtest under a temp ECHODIAR_LEG_ROOT. Guarded: the bytes of one tag come from one
# builder, and the fallback never runs after a Windows asset was uploaded. Fails when this checkout's
# git status or release/windows/ listing changed.
#
# Usage:
#   scripts/windows-leg.test.sh      # prints "8 passed", exit 0
#
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LEG_SH="$HERE/windows-leg.sh"
REAL_ROOT="$(git -C "$HERE" rev-parse --show-toplevel)"
TAG="v0.0.0-legtest"
SHA="0123456789abcdef0123456789abcdef01234567"
KEY_WARNING="error: release key may remain in the Windows VM"

die() { echo "error: $*" >&2; exit 1; }
[ -x "$LEG_SH" ] || die "$LEG_SH is not executable"

snapshot() {
  git -C "$REAL_ROOT" status --porcelain
  echo "--- release/windows"
  ls -A "$REAL_ROOT/release/windows" 2>/dev/null || true
}
BEFORE="$(snapshot)"

TMP="$(mktemp -d "${TMPDIR:-/tmp}/windows-leg-test.XXXXXX")"
# The build groups started (cases run in subshells): any left alive get SIGTERM at the end.
PGIDS="$TMP/pgids"
cleanup() {
  local g
  if [ -f "$PGIDS" ]; then
    while read -r g; do kill -TERM -- "-$g" 2>/dev/null || true; done <"$PGIDS"
  fi
  rm -rf "$TMP"
}
trap cleanup EXIT

ROOT="$TMP/root"
STUBS="$TMP/stubs"
mkdir -p "$ROOT/release/windows" "$STUBS"

# --- Stubs -------------------------------------------------------------------------------------------------------
cat >"$STUBS/vm-release.sh" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
echo "vm-release.sh $*" >>"$STUB_LOG"
case "$#:${1:-}" in
  1:ready) ;;
  4:build|4:sign) [ "$2" = "$STUB_TAG" ] && [ "$3" = --sha ] && [ "$4" = "$STUB_SHA" ] || exit 64 ;;
  2:clean) [ "$2" = "$STUB_TAG" ] || exit 64 ;;
  3:clean) [ "$2" = "$STUB_TAG" ] && [ "$3" = --stop-vm ] || exit 64 ;;
  *) exit 64 ;;
esac
out="$ECHODIAR_LEG_ROOT/release/windows/$STUB_TAG"
case "$1" in
  ready)
    if [ -e "$STUB_STATE/vm-stopped" ]; then echo "not ready: stopped" >&2; exit 1; fi
    echo ready ;;
  build)
    echo "building $STUB_TAG"
    sleep 1
    echo "build-done" >>"$STUB_LOG"
    exit "${STUB_BUILD_RC:-0}" ;;
  sign)
    # A failed sign also leaves files, so the removal checks see something to remove (or to keep).
    mkdir -p "$out"
    echo bundle >"$out/EchoDiar_0.0.0-legtest.0.msixbundle"
    printf '%s\nlocal\n' "$STUB_SHA" >"$out.local-build"
    exit "${STUB_SIGN_RC:-0}" ;;
  clean) exit 0 ;;
esac
EOF

cat >"$STUBS/vmpal" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
echo "vmpal $*" >>"$STUB_LOG"
[ "$#" = 3 ] && [ "$1" = start ] && [ "$3" = --wait ] || exit 64
# vm-stays-stopped: the VM boots but ready still says stopped.
[ -e "$STUB_STATE/vm-stays-stopped" ] || rm -f "$STUB_STATE/vm-stopped"
sleep "${STUB_BOOT_SLEEP:-0}"
EOF

cat >"$STUBS/gh" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
echo "gh $*" >>"$STUB_LOG"
[ "${1:-} ${2:-} ${3:-}" = "release view $STUB_TAG" ] || exit 64
[ "${STUB_GH_RC:-0}" = 0 ] || exit "$STUB_GH_RC"
[ -z "${STUB_ASSETS:-}" ] || printf '%s\n' "$STUB_ASSETS"
EOF
chmod +x "$STUBS/vm-release.sh" "$STUBS/vmpal" "$STUBS/gh"

export PATH="$STUBS:$PATH"
export ECHODIAR_LEG_ROOT="$ROOT"
export ECHODIAR_VM_RELEASE="$STUBS/vm-release.sh"
export ECHODIAR_VMPAL="$STUBS/vmpal"
export ECHODIAR_WIN_VM="LegTestVM"
export ECHODIAR_LEG_POLL="0.2"
export ECHODIAR_LEG_TIMEOUT="30"
export STUB_LOG="$TMP/calls.log"
export STUB_STATE="$TMP/state"
export STUB_TAG="$TAG"
export STUB_SHA="$SHA"

W="$ROOT/release/windows"
LEG="$W/$TAG.leg"

# --- Helpers -----------------------------------------------------------------------------------------------------
reset_case() {
  rm -rf "$ROOT/release" "$STUB_STATE"
  mkdir -p "$W" "$STUB_STATE"
  : >"$STUB_LOG"
  export STUB_BUILD_RC=0 STUB_SIGN_RC=0 STUB_ASSETS="" STUB_GH_RC=0
}

leg_get() { awk -v k="$1" 'index($0, k "=") == 1 { print substr($0, length(k) + 2); exit }' "$LEG"; }
# Each case runs in a subshell, where set -e does not hold (an if condition): fail exits it.
fail() { echo "  $*" >&2; exit 1; }

# Runs start; it must exit 0 and return before the 1 s stub build ends.
run_start() {
  local rc=0
  START_OUT="$("$LEG_SH" start "$TAG" "$SHA" "$@" 2>&1)" || rc=$?
  [ "$rc" = 0 ] || fail "start exited $rc: $START_OUT"
  [ -f "$LEG" ] || fail "start wrote no .leg"
  if [ "$(leg_get builder)" = local ]; then
    leg_get pgid >>"$PGIDS"
    [ ! -e "$W/$TAG.leg.status" ] || fail "start waited for the build (.leg.status already there)"
  fi
}

# Runs finish (stdout and stderr merged); sets FINISH_OUT and FINISH_RC.
run_finish() {
  FINISH_RC=0
  FINISH_OUT="$("$LEG_SH" finish "$TAG" "$SHA" 2>&1)" || FINISH_RC=$?
}

last_line() { printf '%s\n' "$FINISH_OUT" | tail -n 1; }
called() { grep -qxF -- "$1" "$STUB_LOG"; }
line_no() { grep -nxF -- "$1" "$STUB_LOG" | tail -n 1 | cut -d: -f1; }

# The build's process group is its own: pgid == pid, not the test's group.
check_group() {
  local pid pgid own got="" _
  pid="$(leg_get pid)"
  pgid="$(leg_get pgid)"
  own="$(ps -o pgid= -p $$ | tr -d ' ')"
  [ "$pid" = "$pgid" ] || fail ".leg pid $pid != pgid $pgid"
  for _ in 1 2 3 4 5 6 7 8 9 10; do
    got="$(ps -o pgid= -p "$pid" 2>/dev/null | tr -d ' ')"
    [ "$got" != "$pid" ] || break
    sleep 0.1
  done
  [ "$got" = "$pid" ] || fail "the build's process group is '$got', not its pid $pid"
  [ "$got" != "$own" ] || fail "the build runs in the test's process group"
}

group_gone() {
  local g
  g="$(leg_get pgid)"
  ! kill -0 -- "-$g" 2>/dev/null || fail "the build's process group $g is still alive"
}

# --- Cases -------------------------------------------------------------------------------------------------------
case_local_ok() {
  reset_case
  run_start
  [ "$(leg_get builder)" = local ] || fail "builder is $(leg_get builder), not local"
  [ "$(leg_get started_vm)" = 0 ] || fail "started_vm is not 0"
  check_group
  run_finish
  [ "$FINISH_RC" = 0 ] || fail "finish exited $FINISH_RC: $FINISH_OUT"
  [ "$(last_line)" = "Windows builder: built locally in the Windows VM" ] || fail "last line: $(last_line)"
  called "build-done" || fail "the build did not end"
  called "vm-release.sh sign $TAG --sha $SHA" || fail "sign not called"
  (( $(line_no "vm-release.sh sign $TAG --sha $SHA") > $(line_no "build-done") )) || fail "sign before the build ended"
  ! grep -qE '^(vm-release\.sh clean|gh |vmpal )' "$STUB_LOG" || fail "clean, gh or vmpal called"
  [ -d "$W/$TAG" ] || fail "the signed folder is missing"
  group_gone
}

# Stopped VM (started by start, cleaned and stopped by finish), sign exit 3, no asset on the release.
case_sign_fails_no_asset() {
  reset_case
  touch "$STUB_STATE/vm-stopped"
  export STUB_SIGN_RC=3
  run_start
  called "vmpal start LegTestVM --wait" || fail "the stopped VM was not started"
  [ "$(leg_get started_vm)" = 1 ] || fail "started_vm is not 1"
  [ "$(leg_get builder)" = local ] || fail "builder is $(leg_get builder), not local"
  run_finish
  [ "$FINISH_RC" = 0 ] || fail "finish exited $FINISH_RC: $FINISH_OUT"
  called "gh release view $TAG --repo Coprimal/EchoDiar --json assets --jq .assets[].name" || fail "assets not counted"
  [ ! -e "$W/$TAG" ] && [ ! -e "$W/$TAG.local-build" ] || fail "the local files were not removed"
  [ "$(leg_get builder)" = fallback ] || fail ".leg builder is $(leg_get builder), not fallback"
  called "vm-release.sh clean $TAG --stop-vm" || fail "clean --stop-vm not called"
  [ "$(printf '%s\n' "$FINISH_OUT" | tail -n 2 | head -n 1)" = "$KEY_WARNING" ] || fail "no key warning before the last line"
  [ "$(last_line)" = "Windows builder: GitHub Actions (fallback: sign failed (exit 3))" ] || fail "last line: $(last_line)"
  group_gone
}

case_sign_fails_one_asset() {
  reset_case
  export STUB_SIGN_RC=1 STUB_ASSETS=$'EchoDiar.cer\nEchoDiar-0.0.0.zip'
  run_start
  run_finish
  [ "$FINISH_RC" = 2 ] || fail "finish exited $FINISH_RC, not 2: $FINISH_OUT"
  [ -d "$W/$TAG" ] && [ -f "$W/$TAG.local-build" ] || fail "local files were removed"
  [ "$(leg_get builder)" = local ] || fail ".leg builder changed to $(leg_get builder)"
  ! grep -q '^Windows builder:' <<<"$FINISH_OUT" || fail "a builder line was printed"
  grep -qF -- "--attach $TAG" <<<"$FINISH_OUT" || fail "no re-run hint"
  ! called "vm-release.sh clean $TAG --stop-vm" || fail "clean called though start did not start the VM"
  group_gone
}

# gh cannot list the assets after a local sign failure: no fallback, nothing removed.
case_sign_fails_gh_error() {
  reset_case
  export STUB_SIGN_RC=1 STUB_GH_RC=1
  run_start
  run_finish
  [ "$FINISH_RC" = 2 ] || fail "finish exited $FINISH_RC, not 2: $FINISH_OUT"
  called "gh release view $TAG --repo Coprimal/EchoDiar --json assets --jq .assets[].name" || fail "assets not listed"
  [ -d "$W/$TAG" ] && [ -f "$W/$TAG.local-build" ] || fail "local files were removed"
  [ "$(leg_get builder)" = local ] || fail ".leg builder changed to $(leg_get builder)"
  ! grep -q '^Windows builder:' <<<"$FINISH_OUT" || fail "a builder line was printed"
  grep -qF "cannot list the assets of $TAG" <<<"$FINISH_OUT" || fail "no gh error: $FINISH_OUT"
  ! called "vm-release.sh clean $TAG --stop-vm" || fail "clean called though start did not start the VM"
  group_gone
}

# start boots the stopped VM but ready still fails: fallback, and finish cleans and stops the VM it started.
case_vm_started_not_ready() {
  reset_case
  touch "$STUB_STATE/vm-stopped" "$STUB_STATE/vm-stays-stopped"
  run_start
  called "vmpal start LegTestVM --wait" || fail "the stopped VM was not started"
  [ "$(leg_get builder)" = fallback ] || fail "builder is $(leg_get builder), not fallback"
  [ "$(leg_get started_vm)" = 1 ] || fail "started_vm is not 1"
  run_finish
  [ "$FINISH_RC" = 0 ] || fail "finish exited $FINISH_RC: $FINISH_OUT"
  [ "$(last_line)" = "Windows builder: GitHub Actions (fallback: stopped)" ] || fail "last line: $(last_line)"
  called "vm-release.sh clean $TAG --stop-vm" || fail "clean --stop-vm not called"
  ! grep -qE '^(vm-release\.sh (build|sign)|gh )' "$STUB_LOG" || fail "build, sign or gh called"
}

# A signal while the VM boots: .leg already says that start started it (ship.sh's EXIT handler stops it), no build runs.
case_interrupted_boot() {
  local pid rc=0 _
  reset_case
  touch "$STUB_STATE/vm-stopped"
  STUB_BOOT_SLEEP=2 "$LEG_SH" start "$TAG" "$SHA" >/dev/null 2>&1 &
  pid=$!
  for _ in 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20; do
    ! called "vmpal start LegTestVM --wait" || break
    sleep 0.1
  done
  kill -TERM "$pid"
  wait "$pid" || rc=$?
  [ "$rc" = 143 ] || fail "the interrupted start exited $rc"
  [ "$(leg_get started_vm)" = 1 ] || fail "started_vm is not 1"
  [ "$(leg_get builder)" = fallback ] || fail "builder is $(leg_get builder), not fallback"
  [ "$(leg_get reason)" = "interrupted while the VM started" ] || fail "reason: $(leg_get reason)"
  ! called "vm-release.sh build $TAG --sha $SHA" || fail "a build was started"
}

case_remote() {
  reset_case
  run_start --remote
  [ "$(leg_get builder)" = remote ] || fail "builder is $(leg_get builder), not remote"
  run_finish
  [ "$FINISH_RC" = 0 ] || fail "finish exited $FINISH_RC: $FINISH_OUT"
  [ "$(last_line)" = "Windows builder: GitHub Actions (--remote)" ] || fail "last line: $(last_line)"
  [ ! -s "$STUB_LOG" ] || fail "tools called: $(tr '\n' ';' <"$STUB_LOG")"
}

case_rerun_stale_status() {
  reset_case
  echo 1 >"$W/$TAG.leg.status"
  echo "old build output" >"$W/$TAG.local-build.log"
  run_start
  [ "$(leg_get builder)" = local ] || fail "builder is $(leg_get builder), not local"
  ! grep -q "old build output" "$W/$TAG.local-build.log" || fail "the old log was kept"
  run_finish
  [ "$FINISH_RC" = 0 ] || fail "finish exited $FINISH_RC: $FINISH_OUT"
  [ "$(last_line)" = "Windows builder: built locally in the Windows VM" ] || fail "last line: $(last_line)"
  (( $(line_no "vm-release.sh sign $TAG --sha $SHA") > $(line_no "build-done") )) || fail "sign before the new build ended"
  [ "$(cat "$W/$TAG.leg.status")" = 0 ] || fail ".leg.status is not the new build's 0"
  group_gone
}

# --- Run ---------------------------------------------------------------------------------------------------------
passed=0
failed=0
for c in case_local_ok case_sign_fails_no_asset case_sign_fails_one_asset case_sign_fails_gh_error \
    case_vm_started_not_ready case_interrupted_boot case_remote case_rerun_stale_status; do
  if ( "$c" ); then
    echo "ok   ${c#case_}"
    passed=$((passed + 1))
  else
    echo "FAIL ${c#case_}"
    failed=$((failed + 1))
  fi
done

AFTER="$(snapshot)"
if [ "$BEFORE" != "$AFTER" ]; then
  echo "FAIL the checkout's git status or release/windows/ listing changed" >&2
  failed=$((failed + 1))
fi

if (( failed > 0 )); then
  echo "$passed passed, $failed failed"
  exit 1
fi
echo "$passed passed"
