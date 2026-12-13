#!/usr/bin/env bash
# Builds and signs an EchoDiar Windows release in the Windows VM, the local counterpart of
# .github/workflows/windows-release.yml, through windows/scripts/vm-release.ps1 (docs/RELEASING.md).
#
#   windows/scripts/vm-release.sh ready                                  # can a local release run now?
#   windows/scripts/vm-release.sh build vX.Y.Z --sha <sha>               # unsigned build, no secret
#   windows/scripts/vm-release.sh sign vX.Y.Z --sha <sha> [--out DIR]    # sign, fetch and check
#   windows/scripts/vm-release.sh clean vX.Y.Z [--stop-vm]               # free the VM's disk
#   windows/scripts/vm-release.sh clean-ready                            # can clean run now?
#   windows/scripts/vm-release.sh check-clean                            # no release key left in the VM?
#
# ready       never starts or stops the VM: a stopped or suspended VM gives "not ready: stopped". Otherwise checks the
#             SSD, VMPal (state, Tools, exec, agent control, no controller or mask), no live EchoDiar lock and no
#             foreign build process in the guest, the VM's disk (diskUsedGB < 270), the release PFX, the Keychain
#             item holding its password (60 s timeout: "keychain prompt" asks for Always Allow), the PFX's pin
#             (or "pin checked in the VM" when openssl can't read it) and the WINDOWS_PUBLIC_PUBLISHER variable.
#             Prints "ready" on stdout and exits 0, else "not ready: <reason>" on stderr and exits 1.
# build       git archive of <sha>'s windows/ into ~/Downloads/EchoDiarRelease-src/<tag>-<sha7>.tar, this checkout's
#             windows/scripts/ mirrored to ~/Downloads/EchoDiarRelease-tools (old tags lack the scripts), then
#             vm-release.ps1 -Step build (the Store variant when the four WINDOWS_STORE_* variables are set). The
#             output also goes to release/windows/<tag>.local-build.log, unless stdout already is that file.
# sign        refuses a tag on origin whose commit is not <sha>, a <sha> not on origin/main, and a live EchoDiar lock
#             in the guest (another sign or build: nothing then runs in the VM). Reads the release
#             PFX and its password into variables that are never exported, printed or written, and passes them to
#             one exec only (vmpal exec --env NAME takes this Mac's value off the command line). That exec runs a
#             bootstrap that checks the SHA-256 of the mirrored vm-release.ps1 and check-package.ps1 against this
#             checkout's and runs the checked bytes with -Step sign. -Step check-clean runs once before that exec (a
#             crashed run's unchecked key-store baseline) and always follows it (a trap set before the exec: also on
#             failure, timeout or interrupt); when either fails, sign prints
#             "error: release key may remain in the Windows VM" and exits 3. The files come back through
#             ~/Downloads/.EchoDiarRelease-out/<tag>.partial, are checked with release.sh --check and moved to DIR
#             (default release/windows/<tag>, must not exist); DIR.local-build then holds two lines: <sha>, local.
# clean       vm-release.ps1 -Step clean (the tag's out tree and the variant trees; the NuGet cache stays), then,
#             only when it succeeded, the tag's tar and out folder in ~/Downloads, the VM's diskUsedGB before and after.
#             --stop-vm then shuts the VM down (not forced) unless a live EchoDiar lock or a foreign build process is in
#             the guest: the caller passes it only when its flow started the VM.
# clean-ready a light check before clean: VM running and free, Tools connected, no live EchoDiar lock.
# check-clean runs -Step check-clean alone (after "release key may remain in the Windows VM"), with no key;
#             exits 3 when it fails.
#
# ECHODIAR_WIN_VM names another VM; ECHODIAR_SIGN_TIMEOUT sets the sign exec's timeout (default 30m, at most 30m:
# check-clean's sign window assumes it).
set -euo pipefail

VM="${ECHODIAR_WIN_VM:-WinVM2}"
if command -v vmpal >/dev/null; then
  VMPAL=(vmpal)
else
  VMPAL=('/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine' --cli)
fi
GH_REPO="Coprimal/EchoDiar"
DEV_PUBLISHER="CN=EchoDiar Dev"
APPINSTALLER_URI="https://echodiar.coprimal.dev/windows/EchoDiar.appinstaller"
PIN_FILE="windows/packaging/release-cert.sha256"
PFX="$HOME/.config/echodiar/windows-release-cert.pfx"
KEYCHAIN_SERVICE="echodiar-windows-release-cert"
KEYCHAIN_ACCOUNT="ci"
DISK_LIMIT_GB=270
SRC_DIR="$HOME/Downloads/EchoDiarRelease-src"
TOOLS_DIR="$HOME/Downloads/EchoDiarRelease-tools"
OUT_DIR="$HOME/Downloads/.EchoDiarRelease-out"
PS1_WIN='Z:\Downloads\EchoDiarRelease-tools\windows\scripts\vm-release.ps1'
PS=(powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass)

USAGE="usage: windows/scripts/vm-release.sh ready
       windows/scripts/vm-release.sh build vX.Y.Z --sha <sha>
       windows/scripts/vm-release.sh sign vX.Y.Z --sha <sha> [--out DIR]
       windows/scripts/vm-release.sh clean vX.Y.Z [--stop-vm]
       windows/scripts/vm-release.sh clean-ready
       windows/scripts/vm-release.sh check-clean"

usage() { echo "$USAGE" >&2; exit 64; }
die() { echo "error: $*" >&2; exit 1; }
not_ready() { echo "not ready: $*" >&2; exit 1; }

# --- Args --------------------------------------------------------------------------------------------------------
(( $# > 0 )) || usage
CMD="$1"
shift
TAG=""
SHA=""
OUT=""
STOP_VM=false
case "$CMD" in
  ready|clean-ready|check-clean) (( $# == 0 )) || usage ;;
  build|sign|clean)
    (( $# > 0 )) || usage
    TAG="$1"
    shift
    while (( $# > 0 )); do
      case "$1" in
        --sha) [[ "$CMD" != clean && $# -gt 1 ]] || usage; SHA="$2"; shift ;;
        --out) [[ "$CMD" == sign && $# -gt 1 && -n "$2" ]] || usage; OUT="$2"; shift ;;
        --stop-vm) [[ "$CMD" == clean ]] || usage; STOP_VM=true ;;
        *) usage ;;
      esac
      shift
    done
    [[ "$CMD" == clean || -n "$SHA" ]] || usage
    ;;
  -h|--help) echo "$USAGE"; exit 0 ;;
  *) usage ;;
esac
# A relative --out is the caller's: resolved before the cd below.
[[ -z "$OUT" || "$OUT" == /* ]] || OUT="$PWD/$OUT"

REPO="$(git -C "$(dirname "$0")" rev-parse --show-toplevel)"
cd "$REPO"

for tool in git gh jq rsync shasum perl; do
  command -v "$tool" >/dev/null 2>&1 || die "$tool not found"
done

# --- Helpers -----------------------------------------------------------------------------------------------------
# Checks TAG (vX.Y.Z, each part 0-65535, no leading zeros) and SHA; sets VERSION and VERSION4.
check_release_args() {
  local part='(0|[1-9][0-9]{0,4})' p
  [[ "$TAG" =~ ^v$part\.$part\.$part$ ]] || die "the tag must be vX.Y.Z (0-65535, no leading zeros), not '$TAG'"
  for p in "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}" "${BASH_REMATCH[3]}"; do
    (( p <= 65535 )) || die "version part $p of $TAG is above 65535"
  done
  VERSION="${TAG#v}"
  VERSION4="$VERSION.0"
  [[ -z "$SHA" || "$SHA" =~ ^[0-9a-f]{40}$ ]] || die "--sha must be 40 lowercase hex characters, not '$SHA'"
}

# The release certificate subject from the repository variable (as release.sh --check reads it). Whitelisted: the
# value goes into a single-quoted PowerShell literal of the sign bootstrap.
read_publisher() {
  local publisher re='^CN=[A-Za-z0-9 .,_-]+$'
  publisher="$(gh variable get WINDOWS_PUBLIC_PUBLISHER --repo "$GH_REPO" 2>/dev/null || true)"
  [[ -n "$publisher" && "$publisher" != "$DEV_PUBLISHER" && "$publisher" != *$'\n'* ]] || return 1
  [[ "$publisher" =~ $re ]] || return 1
  printf '%s\n' "$publisher"
}

# The VM's diskUsedGB from vmpal info, one decimal ("?" when unknown).
vm_disk() {
  "${VMPAL[@]}" info "$VM" --json 2>/dev/null | jq -r 'if (.diskUsedGB | type) == "number"
    then (.diskUsedGB * 10 | round / 10 | tostring) else "?" end' 2>/dev/null || echo "?"
}

# The VM state checks shared by ready and clean-ready; never starts or stops the VM. Sets INFO.
check_vm() {
  local state status path expected
  [ -d /Volumes/Thi2TB ] || not_ready "/Volumes/Thi2TB is not mounted (the VM lives on it)"
  # status fails on a VM that isn't running; info says its state either way.
  INFO="$("${VMPAL[@]}" info "$VM" --json 2>/dev/null)" || not_ready "$VM not found or VMPal not running"
  state="$(jq -r '.state // ""' <<<"$INFO" 2>/dev/null)" || not_ready "$VM info is not JSON"
  if [ "$state" = "stopped" ] || [ "$state" = "suspended" ]; then
    not_ready "stopped"
  fi
  status="$("${VMPAL[@]}" status "$VM" --json 2>/dev/null)" || not_ready "$VM status failed (state: ${state:-unknown})"
  jq -e 'type == "object"' >/dev/null 2>&1 <<<"$status" || not_ready "$VM status is not JSON"
  while read -r path expected; do
    jq -e "$path == $expected" >/dev/null 2>&1 <<<"$status" ||
      not_ready "$VM $path is $(jq -c "$path" <<<"$status" 2>/dev/null), not $expected"
  done <<'EOF'
.state "running"
.available true
.vm.tools.connected true
.executionAvailable true
.enabled true
.authorized true
.controller "free"
.mask.state "off"
EOF
}

# One PowerShell line from a heredoc: newlines become spaces (statements end with ';' there).
ps_line() { tr '\n' ' ' <<<"$1"; }

# The guest-side busy probe: a live EchoDiar lock (vm-build.ps1's format, "<PID> <start time>"), and with
# @PROCS@ = yes a foreign build process (vm-build.ps1's list; command lines under C:\Build\EchoDiar are ours).
read -r -d '' BUSY_PS <<'PS' || true
$ErrorActionPreference = 'Stop';
$root = 'C:\Build\EchoDiar';
$lock = 'C:\Build\EchoDiar\.lock';
$busy = @();
if (Test-Path -LiteralPath $lock) {
  $other = ('' + (Get-Content -LiteralPath $lock -Raw)).Trim() -split ' ', 2;
  $otherPid = 0;
  if ($other.Count -eq 2 -and [int]::TryParse($other[0], [ref]$otherPid)) {
    $proc = Get-Process -Id $otherPid -ErrorAction SilentlyContinue;
    if ($proc -and $proc.StartTime.ToString('o') -eq $other[1]) { $busy += ('live EchoDiar lock (PID ' + $otherPid + ')') }
  }
};
if ('@PROCS@' -eq 'yes') {
  $foreign = @(Get-CimInstance Win32_Process | Where-Object {
    $_.Name -match '^(MSBuild|dotnet|VBCSCompiler|cargo|rustc|link)\.exe$' -and
    -not ($_.CommandLine -and $_.CommandLine.IndexOf($root, [StringComparison]::OrdinalIgnoreCase) -ge 0) });
  if ($foreign.Count -gt 0) {
    $busy += ('foreign build process(es): ' + (($foreign | ForEach-Object { $_.Name + ' ' + $_.ProcessId }) -join ', '))
  }
};
if ($busy.Count -gt 0) { 'busy: ' + ($busy -join '; ') } else { 'ok' }
PS

# not_ready unless the guest probe prints exactly "ok". $1: yes to also refuse foreign build processes.
check_guest_free() {
  local out
  out="$("${VMPAL[@]}" exec "$VM" --timeout 2m -- "${PS[@]}" -Command "$(ps_line "${BUSY_PS//@PROCS@/$1}")" 2>&1)" ||
    not_ready "the guest check failed in $VM: $(tr -d '\r' <<<"$out" | tail -n 1)"
  out="$(tr -d '\r' <<<"$out" | sed '/^[[:space:]]*$/d' | tail -n 1)"
  [ "$out" = "ok" ] || not_ready "$VM ${out:-gave no answer to the guest check}"
}

# Reads the release PFX password from the Keychain into the caller's pfx_pw (never printed); a dialog waiting for
# an answer is killed after 60 s (macOS has no timeout(1)). Returns 0, 2 on a timeout, 1 on any other failure.
read_password() {
  local rc=0
  pfx_pw="$(perl -e 'alarm 60; exec @ARGV' security find-generic-password \
    -s "$KEYCHAIN_SERVICE" -a "$KEYCHAIN_ACCOUNT" -w 2>/dev/null)" || rc=$?
  if [ "$rc" = 142 ]; then return 2; fi   # 128 + SIGALRM
  [ "$rc" = 0 ] && [ -n "$pfx_pw" ] || return 1
}

# Prints the DER SHA-256 of the PFX's certificate, read with the caller's pfx_pw (passed through the environment of
# openssl only); fails when no openssl here can read the PFX.
pfx_pin() {
  local ossl legacy fp
  for ossl in openssl /opt/homebrew/opt/openssl@3/bin/openssl /usr/bin/openssl; do
    command -v "$ossl" >/dev/null 2>&1 || continue
    for legacy in "" -legacy; do
      fp="$(ECHODIAR_PFX_PASSWORD="$pfx_pw" "$ossl" pkcs12 ${legacy:+"$legacy"} -in "$PFX" -nokeys -clcerts \
        -passin env:ECHODIAR_PFX_PASSWORD 2>/dev/null | "$ossl" x509 -noout -fingerprint -sha256 2>/dev/null)" || continue
      fp="$(printf '%s' "${fp#*=}" | tr -d ':' | tr 'A-F' 'a-f')"
      if [[ "$fp" =~ ^[0-9a-f]{64}$ ]]; then
        printf '%s\n' "$fp"
        return 0
      fi
    done
  done
  return 1
}

# The pinned certificate SHA-256 at HEAD (as release.sh's read_pin).
read_pin() {
  local pin
  pin="$(git show "HEAD:$PIN_FILE" 2>/dev/null)" || return 1
  [[ "$pin" =~ ^[0-9a-f]{64}$ ]] || return 1
  printf '%s\n' "$pin"
}

# Mirrors this checkout's windows/scripts/ to the tools folder the VM runs vm-release.ps1 from.
sync_tools() {
  mkdir -p "$TOOLS_DIR/windows/scripts"
  rsync -a --checksum --delete --exclude='.DS_Store' "$REPO/windows/scripts/" "$TOOLS_DIR/windows/scripts/"
}

# --- ready -------------------------------------------------------------------------------------------------------
cmd_ready() {
  local pfx_pw="" pin actual rc
  check_vm
  jq -e --argjson max "$DISK_LIMIT_GB" '(.diskUsedGB | type) == "number" and .diskUsedGB < $max' >/dev/null 2>&1 \
    <<<"$INFO" || not_ready "$VM disk is $(jq -c '.diskUsedGB' <<<"$INFO" 2>/dev/null) GB used, not under $DISK_LIMIT_GB GB"
  check_guest_free yes
  [ -f "$PFX" ] || not_ready "no release PFX at $PFX (docs/RELEASING.md §3.0)"
  rc=0
  read_password || rc=$?
  [ "$rc" != 2 ] || not_ready "keychain prompt (Always Allow, RELEASING §3.0)"
  [ "$rc" = 0 ] || not_ready "the Keychain item $KEYCHAIN_SERVICE/$KEYCHAIN_ACCOUNT is not readable (RELEASING §3.0)"
  pin="$(read_pin)" || not_ready "$PIN_FILE at HEAD is missing or not 64 lowercase hex characters"
  if actual="$(pfx_pin)"; then
    pfx_pw=""
    [ "$actual" = "$pin" ] || not_ready "the release PFX's certificate SHA-256 $actual is not the pin $pin ($PIN_FILE)"
  else
    pfx_pw=""
    echo "note: openssl cannot read the release PFX here: pin checked in the VM" >&2
  fi
  read_publisher >/dev/null || not_ready "gh variable get WINDOWS_PUBLIC_PUBLISHER failed or is not the release subject"
  echo "ready"
}

# --- clean-ready -------------------------------------------------------------------------------------------------
cmd_clean_ready() {
  check_vm
  check_guest_free no
  echo "ready"
}

# --- build -------------------------------------------------------------------------------------------------------
do_build() {
  local publisher vars name value tar tmp store=()
  publisher="$(read_publisher)" || die "WINDOWS_PUBLIC_PUBLISHER is not the release certificate's subject"
  # One listing, as release.sh --check: the Store variant only with all four variables set (a value holding a
  # line break counts as not set).
  vars="$(gh variable list --repo "$GH_REPO" --json name,value)" || die "cannot list the repository variables"
  for name in WINDOWS_STORE_IDENTITY_NAME WINDOWS_STORE_PUBLISHER WINDOWS_STORE_PUBLISHER_DISPLAY_NAME \
    WINDOWS_STORE_PRODUCT_ID; do
    value="$(jq -r --arg n "$name" '[.[] | select(.name == $n) | .value][0]
      | if type == "string" and (test("[\r\n]") | not) then . else "" end' <<<"$vars")" ||
      die "cannot read the repository variables"
    if [ -z "$value" ]; then
      store=()
      echo "==> $name is not set: no Store variant"
      break
    fi
    case "$name" in
      WINDOWS_STORE_IDENTITY_NAME) store+=(-StoreName "$value") ;;
      WINDOWS_STORE_PUBLISHER) store+=(-StorePublisher "$value") ;;
      WINDOWS_STORE_PUBLISHER_DISPLAY_NAME) store+=(-StorePublisherDisplayName "$value") ;;
    esac
  done

  tar="$SRC_DIR/$TAG-${SHA:0:7}.tar"
  tmp="$tar.tmp"
  mkdir -p "$SRC_DIR"
  echo "==> sources: git archive $SHA windows -> $tar"
  git archive --format=tar -o "$tmp" "$SHA" windows
  mv -f "$tmp" "$tar"
  echo "==> tools: windows/scripts -> $TOOLS_DIR"
  sync_tools
  echo "==> build $TAG in $VM (diskUsedGB $(vm_disk))"
  "${VMPAL[@]}" exec "$VM" --timeout 90m -- "${PS[@]}" -File "$PS1_WIN" -Step build -Tag "$TAG" -Sha "$SHA" \
    -Version "$VERSION" -Publisher "$publisher" ${store[@]+"${store[@]}"} ||
    { local rc=$?; echo "error: the build of $TAG failed in $VM (exit $rc)" >&2; exit "$rc"; }
  echo "==> build $TAG done (diskUsedGB $(vm_disk))"
}

cmd_build() {
  local log fd_inode log_inode
  check_release_args
  git cat-file -e "$SHA^{commit}" 2>/dev/null || die "$SHA is not a commit here"
  log="$REPO/release/windows/$TAG.local-build.log"
  mkdir -p "$REPO/release/windows"
  # A caller (ship.sh) may already send stdout to the log: then no tee (the same inode; macOS gives /dev/fd another
  # device number).
  { fd_inode="$(stat -L -f '%i' /dev/fd/3 2>/dev/null || true)"; } 3>&1
  log_inode="$(stat -f '%i' "$log" 2>/dev/null || true)"
  if [ -n "$fd_inode" ] && [ "$fd_inode" = "$log_inode" ]; then
    do_build 2>&1
  else
    do_build 2>&1 | tee "$log"
  fi
}

# --- sign --------------------------------------------------------------------------------------------------------
# Run by vm-release.sh sign as powershell -Command: checks the mirrored scripts against this checkout's SHA-256 and
# runs the checked bytes (no second read); vm-release.ps1 exits 1 on failure, so nothing follows the call. The
# PSModulePath is the system modules only. @...@ are replaced with checked values, each inside single quotes.
read -r -d '' SIGN_PS <<'PS' || true
$ErrorActionPreference = 'Stop';
$env:PSModulePath = [IO.Path]::Combine($env:SystemRoot, 'System32\WindowsPowerShell\v1.0\Modules');
$bootDir = 'Z:\Downloads\EchoDiarRelease-tools\windows\scripts';
$bootSha = [Security.Cryptography.SHA256]::Create();
$bootCheck = [IO.File]::ReadAllBytes([IO.Path]::Combine($bootDir, 'check-package.ps1'));
$bootHash = (($bootSha.ComputeHash($bootCheck) | ForEach-Object { $_.ToString('x2') }) -join '');
if ($bootHash -ne '@CHECK_SHA256@') { throw ('check-package.ps1 in the tools mirror is not the checkout''s: ' + $bootHash) };
$bootBytes = [IO.File]::ReadAllBytes([IO.Path]::Combine($bootDir, 'vm-release.ps1'));
$bootHash = (($bootSha.ComputeHash($bootBytes) | ForEach-Object { $_.ToString('x2') }) -join '');
if ($bootHash -ne '@RELEASE_SHA256@') { throw ('vm-release.ps1 in the tools mirror is not the checkout''s: ' + $bootHash) };
$bootText = (New-Object Text.UTF8Encoding($false)).GetString($bootBytes).TrimStart([char]0xFEFF);
& ([scriptblock]::Create($bootText)) -Step sign -Tag '@TAG@' -Sha '@SHA@' -Version '@VERSION@' -Publisher '@PUBLISHER@' -PinSha256 '@PIN@' -BundleUri '@BUNDLE_URI@' -AppInstallerUri '@APPINSTALLER_URI@'
PS

CLEANED=true
# check-clean in the VM, once; on failure prints the key warning and returns 1.
check_clean() {
  local rc=0
  [ "$CLEANED" = false ] || return 0
  echo "==> check-clean in $VM"
  "${VMPAL[@]}" exec "$VM" --timeout 5m -- "${PS[@]}" -File "$PS1_WIN" -Step check-clean || rc=$?
  # Set only once the exec returned: a Ctrl-C during it leaves the trap to run check-clean again.
  CLEANED=true
  if [ "$rc" != 0 ]; then
    echo "error: release key may remain in the Windows VM" >&2
    return 1
  fi
}

# EXIT trap of sign: check-clean when the sign exec ran and it has not run yet; its failure makes the exit 3.
on_sign_exit() {
  local rc=$?
  # A second Ctrl-C must not skip check-clean or its warning (rc is read first: trap resets $?).
  trap '' INT TERM
  set +e
  check_clean || rc=3
  exit "$rc"
}

cmd_sign() {
  local out pin publisher bundle_uri remote peeled check_sha release_sha q bootstrap pfx_b64="" pfx_pw="" rc partial bad
  check_release_args
  out="${OUT:-$REPO/release/windows/$TAG}"
  while [[ "$out" == */ && "$out" != / ]]; do out="${out%/}"; done
  [ ! -e "$out" ] || die "$out already exists"
  [ ! -e "$out.partial" ] || die "$out.partial already exists (left by a failed check: inspect it, then remove it)"
  # check-clean's sign window ends 35 min after the baseline when the sign's end was not recorded.
  local t="${ECHODIAR_SIGN_TIMEOUT:-30m}" secs
  [[ "$t" =~ ^([0-9]+)([sm])$ ]] || die "ECHODIAR_SIGN_TIMEOUT must be <n>s or <n>m, not '$t'"
  secs=$((10#${BASH_REMATCH[1]}))
  [ "${BASH_REMATCH[2]}" = s ] || secs=$((secs * 60))
  [ "$secs" -ge 1 ] && [ "$secs" -le 1800 ] || die "ECHODIAR_SIGN_TIMEOUT must be at most 30m, not '$t'"

  # Every refusal before the key is read.
  git cat-file -e "$SHA^{commit}" 2>/dev/null || die "$SHA is not a commit here"
  git fetch -q origin main || die "cannot fetch origin/main"
  remote="$(git ls-remote origin "refs/tags/$TAG" "refs/tags/$TAG^{}")" || die "cannot read the tag $TAG on origin"
  peeled="$(awk -v r="refs/tags/$TAG^{}" '$2 == r { print $1 }' <<<"$remote")"
  [ -n "$peeled" ] || peeled="$(awk -v r="refs/tags/$TAG" '$2 == r { print $1 }' <<<"$remote")"
  if [ -n "$peeled" ]; then
    [ "$peeled" = "$SHA" ] || die "the tag $TAG on origin is the commit $peeled, not $SHA"
  fi
  git merge-base --is-ancestor "$SHA" origin/main || die "$SHA is not on origin/main: only main's code gets the release key"
  pin="$(read_pin)" || die "$PIN_FILE at HEAD is missing or not 64 lowercase hex characters"
  publisher="$(read_publisher)" || die "WINDOWS_PUBLIC_PUBLISHER is not the release certificate's subject"
  bundle_uri="https://github.com/$GH_REPO/releases/download/$TAG/EchoDiar_$VERSION4.msixbundle"
  [ -f "$PFX" ] || die "no release PFX at $PFX"

  sync_tools
  check_sha="$(shasum -a 256 "$REPO/windows/scripts/check-package.ps1" | awk '{print $1}')"
  release_sha="$(shasum -a 256 "$REPO/windows/scripts/vm-release.ps1" | awk '{print $1}')"
  [[ "$check_sha" =~ ^[0-9a-f]{64}$ && "$release_sha" =~ ^[0-9a-f]{64}$ ]] || die "cannot hash the tools scripts"
  q="'"
  bootstrap="$(ps_line "$SIGN_PS")"
  bootstrap="${bootstrap//@CHECK_SHA256@/$check_sha}"
  bootstrap="${bootstrap//@RELEASE_SHA256@/$release_sha}"
  bootstrap="${bootstrap//@TAG@/$TAG}"
  bootstrap="${bootstrap//@SHA@/$SHA}"
  bootstrap="${bootstrap//@VERSION@/$VERSION}"
  bootstrap="${bootstrap//@PUBLISHER@/${publisher//$q/$q$q}}"
  bootstrap="${bootstrap//@PIN@/$pin}"
  bootstrap="${bootstrap//@BUNDLE_URI@/$bundle_uri}"
  bootstrap="${bootstrap//@APPINSTALLER_URI@/$APPINSTALLER_URI}"
  [[ "$bootstrap" != *@[A-Z_0-9]*@* ]] || die "placeholder left in the sign bootstrap"

  # A live EchoDiar lock (another sign, a build) refuses first: check-clean would stop a live sign after 60 s. A
  # subshell, as check_guest_free exits; CLEANED is still true and no trap is set, so no check-clean follows.
  ( check_guest_free no ) || die "$VM is busy or the guest check failed (above): not signing"
  # A crashed run's unchecked baseline is checked clean first (vm-release.ps1 -Step sign refuses it).
  CLEANED=false
  check_clean || exit 3

  # The secrets: local, never exported, printed or written.
  pfx_b64="$(base64 < "$PFX" | tr -d '\n')" || die "cannot read $PFX"
  [ -n "$pfx_b64" ] || die "$PFX is empty"
  rc=0
  read_password || rc=$?
  [ "$rc" != 2 ] || die "keychain prompt (Always Allow, RELEASING §3.0)"
  [ "$rc" = 0 ] || die "the Keychain item $KEYCHAIN_SERVICE/$KEYCHAIN_ACCOUNT is not readable"

  rm -rf "${OUT_DIR:?}/$TAG.partial"
  CLEANED=false
  trap on_sign_exit EXIT
  trap 'exit 130' INT
  trap 'exit 143' TERM
  echo "==> sign $TAG in $VM"
  rc=0
  ECHODIAR_PFX_B64="$pfx_b64" ECHODIAR_PFX_PASSWORD="$pfx_pw" "${VMPAL[@]}" exec "$VM" \
    --timeout "${secs}s" --env ECHODIAR_PFX_B64 --env ECHODIAR_PFX_PASSWORD \
    -- "${PS[@]}" -Command "$bootstrap" || rc=$?
  unset pfx_b64 pfx_pw
  [ "$rc" = 0 ] || { echo "error: the sign step failed in $VM (exit $rc)" >&2; exit "$rc"; }
  check_clean || exit 3

  # The VM's output is data: checked, never run. Moved out of the VM's shared folder first, so the checked bytes are
  # the kept ones.
  partial="$OUT_DIR/$TAG.partial"
  [ -d "$partial" ] && [ ! -L "$partial" ] || die "no $partial from the VM"
  mkdir -p "$(dirname "$out")"
  [ ! -e "$out.partial" ] || die "$out.partial already exists"
  mv "$partial" "$out.partial"
  partial="$out.partial"
  find "$partial" -name .DS_Store -type f -delete
  bad="$(find "$partial" ! -type f ! -type d | head -n 1)"
  [ -z "$bad" ] || die "$partial holds something that is not a file or a folder: $bad (kept for inspection)"
  "$REPO/windows/scripts/release.sh" --check "$TAG" --dir "$partial" \
    || die "the check of $partial failed (kept for inspection: remove it before signing again)"
  mv "$partial" "$out"
  printf '%s\nlocal\n' "$SHA" >"$out.local-build"
  rm -rf "${OUT_DIR:?}/$TAG.partial"
  echo "==> $TAG signed locally: $out ($out.local-build)"
}

# --- clean -------------------------------------------------------------------------------------------------------
cmd_clean() {
  local before rc=0
  check_release_args
  before="$(vm_disk)"
  echo "==> clean $TAG in $VM (diskUsedGB $before)"
  sync_tools
  "${VMPAL[@]}" exec "$VM" --timeout 30m -- "${PS[@]}" -File "$PS1_WIN" -Step clean -Tag "$TAG" || rc=$?
  # A failed guest step (e.g. busy: another build holds the lock) keeps the Mac's files and the VM running.
  [ "$rc" = 0 ] || { echo "error: -Step clean failed in $VM (exit $rc)" >&2; return "$rc"; }
  rm -f "$SRC_DIR/$TAG"-*.tar "$SRC_DIR/$TAG"-*.tar.tmp
  rm -rf "${OUT_DIR:?}/$TAG.partial"
  echo "==> diskUsedGB before $before, after $(vm_disk)"
  if [ "$STOP_VM" = true ]; then
    # Not while another build runs in the guest (a subshell: check_guest_free exits on busy).
    if ( check_guest_free yes ); then
      echo "==> shutting $VM down"
      "${VMPAL[@]}" stop "$VM" || { echo "error: $VM did not shut down" >&2; rc=1; }
    else
      echo "==> $VM is busy: not shut down"
    fi
  fi
  return "$rc"
}

case "$CMD" in
  ready) cmd_ready ;;
  clean-ready) cmd_clean_ready ;;
  build) cmd_build ;;
  sign) cmd_sign ;;
  clean) cmd_clean ;;
  check-clean) check_vm; sync_tools; CLEANED=false; check_clean || exit 3; echo "==> no release key left in $VM" ;;
esac
