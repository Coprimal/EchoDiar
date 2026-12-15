#!/usr/bin/env bash
# Signs the Linux update feed on the release Mac: writes <feed.json>.sig with the production key.
#
#   sign-feed.sh <feed.json>
#
# The private key goes from the login Keychain into the environment of the one FeedSigner process that signs: never
# into argv, output, a file, a trace or another process. macOS may ask to allow the access.
#
# FeedSigner is built from this checkout on every run, into an owner-only folder on the internal disk that is deleted on
# exit: never kept, and never on the SSD, which is mounted without ownership, so any account could swap the DLL there.
# The build and FeedSigner get a fixed environment, so no variable of the caller (DOTNET_STARTUP_HOOKS, ...) reaches them.
#
# The old .sig is deleted first, and the new one is kept only when UpdateFeed.ProductionPublicKey verifies it. So after
# a failure there is no .sig, and one made for an earlier feed is never published beside a new one.
# Exit codes: 1 not signed (the reason is on stderr), 2 usage.
set -euo pipefail

# One from the caller must not reach any process started here.
unset ECHODIAR_LINUX_UPDATE_KEY

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LINUX_DIR="$(dirname "$SCRIPT_DIR")"
UPDATE_FEED="$LINUX_DIR/src/EchoDiar.Linux.Core/Update/UpdateFeed.cs"
DOTNET="$HOME/.dotnet/dotnet"
KEYCHAIN_SERVICE=echodiar-linux-update-key
KEYCHAIN_ACCOUNT=echodiar

fail() {
  echo "sign-feed: $*" >&2
  exit 1
}

# In linux/, for its global.json. No build servers: one that already runs has its starter's environment.
build_signer() (
  cd "$LINUX_DIR"
  "${CLEAN_ENV[@]}" "$DOTNET" publish tools/FeedSigner -c Release -o "$WORK/out" --artifacts-path "$WORK/artifacts" \
    --disable-build-servers -nologo -v:quiet || fail "FeedSigner did not build"
)

# A subshell, so that the key and the switched-off trace (it prints assignments) end with it.
sign() (
  { set +x; } 2>/dev/null
  rc=0
  key="$(security find-generic-password -s "$KEYCHAIN_SERVICE" -a "$KEYCHAIN_ACCOUNT" -w)" || rc=$?
  [[ $rc -ne 44 ]] || fail "no Keychain item $KEYCHAIN_SERVICE (account $KEYCHAIN_ACCOUNT)"
  [[ $rc -eq 0 && -n $key ]] || fail "could not read $KEYCHAIN_SERVICE from the Keychain (security exited with $rc): access denied, or the Keychain is locked"
  # Through a pipe: env NAME=value would show the key in argv. The inner bash becomes FeedSigner.
  # shellcheck disable=SC2016 # expanded by the inner bash
  printf '%s\n' "$key" | "${CLEAN_ENV[@]}" /bin/bash -c \
    'IFS= read -r ECHODIAR_LINUX_UPDATE_KEY && export ECHODIAR_LINUX_UPDATE_KEY && exec "$@" </dev/null' \
    bash "$DOTNET" "$WORK/out/FeedSigner.dll" sign "$FEED" || fail "FeedSigner could not sign $FEED"
)

# verify <public key>: CryptoKit, because macOS's own openssl (LibreSSL) has no Ed25519.
verify() {
  xcrun swift - "$1" "$FEED" "$SIG" <<'SWIFT'
import CryptoKit
import Foundation

let args = CommandLine.arguments
let key = try Curve25519.Signing.PublicKey(rawRepresentation: Data(base64Encoded: args[1]) ?? Data())
let feed = try Data(contentsOf: URL(fileURLWithPath: args[2]))
let text = try String(contentsOfFile: args[3], encoding: .utf8).trimmingCharacters(in: .newlines)
exit(key.isValidSignature(Data(base64Encoded: text) ?? Data(), for: feed) ? 0 : 1)
SWIFT
}

[[ $# -eq 1 && -n $1 && $1 != -* ]] || { echo "usage: sign-feed.sh <feed.json>" >&2; exit 2; }
FEED="$1"
SIG="$FEED.sig"
[[ $(uname -s) == Darwin ]] || fail "macOS only: the key is in the login Keychain"

rm -f "$SIG"
[[ -f $FEED && -r $FEED ]] || fail "can't read $FEED"
PUBLIC_KEY="$(sed -n 's/.* ProductionPublicKey = "\([A-Za-z0-9+/]\{43\}=\)";$/\1/p' "$UPDATE_FEED")"
[[ ${#PUBLIC_KEY} -eq 44 ]] || fail "no ProductionPublicKey in $UPDATE_FEED"

# Not the caller's TMPDIR, which could be on another disk.
WORK="$(mktemp -d "$(getconf DARWIN_USER_TEMP_DIR)sign-feed.XXXXXX")"
VERIFIED=""
trap 'rm -rf "$WORK"; [[ -n $VERIFIED ]] || rm -f "$SIG"' EXIT
# A trapped signal waits for the running command, which could otherwise write into $WORK after it is deleted.
trap 'exit 1' HUP INT TERM
mkdir "$WORK/tmp"
CLEAN_ENV=(/usr/bin/env -i "HOME=$HOME" "TMPDIR=$WORK/tmp" PATH=/usr/bin:/bin:/usr/sbin:/sbin
  DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1)

build_signer
sign
verify "$PUBLIC_KEY" || fail "the signature does not verify with ProductionPublicKey: not the production key, or the check could not run"
VERIFIED=1
echo "signed $SIG"
