# Contributing to EchoDiar

Thanks for helping. EchoDiar is in early development: please open an issue before larger changes.

## Prerequisites

- macOS 15+ on Apple Silicon or Intel to run the app.
- Xcode 27 to compile it (the app icon is an Icon Composer `.icon`).
- XcodeGen:

  ```sh
  brew install xcodegen
  ```

## Setup

Generate the Xcode project:

```sh
xcodegen generate
```

`project.yml` is the source of truth. `EchoDiar.xcodeproj` is generated from it and gitignored: change settings, targets and packages in `project.yml`, never in the `.xcodeproj`.

## Run

```sh
scripts/dev.sh           # xcodegen generate, Debug build, launch
scripts/dev.sh --clean   # clean build first
```

Debug is signed with the "Developer ID Application" identity, like Release, so the Microphone and System Audio Recording grants survive rebuilds. Without that certificate, override `CODE_SIGN_STYLE`, `CODE_SIGN_IDENTITY` and `DEVELOPMENT_TEAM` on the `xcodebuild` command line with your own identity.

### Testing permissions

macOS (TCC) gives the Microphone and System Audio Recording grants to the app that launched the process. Test permissions only with an app launched from Finder or with `open`, never from Xcode's Run or by running the binary from Terminal: those grants go to Xcode or Terminal, not to EchoDiar.

## VM testing

```sh
scripts/vm-test.sh                              # build, install and launch in the VMPal test VM
scripts/vm-test.sh --fixtures                   # also make the audio fixtures and copy them to ~/EchoDiarQA
scripts/vm-test.sh --reset-tcc                  # reset the Microphone and System Audio grants first
scripts/vm-test.sh --args "--force-fallbacks"   # pass arguments to the app
```

The script builds Debug on this Mac, zips the app with `ditto`, copies it into `~/EchoDiarQA` in the VM, unzips it there and launches it with `open`. Nothing is ever built inside the VM. It needs VMPal with agent control turned on for the test VM (the VM id is set at the top of the script).

## Windows build

The Windows app can't build on a Mac. Build it locally in the Windows VM (`windows/scripts/vm-build.sh`) or on the x64 build PC (`windows/scripts/pc-build.sh`), or let CI build it. See [Local Windows build](windows/README.md#local-windows-build) for details.

## Linux build

The Linux app is an Uno Platform head that compiles the Windows app's sources. `linux/scripts/buildvm.sh` builds, tests and packages it (AppImage and .deb) in the two shared Linux build VMs, never on the Mac or in the Linux test VM (arm64 native, amd64 through Rosetta and about 4x slower, used at gates and releases). GUI tests run in the Linux test VM (`linux/scripts/vm-deploy.sh`). Only one Linux VM runs at a time, under the lock `~/.vmpal-locks/linux.lock` (`linux/scripts/vmlock.sh`; exit 75 when it is held). See [linux/README.md](linux/README.md) for details.

## Three-OS parity

Every change that isn't OS-specific goes into the macOS, Windows and Linux apps. The three apps share one version and ship in one vX.Y.Z release.

## Tests

```sh
xcodebuild test -project EchoDiar.xcodeproj -scheme EchoDiar
swift test --package-path Packages/EchoKit
```

Tests use Swift Testing and live in `Packages/EchoKit/Tests/`. They cover the guarded behaviors only: settings store, crash recovery of an interrupted recording, and compression (the original is deleted only after a verified encode). Tests never touch the real Application Support folder.

### DEBUG harness

Debug builds accept these launch arguments:

- `--capture-probe <seconds> [bundleID|pid:N|global]`: records a probe session, writes `probe.json` next to `Conversations/` and the same JSON to stdout, then quits. It needs the TCC grants, so launch it with `open` (`APP` is `EchoDiar.app` in the `BUILT_PRODUCTS_DIR` that `xcodebuild -showBuildSettings` prints; read the stdout file, not the exit code):

  ```sh
  open -n -W --stdout /tmp/echodiar-probe.txt -a "$APP" --args --capture-probe 5 global
  ```

- `--force-fallbacks`: forces the pre-macOS 26 code paths (no Liquid Glass, process taps without bundle IDs), to check them on macOS 26+.

- `--measure <caf> --out <dir> [--engine <catalog id>] [--diarizer <catalog id>] [--language <code>] [--pace <x>] [--diarization on|off] [--incremental on|off] [--tag <git sha>]`: copies a 2-channel 16 kHz Int16 CAF into a temp session folder (`EchoDiar-measure-<uuid>`, never `Conversations/`), runs the post-Stop sequence on it (transcription of the CAF, then compression) with in-memory settings (the saved ones are neither read nor written), writes `result.json` (Stop to transcript, Stop to compressed, pipeline steps, max footprint and CPU per phase, post-conditions) and a copy of `transcript.json` to `--out`, then quits: exit 0 when every post-condition holds, else 1 with the error on stderr. Cloud engines are refused. Defaults: the catalog's default ASR, the first installed diarizer (pyannote), English, pace 1, `--diarization on` and `--incremental off` (never the saved settings). `--incremental on` transcribes while recording: the fixture goes in 100 ms blocks at `--pace` into the recording transcriber, whose result goes to the post-Stop sequence, and `result.json` gains its stats (load and finish seconds, chunks, gap seconds, max pending seconds). Launch crash recovery and the update check are skipped. Add `--background` so no main window opens. `scripts/measure-transcribe.sh` runs it (see below).

- `--measure-screen <static|slides|scroll|meeting|video> --target window|display|area:x,y,w,h --seconds <n> --out <dir> --stage <screen-stage.html> --clip <mp4> [--fps <n>] [--quality <q>] [--pause-at <s>] [--resume-at <s>] [--no-video] [--no-cursor] [--sync-marks] [--stage-only] [--mov] [--via-model] [--no-transcribe] [--resize-at <s>] [--screen-off-at <s>] [--screen-on-at <s>] [--screen-off-during-on]`: shows the stage page (`scripts/fixtures/screen-stage.html`) playing the scenario on the built-in display and records it with the real pipeline (the audio engine with the microphone muted, plus the screen recorder on the audio file's clock), then writes `result.json` (size, MB/min, frames, durations, ...) to `--out` and quits. `--target window` records a 1440x900 stage window by its window ID; `display` and `area` cover the whole built-in display with the stage first (an area is in points, top-left, inside that display). `--via-model` records through the app's own path instead (armed source, Record, Pause, Stop), and `--no-transcribe` makes that a "screen only" recording. With `--via-model`, `--screen-off-at` and `--screen-on-at` turn the screen off and on again (with the run's source) that many seconds after the video started, the turn-on after the turn-off and outside a pause. `--screen-off-during-on` (needs both, `--screen-on-at` at least 3 s before `--seconds`) turns the screen off again 20 ms into the turn-on: it must stay off with no notice and the recorder must write no real frame after that. Sub-commands, under the same argument:
  - `preflight --out <dir> --stage <page> --clip <mp4>`: checks that no other EchoDiar runs, the Screen Recording and system audio grants, the built-in 2x display, the stage files, a 2 s capture and a 3 s engine probe whose beep must reach the system channel; it deletes what it recorded.
  - `playback <conversation folder> --seconds <n> --out <dir>`: plays that folder's audio and video muted and reports the largest picture/sound drift and the final play head.
  - `export <conversation folder> --audio both|mic|system|none --out <dir> --file <mp4>`: writes the video with the chosen audio, as "Export video…" does.

  Every form takes `--out` (else exit 8, before any settings or library store is opened). The settings, the library and its index live in `--out`, never in the real Application Support folder; auto-transcribe, transcribe while recording, the end prompt, auto-delete and delete audio after transcription are off; nothing is compressed, transcribed, summarized or indexed, and `result.json` says `transcriberStarted: false`. Exit codes: 0 ok, 1 usage or pipeline error, 2 another EchoDiar runs, 3 no built-in 2x display (or the stage is not on it), 4 the stage does not cover the display, 5 a video run wrote no frame, 6 too few frames on moving content, 7 the clip does not play, 8 `--out` missing or unusable, 9 `--screen-off-during-on` failed; `preflight` uses 10 to 16, one per check. Add `--background` so no main window opens. `--any-display` accepts the main display at any scale, for runs inside a VM only, never on the host Mac. `scripts/measure-screen.sh` runs it (see below).

## Measuring transcription latency

`scripts/measure-transcribe.sh` measures Stop to transcript, Stop to compressed, footprint, CPU and word error rate with the `--measure` harness, on this Mac or in the VMPal test VM:

```sh
scripts/measure-transcribe.sh fixture --minutes 15                    # make the 15-minute fixture and its reference
scripts/measure-transcribe.sh host --label baseline --runs 2          # build Debug, run the harness twice on this Mac
scripts/measure-transcribe.sh vm --label baseline                     # build Debug here, run the harness in the VM
scripts/measure-transcribe.sh vm --label baseline --install-models    # also copy the models into the VM first
scripts/measure-transcribe.sh report <result dir>...                  # one Markdown table row per run, with WER
```

`fixture` speaks `scripts/fixtures/measure-meeting.txt` with `say` into `~/EchoDiarQA/measure/fixture-<N>m.caf` plus `reference-<N>m.json`. `host` and `vm` take `--minutes` (default 15) to pick the fixture, `--runs` (default 1) and, after `--`, extra harness arguments (`-- --engine <catalog id>`); each run lands in `~/EchoDiarQA/measure/results/<label>-host-<n>` or `<label>-vm-<n>` and both end with the `report` table. `--install-models` copies whisperkit-large-v3-turbo-626 and pyannote-community-1 from this Mac's models folder into the VM (skipped when the VM has them).

- Quit EchoDiar before `host`: the script refuses while it runs (in the VM too, for `vm`).
- Run host and VM one after the other, never at once: both share this Mac's CPU and memory.
- Nothing is built inside the VM: the script builds on this Mac and copies the zipped app and the fixture in, as `scripts/vm-test.sh` does.
- Before the first VM run, do a 1-minute warm-up (`fixture --minutes 1`, then `vm --label warmup --minutes 1 --install-models`): the first launch compiles the CoreML models, which would inflate the first real run.
- VM numbers are only good for before/after ratios: the VM has no Neural Engine, so its absolute times say nothing about a real Mac.
- CPU and footprint cover the EchoDiar process only: work done in other processes (such as CoreML's compiler) is not counted.
- Apple Speech live: `scripts/measure-transcribe.sh host --label apple-live -- --engine apple-speech --incremental on --diarization off` (the QA runs used no diarization). Its live text is display only, so `priorReturned` is `false`, the gaps show as n/a, "chunks done" counts its final lines, and the WER is the batch transcript's, made after Stop. `result.json` has no live latency: add a temporary `NSLog` where `RecordingTranscriber` publishes a tentative or final line (never commit it) and compute (samples seen at publish − phrase start or end sample) / 16000 / pace, with phrases cut by `SpeechChunker`'s energy VAD (start = speech onset, end = last speech frame before a 0.5 s pause). Apple Speech does not run in VMPal VMs (`SpeechTranscriber.isAvailable` is false there), so measure it on a real Mac with `host`, not `vm`.

## Measuring screen recording

`scripts/measure-screen.sh` builds Debug and runs the `--measure-screen` harness on this Mac, one recorder at a time, to check size, picture quality, CPU, crash safety and picture/sound sync of screen recordings:

```sh
scripts/measure-screen.sh preflight          # grants, built-in display, stage, a short capture and an engine probe
scripts/measure-screen.sh gate               # measure G1 to G6 and D1 to D3 (about 40 minutes), print the table and the verdict
scripts/measure-screen.sh gate --only G4,D1  # re-measure only these IDs, keep the stored results of the others
```

`gate` prints one table and one verdict line, `GATE: PASS` (exit 0), `FAIL` (1), `INVALID` (2, a measurement could not be made) or `CHECK` (3, a design check missed), followed by the IDs that did not pass; exit 4 is a stop to fix by hand (another EchoDiar runs, no built-in display or the lid is closed, a missing grant) and 5 a script error. The thresholds and the preset (native resolution, 15 fps, quality 0.75) are constants at the top of the script: never change them to make a run pass.

- Outputs go to `~/EchoDiarQA/screen-2026-11-23/`, outside the repository: `preflight/`, and `gate/<run>/result.json` plus `gate/table.md`. A full `gate` deletes every stored result first; `gate --only` keeps the others.
- Capture test outputs (video, audio and images) are never committed. The script deletes every video, audio and image file at the end of the run that made it, also on failure or Ctrl-C, and keeps only the `result.json` files and the table. After a run of the harness by hand, delete its media the same way.
- Every stage window opens on the built-in display, never on an external one. Display and area runs cover the whole built-in display with the stage (about 8 minutes of a full `gate`), so run them on an unlocked Mac with the lid open, idle and with no call in progress. Window runs record the stage window by its ID; never use `screencapture -R`.
- Quit EchoDiar first: the harness refuses while another EchoDiar runs.
- The script starts the binary from the terminal, so the Screen Recording and system audio grants it needs are the terminal's (unlike [Testing permissions](#testing-permissions), which is about the app itself). `preflight` checks them. Runs record system audio (with the stage's sound) to temporary files; the microphone is muted as soon as the engine starts.
- The clip played by the stage is `docs/showcase/echodiar-intro.mp4`, which is not in the repository; the script stops when it is missing.

## Xcode cache

Never pass `-derivedDataPath` to local `xcodebuild` builds and tests. The default DerivedData folder is the one Xcode uses, so Xcode's Run reuses the CLI build, and the app path stays stable so the permission grants survive rebuilds.

## Localization

The UI is in English (source), Vietnamese, French, Spanish, Simplified Chinese and Traditional Chinese (`vi`, `fr`, `es`, `zh-Hans`, `zh-Hant`). The user picks one in Settings › General › App language, which applies after a relaunch.

- `EchoDiar/Localizable.xcstrings` is the source of truth. Keys are the English text; write whole sentences (`String(localized: "Delete \(count) conversations?")`), not English words spliced into other sentences.
- SwiftUI string literals are localized; a `String` passed to `Text`, `Label` or `Section`, an `NSMenuItem` title or an `NSAlert` text is not, so use `String(localized:)`, `LocalizedStringKey` or `LocalizedStringResource` there.
- CLI `xcodebuild` builds never add new keys to the catalog (only Xcode IDE builds do). After a Debug CLI build, run `scripts/sync-strings.sh` to add them, as Xcode would. Never add keys by hand.
- `xcstringstool` sorts a few keys differently from Xcode (punctuation and case), so a sync after an IDE build, or the other way round, can reorder them without changing their content.
- Traditional Chinese uses Taiwan's software vocabulary (設定, 檔案, 預設, 逐字稿 for a transcript), not the Simplified words in other characters.
- To try a language without the picker: `defaults write dinh.thi.EchoDiar AppleLanguages '("fr")'`, relaunch, then `defaults delete dinh.thi.EchoDiar AppleLanguages` (and `AppleLocale`, which the picker also sets).
- EchoKit's error texts, Info.plist permission prompts and the default conversation titles stay English.

## Code layout

- `EchoDiar/`: the app target (SwiftUI and AppKit): window, menu bar item, onboarding, library list, settings. `EchoDiar/Info.plist` holds the permission prompts.
- `Packages/EchoKit/`: Swift package with the app's modules.
  - `EchoCore`: settings, recording session and conversation models, library store. No dependencies.
  - `EchoAudio`: process tap, mic capture, channel writer, recording engine, crash recovery, AAC compression. Depends on EchoCore.
  - Planned: `EchoTranscribe` (transcription, speaker separation), `EchoAI` (AI providers, summary), `EchoLocalLLM` (on-device models).
- `assets/`: `logo.icon` (app icon), `logo_square*.png` (README, About panel, website) and `logo_white.png` / `logo_black.png` (menu bar, dark / light).
- `scripts/`: `dev.sh`, `vm-test.sh`, `measure.sh` (memory and CPU targets), `measure-transcribe.sh` (transcription latency, with `fixtures/measure-meeting.txt`), `measure-screen.sh` (screen recording size, quality and CPU, with `fixtures/screen-stage.html`), and the release scripts `build-and-notarize.sh`, `bump-version.sh`, `publish-release.sh`, `publish-appcast.sh`, `ship.sh`, `clean-local.sh` (after a release: deletes this Mac's older builds) (see docs/RELEASING.md).

## Commit style

One-line conventional commits: `<type>(<scope>): <summary>`, for example `fix(audio): keep the CAF when the encode fails`. Types: `feat`, `fix`, `docs`, `style`, `refactor`, `test`, `chore`. No body.

## Update feed

- macOS: `SUFeedURL` is `https://echodiar.coprimal.dev/appcast.xml`.
- Windows (self-signed copies): the feed is `https://echodiar.coprimal.dev/windows/EchoDiar.appinstaller`.
- Linux (AppImage): the feed is `https://echodiar.coprimal.dev/linux/update-feed.json`, with its Ed25519 signature in `update-feed.json.sig` beside it ([key](linux/README.md#update-feed-and-key)). It goes live with the first Linux release; until then both answer 404.
- `.github/workflows/pages.yml` deploys them from `main` to the GitHub Pages of `Coprimal/EchoDiar` (Source = "GitHub Actions", custom domain `echodiar.coprimal.dev`).
- Linux (.deb): from 1.11.0 the .deb updates through apt from the signed repository `https://apt.coprimal.dev/echodiar` (suite `stable`, component `main`, amd64 and arm64), on Cloudflare R2, not Pages. The .deb installs its source `/etc/apt/sources.list.d/echodiar.sources` and keyring `/etc/apt/keyrings/echodiar-archive-keyring.pgp`. A release publishes it (`linux/scripts/apt-publish.sh` in `release.sh --attach`); setup, key and rollback are in docs/RELEASING.md §4.
- Builds up to 1.5.5 read `https://ed.dinhanhthi.com/...` and reach the new host through a permanent 301 ([Old addresses](#old-addresses)). Sparkle and App Installer both follow it, and a Windows install takes the new feed Uri once it updates to 1.5.6 or later.

Check:

```sh
curl -sI https://echodiar.coprimal.dev/appcast.xml                          # 200, no location
curl -sI https://echodiar.coprimal.dev/windows/EchoDiar.appinstaller        # 200, no location
curl -s https://echodiar.coprimal.dev/appcast.xml | cmp - appcast.xml       # equal
curl -s https://echodiar.coprimal.dev/windows/EchoDiar.appinstaller | cmp - windows/EchoDiar.appinstaller   # equal
curl -sI 'https://ed.dinhanhthi.com/docs.html?x=1'                          # 301, location: https://echodiar.coprimal.dev/docs.html?x=1
curl -sIL https://ed.dinhanhthi.com/appcast.xml                             # 301, then 200
curl -sIL https://ed.dinhanhthi.com/windows/EchoDiar.appinstaller           # 301, then 200
```

Linux, from the first Linux release on (the signature check needs OpenSSL 3 or later, for example Homebrew's: macOS's own `openssl` has no Ed25519):

```sh
feed=https://echodiar.coprimal.dev/linux/update-feed.json
curl -sI "$feed"                                                            # 200, no location
curl -s "$feed" | cmp - linux/update-feed.json                              # equal
curl -s "$feed.sig" | cmp - linux/update-feed.json.sig                      # equal
curl -s "$feed" | python3 -I -c 'import json, sys; print(json.load(sys.stdin)["version"])'   # the released version

# The signature, with the app's public key (UpdateFeed.ProductionPublicKey): "Signature Verified Successfully"
tmp="$(mktemp -d)"
key="$(sed -n 's/.* ProductionPublicKey = "\(.*\)";$/\1/p' linux/src/EchoDiar.Linux.Core/Update/UpdateFeed.cs)"
{ printf '\x30\x2a\x30\x05\x06\x03\x2b\x65\x70\x03\x21\x00'; printf %s "$key" | base64 -d; } >"$tmp/key.der"
curl -s "$feed" -o "$tmp/feed.json"
curl -s "$feed.sig" | base64 -d >"$tmp/feed.sig"
openssl pkeyutl -verify -pubin -keyform DER -inkey "$tmp/key.der" -rawin -in "$tmp/feed.json" -sigfile "$tmp/feed.sig"
```

## Old addresses

- `ed.dinhanhthi.com` answers with a 301 to the same path and query on `echodiar.coprimal.dev`: a Cloudflare redirect rule in the zone `dinhanhthi.com` plus the proxied `ed` DNS record. Installed copies up to 1.5.5 update through it, so never delete either.
- Never create a repo named `dinhanhthi/EchoDiar`: it would take over the old path and end GitHub's redirects to `Coprimal/EchoDiar`.
- What stays personal, on purpose:
  - Developer ID "Anh-Thi Dinh": Gatekeeper trusts the app through it; changing it needs an organization Apple developer account.
  - Windows Publisher `CN=Anh-Thi Dinh`: a different Publisher is a different app, so installed copies would stop updating.
  - Microsoft Store publisher "Anh-Thi DINH": it is the Partner Center account.

## Releasing

Releases are built, signed, notarized and published from a maintainer's Mac, not in CI. Run `/cf-ship` (guide: `.coding-friend/skills/cf-ship-custom/SKILL.md`): it picks the version, writes the `CHANGELOG.md` section, commits `chore(release): vX.Y.Z` and runs `scripts/ship.sh`, which chains `build-and-notarize.sh`, `publish-release.sh` and `publish-appcast.sh`. See [docs/RELEASING.md](docs/RELEASING.md) for the one-time setup (Developer ID, notary profile, Sparkle key), the manual steps and rollback.

## License

By contributing, you agree that your contributions are licensed under the [GNU AGPL v3.0](LICENSE).
