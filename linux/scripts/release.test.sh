#!/usr/bin/env bash
#
# release.test.sh - Tests linux/scripts/release.sh --attach with stub tools, in a temp dir.
#
# Real: release.sh (a copy in a temp repository, pushing to a temp bare one), git, python3, and package files with just
# the bytes the check reads. Stubs: gh (the release is a folder), sign-feed.sh (no key, no build), df, and git for
# one answer, the URL of origin. Nothing real runs: no GitHub, no Keychain, no SSD. Guarded: an asset is never replaced, the
# feed never goes back or gets a pulled version again, only the packages linux-leg.sh recorded are attached, and only a
# signed feed of them is committed.
#
# Usage:
#   linux/scripts/release.test.sh      # prints "20 passed", exit 0
#
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
FEED="linux/update-feed.json"
SIG="$FEED.sig"
V1=v0.0.1 V2=v0.0.2

TMP="$(mktemp -d "${TMPDIR:-/tmp}/release-test.XXXXXX")"
trap 'rm -rf "${TMP:?}"' EXIT
ROOT="$TMP/root"
BIN="$TMP/bin"
mkdir -p "$BIN" "$TMP/home"

# --- Stubs -------------------------------------------------------------------------------------------------------
cat >"$BIN/git" <<'EOF'
#!/usr/bin/env bash
# release.sh checks that origin is the GitHub repository; everything else is the real git.
[ "$*" != "remote get-url origin" ] || { echo "https://github.com/Coprimal/EchoDiar.git"; exit; }
if [ "$1" = push ] && [ -e "$STUB_STATE/push-fails" ]; then exit 1; fi
exec "$REAL_GIT" "$@"
EOF
cat >"$BIN/gh" <<'EOF'
#!/usr/bin/env bash
# The release of a tag is the folder $STUB_STATE/<tag>; bad-digest: its digests are of other bytes. swap-on-view,
# swap-on-upload: the file on the SSD changes during that call; bad-upload: GitHub gets other bytes.
set -euo pipefail
echo "gh $*" >>"$STUB_LOG"
swap() { echo swapped >>"$ECHODIAR_LINUX_LEG_OUT/release/$1/EchoDiar-${1#v}-x86_64.AppImage"; }
case "$1 ${2:-}" in
  "auth status") ;;
  "release view")
    if [ "$7" = isDraft,publishedAt ]; then echo "false 2026-01-02T03:04:05Z"; exit; fi
    [ ! -e "$STUB_STATE/swap-on-view" ] || swap "$3"
    cd "$STUB_STATE/$3"
    for f in *; do
      [ -f "$f" ] || continue
      jq -n --arg name "$f" --arg digest "sha256:$(shasum -a 256 "$f" | cut -d' ' -f1)" --argjson size "$(stat -f %z "$f")" \
        '{$name, $digest, $size}'
    done | if [ -e "$STUB_STATE/bad-digest" ]; then jq '.digest |= "sha256:0" + .[8:]'; else cat; fi | jq -s '{assets: .}' ;;
  "release upload")
    tag="$3"
    shift 3
    [ ! -e "$STUB_STATE/swap-on-upload" ] || swap "$tag"
    echo "upload folder: $(stat -f %Lp "$(dirname "$1")") $(dirname "$1")" >>"$STUB_LOG"
    while [ "$1" != --repo ]; do
      [ ! -e "$STUB_STATE/$tag/$(basename "$1")" ] || exit 1
      cp "$1" "$STUB_STATE/$tag/"
      [ ! -e "$STUB_STATE/bad-upload" ] || echo cut >>"$STUB_STATE/$tag/$(basename "$1")"
      shift
    done ;;
  *) exit 64 ;;
esac
EOF
cat >"$BIN/df" <<'EOF'
#!/usr/bin/env bash
echo "df $*" >>"$STUB_LOG"
[ -e "$STUB_STATE/no-room" ] || exec /bin/df "$@"
printf 'Filesystem 1024-blocks Used Available Capacity Mounted on\n/dev/x 9 8 1 99%% /\n'
EOF
cat >"$TMP/sign-feed.sh" <<'EOF'
#!/usr/bin/env bash
echo "sign-feed.sh $*" >>"$STUB_LOG"
[ ! -e "$STUB_STATE/sign-fails" ] || { echo partial >"$1.sig"; exit 1; }
echo "signature of $(shasum -a 256 <"$1")" >"$1.sig"
EOF
chmod +x "$BIN"/* "$TMP/sign-feed.sh"

REAL_GIT="$(type -P git)"
export REAL_GIT HOME="$TMP/home" PATH="$BIN:$PATH" GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL="$TMP/gitconfig"
export STUB_LOG="$TMP/calls.log"
printf '[user]\n  name = t\n  email = t@example.invalid\n' >"$TMP/gitconfig"

# --- Helpers -----------------------------------------------------------------------------------------------------
# packages <tag>: the five files in $OUT/release/<tag>, as small as release.sh --check accepts.
packages() {
  python3 -I - "$ECHODIAR_LINUX_LEG_OUT/release/$1" "${1#v}" <<'PY'
import hashlib, io, os, struct, sys, tarfile
out, version = sys.argv[1:]
os.makedirs(out)
files = {}
for machine, number in (("x86_64", 62), ("aarch64", 183)):
    files[f"EchoDiar-{version}-{machine}.AppImage"] = \
        b"\x7fELF\x02\x01\x01\x00AI\x02" + bytes(5) + struct.pack("<HH", 2, number) + version.encode()
for arch in ("amd64", "arm64"):
    control = f"Package: echodiar\nVersion: {version}\nArchitecture: {arch}\n".encode()
    tar = io.BytesIO()
    with tarfile.open(fileobj=tar, mode="w") as archive:
        info = tarfile.TarInfo("./control")
        info.size = len(control)
        archive.addfile(info, io.BytesIO(control))
    data = tar.getvalue()
    member = f"{'control.tar':<16}{0:<12}{0:<6}{0:<6}{'100644':<8}{len(data):<10}`\n".encode()
    files[f"echodiar_{version}_{arch}.deb"] = b"!<arch>\n" + member + data
files["SHA256SUMS-linux.txt"] = "".join(
    f"{hashlib.sha256(data).hexdigest()}  {name}\n" for name, data in files.items()).encode()
for name, data in files.items():
    with open(os.path.join(out, name), "wb") as file:
        file.write(data)
PY
}

# record <tag> [<commit>]: what linux-leg.sh writes after its build of the tag's commit.
record() {
  local f dir="$ECHODIAR_LINUX_LEG_OUT/release/$1" v="${1#v}"
  mkdir -p "$ROOT/release/linux"
  {
    echo "commit=${2:-$(git -C "$ROOT" rev-parse "$1^{commit}")}"
    for f in "EchoDiar-$v-"{x86_64,aarch64}.AppImage "echodiar_${v}_"{amd64,arm64}.deb SHA256SUMS-linux.txt; do
      echo "$(shasum -a 256 <"$dir/$f" | cut -d' ' -f1) $(stat -f %z "$dir/$f") $f"
    done
  } >"$ROOT/release/linux/$1.packages"
}

# swap <tag>: another x86_64 AppImage, with checksums that match it.
swap() (
  cd "$ECHODIAR_LINUX_LEG_OUT/release/$1"
  echo swapped >>"EchoDiar-${1#v}-x86_64.AppImage"
  shasum -a 256 ./*.AppImage ./*.deb | sed 's|\./||' >SHA256SUMS-linux.txt
)

# release <tag>: a release commit with its tag, on main and origin, and a published release without Linux assets.
release() {
  printf 'settings:\n  MARKETING_VERSION: "%s"\n  CURRENT_PROJECT_VERSION: "7"\n' "${1#v}" >"$ROOT/project.yml"
  git -C "$ROOT" add -A
  git -C "$ROOT" commit -qm "chore(release): $1"
  git -C "$ROOT" tag -a "$1" -m "$1"
  git -C "$ROOT" push -q origin main "$1"
  mkdir -p "$STUB_STATE/$1"
  packages "$1"
  record "$1"
}

# A new set of folders for each case ($TMP goes at the end).
reset_case() {
  local dir="$TMP/${FUNCNAME[1]}"
  mkdir "$dir"
  ROOT="$dir/root"
  ORIGIN="$dir/origin.git"
  export STUB_STATE="$dir/state" ECHODIAR_LINUX_LEG_OUT="$dir/ssd"
  mkdir "$STUB_STATE"
  git init -q --bare "$ORIGIN"
  git init -q -b main "$ROOT"
  git -C "$ROOT" remote add origin "$ORIGIN"
  mkdir -p "$ROOT/linux/scripts"
  cp "$HERE/release.sh" "$TMP/sign-feed.sh" "$ROOT/linux/scripts/"
  echo release/ >"$ROOT/.gitignore"
  : >"$ROOT/linux/scripts/buildvm.sh" # release.sh: the tag has the Linux app
  release "$V1"
}

# Each case runs in a subshell, where set -e does not hold (an if condition): fail exits it.
fail() { echo "  $*" >&2; exit 1; }

# refused <text>: --attach of V1 stops with it, before anything is uploaded, signed or committed.
refused() {
  local before
  before="$(head_of HEAD)"
  attach 1 "$V1"
  has "$1"
  [ "$(assets "$V1")" = 0 ] || fail "something was uploaded"
  ! called "sign-feed.sh" || fail "the feed was signed"
  unchanged "$before"
}

# attach <expected exit code> <tag> [<option>...]: sets OUTPUT (stdout and stderr).
attach() {
  local want="$1" tag="$2" rc=0
  shift 2
  : >"$STUB_LOG"
  OUTPUT="$("$ROOT/linux/scripts/release.sh" --attach "$tag" --yes "$@" 2>&1)" || rc=$?
  [ "$rc" = "$want" ] || fail "--attach $tag $* exited $rc, not $want: $OUTPUT"
}

head_of() { git -C "$ROOT" rev-parse "$1"; }
has() { grep -qF -- "$1" <<<"$OUTPUT" || fail "no '$1' in: $OUTPUT"; }
called() { grep -qF -- "$1" "$STUB_LOG"; }
assets() { find "$STUB_STATE/$1" -type f | wc -l | tr -d ' '; }
feed_is() {
  grep -qF "\"version\": \"${1#v}\"" <<<"$(git -C "$ORIGIN" show "main:$FEED")" || fail "origin's feed is not $1"
}
# The checkout is as committed, and nothing was committed since <commit>.
unchanged() {
  [ "$(head_of HEAD)" = "$1" ] || fail "a commit was made: $(git -C "$ROOT" log -1 --format=%s)"
  [ -z "$(git -C "$ROOT" status --porcelain)" ] || fail "the checkout changed: $(git -C "$ROOT" status --porcelain)"
}
# As docs/RELEASING.md: revert the feed commit on main, delete the Linux assets.
pull_update() {
  git -C "$ROOT" revert --no-edit HEAD >/dev/null
  git -C "$ROOT" push -q origin main
  mv "$STUB_STATE/$1" "$STUB_STATE/deleted"
  mkdir "$STUB_STATE/$1"
}

# --- Cases -------------------------------------------------------------------------------------------------------
case_attach() {
  local before folder
  reset_case
  before="$(head_of HEAD)"
  echo zip >"$STUB_STATE/$V1/EchoDiar-0.0.1.zip"
  attach 0 "$V1"
  [ "$(assets "$V1")" = 6 ] || fail "the release has $(assets "$V1") assets, not 6"
  feed_is "$V1"
  [ "$(git -C "$ROOT" diff --name-only "$before" HEAD)" = "$FEED"$'\n'"$SIG" ] || fail "other files were committed"
  [ "$(head_of HEAD^)" = "$before" ] || fail "more than one commit"
  [ "$(head_of HEAD)" = "$(head_of origin/main)" ] || fail "the feed commit is not pushed"
  folder="$(sed -n 's/^upload folder: 700 //p' "$STUB_LOG")"
  [[ "$folder" == "$(getconf DARWIN_USER_TEMP_DIR)"* ]] || fail "not uploaded from a private folder: $(cat "$STUB_LOG")"
  [ ! -e "$folder" ] || fail "the copy $folder was left behind"
  before="$(head_of HEAD)"
  attach 0 "$V1"
  unchanged "$before"
  ! called "gh release upload" || fail "the second run uploaded"
  ! called "df " || fail "the second run copied the files"
  ! called "sign-feed.sh" || fail "the second run signed"
}

case_differing_asset() {
  local before
  reset_case
  before="$(head_of HEAD)"
  echo other >"$STUB_STATE/$V1/echodiar_0.0.1_amd64.deb"
  attach 1 "$V1"
  has "differ from the local files"
  [ "$(assets "$V1")" = 1 ] || fail "something was uploaded"
  [ "$(cat "$STUB_STATE/$V1/echodiar_0.0.1_amd64.deb")" = other ] || fail "the asset was replaced"
  unchanged "$before"
}

# Attaching an older release that never had Linux leaves the newer feed.
case_newer_feed() {
  local before
  reset_case
  release "$V2"
  attach 0 "$V2"
  before="$(head_of HEAD)"
  attach 0 "$V1"
  [ "$(assets "$V1")" = 5 ] || fail "the older release has $(assets "$V1") assets, not 5"
  ! called "sign-feed.sh" || fail "an older feed was signed"
  unchanged "$before"
  feed_is "$V2"
}

case_pulled() {
  local before
  reset_case
  attach 0 "$V1"
  release "$V2"
  attach 0 "$V2"
  pull_update "$V2"
  before="$(head_of HEAD)"
  attach 1 "$V2"
  has "it was pulled"
  [ "$(assets "$V2")" = 0 ] || fail "the pulled packages were uploaded again"
  ! called "sign-feed.sh" || fail "the pulled version was signed again"
  unchanged "$before"
  feed_is "$V1"
  attach 0 "$V2" --republish
  [ "$(assets "$V2")" = 5 ] || fail "--republish did not upload"
  feed_is "$V2"
}

# A release whose feed a newer one replaced needs --republish too, and the newer feed stays.
case_superseded() {
  local before
  reset_case
  attach 0 "$V1"
  release "$V2"
  attach 0 "$V2"
  before="$(head_of HEAD)"
  attach 1 "$V1"
  has "a newer release replaced it"
  attach 0 "$V1" --republish
  ! called "sign-feed.sh" || fail "an older feed was signed"
  unchanged "$before"
  feed_is "$V2"
}

# The first feed ever, pulled: main then has none.
case_pulled_first() {
  reset_case
  attach 0 "$V1"
  pull_update "$V1"
  attach 1 "$V1"
  has "it was pulled"
  [ "$(assets "$V1")" = 0 ] || fail "the pulled packages were uploaded again"
}

case_sign_fails() {
  local before
  reset_case
  touch "$STUB_STATE/sign-fails"
  before="$(head_of HEAD)"
  attach 1 "$V1"
  unchanged "$before" # main has no feed yet: both files are gone
  rm "$STUB_STATE/sign-fails"
  attach 0 "$V1"
  release "$V2"
  before="$(head_of HEAD)"
  touch "$STUB_STATE/sign-fails"
  attach 1 "$V2"
  unchanged "$before" # both files are the committed ones
  feed_is "$V1"
}

# The release's bytes are not the local ones when the feed is about to be signed.
case_digest_changed() {
  local before
  reset_case
  before="$(head_of HEAD)"
  touch "$STUB_STATE/bad-digest"
  attach 1 "$V1"
  has "are not the packages that were built"
  ! called "sign-feed.sh" || fail "the feed was signed"
  unchanged "$before"
}

# A failed push leaves this release's feed commit: the next run pushes it.
case_push_fails() {
  local before
  reset_case
  touch "$STUB_STATE/push-fails"
  attach 1 "$V1"
  before="$(head_of HEAD)"
  rm "$STUB_STATE/push-fails"
  attach 0 "$V1"
  unchanged "$before"
  feed_is "$V1"
}

# The release's assets changed after that failed push: the commit is not pushed.
case_unpushed_feed_checked() {
  local before
  reset_case
  touch "$STUB_STATE/push-fails"
  attach 1 "$V1"
  before="$(head_of origin/main)"
  rm "$STUB_STATE/push-fails"
  mv "$STUB_STATE/$V1" "$STUB_STATE/deleted"
  mkdir "$STUB_STATE/$V1"
  touch "$STUB_STATE/bad-digest"
  attach 1 "$V1"
  has "the feed commit of $V1 is not pushed"
  [ "$(git -C "$ORIGIN" rev-parse main)" = "$before" ] || fail "the feed commit was pushed"
}

case_no_record() {
  reset_case
  rm "$ROOT/release/linux/$V1.packages"
  refused "no record of the packages"
  has "scripts/linux-leg.sh start $V1 $V1 && scripts/linux-leg.sh finish $V1 $V1"
}

case_swapped_file() {
  reset_case
  swap "$V1"
  refused "EchoDiar-0.0.1-x86_64.AppImage is not the file that was built"
  has "scripts/linux-leg.sh start $V1 $V1"
}

case_record_of_other_commit() {
  reset_case
  record "$V1" 0123456789abcdef0123456789abcdef01234567
  refused "were built from 0123456789abcdef0123456789abcdef01234567"
}

# Swapped on the SSD after the check, before the copy: the copy is not the recorded file.
case_swapped_before_copy() {
  reset_case
  touch "$STUB_STATE/swap-on-view"
  refused "EchoDiar-0.0.1-x86_64.AppImage is not the file that was built: it changed after the check"
  has "scripts/linux-leg.sh start $V1 $V1"
}

# Swapped on the SSD during the upload: the release still gets the recorded file.
case_swapped_on_upload() {
  local name="EchoDiar-0.0.1-x86_64.AppImage"
  reset_case
  touch "$STUB_STATE/swap-on-upload"
  attach 0 "$V1"
  grep -q "^$(shasum -a 256 <"$STUB_STATE/$V1/$name" | cut -d' ' -f1) .* $name\$" "$ROOT/release/linux/$V1.packages" ||
    fail "the release has not the recorded $name"
  ! cmp -s "$STUB_STATE/$V1/$name" "$ECHODIAR_LINUX_LEG_OUT/release/$V1/$name" || fail "nothing was swapped"
}

case_no_room() {
  reset_case
  touch "$STUB_STATE/no-room"
  refused "not enough room"
}

# GitHub gets other bytes, and main already has this feed: an asset that was missing is uploaded again.
case_bad_upload_same_feed() {
  reset_case
  attach 0 "$V1"
  mv "$STUB_STATE/$V1/echodiar_0.0.1_amd64.deb" "$STUB_STATE/"
  touch "$STUB_STATE/bad-upload"
  attach 1 "$V1"
  has "the upload to $V1 went wrong"
}

# The same with a newer feed on main.
case_bad_upload_newer_feed() {
  reset_case
  release "$V2"
  attach 0 "$V2"
  touch "$STUB_STATE/bad-upload"
  attach 1 "$V1"
  has "the upload to $V1 went wrong"
  feed_is "$V2"
}

# --check: with the record, without it, and with a record others can write.
case_check() {
  local rc=0 release
  reset_case
  release="$ROOT/linux/scripts/release.sh"
  OUTPUT="$("$release" --check "$V1" 2>&1)" || fail "--check failed: $OUTPUT"
  has "against release/linux/$V1.packages"
  swap "$V1"
  OUTPUT="$("$release" --check "$V1" 2>&1)" && fail "--check accepted a swapped file"
  has "is not the file that was built"
  mv "$ROOT/release/linux/$V1.packages" "$ROOT/release/linux/old"
  OUTPUT="$("$release" --check "$V1" 2>&1)" || fail "--check failed without a record: $OUTPUT"
  has "no release/linux/$V1.packages"
  record "$V1"
  chmod 666 "$ROOT/release/linux/$V1.packages"
  OUTPUT="$("$release" --check "$V1" 2>&1)" || rc=$?
  [ "$rc" = 1 ] || fail "--check exited $rc with a record others can write"
  has "is not a file only you can write"
}

case_untracked_file() {
  reset_case
  echo x >"$ROOT/stray"
  attach 1 "$V1"
  has "uncommitted or untracked files"
  [ "$(assets "$V1")" = 0 ] || fail "something was uploaded"
}

# --- Run ---------------------------------------------------------------------------------------------------------
passed=0
failed=0
for c in case_attach case_differing_asset case_newer_feed case_pulled case_superseded case_pulled_first case_sign_fails \
    case_digest_changed case_push_fails case_unpushed_feed_checked case_no_record case_swapped_file \
    case_record_of_other_commit case_swapped_before_copy case_swapped_on_upload case_no_room \
    case_bad_upload_same_feed case_bad_upload_newer_feed case_check case_untracked_file; do
  if ( "$c" ); then
    echo "ok   ${c#case_}"
    passed=$((passed + 1))
  else
    echo "FAIL ${c#case_}"
    failed=$((failed + 1))
  fi
done

if (( failed > 0 )); then
  echo "$passed passed, $failed failed"
  exit 1
fi
echo "$passed passed"
