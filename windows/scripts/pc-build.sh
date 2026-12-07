#!/usr/bin/env bash
# Builds local, unpushed Windows changes on the x64 build PC (a real Windows PC reached over ssh) and registers the
# Debug x64 app there for testing.
#
#   windows/scripts/pc-build.sh                # build and register
#   windows/scripts/pc-build.sh -Test          # also run EchoDiar.Tests there
#   windows/scripts/pc-build.sh -Launch        # then start the app on the PC's desktop
#
# The link to the PC is slow, so the sources never go over it: the PC's clone checks out the base commit from origin
# (the merge base with this branch's upstream, else with origin/main; it must be pushed) and applies a patch of
# every windows/ change since it, committed or not, untracked files included (ignored ones left out). The patch is
# made with a temporary index: the real one is not touched. pc-build.ps1 builds over ssh and leaves the layout in
# C:\thi\build\layout. Registering it (and -Launch) runs through VMPal, in the PC owner's session: Windows refuses
# Add-AppxPackage from an ssh (network) logon. So the PC must be listed in VMPal (a Remote computer); when VMPal is
# not connected to it, this script connects it and disconnects it again at the end (the PC keeps running as it was).
# ECHODIAR_PC_SSH names another ssh host, ECHODIAR_PC_VMPAL another VMPal entry.
set -euo pipefail

host="${ECHODIAR_PC_SSH:-winbuild}"
pcvm="${ECHODIAR_PC_VMPAL:-HuyCom}"
if command -v vmpal >/dev/null; then
  VMPAL=(vmpal)
else
  VMPAL=('/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine' --cli)
fi

tmp=""
connected=0
on_exit() {
  if [ -n "$tmp" ]; then
    rm -rf "$tmp"
  fi
  if [ "$connected" = 1 ]; then
    "${VMPAL[@]}" stop "$pcvm" >/dev/null || echo "could not disconnect VMPal from $pcvm: vmpal stop $pcvm" >&2
  fi
}
trap on_exit EXIT

launch=0
test=false
for arg in "$@"; do
  case "$(printf '%s' "$arg" | tr '[:upper:]' '[:lower:]')" in
    -launch) launch=1 ;;
    -test) test=true ;;
    *)
      echo "usage: $0 [-Launch] [-Test]" >&2
      exit 2
      ;;
  esac
done

if ! ssh -o ConnectTimeout=15 -o BatchMode=yes "$host" "echo ok" >/dev/null 2>&1; then
  echo "not reachable: $host" >&2
  exit 1
fi

repo=$(git -C "$(dirname "$0")" rev-parse --show-toplevel)
cd "$repo"
git fetch -q origin
upstream=origin/main
if git rev-parse -q --verify '@{upstream}' >/dev/null 2>&1; then
  upstream='@{upstream}'
fi
base=$(git merge-base HEAD "$upstream")
if [ -z "$(git branch -r --contains "$base")" ]; then
  echo "base $base is not on origin: push it" >&2
  exit 1
fi

tmp=$(mktemp -d)
GIT_INDEX_FILE="$tmp/index" git read-tree HEAD
GIT_INDEX_FILE="$tmp/index" git add -A -- windows/
GIT_INDEX_FILE="$tmp/index" git diff --binary --cached "$base" -- windows/ >"$tmp/patch"
size=$(wc -c <"$tmp/patch" | tr -d ' ')
if [ "$size" -gt $((5 * 1024 * 1024)) ]; then
  echo "patch is $(((size + 1024 * 1024 - 1) / (1024 * 1024))) MB: push it, then run again" >&2
  exit 1
fi
echo "==> base $base, patch of $size bytes"

# One line per statement: powershell -Command - runs its input line by line, and a multi-line block with a blank
# line in it does not run. pc-build.ps1 goes as base64 and runs as a script block; it ends with exit 0 or 1, so the
# last line (exit 1) is reached only when it could not run at all.
rc=0
{
  printf "\$PatchB64 = '"
  base64 <"$tmp/patch" | tr -d '\n'
  printf "'\n"
  printf "try { \$s = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('"
  base64 <"$repo/windows/scripts/pc-build.ps1" | tr -d '\n'
  printf "')); & ([scriptblock]::Create(\$s)) -Base '%s' -PatchB64 \$PatchB64 -Test:\$%s } " "$base" "$test"
  printf "catch { [Console]::Error.WriteLine(\"error: \$_\"); exit 1 }\n"
  printf 'exit 1\n'
} | ssh -o BatchMode=yes "$host" powershell -NoProfile -NonInteractive -Command - || rc=$?
[ "$rc" = 0 ] || exit "$rc"

# Registration, through VMPal (see above). Single quotes: PowerShell code, with only double-quoted strings in it.
# shellcheck disable=SC2016
register='$ErrorActionPreference = "Stop"; try { $layout = "C:\thi\build\layout"; '\
'$old = Get-AppxPackage -Name dinh.thi.EchoDiar; '\
'if ($old -and $old.InstallLocation.TrimEnd([char]92) -ne $layout) { '\
'$prefix = $old.InstallLocation.TrimEnd([char]92) + [char]92; '\
'$procs = @(Get-Process -Name EchoDiar.App -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) }); '\
'if ($procs.Count -gt 0) { $procs | Stop-Process -Force; $procs | Wait-Process -Timeout 30 }; '\
'if ($old.IsDevelopmentMode) { Remove-AppxPackage -Package $old.PackageFullName -PreserveApplicationData } else { Remove-AppxPackage -Package $old.PackageFullName } }; '\
'Add-AppxPackage -Register "$layout\AppxManifest.xml" -ForceApplicationShutdown; '\
'Get-AppxPackage -Name dinh.thi.EchoDiar | Format-List Version, Architecture, IsDevelopmentMode, InstallLocation | Out-String } '\
'catch { [Console]::Error.WriteLine("error: $_"); exit 1 }'

can_exec() {
  "${VMPAL[@]}" status "$pcvm" --json 2>/dev/null | jq -e '.executionAvailable == true' >/dev/null
}
if ! can_exec; then
  # Only a link this script made is cut again at the end.
  state=$("${VMPAL[@]}" info "$pcvm" --json 2>/dev/null | jq -r '.state // ""') || state=""
  if [ "$state" = "disconnected" ]; then
    echo "==> connecting VMPal to $pcvm"
    connected=1
    "${VMPAL[@]}" start "$pcvm" --wait >/dev/null || true
  fi
  if ! can_exec; then
    echo "cannot reach $pcvm through VMPal; register by hand on the PC:" >&2
    printf '%s\n' '  Add-AppxPackage -Register C:\thi\build\layout\AppxManifest.xml -ForceApplicationShutdown' >&2
    exit 1
  fi
fi
"${VMPAL[@]}" exec "$pcvm" -- powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "$register"
echo "==> registered"

if [ "$launch" = 1 ]; then
  # explorer.exe exits 1 even when it starts the app.
  "${VMPAL[@]}" exec "$pcvm" -- explorer.exe 'shell:AppsFolder\dinh.thi.EchoDiar_41vne1tfmpqjg!App' || true
  echo "==> launched EchoDiar (the window shows in ~10 s)"
fi
