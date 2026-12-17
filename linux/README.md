# EchoDiar for Linux

The Linux port of EchoDiar: an Uno Platform head (Skia desktop, X11 host, `net10.0-desktop`) that compiles the Windows app's WinUI sources, for x64 and arm64. It reads and writes the same library layout and JSON as the macOS and Windows apps. It ships as an AppImage and a .deb per architecture, in the same vX.Y.Z release as the other two apps. The Windows port is described in [windows/README.md](../windows/README.md), the macOS app in [CONTRIBUTING.md](../CONTRIBUTING.md).

## Supported systems

- GUI-tested on Ubuntu 26.04 LTS with GNOME, on arm64 only.
- amd64 is covered only by an automated smoke run (`buildvm.sh amd64 smoke <AppImage>`): the app starts under xvfb and its main window loads. There is no GUI test on amd64.
- Builds link against glibc 2.35 (the Ubuntu 22.04 build VMs), and the .deb asks for `libc6 (>= 2.35)`. That is a floor, not a promise that every distro works:
  - arm64 local language models (llama.cpp) need glibc 2.38.
  - Ubuntu 22.04's GStreamer lacks `videoconvertscale`, which screen capture and the camera use.
  - Other distros, desktops and GNOME versions are untested.

## Install

Arch names: `x86_64` / `aarch64` for the AppImage, `amd64` / `arm64` for the .deb.

**.deb:**

```sh
sudo apt install ./echodiar_<version>_<arch>.deb
```

It uses the distro's ffmpeg and libVLC (as dependencies) and installs `/usr/bin/echodiar`, `/usr/bin/echodiar-mcp` and the GNOME extension in `/usr/share/gnome-shell/extensions/echodiar-helper@coprimal.dev`.

Install the .deb once. From EchoDiar 1.11.0 it also adds the signed apt repository `https://apt.coprimal.dev/echodiar` (`/etc/apt/sources.list.d/echodiar.sources` and its key `/etc/apt/keyrings/echodiar-archive-keyring.pgp`), so later versions come through Software Updater or `sudo apt update && sudo apt upgrade`. With 1.10.0, install the next .deb once by hand. To opt out, delete the sources file or add `Enabled: no` to it: upgrades keep that. The .deb and its apt source are for Ubuntu LTS (22.04, 24.04, 26.04); Debian is not supported.

To remove it, its apt source and key, and the ffmpeg and libVLC packages it pulled in (`apt remove` keeps the source and key):

```sh
sudo apt purge echodiar
sudo apt autoremove --purge
```

**AppImage:**

```sh
chmod +x EchoDiar-<version>-<arch>.AppImage
./EchoDiar-<version>-<arch>.AppImage
```

It bundles a static FFmpeg (BtbN's GPL build) and Ubuntu 22.04's libVLC. On its first run it writes a user desktop entry and icon (`~/.local/share/applications/dinh.thi.EchoDiar.desktop`, `~/.local/share/icons/hicolor/256x256/apps/dinh.thi.EchoDiar.png`), so EchoDiar shows up in the launcher.

## Updates

- **AppImage:** it reads the signed feed `https://echodiar.coprimal.dev/linux/update-feed.json` (with its Ed25519 signature in `update-feed.json.sig`), downloads a newer AppImage in the background, checks its size and sha256 against the feed, and replaces its own file. The Update button then relaunches into the new version. The AppImage's folder must be writable.
- **.deb:** from 1.11.0, apt updates it from `https://apt.coprimal.dev/echodiar` (Software Updater, or `sudo apt update && sudo apt upgrade`). While that source is present and enabled, its update dialog says so; otherwise it says to download the new .deb. Its Download button opens the GitHub releases page. 1.10.0 has no apt source: install the next .deb once by hand.

The feed and its key are described in [Update feed and key](#update-feed-and-key); the apt repository and its key in docs/RELEASING.md §4.

## GNOME helper

A GNOME Shell extension (`gnome-extension/echodiar-helper@coprimal.dev`) gives the app what a Wayland client can't read itself: the titles and geometry of other windows, the window under the pointer, and clicks anywhere on the desktop. EchoDiar uses it to read browser meeting titles, attach the indicator to the meeting window, highlight the window you pick to record, and show clicks in screen recordings.

- It talks to the app over a private socket (`$XDG_RUNTIME_DIR/echodiar/shell-helper.sock`, folder 0700) that only the running EchoDiar app can use. The protocol is in the header of its `extension.js`.
- Its `metadata.json` lists GNOME Shell 50 only. On another version, or another desktop, the row says it is not supported.
- **Settings › General › GNOME helper** shows its state and an Install or Enable button. The AppImage copies its bundled extension to `~/.local/share/gnome-shell/extensions/echodiar-helper@coprimal.dev`; the .deb's system copy is used as it is. The button then adds it to `org.gnome.shell enabled-extensions`. When GNOME's user extensions are off, the row says so and the button turns them on (with any other extensions you installed).
- GNOME Shell on Wayland loads a new extension only at log in: the row says "Log out and back in to finish." It also shows that while the screen is locked (the shell turns extensions off there).

## External access (MCP)

**Settings › External access** shows the MCP command to give an MCP client:

- .deb: `/usr/bin/echodiar-mcp`.
- AppImage: `"$APPIMAGE" --mcp`, that is the AppImage file with `--mcp` as its own argument (`"args": ["--mcp"]` in the JSON). `AppRun` starts the bundled `echodiar-mcp` for it.

## Layout

```
linux/
  global.json                   .NET SDK 10.0.402, rollForward latestFeature; Uno.Sdk 7.0.22 in msbuild-sdks
  Directory.Build.props         imports ../windows/Directory.Build.props; Uno0001 stays a warning
  Directory.Packages.props      imports ../windows/Directory.Packages.props, plus Linux-only versions
  EchoDiar.Linux.slnx           windows/src Core, AI, Transcribe, LocalLLM + the Linux projects
  src/EchoDiar.Linux.App/       Uno head (app id dinh.thi.EchoDiar, assembly EchoDiar): links the
                                sources of windows/src/EchoDiar.App; Shims/ (shims and the Linux parts
                                of shared partial classes) and Debug/ are Linux-only, differences
                                inside a shared file are under #if HAS_UNO; Program.cs handles
                                --smoke and the bundled libVLC; Strings/ (Linux catalog, below)
  src/EchoDiar.Platform.Linux/  same-name twins of the Windows EchoDiar.Platform types (assembly
                                EchoDiar.Platform): AI/ Audio/ Calendar/ Interop/ Screen/ System/
                                Windowing/, with PipeWire/Pulse, portals, D-Bus, X11, libVLC, ffmpeg, EDS
  src/EchoDiar.Linux.Core/      net10.0, no Uno: pure logic (update feed, shell-helper contract, iCal
                                mapping, audio, hotkeys, media)
  src/EchoDiar.Linux.Mcp/       the MCP helper echodiar-mcp (links the Windows MCP server's Program.cs)
  tests/EchoDiar.Linux.Tests/   xunit tests of EchoDiar.Linux.Core (plus the linked AppImageUpdater.cs)
  tools/FeedSigner/             signs the update feed (keygen | sign; the key from the environment only)
  gnome-extension/echodiar-helper@coprimal.dev/
                                the GNOME helper extension (shipped next to the app)
  packaging/                    AppRun, the .desktop file, the AppStream metainfo, deb/ (control.in,
                                the /usr/bin/echodiar wrapper, the apt source echodiar.sources and
                                its keyring echodiar-archive-keyring.pgp)
  ThirdParty/CommunityToolkit.SettingsControls/
                                vendored MIT source of the SettingsControls package (its NuGet builds
                                fail on Uno 7), same assembly name
  scripts/vmlock.sh             the Linux VM lock (one Linux VM at a time)
  scripts/buildvm.sh            from the Mac: builds, tests, publishes and packages in the Linux build VMs
  scripts/bundle-vlc.py         in a build VM: the libVLC bundle next to the published app
  scripts/vm-deploy.sh          from the Mac: copies a build into the Linux test VM, optionally launches it
  scripts/sign-feed.sh          on the release Mac: signs the update feed with the Keychain key
  scripts/apt-publish.sh        on the release Mac: publishes the .debs to the apt repository
  scripts/apt_index.py          its index (Packages, Release)
  scripts/sign-apt.sh           on the release Mac: signs the apt index with the Keychain key
  scripts/release.sh            on the release Mac: checks the packages, attaches them, publishes the
                                .debs to apt, commits the feed
                                (release.test.sh tests it with stubs)
                                (the repo's scripts/linux-leg.sh runs a release's build and this)
```

## Prerequisites

- The SSD `/Volumes/Thi2TB`, mounted. The build VMs' disks, their outputs and the VM registry live there.
- Two shared Linux build VMs (VMPal Agent OS, headless, used by several projects): the **Linux build VM (arm64)**, native, and the **Linux build VM (amd64)**, through Rosetta and about 4x slower (only at gate points and releases). Both run Ubuntu 22.04, so the builds link against glibc 2.35 (see [Supported systems](#supported-systems) for what that does and doesn't cover). Each has the non-root build account `builder`.
- The **Linux test VM** for GUI tests (see [Linux test VM](#linux-test-vm)).
- The VM registry `/Volumes/Thi2TB/vmpal-build/linux-vms.conf` (outside git), with the lines `build-arm64=<id>`, `build-amd64=<id>` and `test=<id>`. The scripts read the VM ids only from there (`ECHODIAR_LINUX_VMS_CONF` overrides the path for `buildvm.sh` and `vm-deploy.sh`). The repo and these docs name the VMs by role only.
- `vmpal`, the VMPal CLI. When it is not on the PATH, the scripts call `'/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine' --cli`.
- `jq` on the Mac (the scripts read `vmpal ... --json` with it).
- .NET SDK 10.0.402 on the Mac (`~/.dotnet/dotnet`) for Mac-side builds of the shared libraries, e.g. `cd linux && ~/.dotnet/dotnet build EchoDiar.Linux.slnx`, and for `sign-feed.sh`. Their `bin/` and `obj/` are gitignored and never synced into a VM.

No OrbStack: Linux builds run only in the Linux build VMs.

## One Linux VM at a time: the lock

At most one Linux VM runs at a time, across all projects. [scripts/vmlock.sh](scripts/vmlock.sh) owns the shared lock `~/.vmpal-locks/linux.lock`. `ECHODIAR_SESSION` names the session and is required by every command (empty: exit 2).

```sh
ECHODIAR_SESSION=<session> linux/scripts/vmlock.sh acquire <purpose>   # take the lock, or reuse it
ECHODIAR_SESSION=<session> linux/scripts/vmlock.sh switch <vm>         # <vm> is an id from the registry
ECHODIAR_SESSION=<session> linux/scripts/vmlock.sh release
ECHODIAR_SESSION=<session> linux/scripts/vmlock.sh status
```

- `acquire` creates the lock only when it is absent (`set -o noclobber`), with key=value lines `project=EchoDiar`, `session=`, `started=` (UTC ISO 8601), `purpose=`, `vm=`, plus one `started_vm=<id>` line per VM this session started. A lock with `project=EchoDiar` and the same session is reused; any other lock is held.
- `switch <vm>` stops (never force) the other Linux VMs this session started, then starts `<vm>` when it is stopped or suspended (recorded as `started_vm=`) and sets `vm=`. A VM that was already running is never recorded and never stopped.
- `release` stops every `started_vm=` VM and deletes the lock, also when a stop fails.
- `status` prints the lock (or `linux lock free`) and the Linux VMs' states.

Exit codes:

- `75`: the lock is held by another project or session (`linux lock held: <project> <session> <started>`). Wait and retry later; never take it over.
- `76`: `switch` found a running Linux VM that this session did not start (`linux VM running without a lock: <id>`). It runs outside any lock: ask the user, don't retry.
- `1`: not ready (`switch` without a lock, or `<vm>` is not a Linux VM known to VMPal), or `release` could not stop a VM (the lock is still deleted).
- `2`: usage, or no `ECHODIAR_SESSION`.

`buildvm.sh` and `vm-deploy.sh` run `acquire` + `switch` themselves (so a build stops the test VM this session started, and a deploy stops the build VM), and never release. Run `vmlock.sh release` when the work is done, also after a failure.

## Building in the Linux build VMs

[scripts/buildvm.sh](scripts/buildvm.sh) runs from the Mac. Every mode checks its arguments, the SSD and the registry, takes the lock, switches to that build VM, checks it is not busy (controller free, no mask, command execution available), and syncs the sources first, except `setup` and `<arm64|amd64> clean`, which empties the VM's `/build/EchoDiar/artifacts` and `publish` (the caches and the SDK stay) and prints the size before and after.

```sh
ECHODIAR_SESSION=<session> linux/scripts/buildvm.sh <arm64|amd64> setup
ECHODIAR_SESSION=<session> linux/scripts/buildvm.sh <arm64|amd64> sync
ECHODIAR_SESSION=<session> linux/scripts/buildvm.sh <arm64|amd64> gate
ECHODIAR_SESSION=<session> linux/scripts/buildvm.sh <arm64|amd64> publish [--debug]
ECHODIAR_SESSION=<session> linux/scripts/buildvm.sh <arm64|amd64|all> package [--debug] [--version <x.y.z>] [--ref <sha|tag>]
ECHODIAR_SESSION=<session> linux/scripts/buildvm.sh amd64 smoke [<dir|.AppImage>]
ECHODIAR_SESSION=<session> linux/scripts/buildvm.sh <arm64|amd64> clean
```

- `setup`: installs the missing apt packages (machine-wide, as root) and the .NET SDK 10.0.402 into `/build/EchoDiar/dotnet` (as the build account). Idempotent: a second run reports both as already installed. It does not create the build account; without it, it stops with `not ready`.
- `sync`: copies this checkout into `/build/EchoDiar/src` (below).
- `gate`: `dotnet build EchoDiar.Linux.slnx -warnaserror`, then `dotnet test` of each project under `linux/tests` and of `windows/tests/EchoDiar.Tests` with `Category!=Native&Category!=NativeLLM` (minus `KNOWN_LINUX_FAILURES`, empty today). Prints `UNO0001 <n>` as a trend number and ends with `LINUX GATE OK <arch>`. amd64 runs the tests with `-- xUnit.MaxParallelThreads=1`. Log: `$OUT/logs/gate-<arch>.log`.
- `publish [--debug]`: a self-contained `dotnet publish` of the app (Release, or Debug with `--debug`) for `linux-arm64` or `linux-x64`, each in its own VM, copied back to `$OUT/publish/<rid>`. Next to the `EchoDiar` binary it puts the codecs, so the folder needs no ffmpeg or libVLC from the system:
  - `ffmpeg`: BtbN's static 9.1 GPL build, pinned in `buildvm.sh` (URL of a month-end autobuild, which BtbN keeps two years, and the sha256 per arch), downloaded once into `/build/EchoDiar/cache` and checked on every publish.
  - `vlc/`: libVLC 3.0.16 from the VM's Ubuntu 22.04 packages, made by `scripts/bundle-vlc.py`: `vlc/lib` holds only `libvlc*` and the `libvlc.so` symlink Uno probes, `vlc/lib/vlc/plugins` the plugins EchoDiar plays with, `vlc/deps` their library closure, found through `$ORIGIN` RUNPATHs only. At start the app restarts itself once with `vlc/lib` first on `LD_LIBRARY_PATH` (Program.cs). Uno's Windows libVLC (`libvlc/`) is never in the folder.

  Prints the folder's path.
- `package [--debug] [--version <x.y.z>] [--ref <sha|tag>]`: publishes with the version of `project.yml`, then makes and checks the AppImage and the .deb in `$OUT/release/v<x.y.z>/` (`all`: arm64, then amd64). `all` deletes both arches' old files first and writes `SHA256SUMS-linux.txt` over the four files once both succeed; a single arch keeps the other arch's files and deletes the checksums. With `--debug` or `--version` it is a test build, in `$OUT/release/test-<x.y.z>/`. `--ref` (only for `ship-*` sessions) takes the version and the sources from that commit instead of `HEAD`. In a `ship-*` session it first empties the VM's build output (as `clean`), so a release is a full build of the commit: MSBuild compares file times, and a commit's files can be older than the output of a later development build.
- `smoke [<dir|.AppImage>]` (amd64 only): runs the app with `--smoke` under `dbus-run-session -- xvfb-run` (the Agent OS image has no systemd or session bus) and expects `smoke: main window shown`, then ends with `LINUX SMOKE OK amd64`. Without an argument it runs the VM's `/build/EchoDiar/publish/linux-x64` (publish amd64 first); a Mac folder or AppImage is copied in first (an AppImage runs with `APPIMAGE_EXTRACT_AND_RUN=1`, as there is no FUSE). Log: `$OUT/logs/smoke-amd64.log`.

`OUT` is `/Volumes/Thi2TB/vmpal-build/EchoDiar` on the Mac (`incoming/`, `logs/`, `publish/`, `release/`). Exit codes: `2` usage, `1` not ready, `75` lock held, `76` a Linux VM runs without a lock, `124` a VM command timed out. `ECHODIAR_GATE_TIMEOUT` sets the timeout of every VM command in seconds (default 1800).

**Copy-in, never a clone.** `sync` tars the script's own checkout on the Mac: the tracked and untracked-unignored files that exist, without `bin/`, `obj/`, `node_modules/` or dotenv files (`COPYFILE_DISABLE=1`, no xattrs). A `ship-*` session tars one commit only (`git archive`): `HEAD`, or `package --ref`. The tar goes in with `vmpal cp` to `/build/EchoDiar/incoming/` and is mirrored into `/build/EchoDiar/src` (`rsync -a --delete`). The build VMs have no shared folders.

**Non-root builds.** `vmpal exec` runs as root in the build VMs. Root does only apt and directory setup: the apt install, `mkdir`, unpacking the copy-in, and `chown -R` of `/build/EchoDiar` (after every copy-in). Every `dotnet build`, `test` and `publish` and every smoke run is run by the build account (`builder`, override with `BUILD_USER`) through `setpriv --reuid --regid --init-groups`, and refuses to run as root: root would change permission-dependent tests.

## Build cache (.NET and NuGet in the build VMs, on the SSD)

Everything of this project inside each build VM lives in `/build/EchoDiar/`, owned by the build account:

```
/build/EchoDiar/
  dotnet/      .NET SDK 10.0.402 (DOTNET_ROOT)
  nuget/       NuGet package cache (NUGET_PACKAGES)
  artifacts/   build output of every dotnet call (--artifacts-path)
  home/        HOME and DOTNET_CLI_HOME of the build commands
  cache/       XDG_CACHE_HOME (and dotnet-install.sh, the pinned ffmpeg tarball and AppImage tools)
  publish/     publish output per RID, before the copy back to $OUT/publish/
  src/         the synced sources
  spikes/      spike code copied in from $OUT/spikes (never committed)
  incoming/    copy-in tars
```

- Every `dotnet build`, `test` and `publish` passes `--artifacts-path /build/EchoDiar/artifacts`, so `src/` never gets `bin/` or `obj/` and a sync never deletes build output.
- The build VMs' disks are in VMPal's location on the SSD, so none of this is on the Mac's internal disk. Outputs copied back (`$OUT`) are on the SSD too.
- After a milestone or a release, delete `/build/EchoDiar/artifacts` and `publish` in both build VMs (keep `dotnet/` and `nuget/`) and note the disk use before and after.

## Linux test VM

The **Linux test VM** (Ubuntu 26.04, GNOME) is for GUI tests of builds made in the build VMs, and only that:

- Never build in it: no SDK, no sources, no clone.
- Keep it stock: no apt installs, except the .deb under test. `vm-deploy.sh` only copies a .deb, so install it by hand in the VM (`sudo apt install ./echodiar_<version>_<arch>.deb`) and remove it after the test (`sudo apt purge echodiar`, then `sudo apt autoremove --purge`). Behaviour evidence and the .deb's dependency names come from it, never from a build VM.
- Delete what a test left behind (big files, models, caches) and check `du -sh` before and after.

### Linux GUI test flow

[scripts/vm-deploy.sh](scripts/vm-deploy.sh) runs from the Mac. It reads the `test=` line of the registry, takes the lock and switches to the test VM (which stops a build VM this session started).

```sh
ECHODIAR_SESSION=<session> linux/scripts/vm-deploy.sh <dir|.AppImage|.deb> [--launch]
```

- `<dir>` is a publish folder holding the `EchoDiar` executable, e.g. `$OUT/publish/linux-arm64`.
- It first stops a running `echodiar-test` unit and deletes older `echodiar-*` zips and folders in the VM's `~/Downloads` (printing its size before and after). Then it zips the build on the Mac (`ditto -c -k --norsrc`), copies the zip in with `vmpal cp` and unzips it:
  - a folder lands at `~/Downloads/echodiar-<name>/<folder>/EchoDiar` (`<name>` is the folder or file name with unsafe characters replaced by `_`);
  - an AppImage at `~/Downloads/echodiar-<name>/<file>.AppImage`;
  - a `.deb` is only copied (installing it needs root), and `--launch` is skipped.
  - Without `unzip` in the VM it falls back to `python3 -m zipfile`, which restores only the app's own exec bit (other bundled executables stay non-executable).
- `--launch` runs the app in the user session as the transient unit `echodiar-test` (`systemd-run --user --collect --unit echodiar-test`, with `DISPLAY=:0` when the session has not exported a display yet), then prints its state and journal. Read more of the log later in the VM with `journalctl --user -u echodiar-test`.
- Exit codes: `2` usage, `1` not ready, `75` lock held, `76` a Linux VM runs without a lock.

Portal tests (GlobalShortcuts, ScreenCast) launch the app from the GNOME launcher instead: the portals identify the app by its registered `.desktop` app id (`dinh.thi.EchoDiar`), which a `systemd-run` unit doesn't have.

## Packages

`ECHODIAR_SESSION=<session> linux/scripts/buildvm.sh <arm64|amd64> package` publishes the app with the version of `project.yml` (the version macOS, Windows and Linux share), then makes both packages in the build VM and copies them to `$OUT/release/v<x.y.z>/`. `buildvm.sh all package` does arm64, then amd64, and writes `SHA256SUMS-linux.txt` over the four files. The package step stops when `EchoDiar.dll` or `echodiar-mcp.dll` does not carry `<x.y.z>.0`.

- `EchoDiar-<version>-<x86_64|aarch64>.AppImage`: the app in `usr/lib/echodiar/` with the pinned static ffmpeg, the libVLC bundle and the GNOME extension next to it, and their licences and source pointers in `usr/share/doc/echodiar/` (`ffmpeg/`, `vlc/`). [packaging/AppRun](packaging/AppRun) starts the app, or with `--mcp` first the MCP helper. Made with pinned appimagetool and type2-runtime releases (sha256 per arch in `buildvm.sh`).
- `echodiar_<version>_<amd64|arm64>.deb`: the app in `/usr/lib/echodiar/`, without ffmpeg or the libVLC bundle (they come from `Depends` in [packaging/deb/control.in](packaging/deb/control.in)); the wrapper [packaging/deb/echodiar](packaging/deb/echodiar) as `/usr/bin/echodiar`, the link `/usr/bin/echodiar-mcp`, the extension in `/usr/share/gnome-shell/extensions/`, and as conffiles (listed in `DEBIAN/conffiles`) the apt source [packaging/deb/echodiar.sources](packaging/deb/echodiar.sources) as `/etc/apt/sources.list.d/echodiar.sources` and the repository's public key [packaging/deb/echodiar-archive-keyring.pgp](packaging/deb/echodiar-archive-keyring.pgp) as `/etc/apt/keyrings/echodiar-archive-keyring.pgp`. dpkg keeps a user's edit or deletion of a conffile across upgrades; `apt purge` removes them. Every file is owned by root.
- Both carry the .desktop file and the AppStream metainfo of [packaging/](packaging) (checked with `desktop-file-validate` and `appstreamcli validate`) and the 256 and 512 px icons.

## Releasing

[scripts/linux-leg.sh](../scripts/linux-leg.sh) is the Linux part of a release (`scripts/ship.sh`). Its header lists every option and exit code; `scripts/linux-leg.test.sh` tests it with stubs.

```sh
scripts/linux-leg.sh preflight [<tag>]                  # read-only: SSD, VMs, lock, Keychain item, FeedSigner builds, apt key and repo
scripts/linux-leg.sh start <tag> <sha>                  # take the lock, build the packages of <sha> in the background
scripts/linux-leg.sh finish <tag> <sha> [--no-attach]   # wait for them, attach them, release the lock
scripts/linux-leg.sh abort <tag>                        # end the build, release the lock
```

The build log is `$OUT/logs/<tag>.build.log`, the state `release/linux/<tag>.leg` (gitignored). Right after the build, the leg records the commit and the SHA-256 and size of the five files in `release/linux/<tag>.packages` (gitignored, owner-only): the packages themselves are on the SSD, which is mounted without ownership. `finish` attaches only the recorded files, built from the tag's commit.

[scripts/release.sh](scripts/release.sh) does the attaching, and can be re-run on its own:

```sh
linux/scripts/release.sh --check vX.Y.Z [--dir <dir>]   # read-only check of the five files (against the record, if any)
linux/scripts/release.sh --attach vX.Y.Z --yes          # upload what the release lacks, publish to apt, sign and push the feed
```

`--attach` needs `main`, equal to `origin/main`, without uncommitted or untracked files. It never replaces an asset. It needs the record of `linux-leg.sh` (so packages built with `buildvm.sh` alone can't be attached): the files must be the recorded ones, the commit the tag's, and the feed gets its hashes and sizes from the record. What the release lacks is copied to a private folder on the internal disk first, checked against the record there, and uploaded from there (it needs the room of those files, and the copy is deleted at the end). It refuses a version whose feed was on `main` and is not any more (a pulled update, or one a newer release replaced); `--republish` overrides that. After an upload, and right before signing, it checks that the feed's hashes and sizes and all five recorded hashes are those of the assets on the release. `linux/scripts/release.test.sh` tests it with stubs.

After the GitHub upload and before the feed, `--attach` publishes both .debs to the apt repository `https://apt.coprimal.dev/echodiar` with [scripts/apt-publish.sh](scripts/apt-publish.sh): it builds the index with `apt_index.py` (the newest 2 versions per arch), signs it with [scripts/sign-apt.sh](scripts/sign-apt.sh) (the key is in the release Mac's login Keychain, item `coprimal-apt-signing-key`) and uploads it with the `cloudflare` CLI, InRelease last. When HEAD ships `linux/packaging/deb/echodiar.sources`, `--attach` refuses before any upload unless the live repo verifies (`apt-publish.sh --check-live`). After a failed apt step, run `--attach` again. The repository, its key, the seed and the rollback are in docs/RELEASING.md §4.

## Update feed and key

- The feed is `https://echodiar.coprimal.dev/linux/update-feed.json`, with `update-feed.json.sig` beside it: the base64 Ed25519 signature of the feed's exact bytes. A release writes and signs it (see docs/RELEASING.md).
- The app reads both as untrusted input: it refuses a feed whose signature does not verify with `UpdateFeed.ProductionPublicKey`, and downloads only from `https://github.com/Coprimal/EchoDiar/releases/download/`.
- The private key is in the release Mac's login Keychain, item `echodiar-linux-update-key` (account `echodiar`). It is a separate key from Sparkle's. Never print it, write it to a file or pass it in argv.
- [scripts/sign-feed.sh](scripts/sign-feed.sh) signs a feed:

  ```sh
  linux/scripts/sign-feed.sh <feed.json>   # writes <feed.json>.sig
  linux/scripts/sign-feed.sh --preflight   # the same checks and build, without the key
  ```

  It refuses a checkout with uncommitted or untracked files (the feed and its `.sig` aside), and builds `tools/FeedSigner` from an export of `HEAD`'s committed files, so an ignored file never takes part. The export and the build go into a temporary owner-only folder on the internal disk, with a home, a NuGet cache and a NuGet config (`tools/FeedSigner/nuget.config`, nuget.org only) of their own: your NuGet and MSBuild settings and your package cache are not used, only the SDK in `~/.dotnet`. So every run downloads FeedSigner's one package, BouncyCastle.Cryptography, from nuget.org (it needs the network), and the build fails when its content hash is not the one in `tools/FeedSigner/packages.lock.json`. The key reaches FeedSigner through its environment only, and the `.sig` is kept only when it verifies with `ProductionPublicKey`. macOS may ask to allow the Keychain access. Exit codes: `1` not signed (the reason is on stderr; no `.sig` is left), `2` usage.
- After a version change of BouncyCastle.Cryptography in `Directory.Packages.props`, FeedSigner's restore fails (`NU1004`), also in the solution build. Write its lock file again and review it:

  ```sh
  cd linux && ~/.dotnet/dotnet restore tools/FeedSigner -p:RestoreLockedMode=false -p:RestoreForceEvaluate=true
  ```

## Localization

The app's texts are the Windows app's, with a Linux catalog laid over them: `EchoDiar/Localizable.xcstrings` (macOS) + `windows/src/EchoDiar.App/Strings/Windows.xcstrings` + `src/EchoDiar.Linux.App/Strings/Linux.xcstrings`. A key of `Linux.xcstrings` replaces the whole entry of the same key in the other two ("Recycle Bin" becomes "Trash"), or adds a Linux-only text. Translate each of its keys in all 5 languages: a missing language falls back to English, not to the Windows translation.

The head compiles and ships the generated `src/EchoDiar.Linux.App/Strings/<language>/Resources.resw` and `LocKeys.g.cs`, not the Windows ones. After a change in any of the three catalogs, regenerate them from the repo root (with `--check` at the end: exit 1 when they are out of date or a literal is in no catalog):

```sh
python3 -I windows/tools/xcstrings_to_resw.py --extra linux/src/EchoDiar.Linux.App/Strings/Linux.xcstrings --out linux/src/EchoDiar.Linux.App/Strings
python3 -I windows/tools/xcstrings_to_resw.py --extra linux/src/EchoDiar.Linux.App/Strings/Linux.xcstrings --out linux/src/EchoDiar.Linux.App/Strings --check
```

Always pass `--out` with `--extra`, or the Linux texts land in the Windows folder. A Linux-only text in a shared Windows App file (under `#if HAS_UNO`, or a `not_win:` element) goes into `Linux.xcstrings` only: the Windows check (`xcstrings_to_resw.py --check`, run by `windows.yml`) accepts its Linux-only keys (English equal to the key) too, but not its overrides. `scripts/buildvm.sh <arch> gate` runs the Linux `--check` on the Mac before it syncs, and fails when the files are stale.

## Calendar and notes editor

- **Calendar:** Evolution Data Server, the calendar store of GNOME, through libecal P/Invoke (`libecal-2.0`, `libedataserver-1.2`, `libical-glib`; no NuGet package). The library names differ per release (Ubuntu 26.04 `libecal-2.0.so.3`, 22.04 `.so.1`), so they are probed at runtime. Without them the calendar is unavailable, not an error. EchoDiar keeps its own local calendar beside the user's; changes made by other apps arrive through a live view on a GLib main-loop thread. The iCalendar text in and out is mapped by `src/EchoDiar.Linux.Core/Calendar/ICalMapping.cs` and treated as untrusted. GNOME Calendar is not on a default Ubuntu desktop, so the VM checks use an independent EDS client. Two EDS file-backend faults (3.44 and 3.56) are worked around in `AppointmentCalendarStore.cs`: a changed or removed occurrence stays stale in the backend's time-range index until the calendar is reloaded (each series is expanded again from its stored master), and a this-and-future removal sets UNTIL off by the series' UTC offset (the series is then cut on the day before, as on Windows).
- **Notes editor:** Uno's `RichEditBox` with the shared `Views/NotesMarkdownEditor.cs`. Uno 7.0.65's `RichEditBox` sets no `DefaultStyleKey`, so `Program.cs` gives the editor the `DefaultRichEditBoxStyle` at start (without it the notes pane is blank). The other Linux fixes (hover and click in a scrolled note, the level-1 bullet marker, one newline on Enter) are in the shared file under `#if HAS_UNO`.

## Known limits

- Share is not available on Linux (hidden): there is no system share sheet.
- PDF export is drawn by `src/EchoDiar.Platform.Linux/System/PdfDocumentWriter.cs` (SkiaSharp and HarfBuzzSharp, as there is no WebView2): the text of the HTML export in the system's sans-serif font, with fallback fonts. Right-to-left paragraphs stay left-aligned.
- There are no Linux screenshots. Don't relabel macOS or Windows ones as Linux.

## Troubleshooting

**Builds and VMs**

- Exit `75` from any script: another project or session holds the Linux lock. Wait and run it again; never take the lock over.
- Exit `76`: a Linux VM runs without a lock. Ask the user; don't retry.
- Exit `124`: a VM command timed out. Raise `ECHODIAR_GATE_TIMEOUT` (seconds, default 1800).
- `not ready: ... is busy`: another controller, a mask, or no command execution in that build VM. Wait.
- `gate: the Linux strings check failed`: regenerate the Linux strings ([Localization](#localization)).
- After any failure, run `vmlock.sh release`: only `linux-leg.sh` releases the lock itself.

**Install and run**

- **Switching from the AppImage to the .deb:** the first launcher start after installing the .deb can still run the AppImage, because its user desktop entry shadows the .deb's. That AppImage run then removes its own user entry and icon. GNOME may then show a blank dock icon and not find EchoDiar in the launcher until you log out and back in. When the AppImage file is already deleted, its user entry (same id) keeps hiding the .deb from the launcher, even after logging out and in: run `echodiar` once from a terminal (the .deb app removes the stale entry and icon), then log out and in.
- **Old GNOME helper after switching:** an AppImage's user copy of the extension (`~/.local/share/gnome-shell/extensions/echodiar-helper@coprimal.dev`) shadows the .deb's and is not refreshed.
- **`apt purge` leaves per-user files:** the autostart entry (`~/.config/autostart/dinh.thi.EchoDiar.desktop`, when Launch at login was on), the extension in `org.gnome.shell enabled-extensions`, and your library.
- **GNOME helper says "Log out and back in to finish.":** GNOME Shell loads a new extension only at log in. "not supported": the desktop is not GNOME Shell 50.
- **`APPIMAGE_EXTRACT_AND_RUN=1`:** the AppImage runtime then deletes its extracted folder when one process ends, so a restart or a second process can lose files. The amd64 smoke run sets it only because that build VM has no FUSE.
- **The AppImage does not update:** its folder must be writable, so the new file can replace it.
- **`apt update` error about the EchoDiar source** (from 1.11.0): check that `/etc/apt/sources.list.d/echodiar.sources` and `/etc/apt/keyrings/echodiar-archive-keyring.pgp` are both there and unedited (the source names the keyring in `Signed-By`). A missing or edited file stays so across upgrades: reinstalling the .deb does not restore it. To get both back, `sudo apt purge echodiar` (your library stays) and install the .deb again; or opt out (delete the sources file, or add `Enabled: no` to it).
