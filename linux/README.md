# EchoDiar for Linux

The Linux port of EchoDiar: an Uno Platform head (Skia desktop, X11 host, `net10.0-desktop`) that will compile the Windows app's WinUI sources, for x64 and arm64. It will read and write the same library layout and JSON as the macOS and Windows apps. The Windows port is described in [windows/README.md](../windows/README.md), the macOS app in [CONTRIBUTING.md](../CONTRIBUTING.md).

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
                                --smoke
  ThirdParty/CommunityToolkit.SettingsControls/
                                vendored MIT source of the SettingsControls package (its NuGet builds
                                fail on Uno 7), same assembly name
  scripts/vmlock.sh             the Linux VM lock (one Linux VM at a time)
  scripts/buildvm.sh            from the Mac: builds, tests and publishes in the Linux build VMs
  scripts/vm-deploy.sh          from the Mac: copies a build into the Linux test VM, optionally launches it
```

Later phases add the Linux platform layer (`src/EchoDiar.Platform.Linux`), pure logic (`src/EchoDiar.Linux.Core`) with its tests, the MCP server, the GNOME extension and the packaging (AppImage, .deb).

## Prerequisites

- The SSD `/Volumes/Thi2TB`, mounted. The build VMs' disks, their outputs and the VM registry live there.
- Two shared Linux build VMs (VMPal Agent OS, headless, used by several projects): the **Linux build VM (arm64)**, native, and the **Linux build VM (amd64)**, through Rosetta and much slower (only at gate points and releases). Both run Ubuntu 22.04 (glibc 2.35), so the binaries run on every supported distro. Each has the non-root build account `builder`.
- The **Linux test VM** for GUI tests (see [Linux test VM](#linux-test-vm)).
- The VM registry `/Volumes/Thi2TB/vmpal-build/linux-vms.conf` (outside git), with the lines `build-arm64=<id>`, `build-amd64=<id>` and `test=<id>`. The scripts read the VM ids only from there (`ECHODIAR_LINUX_VMS_CONF` overrides the path for `buildvm.sh` and `vm-deploy.sh`). The repo and these docs name the VMs by role only.
- `vmpal`, the VMPal CLI. When it is not on the PATH, the scripts call `'/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine' --cli`.
- `jq` on the Mac (the scripts read `vmpal ... --json` with it).
- .NET SDK 10.0.402 on the Mac (`~/.dotnet/dotnet`) for Mac-side builds of the shared libraries, e.g. `cd linux && ~/.dotnet/dotnet build EchoDiar.Linux.slnx`. Their `bin/` and `obj/` are gitignored and never synced into a VM.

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

[scripts/buildvm.sh](scripts/buildvm.sh) runs from the Mac. Every mode checks its arguments, the SSD and the registry, takes the lock, switches to that build VM, checks it is not busy (controller free, no mask, command execution available), and syncs the sources (`setup` after its installs, every other mode first).

```sh
ECHODIAR_SESSION=<session> linux/scripts/buildvm.sh <arm64|amd64> setup
ECHODIAR_SESSION=<session> linux/scripts/buildvm.sh <arm64|amd64> sync
ECHODIAR_SESSION=<session> linux/scripts/buildvm.sh <arm64|amd64> gate
ECHODIAR_SESSION=<session> linux/scripts/buildvm.sh <arm64|amd64> publish [--debug]
ECHODIAR_SESSION=<session> linux/scripts/buildvm.sh <arm64|amd64|all> package [--debug] [--version <x.y.z>]
ECHODIAR_SESSION=<session> linux/scripts/buildvm.sh amd64 smoke [<dir|.AppImage>]
```

- `setup`: installs the missing apt packages (machine-wide, as root) and the .NET SDK 10.0.402 into `/build/EchoDiar/dotnet` (as the build account), then syncs. Idempotent: a second run reports both as already installed. It does not create the build account; without it, it stops with `not ready`.
- `sync`: copies this checkout into `/build/EchoDiar/src` (below).
- `gate`: `dotnet build EchoDiar.Linux.slnx -warnaserror`, then `dotnet test` of each project under `linux/tests` (once it exists) and of `windows/tests/EchoDiar.Tests` with `Category!=Native&Category!=NativeLLM` (minus `KNOWN_LINUX_FAILURES`, empty today). Prints `UNO0001 <n>` as a trend number and ends with `LINUX GATE OK <arch>`. amd64 runs the tests with `-- xUnit.MaxParallelThreads=1`. Log: `$OUT/logs/gate-<arch>.log`.
- `publish [--debug]`: a self-contained `dotnet publish` of the app (Release, or Debug with `--debug`) for `linux-arm64` or `linux-x64`, each in its own VM, copied back to `$OUT/publish/<rid>`. Next to the `EchoDiar` binary it puts the codecs, so the folder runs on a stock desktop with nothing installed:
  - `ffmpeg`: BtbN's static 9.1 GPL build, pinned in `buildvm.sh` (URL of a month-end autobuild, which BtbN keeps two years, and the sha256 per arch), downloaded once into `/build/EchoDiar/cache` and checked on every publish.
  - `vlc/`: libVLC 3.0.16 from the VM's Ubuntu 22.04 packages, made by `scripts/bundle-vlc.py`: `vlc/lib` holds only `libvlc*` and the `libvlc.so` symlink Uno probes, `vlc/lib/vlc/plugins` the plugins EchoDiar plays with, `vlc/deps` their library closure, found through `$ORIGIN` RUNPATHs only. At start the app restarts itself once with `vlc/lib` first on `LD_LIBRARY_PATH` (Program.cs). Uno's Windows libVLC (`libvlc/`) is never in the folder.

  Prints the folder's path.
- `package [--debug] [--version <x.y.z>]`: publishes with the version of `project.yml`, then makes and checks the AppImage and the .deb in `$OUT/release/v<x.y.z>/` (`all`: arm64, then amd64). `all` deletes both arches' old files first and writes `SHA256SUMS-linux.txt` over the four files once both succeed; a single arch keeps the other arch's files and deletes the checksums. With either option it is a test build, in `$OUT/release/test-<x.y.z>/`.
- `smoke [<dir|.AppImage>]` (amd64 only): runs the app with `--smoke` under `dbus-run-session -- xvfb-run` (the Agent OS image has no systemd or session bus) and expects `smoke: main window shown`, then ends with `LINUX SMOKE OK amd64`. Without an argument it runs the VM's `/build/EchoDiar/publish/linux-x64` (publish amd64 first); a Mac folder or AppImage is copied in first (an AppImage runs with `APPIMAGE_EXTRACT_AND_RUN=1`, as there is no FUSE). Log: `$OUT/logs/smoke-amd64.log`.

`OUT` is `/Volumes/Thi2TB/vmpal-build/EchoDiar` on the Mac (`incoming/`, `logs/`, `publish/`, `release/`). Exit codes: `2` usage, `1` not ready, `75` lock held, `76` a Linux VM runs without a lock, `124` a VM command timed out. `ECHODIAR_GATE_TIMEOUT` sets the timeout of every VM command in seconds (default 1800).

**Copy-in, never a clone.** `sync` tars the script's own checkout on the Mac: the tracked and untracked-unignored files that exist, without `bin/`, `obj/`, `node_modules/` or dotenv files (`COPYFILE_DISABLE=1`, no xattrs). A `ship-*` session tars committed `HEAD` only (`git archive`). The tar goes in with `vmpal cp` to `/build/EchoDiar/incoming/` and is mirrored into `/build/EchoDiar/src` (`rsync -a --delete`). The build VMs have no shared folders.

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
- Keep it stock: no apt installs. Behaviour evidence and the .deb's dependency names come from it, never from a build VM.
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
- **Notes editor:** Uno's `RichEditBox` with the shared `Views/NotesMarkdownEditor.cs`. Uno 7.0.65's `RichEditBox` sets no `DefaultStyleKey`, so `Program.cs` gives the editor the `DefaultRichEditBoxStyle` at start (without it the notes pane is blank). The other Linux fixes (hover and click in a scrolled note, the level-1 bullet marker, one newline on Enter) are in the shared file under `#if HAS_UNO`. Typing latency is measured again on real hardware (Phase 18).
