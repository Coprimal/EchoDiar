#!/usr/bin/env bash
# Builds EchoDiar for Linux in the shared Linux build VMs (VMPal Agent OS, ubuntu:22.04).
#
#   buildvm.sh <arm64|amd64> setup             apt packages + .NET SDK (idempotent), then sync
#   buildvm.sh <arm64|amd64> sync              copy this checkout into /build/EchoDiar/src
#   buildvm.sh <arm64|amd64> gate              check the generated strings, sync, build linux/EchoDiar.Linux.slnx, run
#                                               the tests
#   buildvm.sh <arm64|amd64> publish [--debug] sync, self-contained publish with the pinned ffmpeg and the libVLC
#                                               bundle next to the app, copy back to $OUT/publish/<rid>
#   buildvm.sh amd64 smoke [<dir|.AppImage>]   run the app with --smoke under xvfb (amd64 only)
#
# VM ids come from the registry linux-vms.conf (ECHODIAR_LINUX_VMS_CONF overrides its path). The
# script takes the Linux lock (vmlock.sh acquire + switch) and never releases it. ECHODIAR_SESSION is
# required. Exit codes: 75 lock held, 76 a Linux VM runs without a lock, 124 a VM command timed out.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
VMLOCK="$SCRIPT_DIR/vmlock.sh"
SSD=/Volumes/Thi2TB
REGISTRY="${ECHODIAR_LINUX_VMS_CONF:-$SSD/vmpal-build/linux-vms.conf}"
OUT="$SSD/vmpal-build/EchoDiar"
VMPAL_MACHINE='/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine'
TIMEOUT="${ECHODIAR_GATE_TIMEOUT:-1800}s"

ROOT=/build/EchoDiar
BUILD_USER="${BUILD_USER:-builder}"
DOTNET_SDK=10.0.402 # keep equal to linux/global.json
APP_PROJECT=linux/src/EchoDiar.Linux.App/EchoDiar.Linux.App.csproj
APP_TFM=net10.0-desktop
APP_EXE=EchoDiar
TEST_FILTER='Category!=Native&Category!=NativeLLM'
# The static ffmpeg bundled next to the app (spikes/decisions.md 1.5): BtbN's 9.1 GPL build from a month-end
# autobuild, which BtbN keeps for two years (daily builds only 14 days). Asset name and sha256 per arch below.
FFMPEG_RELEASE=https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/autobuild-2026-11-30-12-45
# Windows tests that fail on Linux, by FullyQualifiedName (baseline from spikes/decisions.md 1.0).
KNOWN_LINUX_FAILURES=()
# apt packages (phase 1 task 1.0 list, plus the libVLC packages spike 1.9 added).
APT_PACKAGES=(curl ca-certificates xz-utils python3 rsync xvfb xauth dbus dbus-x11 libx11-6 libxrandr2
  libxi6 libxcursor1 libfontconfig1 libgl1 libicu70 libpulse0 libpipewire-0.3-0 gstreamer1.0-pipewire
  gstreamer1.0-plugins-base gstreamer1.0-plugins-good libsecret-1-0 libvlc-dev libvlc5 vlc-plugin-base
  vlc-plugin-video-output ffmpeg strace file desktop-file-utils appstream dpkg-dev patchelf)

# Exported in every build-user command inside the VM.
ENV_PROLOGUE="export HOME=$ROOT/home DOTNET_ROOT=$ROOT/dotnet NUGET_PACKAGES=$ROOT/nuget/ \
DOTNET_CLI_HOME=$ROOT/home XDG_CACHE_HOME=$ROOT/cache PATH=$ROOT/dotnet:/usr/local/bin:/usr/bin:/bin \
DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1"

usage() {
  echo "usage: ECHODIAR_SESSION=<session> buildvm.sh <arm64|amd64> <setup|sync|gate|publish [--debug]|smoke [<dir|.AppImage>]>" >&2
  exit 2
}

not_ready() {
  echo "not ready: $*" >&2
  exit 1
}

vmpal() {
  if type -P vmpal >/dev/null 2>&1; then
    command vmpal "$@"
  else
    "$VMPAL_MACHINE" --cli "$@"
  fi
}

# vm_root <script>: run a bash script in the VM as root (apt, mkdir, chown only).
vm_root() {
  vmpal exec "$VM" --timeout "$TIMEOUT" -- /bin/bash -lc "set -eo pipefail; $1"
}

# vm_build <script>: run a bash script in the VM as BUILD_USER, with ENV_PROLOGUE. It starts in $ROOT:
# exec's working directory is /root, which BUILD_USER can't read (find fails to restore it).
vm_build() {
  local inner
  inner="$(printf '%q' "$ENV_PROLOGUE; set -eo pipefail; $1")"
  vmpal exec "$VM" --timeout "$TIMEOUT" -- /bin/bash -lc \
    "cd $ROOT && setpriv --reuid=$BUILD_USER --regid=$BUILD_USER --init-groups env HOME=$ROOT/home /bin/bash -lc $inner"
}

# Fails when the build would run as root (expanded in the VM, hence the single quotes).
# shellcheck disable=SC2016
NOT_ROOT='[ "$(id -u)" != 0 ] || { echo "refusing to build as root" >&2; exit 1; }; echo "build user: $(whoami)"'

# --- arguments, checked before the lock or a VM is touched ---------------------------------------

ARCH="${1:-}"
MODE="${2:-}"
[[ $# -ge 2 ]] || usage
shift 2
case "$ARCH" in
  arm64)
    ROLE=build-arm64 RID=linux-arm64
    FFMPEG_ASSET=ffmpeg-n9.1-7-gb19b76de55-linuxarm64-gpl-9.1
    FFMPEG_SHA256=4d1269102e02fc809d6564c8c914b955e8210c7cda4a0ae6abaa8601a6388c0f
    ;;
  amd64)
    ROLE=build-amd64 RID=linux-x64
    FFMPEG_ASSET=ffmpeg-n9.1-7-gb19b76de55-linux64-gpl-9.1
    FFMPEG_SHA256=1baa4ab43583a6c9882e7c7e61ed3bf16f8f09254c9a4265d616c30fe1fdf173
    ;;
  *) usage ;;
esac
CONFIG=Release
SMOKE_ARG=""
case "$MODE" in
  setup | sync | gate) [[ $# -eq 0 ]] || usage ;;
  publish)
    [[ $# -eq 0 || ($# -eq 1 && $1 == --debug) ]] || usage
    [[ $# -eq 1 ]] && CONFIG=Debug
    ;;
  smoke)
    [[ $ARCH == amd64 ]] || { echo "smoke runs only in the amd64 build VM" >&2; exit 2; }
    [[ $# -le 1 ]] || usage
    SMOKE_ARG="${1:-}"
    if [[ -n $SMOKE_ARG ]]; then
      [[ -d $SMOKE_ARG || ($SMOKE_ARG == *.AppImage && -f $SMOKE_ARG) ]] ||
        { echo "smoke: $SMOKE_ARG is not a folder or an .AppImage" >&2; exit 2; }
    fi
    ;;
  *) usage ;;
esac
SESSION="${ECHODIAR_SESSION:-}"
[[ -n $SESSION ]] || { echo "ECHODIAR_SESSION is required" >&2; exit 2; }

TOP="$(git -C "$SCRIPT_DIR" rev-parse --show-toplevel)"
if [[ $MODE == publish && ! -f $TOP/$APP_PROJECT ]]; then
  echo "publish: $APP_PROJECT not found in $TOP (the Linux head comes with task 2.3)" >&2
  exit 1
fi
if [[ $MODE == gate ]]; then
  STRINGS_DIR=linux/src/EchoDiar.Linux.App/Strings
  CHECK="$(cd "$TOP" && python3 -I windows/tools/xcstrings_to_resw.py --extra $STRINGS_DIR/Linux.xcstrings \
    --out $STRINGS_DIR --check 2>&1)" || { printf '%s\n' "$CHECK" "gate: the Linux strings check failed" >&2; exit 1; }
fi

# --- preflight ------------------------------------------------------------------------------------

[[ -d $SSD ]] || not_ready "$SSD is not mounted"
[[ -f $REGISTRY ]] || not_ready "no $ROLE in linux-vms.conf"
VM="$(sed -n "s/^$ROLE=//p" "$REGISTRY" | head -n 1)"
[[ -n $VM ]] || not_ready "no $ROLE in linux-vms.conf"
vmpal info "$VM" --json >/dev/null 2>&1 || not_ready "VMPal does not know the $ROLE VM $VM"
mkdir -p "$OUT/incoming" "$OUT/logs" "$OUT/publish"

"$VMLOCK" acquire "buildvm $ARCH $MODE"
"$VMLOCK" switch "$VM"

# Busy: another controller, a mask, or no command execution. The CLI status has no exec-jobs field
# (checked 2026-12-13), so running exec jobs are left to the Linux lock and the caller's vmpal_status.
STATUS="$(vmpal status "$VM" --json)" || not_ready "$ROLE VM $VM has no status"
BUSY="$(jq -r '[
    (if .controller != "free" then "controller " + (.controller | tostring) else empty end),
    (if (.mask.state // "off") != "off" then "mask " + .mask.state else empty end),
    (if .executionAvailable != true then "no command execution" else empty end)
  ] | join(", ")' <<<"$STATUS")"
[[ -z $BUSY ]] || not_ready "$ROLE VM $VM is busy: $BUSY"

# --- modes ----------------------------------------------------------------------------------------

# sync: tar this checkout's files, copy the tar in, mirror it into $ROOT/src, chown to BUILD_USER.
do_sync() {
  local tar="$OUT/incoming/src-$ARCH.tar" list
  list="$(mktemp)"
  if [[ $SESSION == ship-* ]]; then
    # A release builds committed HEAD only.
    git -C "$TOP" archive --format=tar -o "$tar" HEAD
  else
    # Tracked and untracked-unignored files that exist, without build output or dotenv files.
    git -C "$TOP" ls-files -z -co --exclude-standard | while IFS= read -r -d '' p; do
      [[ -e $TOP/$p || -L $TOP/$p ]] || continue
      [[ /$p =~ /(bin|obj|node_modules)/ || ${p##*/} =~ ^\.env(\..*)?$ ]] && continue
      printf '%s\0' "$p"
    done >"$list"
    (cd "$TOP" && COPYFILE_DISABLE=1 tar -cf "$tar" --no-xattrs --no-mac-metadata --null -T "$list")
  fi
  rm -f "$list"
  vmpal cp "$tar" "$VM:$ROOT/incoming/src.tar" >/dev/null
  vm_root "mkdir -p $ROOT/incoming/tree $ROOT/src
find $ROOT/incoming/tree -mindepth 1 -delete
tar --warning=no-unknown-keyword -xf $ROOT/incoming/src.tar -C $ROOT/incoming/tree
rsync -a --delete $ROOT/incoming/tree/ $ROOT/src/
find $ROOT/incoming/tree -mindepth 1 -delete
chown -R $BUILD_USER:$BUILD_USER $ROOT
echo \"synced \$(find $ROOT/src -type f | wc -l) files into $ROOT/src\""
}

do_setup() {
  vm_root "id $BUILD_USER >/dev/null 2>&1 || { echo 'not ready: no build user $BUILD_USER in the VM' >&2; exit 1; }
missing=''
for p in ${APT_PACKAGES[*]}; do
  dpkg-query -W -f='\${Status}' \"\$p\" 2>/dev/null | grep -q 'install ok installed' || missing=\"\$missing \$p\"
done
if [ -z \"\$missing\" ]; then
  echo 'apt: already installed (${#APT_PACKAGES[@]} packages)'
else
  echo \"apt: installing\$missing\"
  apt-get update -q
  DEBIAN_FRONTEND=noninteractive apt-get install -y -q --no-install-recommends \$missing
fi
mkdir -p $ROOT/src $ROOT/dotnet $ROOT/nuget $ROOT/artifacts $ROOT/home $ROOT/cache $ROOT/publish $ROOT/spikes $ROOT/incoming
chown -R $BUILD_USER:$BUILD_USER $ROOT"
  vm_build "$NOT_ROOT
if dotnet --list-sdks 2>/dev/null | grep -q '^$DOTNET_SDK '; then
  echo 'dotnet: SDK $DOTNET_SDK already installed'
else
  echo 'dotnet: installing SDK $DOTNET_SDK'
  curl -fsSL https://dot.net/v1/dotnet-install.sh -o $ROOT/cache/dotnet-install.sh
  bash $ROOT/cache/dotnet-install.sh --version $DOTNET_SDK --install-dir $ROOT/dotnet --no-path
fi
dotnet --version"
  do_sync
}

do_gate() {
  local log="$OUT/logs/gate-$ARCH.log" filter="$TEST_FILTER" run_args="" f rc=0 uno
  do_sync
  for f in ${KNOWN_LINUX_FAILURES[@]+"${KNOWN_LINUX_FAILURES[@]}"}; do
    filter="$filter&FullyQualifiedName!=$f"
  done
  [[ $ARCH == amd64 ]] && run_args="-- xUnit.MaxParallelThreads=1"
  vm_build "$NOT_ROOT
cd $ROOT/src/linux
dotnet build EchoDiar.Linux.slnx --artifacts-path $ROOT/artifacts -warnaserror -nologo -v:minimal" 2>&1 | tee "$log" || rc=$?
  [[ $rc -eq 0 ]] || { echo "gate: build failed ($rc), log $log" >&2; exit "$rc"; }
  uno="$({ grep -iE 'warning UNO0001' "$log" || true; } | sort -u | wc -l | tr -d ' ')"
  echo "UNO0001 $uno"
  vm_build "$NOT_ROOT
cd $ROOT/src
if [ -d linux/tests ]; then
  find linux/tests -name '*.csproj' | sort | while read -r p; do
    dotnet test \"\$p\" --artifacts-path $ROOT/artifacts -nologo $run_args </dev/null
  done
fi
dotnet test windows/tests/EchoDiar.Tests/EchoDiar.Tests.csproj --filter $(printf '%q' "$filter") \
  --artifacts-path $ROOT/artifacts -nologo $run_args" 2>&1 | tee -a "$log" || rc=$?
  [[ $rc -eq 0 ]] || { echo "gate: tests failed ($rc), log $log" >&2; exit "$rc"; }
  echo "LINUX GATE OK $ARCH"
}

# codecs_script: the VM script that puts the codecs next to the published app ($ROOT/publish/$RID): the pinned ffmpeg
# (downloaded once into $ROOT/cache, checked against its sha256 on every use) and the libVLC bundle built from the
# VM's packages by linux/scripts/bundle-vlc.py. The Windows libVLC (libvlc/) must not be there.
codecs_script() {
  local dir="$ROOT/publish/$RID" tarball="$ROOT/cache/$FFMPEG_ASSET.tar.xz"
  cat <<EOF
if ! echo '$FFMPEG_SHA256  $tarball' | sha256sum --check --status 2>/dev/null; then
  echo 'ffmpeg: downloading $FFMPEG_ASSET'
  curl -fsSL -o '$tarball.part' '$FFMPEG_RELEASE/$FFMPEG_ASSET.tar.xz'
  echo '$FFMPEG_SHA256  $tarball.part' | sha256sum --check --quiet
  mv '$tarball.part' '$tarball'
fi
tar -xJf '$tarball' -C $ROOT/cache '$FFMPEG_ASSET/bin/ffmpeg'
install -m 755 '$ROOT/cache/$FFMPEG_ASSET/bin/ffmpeg' $dir/ffmpeg
echo "ffmpeg: \$($dir/ffmpeg -hide_banner -version | head -n 1)"
if [ -e $dir/libvlc ]; then echo 'publish: dropping the Windows libVLC (libvlc/)'; rm -rf $dir/libvlc; fi
python3 -I $ROOT/src/linux/scripts/bundle-vlc.py $dir/vlc
echo "vlc: \$(du -sh $dir/vlc | cut -f1), \$(find $dir/vlc -name '*_plugin.so' | wc -l) plugins"
EOF
}

do_publish() {
  do_sync
  vm_build "$NOT_ROOT
mkdir -p $ROOT/publish/$RID
find $ROOT/publish/$RID -mindepth 1 -delete
cd $ROOT/src
dotnet publish $APP_PROJECT -c $CONFIG -f $APP_TFM -r $RID --self-contained true \
  --artifacts-path $ROOT/artifacts -o $ROOT/publish/$RID -nologo -v:minimal
$(codecs_script)
tar -C $ROOT/publish -cf $ROOT/publish/$RID.tar $RID"
  vmpal cp "$VM:$ROOT/publish/$RID.tar" "$OUT/incoming/$RID.tar" >/dev/null
  rm -rf -- "${OUT:?}/publish/${RID:?}"
  tar -xf "$OUT/incoming/$RID.tar" -C "$OUT/publish"
  echo "$OUT/publish/$RID"
}

do_smoke() {
  local dir="$ROOT/publish/$RID" app="./$APP_EXE" log="$OUT/logs/smoke-$ARCH.log" rc=0 name extra=""
  do_sync
  if [[ -d $SMOKE_ARG ]]; then
    (cd "$SMOKE_ARG/.." && COPYFILE_DISABLE=1 tar --no-xattrs --no-mac-metadata -cf "$OUT/incoming/smoke.tar" "$(basename "$SMOKE_ARG")")
    name="$(basename "$SMOKE_ARG")"
    vmpal cp "$OUT/incoming/smoke.tar" "$VM:$ROOT/incoming/smoke.tar" >/dev/null
    vm_root "mkdir -p $ROOT/publish/smoke
find $ROOT/publish/smoke -mindepth 1 -delete
tar --warning=no-unknown-keyword -xf $ROOT/incoming/smoke.tar -C $ROOT/publish/smoke
chown -R $BUILD_USER:$BUILD_USER $ROOT/publish/smoke"
    dir="$ROOT/publish/smoke/$name"
  elif [[ -n $SMOKE_ARG ]]; then
    name="$(basename "$SMOKE_ARG")"
    vm_root "mkdir -p $ROOT/publish/smoke
find $ROOT/publish/smoke -mindepth 1 -delete"
    vmpal cp "$SMOKE_ARG" "$VM:$ROOT/publish/smoke/$name" >/dev/null
    vm_root "chown -R $BUILD_USER:$BUILD_USER $ROOT/publish/smoke && chmod +x $(printf '%q' "$ROOT/publish/smoke/$name")"
    dir="$ROOT/publish/smoke" app="./$name" extra="export APPIMAGE_EXTRACT_AND_RUN=1;"
  fi
  vm_build "$NOT_ROOT
$extra
cd $(printf '%q' "$dir")
[ -x $(printf '%q' "$app") ] || { echo \"smoke: no $app in $dir\" >&2; exit 1; }
dbus-run-session -- xvfb-run -a timeout --kill-after=5 90 $(printf '%q' "$app") --smoke" 2>&1 | tee "$log" || rc=$?
  [[ $rc -eq 0 ]] || { echo "smoke: the app exited with $rc, log $log" >&2; exit "$rc"; }
  grep -q 'smoke: main window shown' "$log" || { echo "smoke: no 'smoke: main window shown' in $log" >&2; exit 1; }
  echo "LINUX SMOKE OK $ARCH"
}

case "$MODE" in
  setup) do_setup ;;
  sync) do_sync ;;
  gate) do_gate ;;
  publish) do_publish ;;
  smoke) do_smoke ;;
esac
