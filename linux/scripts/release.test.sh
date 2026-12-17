#!/usr/bin/env bash
#
# release.test.sh - Tests linux/scripts/release.sh --attach with stub tools, in a temp dir.
#
# Real: release.sh, apt-publish.sh and apt_index.py (copies in a temp repository, pushing to a temp bare one), git,
# python3, gpg and gpgv, and package files with just the bytes the check reads. Stubs: gh (the release is a folder),
# sign-feed.sh (no key, no build), df, git for one answer, the URL of origin, cloudflare (the R2 bucket is a folder),
# curl (serves that folder as https://apt.coprimal.dev/, and fails on any other URL or a probe of pool/), and
# sign-apt.sh (signs with a throwaway key made for this run, whose public key the temp repository commits as its
# keyring, so the real gpgv checks it). Nothing real runs: no GitHub, no Cloudflare, no network, no Keychain, no SSD.
# Guarded: an asset is never replaced, the feed never goes back or gets a pulled version again, only the packages
# linux-leg.sh recorded are attached, and only a signed feed of them is committed; apt gets the recorded .debs before
# the feed, InRelease last, never over other bytes or a live index that does not verify.
#
# Usage:
#   linux/scripts/release.test.sh      # prints "28 passed", exit 0
#
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
FEED="linux/update-feed.json"
SIG="$FEED.sig"
V1=v0.0.1 V2=v0.0.2 V3=v0.0.3
POOL=echodiar/pool/main/e/echodiar
STABLE=echodiar/dists/stable

GPGHOME=""
TMP="$(mktemp -d "${TMPDIR:-/tmp}/release-test.XXXXXX")"
# The agent of the test keys only: never without GNUPGHOME, which would stop the user's own.
trap '[ -z "$GPGHOME" ] || { GNUPGHOME="$GPGHOME" gpgconf --kill all >/dev/null 2>&1 || true; rm -rf "${GPGHOME:?}"; }
  rm -rf "${TMP:?}"' EXIT
ROOT="$TMP/root"
BIN="$TMP/bin"
mkdir -p "$BIN" "$TMP/home"
mkdir -m 700 "$TMP/gpgv"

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
cat >"$BIN/cloudflare" <<'EOF'
#!/usr/bin/env bash
# The bucket coprimal-apt is the folder $STUB_STATE/r2, the content type of each object in $STUB_STATE/r2-types. A list
# page has at most 3 objects (the real CLI prints no cursor: apt-publish.sh pages with --start-after). put-fails: a put
# of a key that holds its text fails; corrupt-put: R2 gets other bytes of a .deb. ghosts: "key size" lines the list
# shows that are not there, whose delete answers [10007] as R2 does.
set -euo pipefail
echo "cloudflare $*" >>"$STUB_LOG"
r2="$STUB_STATE/r2"
[ "${1:-} ${2:-}" = "r2 objects" ] || exit 64
cmd="$3"
shift 3
key="" bucket="" file="" type="" prefix="" per="" after="" force=""
while [ $# -gt 0 ]; do
  case "$1" in
    --bucket-name) bucket="$2"; shift ;;
    --file) file="$2"; shift ;;
    --content-type) type="$2"; shift ;;
    --prefix) prefix="$2"; shift ;;
    --per-page) per="$2"; shift ;;
    --start-after) after="$2"; shift ;;
    -f) force=1 ;;
    -*) echo "cloudflare stub: unknown option $1" >&2; exit 64 ;;
    *) [ -z "$key" ] || exit 64; key="$1" ;;
  esac
  shift
done
[ "$bucket" = coprimal-apt ] || { echo "cloudflare stub: bucket '$bucket'" >&2; exit 64; }
case "$cmd" in
  put)
    [ -n "$key" ] && [ -f "$file" ] && [ -n "$type" ] || exit 64
    if [ -e "$STUB_STATE/put-fails" ] && [[ "$key" == *"$(cat "$STUB_STATE/put-fails")"* ]]; then
      echo "upload failed" >&2
      exit 1
    fi
    mkdir -p "$(dirname "$r2/$key")" "$(dirname "$STUB_STATE/r2-types/$key")"
    cp "$file" "$r2/$key"
    [[ ! -e "$STUB_STATE/corrupt-put" || "$key" != *.deb ]] || echo cut >>"$r2/$key"
    echo "$type" >"$STUB_STATE/r2-types/$key" ;;
  list)
    [ -z "$key" ] && [ -n "$per" ] || exit 64
    mkdir -p "$r2"
    python3 -I - "$r2" "$prefix" "$after" "$per" "$STUB_STATE/ghosts" <<'PY'
import hashlib, json, os, sys
root, prefix, after, per, ghosts = sys.argv[1:]
objects = {}
for folder, _, names in os.walk(root):
    for name in names:
        with open(os.path.join(folder, name), "rb") as file:
            data = file.read()
        objects[os.path.relpath(os.path.join(folder, name), root)] = (len(data), hashlib.md5(data).hexdigest())
if os.path.exists(ghosts):
    for line in open(ghosts):
        key, size = line.split()
        objects.setdefault(key, (int(size), "0" * 32))
keys = sorted(key for key in objects if key.startswith(prefix) and key > after)[:min(int(per), 3)]
json.dump([{"key": key, "size": objects[key][0], "etag": objects[key][1], "last_modified": "2026-12-16T00:00:00.000Z"}
           for key in keys], sys.stdout, indent=2)
PY
    ;;
  delete)
    [ -n "$key" ] && [ -n "$force" ] || exit 64
    if [ -f "$r2/$key" ]; then
      rm -f "${r2:?}/${key:?}"
    else
      if [ -e "$STUB_STATE/ghosts" ]; then
        grep -vF "$key " "$STUB_STATE/ghosts" >"$STUB_STATE/ghosts.new" || true
        mv "$STUB_STATE/ghosts.new" "$STUB_STATE/ghosts"
      fi
      echo "✘ APIError [10007] The specified key does not exist." >&2
      exit 1
    fi ;;
  *) exit 64 ;;
esac
EOF
cat >"$BIN/curl" <<'EOF'
#!/usr/bin/env bash
# https://apt.coprimal.dev/<key> is the file $STUB_STATE/r2/<key>, 404 without one; http-fails: every answer is a 503.
# Any other URL, a probe of pool/ (whose 404 the edge could cache) or of a by-hash file that is not there fails.
set -euo pipefail
echo "curl $*" >>"$STUB_LOG"
out="" format="" url=""
while [ $# -gt 0 ]; do
  case "$1" in
    -o) out="$2"; shift ;;
    -w) format="$2"; shift ;;
    https://*) url="$1" ;;
  esac
  shift
done
key="${url#https://apt.coprimal.dev/}"
[[ "$url" == https://apt.coprimal.dev/* && "$key" != *..* && -n "$out" && "$format" == '%{http_code}' ]] ||
  { echo "curl stub: unexpected call" >&2; exit 64; }
[[ "$key" != */pool/* ]] || { echo "curl stub: probe of $key" >&2; exit 64; }
if [ -e "$STUB_STATE/http-fails" ]; then
  echo busy >"$out"
  printf 503
elif [ -f "$STUB_STATE/r2/$key" ]; then
  cp "$STUB_STATE/r2/$key" "$out"
  printf 200
else
  [[ "$key" != */by-hash/* ]] || { echo "curl stub: probe of $key" >&2; exit 64; }
  echo "<Error>NoSuchKey</Error>" >"$out"
  printf 404
fi
EOF
cat >"$TMP/sign-apt.sh" <<'EOF'
#!/usr/bin/env bash
# The fake of sign-apt.sh: signs <dir>/Release with the test key (sign-apt-fails: fails). Refuses a checkout with
# untracked files, as the real one does.
set -euo pipefail
echo "sign-apt.sh $*" >>"$STUB_LOG"
[ ! -e "$STUB_STATE/sign-apt-fails" ] || exit 1
[ -z "$(git -C "$(dirname "$0")/../.." status --porcelain --untracked-files=normal)" ] || { echo "dirty checkout" >&2; exit 1; }
export GNUPGHOME="$TEST_GNUPGHOME"
rm -f "$1/InRelease" "$1/Release.gpg"
gpg --batch --yes --quiet --local-user "$TEST_KEY" --digest-algo SHA512 --clearsign --output "$1/InRelease" "$1/Release"
gpg --batch --yes --quiet --local-user "$TEST_KEY" --digest-algo SHA512 --detach-sign --armor --output "$1/Release.gpg" \
  "$1/Release"
EOF
chmod +x "$BIN"/* "$TMP/sign-feed.sh" "$TMP/sign-apt.sh"

# The throwaway keys of this run: the test key (the temp repository's keyring) and another one. A short, owner-only home
# on the internal disk: gpg-agent's socket path must stay under ~104 characters.
GPGHOME="$(mktemp -d "$(getconf DARWIN_USER_TEMP_DIR)rt.XXXXXX")"
chmod 700 "$GPGHOME"
new_key() {
  GNUPGHOME="$GPGHOME" gpg --batch --quiet --pinentry-mode loopback --passphrase '' \
    --quick-gen-key "$1 <t@example.invalid>" ed25519 sign 1d 2>/dev/null
  GNUPGHOME="$GPGHOME" gpg --batch --with-colons --list-secret-keys "$1" 2>/dev/null | awk -F: '$1 == "fpr" { print $10; exit }'
}
TEST_KEY="$(new_key "release test key")"
OTHER_KEY="$(new_key "other key")"
GNUPGHOME="$GPGHOME" gpg --batch --export "$TEST_KEY" >"$TMP/keyring.pgp"
[ -s "$TMP/keyring.pgp" ] && [ -n "$OTHER_KEY" ] || { echo "cannot make the test keys" >&2; exit 1; }
export TEST_GNUPGHOME="$GPGHOME" TEST_KEY

REAL_GIT="$(type -P git)"
export REAL_GIT HOME="$TMP/home" PATH="$BIN:$PATH" GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL="$TMP/gitconfig"
export STUB_LOG="$TMP/calls.log"
printf '[user]\n  name = t\n  email = t@example.invalid\n' >"$TMP/gitconfig"
for tool in curl cloudflare gh df git; do
  [ "$(type -P "$tool")" = "$BIN/$tool" ] || { echo "the stub of $tool is not first on PATH" >&2; exit 1; }
done

# --- Helpers -----------------------------------------------------------------------------------------------------
# packages <tag> [<control line>]: the five files in $OUT/release/<tag>, as small as release.sh --check accepts (other
# .debs with one more control line).
packages() {
  python3 -I - "$ECHODIAR_LINUX_LEG_OUT/release/$1" "${1#v}" "${2:-}" <<'PY'
import hashlib, io, os, struct, sys, tarfile
out, version, extra = sys.argv[1:]
os.makedirs(out)
files = {}
for machine, number in (("x86_64", 62), ("aarch64", 183)):
    files[f"EchoDiar-{version}-{machine}.AppImage"] = \
        b"\x7fELF\x02\x01\x01\x00AI\x02" + bytes(5) + struct.pack("<HH", 2, number) + version.encode()
for arch in ("amd64", "arm64"):
    control = f"Package: echodiar\nVersion: {version}\nArchitecture: {arch}\n{extra}".encode()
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
  mkdir -p "$ROOT/linux/scripts" "$ROOT/linux/packaging/deb"
  # By name: never the real sign-apt.sh, which reads the Keychain.
  cp "$HERE/release.sh" "$HERE/apt-publish.sh" "$HERE/apt_index.py" "$TMP/sign-feed.sh" "$TMP/sign-apt.sh" \
    "$ROOT/linux/scripts/"
  cp "$TMP/keyring.pgp" "$ROOT/linux/packaging/deb/echodiar-archive-keyring.pgp"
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
  ! called "cloudflare r2 objects put" || fail "something was uploaded to apt"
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

# apt_publish <expected exit code> <argument>...: apt-publish.sh of the temp repository; sets OUTPUT.
apt_publish() {
  local want="$1" rc=0
  shift
  : >"$STUB_LOG"
  OUTPUT="$("$ROOT/linux/scripts/apt-publish.sh" "$@" 2>&1)" || rc=$?
  [ "$rc" = "$want" ] || fail "apt-publish.sh $* exited $rc, not $want: $OUTPUT"
}

head_of() { git -C "$ROOT" rev-parse "$1"; }
has() { grep -qF -- "$1" <<<"$OUTPUT" || fail "no '$1' in: $OUTPUT"; }
called() { grep -qF -- "$1" "$STUB_LOG"; }
assets() { find "$STUB_STATE/$1" -type f | wc -l | tr -d ' '; }
ssd() { echo "$ECHODIAR_LINUX_LEG_OUT/release/$1"; }
r2() { echo "$STUB_STATE/r2/$1"; }
# Serves HEAD's keyring and, when HEAD has it, sources file, as the 3-command install fetches them (docs.html).
install_files() {
  local name
  for name in echodiar-archive-keyring.pgp echodiar.sources; do
    git -C "$ROOT" show "HEAD:linux/packaging/deb/$name" >"$(r2 "echodiar/$name")" 2>/dev/null || rm -f "$(r2 "echodiar/$name")"
  done
}
# The keys put into the bucket, in order.
puts() { sed -n 's/^cloudflare r2 objects put \([^ ]*\) .*/\1/p' "$STUB_LOG"; }
# The versions the live Packages of <arch> lists, in order.
versions() { sed -n 's/^Version: //p' "$(r2 "$STABLE/main/binary-$1/Packages")" | tr '\n' ' '; }
# The live InRelease verifies with the test key, and its signed text is the live Release.
live_ok() {
  GNUPGHOME="$TMP/gpgv" gpgv --quiet --keyring "$TMP/keyring.pgp" --output - "$(r2 "$STABLE/InRelease")" 2>/dev/null |
    cmp -s - "$(r2 "$STABLE/Release")" || fail "the live InRelease does not verify, or is not the live Release"
}
# The owner-only work folders of release.sh and apt-publish.sh on the internal disk.
work_folders() { find "$(getconf DARWIN_USER_TEMP_DIR)" -maxdepth 1 \( -name 'linux-release.*' -o -name 'ap.*' \) | sort; }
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
  local before folder folders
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
  live_ok
  before="$(head_of HEAD)"
  folders="$(work_folders)"
  attach 0 "$V1"
  unchanged "$before"
  ! called "gh release upload" || fail "the second run uploaded"
  ! called "sign-feed.sh" || fail "the second run signed"
  has "The live index already lists 0.0.1: nothing to upload"
  ! called "cloudflare r2 objects put" || fail "the second run uploaded to apt"
  [ "$(work_folders)" = "$folders" ] || fail "a private copy was left behind: $(work_folders)"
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
  has "lists a version newer than 0.0.1: not publishing $V1 to apt"
  ! called "cloudflare r2 objects put" || fail "an older version was uploaded to apt"
  [ "$(versions amd64)" = "0.0.2 " ] || fail "the live amd64 index lists $(versions amd64)"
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

# The live index of <tag> matches the record: Packages stanzas, Release SHA256 lines, by-hash names, Packages.gz, pool.
read -r -d '' INDEX_PY <<'PY' || true
import gzip, hashlib, os, sys
r2, record, version = sys.argv[1:]
stable = os.path.join(r2, "echodiar/dists/stable")
recorded = {name: (digest, int(size)) for digest, size, name in
            (line.split() for line in open(record).read().splitlines()[1:])}
lines = open(os.path.join(stable, "Release")).read().splitlines()
signed = {name: (digest, int(size)) for digest, size, name in (line.split() for line in lines[lines.index("SHA256:") + 1:])}
assert set(signed) == {f"main/binary-{arch}/{name}" for arch in ("amd64", "arm64") for name in ("Packages", "Packages.gz")}, signed
for arch in ("amd64", "arm64"):
    folder = os.path.join(stable, f"main/binary-{arch}")
    packages = open(os.path.join(folder, "Packages"), "rb").read()
    packed = open(os.path.join(folder, "Packages.gz"), "rb").read()
    assert gzip.decompress(packed) == packages, f"Packages.gz of {arch} is not Packages"
    for name, data in (("Packages", packages), ("Packages.gz", packed)):
        digest = hashlib.sha256(data).hexdigest()
        assert signed[f"main/binary-{arch}/{name}"] == (digest, len(data)), f"Release: {arch} {name}"
        assert open(os.path.join(folder, "by-hash/SHA256", digest), "rb").read() == data, f"by-hash {arch} {name}"
    name = f"echodiar_{version}_{arch}.deb"
    stanza = packages.decode().split("\n\n")[0].split("\n")
    for line in ("Package: echodiar", f"Version: {version}", f"Architecture: {arch}",
                 f"Filename: pool/main/e/echodiar/{name}", f"Size: {recorded[name][1]}", f"SHA256: {recorded[name][0]}"):
        assert line in stanza, f"{line!r} not in the {arch} stanza {stanza}"
    deb = open(os.path.join(r2, "echodiar/pool/main/e/echodiar", name), "rb").read()
    assert (hashlib.sha256(deb).hexdigest(), len(deb)) == recorded[name], f"the pool {name} is not the recorded one"
PY

# attach publishes apt before the feed: the .debs, by-hash, Packages, Release, Release.gpg, InRelease last.
case_apt_publish() {
  local key order want
  reset_case
  attach 0 "$V1"
  order="$(puts)"
  [ "$(sed -n 1,2p <<<"$order")" = "$POOL/echodiar_0.0.1_amd64.deb"$'\n'"$POOL/echodiar_0.0.1_arm64.deb" ] &&
    [ "$(sed -n 3,6p <<<"$order" | grep -c "^$STABLE/main/binary-[a-z0-9]*/by-hash/SHA256/[0-9a-f]*\$")" = 4 ] &&
    [ "$(sed -n '7,$p' <<<"$order")" = "$(printf '%s\n' "$STABLE/main/binary-amd64/Packages" \
      "$STABLE/main/binary-amd64/Packages.gz" "$STABLE/main/binary-arm64/Packages" "$STABLE/main/binary-arm64/Packages.gz" \
      "$STABLE/Release" "$STABLE/Release.gpg" "$STABLE/InRelease")" ] || fail "upload order: $order"
  # The apt step is done before the feed is signed and committed.
  [ "$(grep -n "objects put $STABLE/InRelease" "$STUB_LOG" | cut -d: -f1)" -lt "$(grep -n '^sign-feed.sh' "$STUB_LOG" |
    cut -d: -f1)" ] || fail "InRelease is not uploaded before the feed is signed: $(cat "$STUB_LOG")"
  feed_is "$V1"
  python3 -I -c "$INDEX_PY" "$(r2 "")" "$ROOT/release/linux/$V1.packages" 0.0.1 || fail "the index is not the record's"
  live_ok
  while IFS= read -r key; do
    case "$key" in
      *.deb) want=application/vnd.debian.binary-package ;;
      */by-hash/*) want=application/octet-stream ;;
      *.gz) want=application/gzip ;;
      *.gpg) want=application/pgp-signature ;;
      *) want=text/plain ;;
    esac
    [ "$(cat "$STUB_STATE/r2-types/$key")" = "$want" ] || fail "$key has the type $(cat "$STUB_STATE/r2-types/$key")"
  done <<<"$order"
  ! grep -q 'curl.*/pool/' "$STUB_LOG" || fail "a pool URL was fetched"
}

# An apt failure leaves the feed as it is; a re-run finishes.
case_apt_fails() {
  local before
  reset_case
  before="$(head_of HEAD)"
  echo InRelease >"$STUB_STATE/put-fails"
  attach 1 "$V1"
  has "the upload of $STABLE/InRelease failed"
  has "the feed is untouched"
  has "re-run linux/scripts/release.sh --attach $V1 --yes"
  [ "$(assets "$V1")" = 5 ] || fail "the assets were not attached"
  [ ! -e "$(r2 "$STABLE/InRelease")" ] || fail "InRelease was uploaded"
  ! called "sign-feed.sh" || fail "the feed was signed"
  unchanged "$before"
  touch "$STUB_STATE/sign-apt-fails"
  rm "$STUB_STATE/put-fails"
  attach 1 "$V1"
  has "sign-apt.sh did not sign the index"
  ! called "cloudflare r2 objects put" || fail "an unsigned index was uploaded"
  unchanged "$before"
  rm "$STUB_STATE/sign-apt-fails"
  attach 0 "$V1"
  ! called "gh release upload" || fail "the re-run uploaded to GitHub"
  has "$POOL/echodiar_0.0.1_amd64.deb (already there)"
  feed_is "$V1"
  live_ok
}

# The live index or the pool has other bytes of this version: nothing is uploaded.
case_apt_differs() {
  local dir
  reset_case
  dir="$(ssd "$V1")"
  # Step 0: a .deb that is not the recorded one stops it before any network call.
  cp -R "$dir" "$dir.swapped"
  echo swapped >>"$dir.swapped/echodiar_0.0.1_arm64.deb"
  apt_publish 1 "$V1" "$dir.swapped"
  has "echodiar_0.0.1_arm64.deb is not the file that was built"
  ! called cloudflare || fail "it went on: $(cat "$STUB_LOG")"
  ! called curl || fail "it went on: $(cat "$STUB_LOG")"
  mkdir -p "$(r2 "$POOL")"
  echo other >"$(r2 "$POOL/echodiar_0.0.1_arm64.deb")"
  apt_publish 1 "$V1" "$dir"
  has "$POOL/echodiar_0.0.1_arm64.deb is already in the bucket with other bytes"
  [ -z "$(puts)" ] || fail "something was uploaded: $(puts)"
  rm -r "$(r2 echodiar)"
  touch "$STUB_STATE/corrupt-put"
  apt_publish 1 "$V1" "$dir"
  has "is not the local file (its etag is not the MD5): the index was not uploaded"
  ! grep -q dists/ <<<"$(puts)" || fail "an index file was uploaded: $(puts)"
  rm -r "$(r2 echodiar)" "$STUB_STATE/corrupt-put"
  # Another build of 0.0.1 is live.
  mv "$dir" "$dir.real"
  packages "$V1" "Description: another build"$'\n'
  record "$V1"
  apt_publish 0 "$V1" "$dir"
  rm -r "$dir"
  mv "$dir.real" "$dir"
  record "$V1"
  apt_publish 1 "$V1" "$dir"
  has "the live index lists 0.0.1 with other bytes than the record: refused, nothing was uploaded"
  [ -z "$(puts)" ] || fail "something was uploaded: $(puts)"
  attach 1 "$V1"
  has "the feed is untouched"
  ! called "sign-feed.sh" || fail "the feed was signed"
}

# A live InRelease signed by another key, with text outside the signed block, or two blocks: refused.
case_apt_bad_live() {
  local live good packages
  reset_case
  attach 0 "$V1"
  release "$V2"
  live="$(r2 "$STABLE/InRelease")"
  good="$STUB_STATE/InRelease.good"
  cp "$live" "$good"
  GNUPGHOME="$GPGHOME" gpg --batch --yes --quiet --local-user "$OTHER_KEY" --clearsign --output "$live" \
    "$(r2 "$STABLE/Release")"
  apt_publish 1 "$V2" "$(ssd "$V2")"
  has "the live InRelease does not verify with linux/packaging/deb/echodiar-archive-keyring.pgp of HEAD: refused"
  [ -z "$(puts)" ] || fail "something was uploaded: $(puts)"
  apt_publish 1 --check-live
  # The live Packages is not the one the signed Release lists.
  cp "$good" "$live"
  packages="$(r2 "$STABLE/main/binary-amd64/by-hash/SHA256/$(shasum -a 256 <"$(r2 "$STABLE/main/binary-amd64/Packages")" |
    cut -d' ' -f1)")"
  cp "$packages" "$STUB_STATE/Packages.good"
  printf '\nPackage: echodiar\nVersion: 9.9.9\n' >>"$packages"
  apt_publish 1 "$V2" "$(ssd "$V2")"
  has "the live Packages of amd64 is not the one the live Release lists: refused"
  [ -z "$(puts)" ] || fail "something was uploaded: $(puts)"
  cp "$STUB_STATE/Packages.good" "$packages"
  { cat "$good"; printf 'Origin: someone else\n'; } >"$live"
  apt_publish 1 "$V2" "$(ssd "$V2")"
  has "not exactly one clearsigned block"
  [ -z "$(puts)" ] || fail "something was uploaded: $(puts)"
  apt_publish 1 --check-live
  { printf 'Package: echodiar\nVersion: 9.9.9\n\n'; cat "$good"; } >"$live"
  apt_publish 1 "$V2" "$(ssd "$V2")"
  has "not exactly one clearsigned block"
  { cat "$good" "$good"; } >"$live"
  apt_publish 1 "$V2" "$(ssd "$V2")"
  has "not exactly one clearsigned block"
  [ -z "$(puts)" ] || fail "something was uploaded: $(puts)"
  touch "$STUB_STATE/http-fails"
  cp "$good" "$live"
  apt_publish 1 "$V2" "$(ssd "$V2")"
  has "answered HTTP 503"
  apt_publish 1 --check-live
  rm "$STUB_STATE/http-fails"
  install_files
  apt_publish 0 --check-live
  has "live OK"
  attach 0 "$V2"
  [ "$(versions arm64)" = "0.0.2 0.0.1 " ] || fail "the live arm64 index lists $(versions arm64)"
  feed_is "$V2"
}

# A .deb that ships the apt source is never attached while the live repository is missing; seeded, it is.
case_apt_sources_no_repo() {
  local before
  reset_case
  printf 'Types: deb\n' >"$ROOT/linux/packaging/deb/echodiar.sources"
  git -C "$ROOT" add -A
  git -C "$ROOT" commit -qm "feat: apt source"
  git -C "$ROOT" push -q origin main
  before="$(head_of HEAD)"
  attach 1 "$V1"
  has "seed the apt repo first, docs/RELEASING.md §4.0"
  [ "$(assets "$V1")" = 0 ] || fail "something was uploaded"
  ! called "gh release upload" || fail "something was uploaded to GitHub"
  ! called "cloudflare r2 objects put" || fail "something was uploaded to apt"
  unchanged "$before"
  apt_publish 0 "$V1" "$(ssd "$V1")" # the seed (docs/RELEASING.md §4.0)
  live_ok
  install_files
  attach 0 "$V1"
  ! called "cloudflare r2 objects put" || fail "the seeded version was uploaded again"
  feed_is "$V1"
}

# The index keeps the newest 2 versions; the pool .debs it does not list are deleted, never a by-hash file.
case_apt_keep_two() {
  local hashes
  reset_case
  attach 0 "$V1"
  release "$V2"
  attach 0 "$V2"
  release "$V3"
  echo stray >"$(r2 "$POOL/echodiar_0.0.0_amd64.deb")"
  echo note >"$(r2 "echodiar/pool/README")"
  echo "$POOL/echodiar_0.0.0_arm64.deb 10" >"$STUB_STATE/ghosts"
  hashes="$(find "$(r2 "$STABLE")" -path '*/by-hash/*' -type f | wc -l | tr -d ' ')"
  attach 0 "$V3"
  [ "$(versions amd64)" = "0.0.3 0.0.2 " ] || fail "the live amd64 index lists $(versions amd64)"
  [ "$(versions arm64)" = "0.0.3 0.0.2 " ] || fail "the live arm64 index lists $(versions arm64)"
  [ "$(find "$(r2 "$POOL")" -type f -exec basename {} \; | sort | tr '\n' ' ')" = "echodiar_0.0.2_amd64.deb echodiar_0.0.2_arm64.deb echodiar_0.0.3_amd64.deb echodiar_0.0.3_arm64.deb " ] ||
    fail "the pool has $(ls "$(r2 "$POOL")")"
  has "Pruning $POOL/echodiar_0.0.1_arm64.deb"
  has "Pruning $POOL/echodiar_0.0.0_arm64.deb" # a ghost: [10007] counts as deleted
  [ -e "$(r2 echodiar/pool/README)" ] || fail "a file that is not a pool .deb was deleted"
  [ "$(find "$(r2 "$STABLE")" -path '*/by-hash/*' -type f | wc -l | tr -d ' ')" = $((hashes + 4)) ] ||
    fail "by-hash files were deleted"
  python3 -I -c "$INDEX_PY" "$(r2 "")" "$ROOT/release/linux/$V3.packages" 0.0.3 || fail "the index is not the record's"
  live_ok
}

# --withdraw drops a version from the index, then deletes its .debs; a re-run only prunes; never the last version.
case_apt_withdraw() {
  reset_case
  attach 0 "$V1"
  release "$V2"
  attach 0 "$V2"
  apt_publish 0 --withdraw "$V2"
  [ "$(versions amd64)" = "0.0.1 " ] || fail "the live amd64 index lists $(versions amd64)"
  [ "$(versions arm64)" = "0.0.1 " ] || fail "the live arm64 index lists $(versions arm64)"
  [ "$(puts | tail -n 1)" = "$STABLE/InRelease" ] || fail "InRelease was not uploaded last: $(puts)"
  ! grep -q '\.deb$' <<<"$(puts)" || fail "a .deb was uploaded: $(puts)"
  [ ! -e "$(r2 "$POOL/echodiar_0.0.2_amd64.deb")" ] && [ -e "$(r2 "$POOL/echodiar_0.0.1_amd64.deb")" ] ||
    fail "the pool has $(ls "$(r2 "$POOL")")"
  live_ok
  cp "$(ssd "$V2")/echodiar_0.0.2_arm64.deb" "$(r2 "$POOL")/" # a prune that did not finish
  apt_publish 0 --withdraw "$V2"
  has "does not list 0.0.2: pruning only"
  [ -z "$(puts)" ] || fail "something was uploaded: $(puts)"
  [ ! -e "$(r2 "$POOL/echodiar_0.0.2_arm64.deb")" ] || fail "the withdrawn .deb is still in the pool"
  apt_publish 1 --withdraw "$V1"
  has "would leave no version"
  [ -z "$(puts)" ] || fail "something was uploaded: $(puts)"
}

# The bucket would hold more than 1 GB: nothing is uploaded.
case_apt_storage_cap() {
  reset_case
  echo "other-app/big.bin 999999000" >"$STUB_STATE/ghosts"
  apt_publish 1 "$V1" "$(ssd "$V1")"
  has "above the cap of 1000 MB"
  [ -z "$(puts)" ] || fail "something was uploaded: $(puts)"
  rm "$STUB_STATE/ghosts"
  apt_publish 0 "$V1" "$(ssd "$V1")/" # a folder with a trailing slash (tab completion)
  live_ok
}

# The keyring and sources file of the 3-command install must be HEAD's, or --check-live (and so attach) refuses.
case_apt_install_files() {
  local key="echodiar/echodiar-archive-keyring.pgp" sources="echodiar/echodiar.sources"
  reset_case
  printf 'Types: deb\n' >"$ROOT/linux/packaging/deb/echodiar.sources"
  git -C "$ROOT" add -A
  git -C "$ROOT" commit -qm "feat: apt source"
  git -C "$ROOT" push -q origin main
  apt_publish 0 "$V1" "$(ssd "$V1")"
  apt_publish 1 --check-live
  has "https://apt.coprimal.dev/$key is missing (HTTP 404)"
  install_files
  apt_publish 0 --check-live
  has "live OK"
  echo changed >>"$(r2 "$key")"
  apt_publish 1 --check-live
  has "https://apt.coprimal.dev/$key is not linux/packaging/deb/echodiar-archive-keyring.pgp of HEAD"
  attach 1 "$V1"
  [ "$(assets "$V1")" = 0 ] || fail "something was uploaded"
  install_files
  rm "$(r2 "$sources")"
  apt_publish 1 --check-live
  has "https://apt.coprimal.dev/$sources is missing (HTTP 404)"
  install_files
  attach 0 "$V1"
  feed_is "$V1"
}

# --- Run ---------------------------------------------------------------------------------------------------------
passed=0
failed=0
for c in case_attach case_differing_asset case_newer_feed case_pulled case_superseded case_pulled_first case_sign_fails \
    case_digest_changed case_push_fails case_unpushed_feed_checked case_no_record case_swapped_file \
    case_record_of_other_commit case_swapped_before_copy case_swapped_on_upload case_no_room \
    case_bad_upload_same_feed case_bad_upload_newer_feed case_check case_untracked_file case_apt_publish \
    case_apt_fails case_apt_differs case_apt_bad_live case_apt_sources_no_repo case_apt_keep_two case_apt_withdraw \
    case_apt_storage_cap case_apt_install_files; do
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
