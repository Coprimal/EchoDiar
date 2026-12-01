#!/usr/bin/env bash
#
# build-and-notarize.sh - Build -> sign -> notarize -> staple a release locally (docs/RELEASING.md).
#
# Releases are built locally only (there is no CI release workflow).
#
# Produces, under release/export/:
#   - EchoDiar-<version>.zip   notarized + stapled -> Sparkle auto-update asset
#   - EchoDiar-<version>.dmg   notarized + stapled -> manual-download asset
# Then hand the .zip to scripts/publish-release.sh to tag + create the GitHub Release
# (scripts/ship.sh runs the whole chain).
#
# EchoDiar ships as a Universal app (arm64 + x86_64) built from two archives, then lipo-merged:
#   - arm64:  release/EchoDiar.xcarchive, default DerivedData, full feature set.
#   - x86_64: release/EchoDiar-x86_64.xcarchive, own DerivedData (release/DerivedData-x86_64),
#     built with ECHODIAR_INTEL_SLICE=1 so Packages/EchoKit/Package.swift drops speech-swift's
#     Qwen3 ASR (its SpeechVAD uses Float16, unavailable on x86_64 macOS). MLX stays compiled into
#     the x86_64 slice and is hidden at run time on Intel.
# ARCHS goes on the command line because SPM package targets ignore a project-level ARCHS.
# Only Contents/MacOS/EchoDiar and Contents/Helpers/echodiar-mcp are merged: every other Mach-O
# in the app (Sparkle, libswiftCompatibilitySpan.dylib) is already universal. release/ is gitignored.
#
# Prereqs (one-time - see docs/RELEASING.md):
#   - "Developer ID Application" cert in the login Keychain
#   - notarytool credential profile (default "echodiar-notary")
#   - Sparkle EdDSA public key pasted into SUPublicEDKey (EchoDiar/Info.plist)
#   - Xcode 27+ selected - REQUIRED to compile the Icon Composer .icon icon (blank-icon guard below)
#   - xcodegen (brew install xcodegen)
#
# Notarization talks to Apple, so this needs network - "local" means your machine, not offline.
#
# Usage:
#   scripts/build-and-notarize.sh
#   ECHODIAR_NOTARY_PROFILE=my-profile scripts/build-and-notarize.sh
#
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

PROJECT="EchoDiar.xcodeproj"
INFO_PLIST="EchoDiar/Info.plist"
ARCHIVE="release/EchoDiar.xcarchive"
ARCHIVE_X86="release/EchoDiar-x86_64.xcarchive"
DERIVED_X86="release/DerivedData-x86_64"
APP_X86="$ARCHIVE_X86/Products/Applications/EchoDiar.app"
# The only arm64-only Mach-O files of the app; step 3a lipo-merges their x86_64 slice in.
MERGED_EXES=(Contents/MacOS/EchoDiar Contents/Helpers/echodiar-mcp)
EXPORT_DIR="release/export"
APP="$EXPORT_DIR/EchoDiar.app"
MIN_MACOS="15.0"   # EchoDiar's hard minimum (project.yml) - guarded below
PROFILE="${ECHODIAR_NOTARY_PROFILE:-echodiar-notary}"
SIGN_ID="Developer ID Application"
TEAM_ID="86H6CNLN4C"

# Submit to Apple and FAIL the script on anything other than "Accepted". notarytool exits 0
# even when the status is Invalid, so without this an Invalid result sails on into stapler and
# surfaces as a confusing "Error 65" instead of a clear stop. On failure, print the log command.
notarize() {  # $1 = file to submit (zip or dmg)
  local out sid
  if ! out="$(xcrun notarytool submit "$1" --keychain-profile "$PROFILE" --wait 2>&1)"; then
    echo "$out" >&2
    echo "error: notarytool submit failed" >&2
    exit 1
  fi
  echo "$out"
  grep -q "status: Accepted" <<<"$out" && return 0
  sid="$(grep -m1 '  id:' <<<"$out" | awk '{print $2}' || true)"
  echo "error: notarization not Accepted for $1 - pull the log to see which binary failed:" >&2
  echo "       xcrun notarytool log $sid --keychain-profile $PROFILE" >&2
  exit 1
}

# True when $1 (a Mach-O file) is the main executable of its bundle, so signing that bundle
# signs it too: <bundle>/Contents/MacOS/<CFBundleExecutable> or <X>.framework/Versions/<v>/<X>.
is_main_executable() {
  local f="$1" dir name exe fw
  dir="$(dirname "$f")"
  name="$(basename "$f")"
  if [[ "$(basename "$dir")" == MacOS ]]; then
    exe="$(/usr/libexec/PlistBuddy -c "Print :CFBundleExecutable" "$dir/../Info.plist" 2>/dev/null || true)"
    [[ "$name" == "$exe" ]]
  elif [[ "$(basename "$(dirname "$dir")")" == Versions ]]; then
    fw="$(dirname "$(dirname "$dir")")"
    [[ "$fw" == *.framework && "$name" == "$(basename "$fw" .framework)" ]]
  else
    return 1
  fi
}

# Every nested code object of the app, deepest first (inside-out signing order): bundles
# (Sparkle's XPC services + Updater.app + framework, SPM resource bundles such as the MLX
# metallib bundle, WhisperKit / FluidAudio / speech-swift bundles, frameworks) plus loose
# Mach-O files that are not a bundle's main executable (Sparkle's Autoupdate, dylibs).
# find never follows symlinks, so a framework's Versions/Current aliases are not listed twice.
nested_code() {
  {
    find "$APP/Contents" -type d \( -name '*.xpc' -o -name '*.app' -o -name '*.appex' \
      -o -name '*.framework' -o -name '*.bundle' -o -name '*.plugin' \)
    find "$APP/Contents" -type f -name '*.dylib'
    find "$APP/Contents" -type f -perm -u+x | while IFS= read -r f; do
      [[ "$(file -b "$f")" == *Mach-O* ]] || continue
      [[ "$f" == "$APP/Contents/MacOS/EchoDiar" ]] && continue
      is_main_executable "$f" || printf '%s\n' "$f"
    done
  } | sort -u | awk -F/ '{ print NF "\t" $0 }' | sort -t $'\t' -k1,1rn | cut -f2-
}

# --- 0. Tools & prereqs (all before the slow archive) -----------------------
command -v xcodebuild >/dev/null || { echo "error: xcodebuild not found" >&2; exit 1; }
command -v xcodegen >/dev/null \
  || { echo "error: xcodegen not found - brew install xcodegen (docs/RELEASING.md)." >&2; exit 1; }
[[ -f project.yml && -f "$INFO_PLIST" ]] \
  || { echo "error: project.yml / $INFO_PLIST not found - run from the EchoDiar repo" >&2; exit 1; }

# Xcode 27+ is REQUIRED (project.yml xcodeVersion; compiles the Icon Composer .icon app icon,
# older toolchains silently ship a blank icon). Fail loudly if not on 27+.
XCODE_VER="$(xcodebuild -version | sed -n '1s/^Xcode //p')"
XCODE_MAJOR="${XCODE_VER%%.*}"
if ! [[ "$XCODE_MAJOR" =~ ^[0-9]+$ ]] || (( XCODE_MAJOR < 27 )); then
  echo "error: Xcode 27+ required to build EchoDiar and compile the .icon app icon (have ${XCODE_VER:-unknown})." >&2
  echo "       sudo xcode-select -s /Applications/Xcode.app   (docs/RELEASING.md)" >&2
  exit 1
fi

# Pin the signing identity to the team: exactly one "Developer ID Application: ... (TEAM_ID)"
# identity, used by its SHA-1 hash so codesign never picks another team's certificate. Capture
# first (grep -q in a pipe trips pipefail, see step 3). The same cert in two keychains lists twice,
# hence sort -u on the hash.
IDENTITIES="$(security find-identity -v -p codesigning 2>/dev/null || true)"
SIGN_HASHES="$(grep -F "\"$SIGN_ID: " <<<"$IDENTITIES" | grep -F "($TEAM_ID)\"" \
  | awk '{print $2}' | sort -u || true)"
SIGN_COUNT="$(grep -c . <<<"$SIGN_HASHES" || true)"
if [[ "$SIGN_COUNT" == 0 ]]; then
  echo "error: no '$SIGN_ID: ... ($TEAM_ID)' identity in the keychain." >&2
  echo "       Create it in Xcode > Settings > Accounts > Manage Certificates (docs/RELEASING.md)." >&2
  exit 1
elif [[ "$SIGN_COUNT" != 1 ]]; then
  echo "error: $SIGN_COUNT '$SIGN_ID: ... ($TEAM_ID)' identities in the keychain - ambiguous." >&2
  echo "       Keep only the current one (security find-identity -v -p codesigning)." >&2
  exit 1
fi
SIGN_HASH="$SIGN_HASHES"

# Sparkle refuses unsigned updates: an empty (or missing) SUPublicEDKey would ship an app that
# can never verify (and so never install) an update.
ED_KEY="$(/usr/libexec/PlistBuddy -c "Print :SUPublicEDKey" "$INFO_PLIST" 2>/dev/null | tr -d '[:space:]' || true)"
[[ -n "$ED_KEY" ]] \
  || { echo "error: SUPublicEDKey is empty or missing in $INFO_PLIST - Sparkle could never verify an update." >&2
       echo "       Run Sparkle's generate_keys --account EchoDiar and paste the public key (docs/RELEASING.md)." >&2
       exit 1; }
# Same rule as Updater.swift: a base64 Ed25519 public key decodes to exactly 32 bytes.
ED_KEY_BYTES="$(printf '%s' "$ED_KEY" | base64 -D 2>/dev/null | wc -c | tr -d ' ' || true)"
[[ "$ED_KEY_BYTES" == "32" ]] \
  || { echo "error: SUPublicEDKey in $INFO_PLIST is not a base64 32-byte Ed25519 key - the updater would stay off." >&2
       exit 1; }

FEED_URL="$(/usr/libexec/PlistBuddy -c "Print :SUFeedURL" "$INFO_PLIST" 2>/dev/null | tr -d '[:space:]' || true)"
[[ "$FEED_URL" == https://* ]] \
  || { echo "error: SUFeedURL in $INFO_PLIST is '${FEED_URL:-unset}', expected an https:// URL." >&2
       echo "       Point it at https://echodiar.coprimal.dev/appcast.xml (docs/RELEASING.md)." >&2
       exit 1; }

xcrun notarytool history --keychain-profile "$PROFILE" >/dev/null 2>&1 \
  || { echo "error: notarytool credential profile '$PROFILE' is missing or invalid." >&2
       echo "       Create it: xcrun notarytool store-credentials echodiar-notary --apple-id <id> --team-id 86H6CNLN4C" >&2
       echo "       or reuse a profile of the same team: ECHODIAR_NOTARY_PROFILE=<profile-name> scripts/build-and-notarize.sh" >&2
       echo "       (docs/RELEASING.md)" >&2
       exit 1; }

# --- 1. Generate the project and guard its Release settings ----------------
# EchoDiar.xcodeproj is generated from project.yml (gitignored), so regenerate it first.
# Check signing / min OS, don't override them: a command-line override would apply to every
# target, including the SPM packages. ARCHS is the exception (see the archive step).
xcodegen generate
if ! APP_SETTINGS="$(xcodebuild -project "$PROJECT" -target EchoDiar -configuration Release -showBuildSettings 2>/dev/null)"; then
  echo "error: xcodebuild -showBuildSettings failed - run it by hand to see why:" >&2
  echo "       xcodebuild -project $PROJECT -target EchoDiar -configuration Release -showBuildSettings" >&2
  exit 1
fi
APP_SIGN_ID="$(sed -n 's/^ *CODE_SIGN_IDENTITY = //p' <<<"$APP_SETTINGS" | head -1)"
APP_MIN_OS="$(sed -n 's/^ *MACOSX_DEPLOYMENT_TARGET = //p' <<<"$APP_SETTINGS" | head -1)"
APP_ENTITLEMENTS="$(sed -n 's/^ *CODE_SIGN_ENTITLEMENTS = //p' <<<"$APP_SETTINGS" | head -1)"
VERSION="$(sed -n 's/^ *MARKETING_VERSION = //p' <<<"$APP_SETTINGS" | head -1)"
[[ "$APP_SIGN_ID" == "$SIGN_ID" ]] \
  || { echo "error: EchoDiar Release CODE_SIGN_IDENTITY is '${APP_SIGN_ID:-unset}', expected '$SIGN_ID' (fix project.yml)." >&2; exit 1; }
[[ "$APP_MIN_OS" == "$MIN_MACOS" ]] \
  || { echo "error: EchoDiar Release MACOSX_DEPLOYMENT_TARGET is '${APP_MIN_OS:-unset}', expected '$MIN_MACOS' (fix project.yml)." >&2; exit 1; }
[[ -n "$APP_ENTITLEMENTS" && -f "$APP_ENTITLEMENTS" ]] \
  || { echo "error: EchoDiar Release CODE_SIGN_ENTITLEMENTS '${APP_ENTITLEMENTS:-unset}' not found (fix project.yml)." >&2; exit 1; }
if grep -q "get-task-allow" "$APP_ENTITLEMENTS"; then
  echo "error: $APP_ENTITLEMENTS carries get-task-allow (Debug entitlement) - instant notarization reject" >&2; exit 1
fi
[[ -n "$VERSION" ]] || { echo "error: no MARKETING_VERSION in the Release build settings" >&2; exit 1; }

echo "==> Building EchoDiar $VERSION (Universal: arm64 + x86_64 archives, notary profile: $PROFILE)"

# --- 2. Archive (arm64, then x86_64) ---------------------------------------
# arm64: default DerivedData (no -derivedDataPath), so Xcode reuses it and publish-appcast.sh finds
# Sparkle's generate_appcast under DerivedData/EchoDiar-*. ARCHS MUST be on the command line: it
# is the one override meant for every target (package targets ignore a project-level ARCHS).
# env -u: ECHODIAR_INTEL_SLICE must never leak into the arm64 archive (it would drop Qwen3 ASR).
rm -rf "$ARCHIVE" "$ARCHIVE_X86" "$EXPORT_DIR"
env -u ECHODIAR_INTEL_SLICE xcodebuild -project "$PROJECT" -scheme EchoDiar \
  -configuration Release \
  -archivePath "$ARCHIVE" \
  ARCHS=arm64 \
  archive
# x86_64: ECHODIAR_INTEL_SLICE=1 makes Package.swift drop speech-swift (Qwen3 ASR), whose Float16
# code does not build for x86_64. Own DerivedData, so this manifest variant never touches the
# default DerivedData that Xcode's cmd+R uses (release scripts may pin their own path).
ECHODIAR_INTEL_SLICE=1 xcodebuild -project "$PROJECT" -scheme EchoDiar \
  -configuration Release \
  -derivedDataPath "$DERIVED_X86" \
  -archivePath "$ARCHIVE_X86" \
  ARCHS=x86_64 \
  archive

# --- 3. Extract the Developer-ID-signed app from the archive ---------------
# The Release config signs directly with Developer ID + hardened runtime + a secure timestamp,
# so the archived app is already distribution-ready; no `xcodebuild -exportArchive` needed.
# Copy the app out with ditto (preserves bundle structure + signatures; never cp -R, which would
# copy nested symlinks verbatim and dangle).
mkdir -p "$EXPORT_DIR"
ditto "$ARCHIVE/Products/Applications/EchoDiar.app" "$APP"
# Sanity-gate the extracted app before the (slow) notarization round-trip. Capture codesign
# output into a var first: piping `codesign | grep -q` trips `set -o pipefail` - grep -q exits
# on first match, SIGPIPEs codesign (exit 141), and the pipeline is wrongly seen as failed.
# The signature guards check the arm64 app as the archive signed it, BEFORE the lipo merge (3a):
# the merge leaves the app's seal stale until step 4 re-signs everything and verifies it again.
SIGN_INFO="$(codesign -dvvv "$APP" 2>&1)"
grep -q "Authority=$SIGN_ID" <<<"$SIGN_INFO" \
  || { echo "error: extracted app is not Developer ID signed" >&2; exit 1; }
grep -q "flags=.*runtime" <<<"$SIGN_INFO" \
  || { echo "error: extracted app lacks the hardened runtime - notarization will reject it" >&2; exit 1; }
ENTITLEMENTS="$(codesign -d --entitlements - "$APP" 2>/dev/null || true)"
if grep -q "get-task-allow" <<<"$ENTITLEMENTS"; then
  echo "error: app carries get-task-allow (Debug entitlement) - instant notarization reject" >&2; exit 1
fi
BUILT_MIN_OS="$(/usr/libexec/PlistBuddy -c "Print :LSMinimumSystemVersion" "$APP/Contents/Info.plist" 2>/dev/null || true)"
[[ "$BUILT_MIN_OS" == "$MIN_MACOS" ]] \
  || { echo "error: built app LSMinimumSystemVersion is '${BUILT_MIN_OS:-unset}', expected '$MIN_MACOS'" >&2; exit 1; }
BUILT_ED_KEY="$(/usr/libexec/PlistBuddy -c "Print :SUPublicEDKey" "$APP/Contents/Info.plist" 2>/dev/null | tr -d '[:space:]' || true)"
[[ -n "$BUILT_ED_KEY" ]] \
  || { echo "error: built app has an empty SUPublicEDKey - the Info.plist merge dropped it" >&2; exit 1; }
[[ -d "$APP/Contents/Frameworks/Sparkle.framework" ]] \
  || { echo "error: Sparkle.framework missing from the app - it could never update" >&2; exit 1; }
SPARKLE_VER="$(/usr/libexec/PlistBuddy -c "Print :CFBundleShortVersionString" \
  "$APP/Contents/Frameworks/Sparkle.framework/Resources/Info.plist" 2>/dev/null || true)"
echo "==> Sparkle (embedded): ${SPARKLE_VER:-unknown}"
echo "==> Extracted Developer-ID-signed arm64 app from archive"

# --- 3a. Merge the x86_64 slice into a Universal app ------------------------
# lipo each arm64-only executable with its x86_64 twin from the x86_64 archive. The temp file sits
# in $EXPORT_DIR (same volume, so mv is atomic, and a failed lipo leaves nothing in the bundle).
[[ -d "$APP_X86" ]] \
  || { echo "error: x86_64 app not found at $APP_X86 - the x86_64 archive failed" >&2; exit 1; }
for key in CFBundleShortVersionString CFBundleVersion; do
  V_ARM="$(/usr/libexec/PlistBuddy -c "Print :$key" "$APP/Contents/Info.plist" 2>/dev/null || true)"
  V_X86="$(/usr/libexec/PlistBuddy -c "Print :$key" "$APP_X86/Contents/Info.plist" 2>/dev/null || true)"
  [[ -n "$V_ARM" && "$V_ARM" == "$V_X86" ]] \
    || { echo "error: $key differs between the archives: arm64 '${V_ARM:-unset}', x86_64 '${V_X86:-unset}'" >&2; exit 1; }
done
for exe in "${MERGED_EXES[@]}"; do
  [[ -f "$APP_X86/$exe" ]] || { echo "error: $exe missing from the x86_64 app ($APP_X86)" >&2; exit 1; }
  lipo -create "$APP/$exe" "$APP_X86/$exe" -output "$EXPORT_DIR/lipo.tmp"
  mv -f "$EXPORT_DIR/lipo.tmp" "$APP/$exe"
  BUILT_ARCHS="$(lipo -archs "$APP/$exe" 2>/dev/null || true)"
  [[ "$BUILT_ARCHS" == "x86_64 arm64" || "$BUILT_ARCHS" == "arm64 x86_64" ]] \
    || { echo "error: $exe architectures are '${BUILT_ARCHS:-unknown}', expected exactly arm64 + x86_64" >&2; exit 1; }
done
# Qwen3 ASR must be in the arm64 slice and absent from the x86_64 one (ECHODIAR_INTEL_SLICE gate).
# grep -c, not grep -q in a pipe (SIGPIPE, see above); runs after the arch guard, so a missing
# slice cannot pass as "0 matches".
QWEN_ARM="$(strings -arch arm64 "$APP/Contents/MacOS/EchoDiar" | grep -c Qwen3ASREngine || true)"
QWEN_X86="$(strings -arch x86_64 "$APP/Contents/MacOS/EchoDiar" | grep -c Qwen3ASREngine || true)"
[[ "${QWEN_ARM:-0}" -gt 0 ]] \
  || { echo "error: arm64 slice has no Qwen3ASREngine - ECHODIAR_INTEL_SLICE leaked into the arm64 archive?" >&2; exit 1; }
[[ "${QWEN_X86:-0}" -eq 0 ]] \
  || { echo "error: x86_64 slice contains Qwen3ASREngine - the x86_64 archive was not built with ECHODIAR_INTEL_SLICE=1" >&2; exit 1; }
echo "==> Merged the x86_64 slice: Universal app (arm64 + x86_64)"

# --- 3b. Guard against a blank-icon build ----------------------------------
# assets/logo.icon is compiled by actool (ASSETCATALOG_COMPILER_APPICON_NAME) into Assets.car
# + <CFBundleIconFile>.icns. If it did not compile, the raw .icon folder ships instead.
ICON_NAME="$(/usr/libexec/PlistBuddy -c "Print :CFBundleIconName" "$APP/Contents/Info.plist" 2>/dev/null || true)"
ICON_FILE="$(/usr/libexec/PlistBuddy -c "Print :CFBundleIconFile" "$APP/Contents/Info.plist" 2>/dev/null || true)"
[[ -n "$ICON_NAME" && -n "$ICON_FILE" ]] \
  || { echo "error: CFBundleIconName / CFBundleIconFile missing from the built Info.plist - the .icon did not compile (need Xcode 27+)." >&2; exit 1; }
[[ "$ICON_FILE" == *.icns ]] || ICON_FILE="$ICON_FILE.icns"
test -f "$APP/Contents/Resources/$ICON_FILE" \
  || { echo "error: $ICON_FILE missing - the .icon app icon did not compile (need Xcode 27+)." >&2; exit 1; }
test -f "$APP/Contents/Resources/Assets.car" \
  || { echo "error: Assets.car missing - the .icon app icon did not compile (need Xcode 27+)." >&2; exit 1; }
[[ -z "$(find "$APP/Contents/Resources" -maxdepth 1 -name '*.icon')" ]] \
  || { echo "error: raw .icon copied unprocessed into Resources." >&2; exit 1; }
echo "==> App icon compiled OK ($ICON_NAME, $ICON_FILE)"

# --- 4. Re-sign nested code inside-out with Developer ID + secure timestamp ----
# The archive leaves some nested code ADHOC-signed with no secure timestamp (Sparkle's
# Updater.app, Autoupdate and XPC services) and SPM resource bundles unsigned; notarization
# rejects the former. Sign inside-out (deepest first -> outer app last; touching nested code
# breaks every seal above it). --preserve-metadata=entitlements keeps each helper's entitlements
# while adding Developer ID + secure timestamp + hardened runtime.
NESTED="$(nested_code)"
while IFS= read -r item; do
  [[ -n "$item" ]] || continue
  echo "    signing ${item#"$APP"/}"
  codesign --force --options runtime --timestamp --preserve-metadata=entitlements \
    --sign "$SIGN_HASH" "$item"
done <<<"$NESTED"
codesign --force --options runtime --timestamp --entitlements "$APP_ENTITLEMENTS" \
  --sign "$SIGN_HASH" "$APP"
codesign --verify --deep --strict --all-architectures "$APP" \
  || { echo "error: deep signature verification failed after re-signing nested code" >&2; exit 1; }
# Every signed object (nested code + app) must carry our team.
while IFS= read -r item; do
  [[ -n "$item" ]] || continue
  grep -qx "TeamIdentifier=$TEAM_ID" <<<"$(codesign -dvvv "$item" 2>&1 || true)" \
    || { echo "error: ${item#"$REPO_ROOT"/} is not signed with team $TEAM_ID" >&2; exit 1; }
done <<<"$NESTED
$APP"
ENTITLEMENTS="$(codesign -d --entitlements - "$APP" 2>/dev/null || true)"
if grep -q "get-task-allow" <<<"$ENTITLEMENTS"; then
  echo "error: re-signed app carries get-task-allow - instant notarization reject" >&2; exit 1
fi
# Both slices of each merged executable must carry the same (non-empty) entitlements, without
# get-task-allow (the check above reads only one slice of the app).
for exe in "${MERGED_EXES[@]}"; do
  ENT_ARM="$(codesign -d --entitlements - --xml -a arm64 "$APP/$exe" 2>/dev/null || true)"
  ENT_X86="$(codesign -d --entitlements - --xml -a x86_64 "$APP/$exe" 2>/dev/null || true)"
  [[ -n "$ENT_ARM" && "$ENT_ARM" == "$ENT_X86" ]] \
    || { echo "error: $exe entitlements differ between the arm64 and x86_64 slices (or are unreadable)" >&2; exit 1; }
  if grep -q "get-task-allow" <<<"$ENT_ARM"; then
    echo "error: $exe carries get-task-allow - instant notarization reject" >&2; exit 1
  fi
done
echo "==> Re-signed nested code + app (Developer ID + timestamp)"

# --- 5. Notarize + staple the app, then ship-zip it ------------------------
# The first zip is a THROWAWAY upload for notarytool; the file we ship is the re-zip AFTER
# stapling (the staple writes the ticket into the .app, not the zip).
( cd "$EXPORT_DIR" && ditto -c -k --keepParent EchoDiar.app "EchoDiar-$VERSION.zip" )
notarize "$EXPORT_DIR/EchoDiar-$VERSION.zip"
( cd "$EXPORT_DIR" \
  && xcrun stapler staple EchoDiar.app \
  && rm -f "EchoDiar-$VERSION.zip" \
  && ditto -c -k --keepParent EchoDiar.app "EchoDiar-$VERSION.zip" )
spctl -a -vv -t exec "$APP"
echo "==> Notarized + stapled the app"

# --- 6. Build the notarized DMG (manual-download asset) --------------------
# A raw .zip breaks when users extract it with a third-party unarchiver (._* files pollute
# Sparkle.framework's seal -> Gatekeeper malware warning). A DMG is drag-to-install: Finder
# copies the bundle verbatim, so the seal always survives. Built from the already-stapled app.
( cd "$EXPORT_DIR"
  rm -rf dmg-stage && mkdir dmg-stage
  ditto EchoDiar.app dmg-stage/EchoDiar.app
  ln -s /Applications dmg-stage/Applications
  hdiutil create -volname "EchoDiar" -srcfolder dmg-stage -ov -format UDZO "EchoDiar-$VERSION.dmg"
  rm -rf dmg-stage
  # A DMG is a container, not an executable: --timestamp, no hardened runtime.
  codesign --force --timestamp --sign "$SIGN_HASH" "EchoDiar-$VERSION.dmg"
  notarize "EchoDiar-$VERSION.dmg"
  xcrun stapler staple "EchoDiar-$VERSION.dmg"
  spctl -a -t open --context context:primary-signature -v "EchoDiar-$VERSION.dmg"
  xcrun stapler validate "EchoDiar-$VERSION.dmg" )
echo "==> Notarized + stapled the DMG"

# --- 7. Done ---------------------------------------------------------------
echo
echo "Done. Notarized + stapled artifacts:"
echo "  zip : $EXPORT_DIR/EchoDiar-$VERSION.zip"
echo "  dmg : $EXPORT_DIR/EchoDiar-$VERSION.dmg"
echo
echo "Next: scripts/publish-release.sh $EXPORT_DIR/EchoDiar-$VERSION.zip"
echo "      then scripts/publish-appcast.sh $EXPORT_DIR/EchoDiar-$VERSION.zip"
