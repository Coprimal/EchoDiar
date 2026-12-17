#!/usr/bin/env bash
#
# linux-leg.test.sh - Tests scripts/linux-leg.sh with stub tools, in a temp dir.
#
# Real: linux-leg.sh and linux/scripts/vmlock.sh, with HOME in the temp dir, so the lock is never this Mac's. Stubs,
# which log their calls: vmpal, security and cloudflare (first on the PATH), buildvm.sh, release.sh, sign-feed.sh,
# sign-apt.sh and apt-publish.sh. The repository is a temp one whose origin is itself. Nothing real runs: no VM, no
# build, no GitHub (gh is a stub that fails), no Keychain, no Cloudflare. Guarded: no build beside another session's lock or VM, no lock or build left behind, and
# packages of one commit only.
#
# Usage:
#   scripts/linux-leg.test.sh      # prints "18 passed", exit 0
#
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LEG_SH="$HERE/linux-leg.sh"
VMLOCK_SH="$(dirname "$HERE")/linux/scripts/vmlock.sh"
TAG="v0.0.1"
ARM=stub-arm64 AMD=stub-amd64 GUI=stub-test

die() { echo "error: $*" >&2; exit 1; }
[ -x "$LEG_SH" ] || die "$LEG_SH is not executable"

# The files this checkout must not get (not git status: other work may go on in the checkout meanwhile).
snapshot() { ls -lAR "$(dirname "$HERE")/release/linux" 2>/dev/null || true; }
BEFORE="$(snapshot)"

TMP="$(mktemp -d "${TMPDIR:-/tmp}/linux-leg-test.XXXXXX")"
# The build groups started (cases run in subshells): any left alive get SIGTERM at the end.
PGIDS="$TMP/pgids"
cleanup() {
  local g
  if [ -f "$PGIDS" ]; then
    while read -r g; do kill -TERM -- "-$g" 2>/dev/null || true; done <"$PGIDS"
  fi
  rm -rf "${TMP:?}"
}
trap cleanup EXIT

ROOT="$TMP/root"
BIN="$TMP/bin"
CFBIN="$TMP/cfbin" # cloudflare alone: a case drops this folder from the PATH
TOOLS="$TMP/tools"
OUT="$TMP/ssd/EchoDiar"
LOCK="$TMP/home/.vmpal-locks/linux.lock"
LEG="$ROOT/release/linux/$TAG.leg"
mkdir -p "$ROOT" "$BIN" "$CFBIN" "$TOOLS" "$TMP/ssd" "$TMP/home"
cp "$VMLOCK_SH" "$TOOLS/vmlock.sh"
printf 'build-arm64=%s\nbuild-amd64=%s\ntest=%s\n' "$ARM" "$AMD" "$GUI" >"$TMP/vms.conf"

# --- Stubs -------------------------------------------------------------------------------------------------------
cat >"$BIN/vmpal" <<'EOF'
#!/usr/bin/env bash
# VMs are files of $STUB_STATE: the name is the id, the content the state.
set -euo pipefail
echo "vmpal $*" >>"$STUB_LOG"
cd "$STUB_STATE"
case "$1" in
  list) for vm in *; do printf '{"id":"%s","guest":"linux","state":"%s"}\n' "$vm" "$(<"$vm")"; done | jq -s '{vms: .}' ;;
  info) [ -f "$2" ] ;;
  start) echo running >"$2" ;;
  stop) echo stopped >"$2" ;;
  *) exit 64 ;;
esac
EOF
cat >"$BIN/security" <<'EOF'
#!/usr/bin/env bash
echo "security $*" >>"$STUB_LOG"
[ "$*" = "find-generic-password -s echodiar-linux-update-key -a echodiar" ] || exit 64
exit "${STUB_KEY_RC:-0}"
EOF
cat >"$BIN/gh" <<'EOF'
#!/usr/bin/env bash
echo "gh $*" >>"$STUB_LOG"
exit 1
EOF
cat >"$CFBIN/cloudflare" <<'EOF'
#!/usr/bin/env bash
echo "cloudflare $*" >>"$STUB_LOG"
[ "$*" = "auth whoami" ] && exit "${STUB_CF_RC:-0}"
exit 64
EOF
cat >"$TOOLS/sign-apt.sh" <<'EOF'
#!/usr/bin/env bash
echo "sign-apt.sh $*" >>"$STUB_LOG"
[ "$*" = --preflight ] && exit "${STUB_APT_SIGN_RC:-0}"
exit 64
EOF
cat >"$TOOLS/apt-publish.sh" <<'EOF'
#!/usr/bin/env bash
echo "apt-publish.sh $*" >>"$STUB_LOG"
[ "$*" = --check-live ] && exit "${STUB_LIVE_RC:-0}"
exit 64
EOF
cat >"$TOOLS/sign-feed.sh" <<'EOF'
#!/usr/bin/env bash
echo "sign-feed.sh $*" >>"$STUB_LOG"
[ "$*" = --preflight ] && exit "${STUB_SIGN_RC:-0}"
exit 64
EOF
cat >"$TOOLS/release.sh" <<'EOF'
#!/usr/bin/env bash
echo "release.sh $*" >>"$STUB_LOG"
if [ "$1" = --check ]; then echo "OK: checked"; exit "${STUB_CHECK_RC:-0}"; fi
echo "Done. Linux is attached"
exit "${STUB_ATTACH_RC:-0}"
EOF
# As buildvm.sh all package: both arches under the session's lock, one VM after the other.
cat >"$TOOLS/buildvm.sh" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
echo "buildvm.sh $* ($ECHODIAR_SESSION)" >>"$STUB_LOG"
here="$(dirname "$0")"
for vm in stub-arm64 stub-amd64; do
  "$here/vmlock.sh" acquire "buildvm"
  "$here/vmlock.sh" switch "$vm"
  sleep "${STUB_BUILD_SLEEP:-0.5}"
  [ "${STUB_BUILD_RC:-0}" = 0 ] || exit "$STUB_BUILD_RC"
done
mkdir -p "$ECHODIAR_LINUX_LEG_OUT/release/$STUB_TAG"
cd "$ECHODIAR_LINUX_LEG_OUT/release/$STUB_TAG"
for f in "EchoDiar-${STUB_TAG#v}-"{x86_64,aarch64}.AppImage "echodiar_${STUB_TAG#v}_"{amd64,arm64}.deb SHA256SUMS-linux.txt; do
  echo "$f" >"$f"
done
[ -z "${STUB_LOSE:-}" ] || rm "$STUB_LOSE"
echo "build-done" >>"$STUB_LOG"
EOF
chmod +x "$BIN"/* "$CFBIN"/* "$TOOLS"/*

export HOME="$TMP/home" PATH="$CFBIN:$BIN:$PATH" GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1
export ECHODIAR_LINUX_LEG_ROOT="$ROOT" ECHODIAR_LINUX_LEG_TOOLS="$TOOLS" ECHODIAR_LINUX_LEG_OUT="$OUT"
export ECHODIAR_LINUX_VMS_CONF="$TMP/vms.conf" ECHODIAR_LINUX_LEG_POLL=0.2 ECHODIAR_LINUX_LEG_TIMEOUT=30
export STUB_LOG="$TMP/calls.log" STUB_STATE="$TMP/vms" STUB_TAG="$TAG"
unset ECHODIAR_SESSION

# --- The temp repository: the tag on the release commit, then a commit on top ------------------------------------
commit() { git -C "$ROOT" -c user.name=t -c user.email=t@example.invalid commit -q --allow-empty "$@"; }
git init -q "$ROOT"
printf 'settings:\n  MARKETING_VERSION: "%s"\n' "${TAG#v}" >"$ROOT/project.yml"
git -C "$ROOT" add project.yml
commit -m release
SHA="$(git -C "$ROOT" rev-parse HEAD)"
git -C "$ROOT" -c user.name=t -c user.email=t@example.invalid tag -a "$TAG" -m "$TAG"
commit -m later
LATER="$(git -C "$ROOT" rev-parse HEAD)"
git -C "$ROOT" remote add origin "$ROOT"

# --- Helpers -----------------------------------------------------------------------------------------------------
reset_case() {
  rm -rf "${TMP:?}/root/release" "${TMP:?}/vms" "${TMP:?}/ssd/EchoDiar" "${TMP:?}/home/.vmpal-locks"
  mkdir -p "$STUB_STATE"
  echo stopped | tee "$STUB_STATE/$ARM" "$STUB_STATE/$AMD" >"$STUB_STATE/$GUI"
  : >"$STUB_LOG"
}

# Each case runs in a subshell, where set -e does not hold (an if condition): fail exits it.
fail() { echo "  $*" >&2; exit 1; }

# leg <expected exit code> <argument>...: sets LEG_OUT (stdout and stderr).
leg() {
  local want="$1" rc=0
  shift
  LEG_OUT="$("$LEG_SH" "$@" 2>&1)" || rc=$?
  if [ "$1" = start ] && [ -f "$LEG" ]; then sed -n 's/^pgid=//p' "$LEG" | tee -a "$PGIDS" >"$TMP/pgid"; fi
  [ "$rc" = "$want" ] || fail "$* exited $rc, not $want: $LEG_OUT"
}

leg_get() { sed -n "s/^$1=//p" "$LEG"; }
last_line() { printf '%s\n' "$LEG_OUT" | tail -n 1; }
called() { grep -qF -- "$1" "$STUB_LOG"; }
has() { grep -qF -- "$1" <<<"$LEG_OUT" || fail "no '$1' in: $LEG_OUT"; }
not_built() { ! called "buildvm.sh" || fail "a build was started"; }
all_stopped() { [ "$(sort -u "$STUB_STATE"/*)" = stopped ] || fail "a VM still runs: $(head "$STUB_STATE"/*)"; }
no_lock() { [ ! -e "$LOCK" ] || fail "the lock is still there: $(cat "$LOCK")"; }
group_gone() { ! kill -0 -- "-$(cat "$TMP/pgid")" 2>/dev/null || fail "the build's process group is still alive"; }
clean_end() { no_lock; all_stopped; group_gone; }
# The PATH without any folder that holds a cloudflare.
no_cloudflare_path() {
  local d out="" IFS=:
  for d in $PATH; do
    [ -x "$d/cloudflare" ] || out="${out:+$out:}$d"
  done
  echo "$out"
}
other_lock() {
  mkdir -p "$(dirname "$LOCK")"
  printf 'project=Other\nsession=o1\nstarted=2026-01-02T03:04:05Z\npurpose=x\nvm=\n' >"$LOCK"
}

# --- Cases -------------------------------------------------------------------------------------------------------
case_held_lock() {
  reset_case
  other_lock
  cp "$LOCK" "$TMP/lock.before"
  leg 75 start "$TAG" "$SHA"
  has "Linux lock held by Other since 2026-01-02T03:04:05Z: wait and re-run /cf-ship, or pass --no-linux"
  leg 75 preflight
  leg 0 abort "$TAG"
  cmp -s "$LOCK" "$TMP/lock.before" || fail "the other session's lock changed"
  not_built
  [ ! -e "$LEG" ] || fail "start wrote a .leg"
  ! grep -qE '^vmpal (start|stop)' "$STUB_LOG" || fail "a VM was started or stopped"
}

case_foreign_vm() {
  reset_case
  echo running >"$STUB_STATE/$GUI"
  leg 76 preflight
  leg 76 start "$TAG" "$SHA"
  has "$GUI"
  not_built
  no_lock
  [ "$(<"$STUB_STATE/$GUI")" = running ] || fail "the foreign VM was stopped"
}

case_preflight_fails() {
  reset_case
  STUB_KEY_RC=44 leg 1 start "$TAG" "$SHA"
  has "no Keychain item"
  no_lock
  STUB_SIGN_RC=1 leg 1 start "$TAG" "$SHA"
  no_lock
  STUB_CF_RC=1 leg 1 start "$TAG" "$SHA"
  has "run ! cloudflare auth login"
  no_lock
  STUB_APT_SIGN_RC=1 leg 1 start "$TAG" "$SHA"
  has "sign-apt.sh --preflight failed"
  no_lock
  # No cloudflare anywhere on the PATH (neither the stub's folder nor one that holds a real one).
  PATH="$(no_cloudflare_path)" leg 1 preflight
  has "install the official Cloudflare CLI as 'cloudflare'"
  mv "$STUB_STATE/$AMD" "$STUB_STATE/unknown"
  leg 1 start "$TAG" "$SHA"
  has "VMPal does not know the build-amd64 VM"
  no_lock
  leg 1 start "$TAG" 0123456789abcdef0123456789abcdef01234567
  leg 1 start v9.9.9 "$SHA"
  has "not 9.9.9"
  leg 64 start "$TAG"
  not_built
  no_lock
  [ ! -e "$LEG" ] || fail "start wrote a .leg"
}

case_preflight_ok() {
  reset_case
  leg 0 preflight
  [ "$(last_line)" = "==> Linux: ready" ] || fail "last line: $(last_line)"
  called "sign-feed.sh --preflight" || fail "no trial build"
  called "cloudflare auth whoami" || fail "the Cloudflare login was not checked"
  called "sign-apt.sh --preflight" || fail "the apt key was not checked"
  ! called "apt-publish.sh" || fail "the live apt repo was checked without the sources file at HEAD"
  not_built
  no_lock
  ! grep -qE '^vmpal (start|stop)' "$STUB_LOG" || fail "a VM was started or stopped"
}

# HEAD ships the apt source: the live repo has to answer, or no release starts.
case_preflight_apt_live() {
  reset_case
  trap 'git -C "$ROOT" reset -q --hard "$LATER"' EXIT
  mkdir -p "$ROOT/linux/packaging/deb"
  echo "Types: deb" >"$ROOT/linux/packaging/deb/echodiar.sources"
  git -C "$ROOT" add linux/packaging/deb/echodiar.sources
  commit -m sources
  STUB_LIVE_RC=1 leg 1 preflight
  has "seed the apt repo first, docs/RELEASING.md §4.0"
  called "apt-publish.sh --check-live" || fail "the live apt repo was not checked"
  STUB_LIVE_RC=1 leg 1 start "$TAG" "$SHA"
  not_built
  no_lock
  : >"$STUB_LOG"
  leg 0 preflight
  [ "$(last_line)" = "==> Linux: ready" ] || fail "last line: $(last_line)"
  called "apt-publish.sh --check-live" || fail "the live apt repo was not checked"
}

case_start_abort() {
  reset_case
  export STUB_BUILD_SLEEP=20
  leg 0 start "$TAG" "$SHA"
  [ "$(leg_get sha)" = "$SHA" ] || fail ".leg sha is $(leg_get sha)"
  grep -qx "session=ship-$TAG" "$LOCK" || fail "the lock is not the release's: $(cat "$LOCK")"
  [ "$(ps -o pgid= -p "$(leg_get pid)" | tr -d ' ')" = "$(leg_get pid)" ] || fail "the build has no group of its own"
  leg 1 start "$TAG" "$SHA"
  has "already runs"
  [ -e "$LOCK" ] || fail "the refused start released the lock"
  leg 0 abort "$TAG"
  clean_end
  called "vmpal stop $ARM" || fail "the build VM was not stopped"
  ! called "build-done" || fail "the build was not ended"
  [ ! -e "$LEG" ] || fail "abort left the .leg"
  # The second one does nothing, also when another session has taken the lock since.
  other_lock
  cp "$STUB_LOG" "$TMP/log.before"
  leg 0 abort "$TAG"
  grep -qx project=Other "$LOCK" || fail "the second abort took the other session's lock"
  cmp -s "$STUB_LOG" "$TMP/log.before" || fail "the second abort called a tool"
  leg 1 finish "$TAG" "$SHA"
}

case_finish_no_attach() {
  reset_case
  leg 0 start "$TAG" "$SHA"
  ! called "build-done" || fail "start waited for the build"
  leg 0 finish "$TAG" "$SHA" --no-attach
  called "build-done" || fail "finish did not wait for the build"
  called "buildvm.sh all package --ref $SHA (ship-$TAG)" || fail "wrong build: $(grep buildvm "$STUB_LOG")"
  [ "$(last_line)" = "Linux: built, not attached ($OUT/release/$TAG)" ] || fail "last line: $(last_line)"
  [ -f "$OUT/release/$TAG/SHA256SUMS-linux.txt" ] || fail "the packages are gone"
  [ -f "$OUT/logs/$TAG.build.log" ] || fail "no log on the SSD"
  ! called "release.sh --attach" || fail "release.sh was called"
  clean_end
  # Resume: the kept packages are attached later, without a build or the lock, also after a start that failed.
  STUB_KEY_RC=44 leg 1 start "$TAG" "$SHA"
  no_lock
  leg 0 finish "$TAG" "$SHA"
  called "release.sh --attach $TAG --yes" || fail "the kept packages were not attached"
}

case_finish_attach() {
  reset_case
  leg 0 start "$TAG" "$SHA"
  leg 0 finish "$TAG" "$SHA"
  [ "$(grep -nF build-done "$STUB_LOG" | cut -d: -f1)" -lt "$(grep -nF "release.sh --attach" "$STUB_LOG" | cut -d: -f1)" ] ||
    fail "attached before the build ended"
  called "release.sh --attach $TAG --yes" || fail "not attached: $(cat "$STUB_LOG")"
  [ "$(last_line)" = "Linux: attached (AppImage + .deb, x64 + arm64), apt published" ] || fail "last line: $(last_line)"
  clean_end
}

# The re-run hint passes the tag as the commit.
case_tag_as_ref() {
  reset_case
  leg 0 start "$TAG" "$TAG"
  [ "$(leg_get sha)" = "$SHA" ] || fail ".leg sha is $(leg_get sha), not the tag's commit"
  leg 0 finish "$TAG" "$TAG"
  clean_end
}

case_attach_fails() {
  reset_case
  leg 0 start "$TAG" "$SHA"
  STUB_ATTACH_RC=1 leg 2 finish "$TAG" "$SHA"
  has "re-run: linux/scripts/release.sh --attach $TAG --yes"
  [ -f "$OUT/release/$TAG/SHA256SUMS-linux.txt" ] || fail "the packages are gone"
  clean_end
}

case_build_fails() {
  reset_case
  export STUB_BUILD_RC=7
  leg 0 start "$TAG" "$SHA"
  leg 1 finish "$TAG" "$SHA"
  has "the build failed (exit 7"
  has "scripts/linux-leg.sh start $TAG $SHA"
  ! called "release.sh" || fail "a failed build was attached"
  clean_end
  # A re-run does not read the old status.
  unset STUB_BUILD_RC
  leg 0 start "$TAG" "$SHA"
  leg 0 finish "$TAG" "$SHA"
  clean_end
}

case_build_times_out() {
  reset_case
  export STUB_BUILD_SLEEP=20
  leg 0 start "$TAG" "$SHA"
  ECHODIAR_LINUX_LEG_TIMEOUT=1 leg 1 finish "$TAG" "$SHA"
  has "took more than 1 s"
  clean_end
}

case_sha_mismatch() {
  reset_case
  export STUB_BUILD_SLEEP=20
  leg 0 start "$TAG" "$SHA"
  leg 1 finish "$TAG" "$LATER"
  has "start built $SHA, not $LATER"
  ! called "release.sh" || fail "packages of another commit were attached"
  clean_end
}

# Built and finished as one commit, but the tag on origin is another.
case_tag_mismatch() {
  reset_case
  leg 0 start "$TAG" "$LATER"
  leg 1 finish "$TAG" "$LATER"
  has "the tag is the commit $SHA"
  has "scripts/linux-leg.sh start $TAG $TAG"
  ! called "release.sh --attach" || fail "packages of another commit were attached"
  clean_end
}

# The record of the packages: owner-only, and needed by finish, which also stops when the files are not those in it.
case_record() {
  local record="$ROOT/release/linux/$TAG.packages" name="EchoDiar-${TAG#v}-x86_64.AppImage"
  reset_case
  leg 0 start "$TAG" "$SHA"
  leg 0 finish "$TAG" "$SHA" --no-attach
  called "release.sh --check $TAG" || fail "the packages were not checked"
  [ "$(stat -f %Lp "$record")" = 600 ] || fail "the record has the mode $(stat -f %Lp "$record")"
  [ "$(head -n 1 "$record")" = "commit=$SHA" ] || fail "the record is not of $SHA: $(head -n 1 "$record")"
  [ "$(wc -l <"$record" | tr -d ' ')" = 6 ] || fail "the record has $(wc -l <"$record") lines, not 6"
  grep -qxF "$(echo "$name" | shasum -a 256 | cut -d' ' -f1) $((${#name} + 1)) $name" "$record" || fail "wrong: $(cat "$record")"
  export STUB_CHECK_RC=1
  leg 1 finish "$TAG" "$SHA"
  has "are not the ones that were built"
  has "scripts/linux-leg.sh start $TAG $SHA"
  export STUB_CHECK_RC=0
  mv "$record" "$record.old"
  leg 1 finish "$TAG" "$SHA"
  has "is not the record of $SHA"
  ! called "release.sh --attach" || fail "packages without a record were attached"
  clean_end
}

# A build that ends well without one of the files has no packages.
case_record_fails() {
  reset_case
  export STUB_LOSE="echodiar_${TAG#v}_arm64.deb"
  leg 0 start "$TAG" "$SHA"
  leg 1 finish "$TAG" "$SHA"
  has "the build failed (exit 1"
  [ ! -e "$ROOT/release/linux/$TAG.packages" ] || fail "a record was written"
  clean_end
}

# A ref that does not resolve: finish ends the build and releases the lock, as for another commit.
case_bad_ref() {
  reset_case
  export STUB_BUILD_SLEEP=20
  leg 0 start "$TAG" "$SHA"
  leg 1 finish "$TAG" no-such-ref
  has "'no-such-ref' is not a commit here"
  has "scripts/linux-leg.sh start $TAG $SHA"
  ! called "build-done" || fail "the build was not ended"
  clean_end
}

# A signal to a waiting finish leaves the build and the lock to the next finish (ship.sh's EXIT handler).
case_finish_interrupted() {
  local pid rc=0
  reset_case
  export STUB_BUILD_SLEEP=1.5
  leg 0 start "$TAG" "$SHA"
  "$LEG_SH" finish "$TAG" "$SHA" >/dev/null 2>&1 &
  pid=$!
  sleep 0.7
  kill -TERM "$pid"
  wait "$pid" || rc=$?
  [ "$rc" = 143 ] || fail "the interrupted finish exited $rc"
  [ -e "$LOCK" ] || fail "the lock was released under a running build"
  leg 0 finish "$TAG" "$SHA" --no-attach
  called "build-done" || fail "the build was ended"
  clean_end
}

# --- Run ---------------------------------------------------------------------------------------------------------
passed=0
failed=0
for c in case_held_lock case_foreign_vm case_preflight_fails case_preflight_ok case_preflight_apt_live \
    case_start_abort case_finish_no_attach \
    case_finish_attach case_tag_as_ref case_attach_fails case_build_fails case_build_times_out case_sha_mismatch \
    case_tag_mismatch case_record case_record_fails case_bad_ref case_finish_interrupted; do
  if ( "$c" ); then
    echo "ok   ${c#case_}"
    passed=$((passed + 1))
  else
    echo "FAIL ${c#case_}"
    failed=$((failed + 1))
  fi
done

if [ "$BEFORE" != "$(snapshot)" ]; then
  echo "FAIL this checkout's release/linux/ changed" >&2
  failed=$((failed + 1))
fi

if (( failed > 0 )); then
  echo "$passed passed, $failed failed"
  exit 1
fi
echo "$passed passed"
