#!/usr/bin/env bash
# Builds the Windows app in the Windows VM from this checkout, instead of waiting for CI (the WinUI build needs
# Windows: its XAML compiler, makepri.exe and mt.exe are Windows-only exes).
#
#   windows/scripts/vm-build.sh -Install -Launch                # Debug app, arm64, registered and started
#   windows/scripts/vm-build.sh -Arch x64 -Install -Launch      # x64 cross-build (runs emulated)
#   windows/scripts/vm-build.sh -Arch both                      # both apps
#   windows/scripts/vm-build.sh -NoApp -Test                    # tests only
#   windows/scripts/vm-build.sh -Configuration Release
#
# Checks first that the VM is ready (its SSD mounted, VMPal Tools connected, no agent or mask on it), starting it
# when it is stopped or suspended (never stopping it). Then mirrors the tracked and untracked, not ignored windows/
# sources to ~/Downloads/EchoDiarBuild-src, the VM's Z:\Downloads\EchoDiarBuild-src, keeping timestamps so MSBuild
# stays incremental, and runs vm-build.ps1 there. Arguments go as they are to vm-build.ps1 (-Arch arm64|x64|both,
# -Configuration Debug|Release, -Install, -Test, -NoApp), except -Launch: it starts the installed app after a
# successful build, in its own exec (a launch from inside the build's PowerShell does not start the app).
# ECHODIAR_WIN_VM names another VM.
set -euo pipefail

VM="${ECHODIAR_WIN_VM:-WinVM2}"
if command -v vmpal >/dev/null; then
  VMPAL=(vmpal)
else
  VMPAL=('/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine' --cli)
fi

started=0
on_exit() {
  if [ "$started" = 1 ]; then
    echo "started $VM; stop it with: vmpal stop $VM" >&2
  fi
}
trap on_exit EXIT

not_ready() {
  echo "not ready: $*" >&2
  exit 1
}

launch=0
args=()
for arg in "$@"; do
  if [ "$(printf '%s' "$arg" | tr '[:upper:]' '[:lower:]')" = "-launch" ]; then
    launch=1
  else
    args+=("$arg")
  fi
done

# Readiness, before any copy. Each check fails closed: a missing field is not ready.
[ -d /Volumes/Thi2TB ] || not_ready "/Volumes/Thi2TB is not mounted (the VM lives on it)"

# status fails on a VM that isn't running; info says its state either way.
info=$("${VMPAL[@]}" info "$VM" --json) || not_ready "$VM not found or VMPal not running"
state=$(jq -r '.state // ""' <<<"$info") || not_ready "$VM info is not JSON"
if [ "$state" = "stopped" ] || [ "$state" = "suspended" ]; then
  echo "==> starting $VM ($state)"
  started=1
  "${VMPAL[@]}" start "$VM" --wait || not_ready "$VM did not start"
fi
status=$("${VMPAL[@]}" status "$VM" --json) || not_ready "$VM status failed"
jq -e 'type == "object"' >/dev/null <<<"$status" || not_ready "$VM status is not JSON"

require() { # <jq path> <expected JSON value>
  jq -e "$1 == $2" >/dev/null <<<"$status" ||
    not_ready "$VM $1 is $(jq -c "$1" <<<"$status"), not $2"
}
require '.state' '"running"'
require '.available' 'true'
require '.vm.tools.connected' 'true'
require '.executionAvailable' 'true'
require '.enabled' 'true'
require '.authorized' 'true'
require '.controller' '"free"'
require '.mask.state' '"off"'

repo=$(git -C "$(dirname "$0")" rev-parse --show-toplevel)
mirror="$HOME/Downloads/EchoDiarBuild-src"
mkdir -p "$mirror"
rsync -a --delete --delete-excluded \
  --filter='dir-merge,- .gitignore' --exclude='.DS_Store' \
  --include='/windows/***' --exclude='*' \
  "$repo/" "$mirror/"

rc=0
"${VMPAL[@]}" exec "$VM" --timeout 2h -- powershell.exe -NoProfile -ExecutionPolicy Bypass \
  -File 'Z:\Downloads\EchoDiarBuild-src\windows\scripts\vm-build.ps1' ${args[@]+"${args[@]}"} || rc=$?
[ "$rc" = 0 ] || exit "$rc"

if [ "$launch" = 1 ]; then
  # explorer.exe exits 1 even when it starts the app.
  "${VMPAL[@]}" exec "$VM" -- explorer.exe 'shell:AppsFolder\dinh.thi.EchoDiar_41vne1tfmpqjg!App' || true
  echo "==> launched EchoDiar (the window shows in ~10 s)"
fi
