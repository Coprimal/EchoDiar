#!/usr/bin/env bash
# Builds EchoDiar for Linux in the shared Linux build VMs (VMPal Agent OS, ubuntu:22.04).
#
#   buildvm.sh <arm64|amd64> setup             apt packages + .NET SDK (idempotent); no sync
#   buildvm.sh <arm64|amd64> sync              copy this checkout into /build/EchoDiar/src
#   buildvm.sh <arm64|amd64> gate              check the generated strings, sync, build linux/EchoDiar.Linux.slnx, run
#                                               the tests
#   buildvm.sh <arm64|amd64> publish [--debug] sync, self-contained publish with the pinned ffmpeg and the libVLC
#                                               bundle next to the app, copy back to $OUT/publish/<rid>
#   buildvm.sh <arm64|amd64|all> package [--debug] [--version <x.y.z>] [--ref <sha|tag>]
#                                               publish, then make the AppImage and the .deb of project.yml's version in
#                                               $OUT/release/v<x.y.z>; with --debug or --version (test
#                                               builds) in $OUT/release/test-<x.y.z>. all: deletes both arches' old
#                                               files, then arm64, then amd64, then SHA256SUMS-linux.txt over the four files. One
#                                               arch: the other arch's files stay, SHA256SUMS-linux.txt is deleted.
#                                               --ref (ship-* sessions only): the version and the sources of that commit,
#                                               not of HEAD
#   buildvm.sh amd64 smoke [<dir|.AppImage>]   run the app with --smoke under xvfb (amd64 only)
#   buildvm.sh <arm64|amd64> clean             empty the VM's build output (artifacts/, publish/), keep its caches and
#                                               SDK; prints the size before and after. No sync
#
# A ship-* session builds committed files only: HEAD, or --ref. Its package is always a full build: it empties the VM's
# build output first.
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
FFMPEG_TAG=autobuild-2026-11-30-12-45
FFMPEG_RELEASE=https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/$FFMPEG_TAG
FFMPEG_COMMIT=b19b76de5528db185d0887a931957afbb16d3194 # the upstream commit in the asset's name
# The AppImage tools, sha256 per arch below (the tags are releases, but GitHub does not lock their assets).
APPIMAGETOOL_RELEASE=https://github.com/AppImage/appimagetool/releases/download/1.9.1
APPIMAGE_RUNTIME_RELEASE=https://github.com/AppImage/type2-runtime/releases/download/20251108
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
  echo "usage: ECHODIAR_SESSION=<session> buildvm.sh <arm64|amd64> <setup|sync|gate|publish [--debug]|smoke [<dir|.AppImage>]|clean>" >&2
  echo "       ECHODIAR_SESSION=<session> buildvm.sh <arm64|amd64|all> package [--debug] [--version <x.y.z>] [--ref <sha|tag>]" >&2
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
    APPIMAGE_ARCH=aarch64
    APPIMAGETOOL_SHA256=f0837e7448a0c1e4e650a93bb3e85802546e60654ef287576f46c71c126a9158
    APPIMAGE_RUNTIME_SHA256=00cbdfcf917cc6c0ff6d3347d59e0ca1f7f45a6df1a428a0d6d8a78664d87444
    ;;
  amd64)
    ROLE=build-amd64 RID=linux-x64
    FFMPEG_ASSET=ffmpeg-n9.1-7-gb19b76de55-linux64-gpl-9.1
    FFMPEG_SHA256=1baa4ab43583a6c9882e7c7e61ed3bf16f8f09254c9a4265d616c30fe1fdf173
    APPIMAGE_ARCH=x86_64
    APPIMAGETOOL_SHA256=ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0
    APPIMAGE_RUNTIME_SHA256=2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d
    ;;
  all)
    [[ $MODE == package ]] || usage
    ;;
  *) usage ;;
esac
CONFIG=Release
SMOKE_ARG=""
VERSION=""
REF=""
RELEASE_PREFIX=v
PACKAGE_ARGS=() # of "all", for each arch
case "$MODE" in
  setup | sync | gate | clean) [[ $# -eq 0 ]] || usage ;;
  publish)
    [[ $# -eq 0 || ($# -eq 1 && $1 == --debug) ]] || usage
    [[ $# -eq 1 ]] && CONFIG=Debug
    ;;
  package)
    while [[ $# -gt 0 ]]; do
      case "$1" in
        --debug)
          CONFIG=Debug RELEASE_PREFIX=test-
          PACKAGE_ARGS+=(--debug)
          ;;
        --version)
          [[ $# -ge 2 && -n $2 ]] || usage
          VERSION="$2" RELEASE_PREFIX=test-
          PACKAGE_ARGS+=(--version "$2")
          shift
          ;;
        --ref)
          [[ $# -ge 2 && -n $2 && $2 != -* ]] || usage
          REF="$2"
          shift
          ;;
        *) usage ;;
      esac
      shift
    done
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
if [[ $SESSION == ship-* ]]; then
  # A release builds one commit: resolved here once, and handed to both arches by "all".
  COMMIT="$(git -C "$TOP" rev-parse --verify --quiet "${REF:-HEAD}^{commit}")" ||
    { echo "${REF:-HEAD} is not a commit in $TOP" >&2; exit 2; }
  [[ -z $REF ]] || git -C "$TOP" cat-file -e "$COMMIT:linux/scripts/buildvm.sh" 2>/dev/null ||
    { echo "--ref $REF has no Linux app (no linux/scripts/buildvm.sh)" >&2; exit 2; }
  PACKAGE_ARGS+=(--ref "$COMMIT")
elif [[ -n $REF ]]; then
  echo "--ref is only for ship-* sessions (ECHODIAR_SESSION is $SESSION)" >&2
  exit 2
fi
if [[ $MODE == publish && ! -f $TOP/$APP_PROJECT ]]; then
  echo "publish: $APP_PROJECT not found in $TOP (the Linux head comes with task 2.3)" >&2
  exit 1
fi
if [[ $MODE == package ]]; then
  if [[ -z $VERSION ]]; then
    # The version macOS, Windows and Linux share, from the sources do_sync copies.
    if [[ $SESSION == ship-* ]]; then PROJECT="$(git -C "$TOP" show "$COMMIT:project.yml")"; else PROJECT="$(<"$TOP/project.yml")"; fi
    VERSION="$(sed -n 's/^ *MARKETING_VERSION: *//p' <<<"$PROJECT" | head -n 1 | tr -d '"')"
  fi
  [[ $VERSION =~ ^(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){2}$ ]] || { echo "package: \"$VERSION\" is not a version x.y.z" >&2; exit 2; }
  RELEASE_DIR="$OUT/release/$RELEASE_PREFIX$VERSION"
  if [[ $ARCH == all ]]; then
    [[ -d $SSD ]] || not_ready "$SSD is not mounted"
    # The lock first: the files may be those of another session's run.
    "$VMLOCK" acquire "buildvm all package"
    # Both arches' files before either build: a run that fails half-way leaves no file of an earlier one.
    FILES=("EchoDiar-$VERSION-"{aarch64,x86_64}.AppImage "echodiar_${VERSION}_"{arm64,amd64}.deb)
    mkdir -p "$RELEASE_DIR"
    (cd "$RELEASE_DIR" && rm -f -- "${FILES[@]}" SHA256SUMS-linux.txt)
    for ARCH in arm64 amd64; do
      "${BASH_SOURCE[0]}" "$ARCH" package ${PACKAGE_ARGS[@]+"${PACKAGE_ARGS[@]}"}
    done
    SUMS="$(cd "$RELEASE_DIR" && shasum -a 256 -- "${FILES[@]}")"
    tee "$RELEASE_DIR/SHA256SUMS-linux.txt" <<<"$SUMS"
    echo "$RELEASE_DIR"
    exit
  fi
  APPIMAGE="EchoDiar-$VERSION-$APPIMAGE_ARCH.AppImage"
  DEB="echodiar_${VERSION}_$ARCH.deb"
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
    git -C "$TOP" archive --format=tar -o "$tar" "$COMMIT"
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
  curl --proto '=https' -fsSL https://dot.net/v1/dotnet-install.sh -o $ROOT/cache/dotnet-install.sh
  bash $ROOT/cache/dotnet-install.sh --version $DOTNET_SDK --install-dir $ROOT/dotnet --no-path
fi
dotnet --version"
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

# fetch_pinned <sha256> <url> <file>, run in the VM: downloads <file> once, and checks its sha256 on every use.
fetch_pinned() {
  if ! echo "$1  $3" | sha256sum --check --status 2>/dev/null; then
    echo "downloading ${3##*/}"
    curl --proto '=https' -fsSL -o "$3.part" "$2"
    echo "$1  $3.part" | sha256sum --check --quiet
    mv "$3.part" "$3"
  fi
}

# clear_appimage_magic <file>, run in the VM: zeroes the "AI\x02" in an AppImage's ELF header. With them the amd64 VM
# (Rosetta) can't run the file ("Exec format error"), probably because its binfmt entry expects zeros there.
clear_appimage_magic() {
  printf '\0\0\0' | dd of="$1" bs=1 seek=8 conv=notrunc status=none
}

# codecs_script: the VM script that puts the codecs next to the published app ($ROOT/publish/$RID): the pinned ffmpeg
# (downloaded once into $ROOT/cache, checked against its sha256 on every use) and the libVLC bundle built from the
# VM's packages by linux/scripts/bundle-vlc.py. The Windows libVLC (libvlc/) must not be there.
codecs_script() {
  local dir="$ROOT/publish/$RID" tarball="$ROOT/cache/$FFMPEG_ASSET.tar.xz"
  cat <<EOF
$(declare -f fetch_pinned)
fetch_pinned '$FFMPEG_SHA256' '$FFMPEG_RELEASE/$FFMPEG_ASSET.tar.xz' '$tarball'
tar -xJf '$tarball' -C $ROOT/cache '$FFMPEG_ASSET/bin/ffmpeg' '$FFMPEG_ASSET/LICENSE.txt'
install -m 755 '$ROOT/cache/$FFMPEG_ASSET/bin/ffmpeg' $dir/ffmpeg
echo "ffmpeg: \$($dir/ffmpeg -hide_banner -version | head -n 1)"
if [ -e $dir/libvlc ]; then echo 'publish: dropping the Windows libVLC (libvlc/)'; rm -rf $dir/libvlc; fi
python3 -I $ROOT/src/linux/scripts/bundle-vlc.py $dir/vlc
echo "vlc: \$(du -sh $dir/vlc | cut -f1), \$(find $dir/vlc -name '*_plugin.so' | wc -l) plugins"
EOF
}

# publish_script [<dotnet argument>]: the VM script that publishes the app, with its codecs, into $ROOT/publish/$RID.
publish_script() {
  cat <<EOF
mkdir -p $ROOT/publish/$RID
find $ROOT/publish/$RID -mindepth 1 -delete
cd $ROOT/src
dotnet publish $APP_PROJECT -c $CONFIG -f $APP_TFM -r $RID --self-contained true \
  --artifacts-path $ROOT/artifacts -o $ROOT/publish/$RID -nologo -v:minimal $*
$(codecs_script)
EOF
}

do_publish() {
  do_sync
  vm_build "$NOT_ROOT
$(publish_script)
tar -C $ROOT/publish -cf $ROOT/publish/$RID.tar $RID"
  vmpal cp "$VM:$ROOT/publish/$RID.tar" "$OUT/incoming/$RID.tar" >/dev/null
  rm -rf -- "${OUT:?}/publish/${RID:?}"
  tar -xf "$OUT/incoming/$RID.tar" -C "$OUT/publish"
  echo "$OUT/publish/$RID"
}

# Run in the VM: makes $APPIMAGE and $DEB in $ROOT/publish/package from the published app ($ROOT/publish/$RID).
package_in_vm() {
  local work="$ROOT/publish/package" src="$ROOT/src" id=dinh.thi.EchoDiar uuid=echodiar-helper@coprimal.dev
  local tool="$ROOT/cache/appimagetool-${APPIMAGETOOL_RELEASE##*/}-$APPIMAGE_ARCH"
  local runtime="$ROOT/cache/appimage-runtime-${APPIMAGE_RUNTIME_RELEASE##*/}-$APPIMAGE_ARCH"
  local appdir="$work/AppDir" deb="$work/deb" app tree doc f list
  local conffiles=(/etc/apt/sources.list.d/echodiar.sources /etc/apt/keyrings/echodiar-archive-keyring.pgp)
  app="$appdir/usr/lib/echodiar"
  rm -rf "$work"
  mkdir -p "$appdir/usr/lib" "$deb/usr/lib" "$deb/usr/bin" "$deb/usr/share/gnome-shell/extensions" "$deb/DEBIAN"

  # The app reports its assembly version (Package.Current.Id.Version), so read it from the built files.
  for f in EchoDiar.dll echodiar-mcp.dll; do
    list="$(python3 -I -c 'import sys
data, key = open(sys.argv[1], "rb").read(), "Assembly Version".encode("utf-16-le")
at = data.rindex(key) + len(key)
print(data[at:at + 60].decode("utf-16-le").strip("\0").split("\0")[0])' "$ROOT/publish/$RID/$f")"
    echo "$f: version $list"
    [[ $list == "$VERSION.0" ]] || { echo "package: $f is $list, not $VERSION.0" >&2; exit 1; }
  done

  # The app folder: Whisper.net and LLamaSharp load only runtimes/<this RID>; no symbols in a Release, as on Windows.
  cp -a "$ROOT/publish/$RID" "$app"
  find "$app/runtimes" -mindepth 1 -maxdepth 1 ! -name "$RID" -exec rm -r {} +
  [[ $CONFIG == Debug ]] || find "$app" -name '*.pdb' -delete
  cp -a "$app" "$deb/usr/lib/"
  for tree in "$appdir" "$deb"; do
    install -D "$src/linux/packaging/$id.desktop" "$tree/usr/share/applications/$id.desktop"
    install -D "$src/linux/packaging/$id.metainfo.xml" "$tree/usr/share/metainfo/$id.metainfo.xml"
    for f in 256 512; do
      install -D "$src/assets/logo_square_$f.png" "$tree/usr/share/icons/hicolor/${f}x$f/apps/$id.png"
    done
    install -D "$src/LICENSE" "$tree/usr/share/doc/echodiar/copyright"
  done

  # The .deb: the distribution's ffmpeg and libVLC (Depends), the GNOME extension in the system's folder.
  mv "$deb/usr/lib/echodiar/gnome-extension/$uuid" "$deb/usr/share/gnome-shell/extensions/"
  rm -r "$deb/usr/lib/echodiar/"{ffmpeg,vlc,gnome-extension}
  mkdir "$deb/usr/lib/echodiar/vlc"
  ln -s "../../$(dpkg-architecture -qDEB_HOST_MULTIARCH)/libvlc.so.5" "$deb/usr/lib/echodiar/vlc/libvlc.so"
  install "$src/linux/packaging/deb/echodiar" "$deb/usr/bin/echodiar"
  ln -s ../lib/echodiar/echodiar-mcp "$deb/usr/bin/echodiar-mcp"
  # Its apt source and keyring as conffiles: dpkg keeps a user's edit, "Enabled: no" or deletion; a purge removes them.
  install -D -m 644 "$src/linux/packaging/deb/echodiar.sources" "$deb/etc/apt/sources.list.d/echodiar.sources"
  install -D -m 644 "$src/linux/packaging/deb/echodiar-archive-keyring.pgp" "$deb/etc/apt/keyrings/echodiar-archive-keyring.pgp"
  printf '%s\n' "${conffiles[@]}" >"$deb/DEBIAN/conffiles"
  sed -e "s/@VERSION@/$VERSION/" -e "s/@ARCH@/$ARCH/" -e "s/@INSTALLED_SIZE@/$(du -sk "$deb/usr" | cut -f1)/" \
    "$src/linux/packaging/deb/control.in" >"$deb/DEBIAN/control"

  # The AppImage: the bundled GPL ffmpeg and Ubuntu's libVLC, with their licences and where their sources are.
  install "$src/linux/packaging/AppRun" "$appdir/AppRun"
  sed -i 's/^Exec=.*/Exec=AppRun %u/' "$appdir/usr/share/applications/$id.desktop"
  cp "$appdir/usr/share/applications/$id.desktop" "$appdir/usr/share/icons/hicolor/256x256/apps/$id.png" "$appdir/"
  doc="$appdir/usr/share/doc/echodiar"
  install -D "$ROOT/cache/$FFMPEG_ASSET/LICENSE.txt" "$doc/ffmpeg/LICENSE.txt"
  printf '%s\n' "usr/lib/echodiar/ffmpeg is an unmodified build of FFmpeg under the GNU GPL version 3 (LICENSE.txt)." \
    "EchoDiar runs it as a separate program." \
    "Binary: $FFMPEG_RELEASE/$FFMPEG_ASSET.tar.xz" \
    "FFmpeg source: https://github.com/FFmpeg/FFmpeg/tree/$FFMPEG_COMMIT" \
    "Build scripts, with the exact source of every library in it (x264 and others):" \
    "https://github.com/FFmpeg-Builds/FFmpeg-Builds/tree/$FFMPEG_TAG" >"$doc/ffmpeg/SOURCE.txt"
  find "$app/vlc" -name '*.so*' -type f -printf '*/%f\n' | sort -u | xargs dpkg -S | cut -d: -f1 | sort -u >"$work/vlc-packages"
  while read -r f; do
    install -D "/usr/share/doc/$f/copyright" "$doc/vlc/$f.copyright"
  done <"$work/vlc-packages"
  {
    echo "usr/lib/echodiar/vlc holds files of these Ubuntu 22.04 packages; only their RUNPATH was changed. Their sources:"
    # shellcheck disable=SC2016 # dpkg-query's fields
    xargs dpkg-query -W -f '${Package} ${Version}: https://launchpad.net/ubuntu/+source/${source:Package}/${source:Version}\n' \
      <"$work/vlc-packages"
  } >"$doc/vlc/SOURCE.txt"
  list="$(find "$appdir" -name 'libwayland*')"
  [[ -z $list ]] || { echo "package: libwayland must come from the system: $list" >&2; exit 1; }

  for tree in "$appdir" "$deb"; do
    find "$tree" -type d -exec chmod 755 {} +
    find "$tree" -type f -exec chmod 644 {} +
    for f in AppRun usr/bin/echodiar usr/lib/echodiar/{EchoDiar,echodiar-mcp,createdump,ffmpeg}; do
      [[ ! -e $tree/$f ]] || chmod 755 "$tree/$f"
    done
    desktop-file-validate "$tree/usr/share/applications/$id.desktop"
    appstreamcli validate --no-net "$tree/usr/share/metainfo/$id.metainfo.xml"
  done

  cd "$work"
  dpkg-deb --build --root-owner-group deb "$DEB"
  dpkg-deb -I "$DEB"
  list="$(dpkg-deb -c "$DEB")"
  [[ "$(awk '{ print $2 }' <<<"$list" | sort -u)" == root/root ]] || { echo "package: $DEB has files not owned by root" >&2; exit 1; }
  if grep '/ffmpeg$' <<<"$list"; then echo "package: $DEB has an ffmpeg" >&2; exit 1; fi
  [[ "$(dpkg-deb -I "$DEB" conffiles)" == "$(printf '%s\n' "${conffiles[@]}")" ]] ||
    { echo "package: $DEB conffiles are not ${conffiles[*]}" >&2; exit 1; }
  for f in "${conffiles[@]}"; do
    awk -v f=".$f" '$1 == "-rw-r--r--" && $2 == "root/root" && $6 == f { found = 1 } END { exit !found }' <<<"$list" ||
      { echo "package: $DEB lacks $f as -rw-r--r-- root/root" >&2; exit 1; }
  done

  fetch_pinned "$APPIMAGETOOL_SHA256" "$APPIMAGETOOL_RELEASE/appimagetool-$APPIMAGE_ARCH.AppImage" "$tool"
  fetch_pinned "$APPIMAGE_RUNTIME_SHA256" "$APPIMAGE_RUNTIME_RELEASE/runtime-$APPIMAGE_ARCH" "$runtime"
  install "$tool" "$work/appimagetool"
  clear_appimage_magic "$work/appimagetool"
  # No FUSE in the VM. appstreamcli ran above: appimagetool looks only for *.appdata.xml.
  ARCH="$APPIMAGE_ARCH" APPIMAGE_EXTRACT_AND_RUN=1 ./appimagetool --no-appstream --runtime-file "$runtime" AppDir "$APPIMAGE"
}

do_package() {
  local f
  # The other arch's files stay and may be from an older run, so one arch never leaves checksums: only "all" writes them.
  mkdir -p "$RELEASE_DIR"
  rm -f "$RELEASE_DIR/$APPIMAGE" "$RELEASE_DIR/$DEB" "$RELEASE_DIR/SHA256SUMS-linux.txt"
  # A commit's files have its time, which can be older than the output of a later development build: MSBuild would then
  # take that output, made from other sources, as up to date.
  [[ $SESSION != ship-* ]] || do_clean
  do_sync
  vm_build "$NOT_ROOT
$(publish_script "-p:EchoDiarVersion=$VERSION")"
  vm_build "$NOT_ROOT
$(declare -p ROOT RID ARCH CONFIG VERSION APPIMAGE DEB APPIMAGE_ARCH FFMPEG_TAG FFMPEG_RELEASE FFMPEG_ASSET FFMPEG_COMMIT \
    APPIMAGETOOL_RELEASE APPIMAGETOOL_SHA256 APPIMAGE_RUNTIME_RELEASE APPIMAGE_RUNTIME_SHA256)
$(declare -f fetch_pinned clear_appimage_magic package_in_vm)
package_in_vm"
  for f in "$APPIMAGE" "$DEB"; do
    vmpal cp "$VM:$ROOT/publish/package/$f" "$RELEASE_DIR/$f" >/dev/null
  done
  echo "$RELEASE_DIR"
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
    vm_root "$(declare -f clear_appimage_magic)
clear_appimage_magic $(printf '%q' "$ROOT/publish/smoke/$name")
chown -R $BUILD_USER:$BUILD_USER $ROOT/publish/smoke && chmod +x $(printf '%q' "$ROOT/publish/smoke/$name")"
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

do_clean() {
  vm_root "echo \"before: \$(du -sh $ROOT)\"
for d in $ROOT/artifacts $ROOT/publish; do
  [ ! -d \$d ] || find \$d -mindepth 1 -delete
done
echo \"after: \$(du -sh $ROOT)\""
}

case "$MODE" in
  setup) do_setup ;;
  sync) do_sync ;;
  gate) do_gate ;;
  publish) do_publish ;;
  package) do_package ;;
  smoke) do_smoke ;;
  clean) do_clean ;;
esac
