# EchoDiar for Windows

The Windows port of EchoDiar: a native WinUI 3 app on .NET 10, packaged as a single-project MSIX for x64 and ARM64 (Windows 11, 10.0.22000+). It reads and writes the same library layout and JSON as the macOS app. The macOS app and its setup are described in [CONTRIBUTING.md](../CONTRIBUTING.md).

## Layout

```
windows/
  EchoDiar.slnx                 solution (platforms x64, ARM64)
  global.json                   .NET SDK 10.0.100, rollForward latestFeature
  Directory.Build.props         nullable, implicit usings, warnings as errors
  Directory.Packages.props      central package versions
  src/EchoDiar.Core/            net10.0: models, JSON, settings, library store, CAF, ring buffer,
                                channel writer, recording engine, merger (portable, runs on macOS)
  src/EchoDiar.Platform/        net10.0-windows10.0.26100.0: WASAPI mic and loopback capture,
                                audio sessions, process info, shell files (CsWin32 interop),
                                screen recording (Screen/: capture, source picker, camera bubble,
                                encoder, export) and the bundled PP-HumanSeg model for background
                                blur (Models/)
  src/EchoDiar.App/             WinUI 3 app, single-project MSIX, win-x64 + win-arm64
  tests/EchoDiar.Tests/         net10.0 xUnit v3 tests for Core, plus the cross-platform Fixtures/
  scripts/vm-install.ps1        installs a CI build in a Windows VM
  scripts/vm-build.sh           from the Mac: builds (and registers) the app in the Windows VM, through vm-build.ps1
  scripts/pc-build.sh           from the Mac: builds and registers the x64 app on the x64 build PC, through pc-build.ps1
  scripts/check-package.ps1     the package contents check of one .msix
  scripts/qa-fixtures.sh        makes the QA audio and model fixtures on the Mac
  scripts/release.sh            from the Mac: dev builds (--dev), the release channel check (--preflight) and
                                the Windows step of a release (--attach)
  scripts/serve-update.sh       serves a local App Installer feed to test updates in the VM
  packaging/                    the release workflow's feed template, the release notes' Windows block
                                (release-notes.md) and the pinned certificates (dev-cert.sha256, release-cert.sha256)
  tools/make-icons.sh           re-run after a logo change: regenerates App/Assets from assets/logo.png
```

ProjectReference graph (no cycles):

- Core: no project references (NAudio.Core package only).
- Platform → Core.
- App → Platform (Core comes transitively). App also carries the native engine packages (Whisper.net, sherpa-onnx, LLamaSharp) so their DLLs ship in the MSIX.
- EchoDiar.Tests → Core. Tests never reference Platform or App, so they build and run on macOS.

Interfaces that Platform implements live in Core. CsWin32 types stay `internal` to Platform; App calls only Platform's public wrappers.

## Prerequisites

- .NET 10 SDK. On the Mac it is used as `~/.dotnet/dotnet` (installed with `dotnet-install.sh`).
- macOS can build and test Core and EchoDiar.Tests only. Platform, App and the MSIX target Windows and build on Windows: locally in the Windows VM or on the x64 build PC (see [Local Windows build](#local-windows-build)), or on CI (see [CI](#ci)).
- Swift toolchain (Xcode) for the cross-platform fixture test in `Packages/EchoKit`.

## Tests

From the repo root, on the Mac:

```sh
~/.dotnet/dotnet test windows/tests/EchoDiar.Tests/EchoDiar.Tests.csproj --filter "Category!=Native&Category!=NativeLLM"
```

Expect 0 failed. The filter skips the native engine test categories. The first run restores NuGet packages (about 100 MB, needs network). Tests always use a temp root: on macOS the default `AppPaths` root is the real `~/Library/Application Support/EchoDiar` library.

### Cross-platform fixtures

The file-format contract with the macOS app is checked both ways through [tests/EchoDiar.Tests/Fixtures/](tests/EchoDiar.Tests/Fixtures/): C# reads `macos-written.json` and `macos-audio.caf`, and Swift ([CrossPlatformFixturesTests.swift](../Packages/EchoKit/Tests/EchoCoreTests/CrossPlatformFixturesTests.swift)) reads `windows-written.json` and `windows-sine.caf`.

To regenerate the fixtures after a format change, write them with `ECHODIAR_WRITE_FIXTURES=1` on each side, then run both test suites without it:

```sh
# C#: writes windows-written.json and windows-sine.caf into the source Fixtures/ folder
ECHODIAR_WRITE_FIXTURES=1 ~/.dotnet/dotnet test windows/tests/EchoDiar.Tests/EchoDiar.Tests.csproj --filter "Category!=Native&Category!=NativeLLM"

# Swift: writes macos-written.json
cd Packages/EchoKit && ECHODIAR_WRITE_FIXTURES=1 swift test --build-system native --filter CrossPlatformFixturesTests

# Check: both sides read the other's fixtures
cd Packages/EchoKit && swift test --build-system native --filter CrossPlatformFixturesTests
```

With the variable set, the output must show the writer tests ran, not "skipped". `--build-system native` is required: the default build system fails to link `EchoTranscribeTests`.

## CI

[.github/workflows/windows.yml](../.github/workflows/windows.yml) runs on pushes to `main` and the plan branches in its `on.push.branches` that touch `windows/**` or the workflow file, on pull requests touching the same paths, and on `workflow_dispatch`. Jobs:

- `test` (windows-latest) and `test-arm64` (windows-11-arm): the same `dotnet test` and filter as above, run from `windows/` so `global.json` applies.
- `package` (matrix x64, arm64): builds the Debug MSIX with MSBuild (`SideloadOnly`, no bundle, manifest Version `0.0.<run number>.0`) and signs it with the dev certificate from the `windows-dev-signing` environment (pull requests run without the environment and build unsigned). A package contents check then fails the job unless every native DLL (Whisper.net, sherpa-onnx, LLamaSharp) is in the `.msix` for the job's architecture, and the only `onnxruntime.dll` is sherpa-onnx's (the Windows App SDK metapackage is not used for this reason: its ML component ships another `onnxruntime.dll`). It also checks the SHA-256 of the bundled models: Silero VAD 6.2.1 (`Models/silero_vad.onnx`, Transcribe) and PP-HumanSeg 2023mar from the OpenCV zoo (`Models/human_segmentation_pphumanseg_2023mar.onnx`, Platform, Apache-2.0).

Each `package` job uploads the artifact `EchoDiar-win-<arch>` (kept 14 days): the `.msix`, the public `EchoDiarDev.cer` and `vm-install.ps1`. The private key never leaves the runner; staging fails if a `.pfx` or `.p12` lands in the artifact.

Download the ARM64 artifact of the latest run on `main` (or another branch of the workflow):

```sh
RUN=$(gh run list --workflow windows.yml --branch main --limit 1 --json databaseId -q '.[0].databaseId')
gh run download "$RUN" -n EchoDiar-win-arm64 -D ~/Downloads/EchoDiar-win/$RUN
```

## Local Windows build

The WinUI build needs Windows (its XAML compiler, `makepri.exe` and `mt.exe` are Windows-only), so instead of waiting for CI the Mac can build this checkout on a Windows machine. Two scripts, both run from the Mac:

- [scripts/vm-build.sh](scripts/vm-build.sh): in the Windows VM (ARM64), the daily loop.
- [scripts/pc-build.sh](scripts/pc-build.sh): on the x64 build PC, a real x64 PC.

Both build with `dotnet build`, not MSBuild: the MSBuild of Visual Studio Build Tools 17.x cannot build net10.0. They make no `.msix` and sign nothing: a copy of the build output folder is registered (in the VM with `-Install`) as a development (loose-layout) package. Registering replaces any other install of the `dinh.thi.EchoDiar` package, a signed dev or CI install included; the library in `%LOCALAPPDATA%\EchoDiar` stays (see [Data root](#data-root)).

Both set `NUGET_PACKAGES` with a trailing backslash: `NuGetPackageRoot` is used as is, and without the separator EchoDiar.LocalLLM's `Content Remove` of LLamaSharp's other-platform natives does not match, so they leak into the output and a packaging build fails in MakeAppx with 0x8007007b.

### In the Windows VM

```sh
windows/scripts/vm-build.sh -Install -Launch                 # Debug arm64 app, registered and started
windows/scripts/vm-build.sh -Arch x64 -Install -Launch       # x64 cross-build (runs emulated)
windows/scripts/vm-build.sh -Arch both -Configuration Release
windows/scripts/vm-build.sh -NoApp -Test                     # tests only
```

- `-Arch arm64|x64|both` (default `arm64`): x64 is cross-built on the ARM64 VM and runs there emulated.
- `-Configuration Debug|Release` (default `Debug`).
- `-Install`: registers the built layout (arm64 for `-Arch arm64` and `both`, x64 for `-Arch x64`). Refused with `-NoApp`.
- `-Launch`: starts the installed app after a successful build, in its own exec (the window shows in about 10 s).
- `-Test`: also runs EchoDiar.Tests (with the filter of [Tests](#tests)) and EchoDiar.Platform.Tests in the VM.
- `-NoApp`: skips the app build (with `-Test`: tests only).

What it does:

1. Checks, before copying anything, that the VM is ready: the external SSD it lives on is mounted, VMPal Tools are connected, commands can run, and no other agent uses it (VMPal's controller free, no mask). A stopped or suspended VM is started; the script never stops it (it prints how to). Anything else fails with `not ready: ...`.
2. Mirrors the tracked and untracked, not ignored `windows/` sources to `~/Downloads/EchoDiarBuild-src` (the VM's `Z:\Downloads\EchoDiarBuild-src`), keeping timestamps so the build stays incremental.
3. Runs [scripts/vm-build.ps1](scripts/vm-build.ps1) in the VM: `robocopy /MIR` onto `C:\Build\EchoDiar\src` (`bin` and `obj` stay; builds run on `C:`, never on `Z:`), `dotnet build` per architecture, a fresh copy of the output folder to `C:\Build\EchoDiar\layout\<arch>` with a check of the native DLLs' architecture, then the registration with `-Install`.

One EchoDiar build at a time: a second one stops with `busy: ...` while `C:\Build\EchoDiar\.lock` belongs to a running build (a stale lock is replaced). The script also refuses while another project's build (MSBuild, dotnet, cargo, ...) runs in the VM, and leaves no MSBuild or compiler server running afterwards. `ECHODIAR_WIN_VM` names another VM.

Measured in the VM: an incremental arm64 build, registration and launch take about 40 s, a cold build with the NuGet cache filled about 1 min, the first build (NuGet download) about 2.5 min. Both test projects run there (`-NoApp -Test`).

In the VM, everything lives under `C:\Build\EchoDiar\`:

- `src\`: the mirror of the sources, with every `bin\` and `obj\`.
- `nuget\`: the NuGet package cache (`NUGET_PACKAGES`). Keep it.
- `layout\<arch>\`: the registered layouts.

To free the VM's disk (after a milestone or a release), delete the build output and keep `nuget\`:

```powershell
Get-ChildItem C:\Build\EchoDiar\src\windows -Directory -Recurse -Include bin,obj | Remove-Item -Recurse -Force
```

### On the x64 build PC

```sh
windows/scripts/pc-build.sh            # Debug x64 app, built and registered
windows/scripts/pc-build.sh -Test      # also runs EchoDiar.Tests there
windows/scripts/pc-build.sh -Launch    # then starts the app on the PC's desktop
```

It always builds the Debug x64 app. The link to the PC is slow, so the sources do not go over it: the PC's own clone checks out the base commit from origin, the merge base with the branch's upstream (else with `origin/main`), which must be pushed. Over ssh the script sends a patch of every `windows/` change since that base, committed or not, untracked files included (made with a temporary index; the real one is not touched). A patch over 5 MB is refused: push, then run again. [scripts/pc-build.ps1](scripts/pc-build.ps1) applies it and builds, everything under `C:\thi` on the PC: the clone `C:\thi\EchoDiar`, the .NET SDK in `C:\thi\dotnet`, the NuGet cache `C:\thi\nuget` and the layout `C:\thi\build\layout`. The scripts install nothing on the PC.

Registration goes through VMPal, in the PC owner's session: Windows refuses `Add-AppxPackage` from an ssh (network) logon. So the PC must be listed in VMPal as a Remote computer; when VMPal is not connected to it, the script connects it and disconnects it again at the end. A patch build and registration take about 50 s. Use `-Launch` only when the PC's owner agrees: it opens the window on their desktop. `ECHODIAR_PC_SSH` names another ssh host, `ECHODIAR_PC_VMPAL` another VMPal entry.

### Package contents check

[scripts/check-package.ps1](scripts/check-package.ps1) is the shared contents check of one `.msix` (native DLL architectures, the MCP helper, the pinned model hashes, the single `onnxruntime.dll`, the Identity), for the release workflow's package job and the local release builds.

### Releases

Releases use a third script, [scripts/vm-release.sh](scripts/vm-release.sh): unlike the two above it builds the `.msix` packages and signs them, in the Windows VM, as the release workflow does. `/cf-ship` builds Windows this way by default, through `scripts/windows-leg.sh`:

- `vm-release.sh ready`: can a local release run now (the VM free with no other build running, its disk under 270 GB, the release PFX, the Keychain item holding its password, the certificate pin, the `WINDOWS_PUBLIC_PUBLISHER` variable)? A stopped VM is started first and asked again, then shut down after the release.
- `vm-release.sh build vX.Y.Z --sha <sha>`: the unsigned Release packages for x64 and ARM64 from a `git archive` of the tag's commit, while macOS builds. No secret; the log is `release/windows/vX.Y.Z.local-build.log`.
- `vm-release.sh sign vX.Y.Z --sha <sha>`: signs and bundles them, brings the four files back to `release/windows/vX.Y.Z/` and checks them with `release.sh --check`.
- `vm-release.sh clean vX.Y.Z`: frees the VM's disk (see below).

The release key is in the VM only while signing. `sign` reads the PFX and its password on the Mac into variables that are never exported, printed or written, and passes them to one short exec in the VM. There the PFX is written only to an ACL'd `C:\Build\EchoDiar\release\key-<guid>\` folder for `signtool`, deleted right after signing. A `check-clean` step runs before that exec and always after it (on failure, timeout or interrupt too) and removes any key file or certificate left behind. When it fails, `sign` prints `error: release key may remain in the Windows VM` and exits 3, and the next sign refuses to run until it passes; `vm-release.sh check-clean` runs it again on its own, with no key (start the Windows VM first if the ship shut it down).

GitHub Actions builds Windows instead (the [windows-release.yml](../.github/workflows/windows-release.yml) run of [Releasing and updating](#releasing-and-updating)):

- with `/cf-ship --remote`;
- when `vm-release.sh ready` is not ready (the ship prints the reason);
- when the local build or sign fails before any Windows asset was uploaded to the release: the local folder and its marker are deleted first.

Once a Windows asset is on the release (or the assets cannot be listed), a failure stops the ship instead: the bytes of one tag come from one builder. Fix the local build, then re-run `windows/scripts/release.sh --attach vX.Y.Z --yes`. The ship's last Windows line names the builder: built locally in the Windows VM, GitHub Actions (--remote) or GitHub Actions (fallback: <reason>).

`sign` writes the marker `release/windows/vX.Y.Z.local-build` (the tag's commit, then `local`). With it, `release.sh --attach` uses `release/windows/vX.Y.Z/` as it is, with no CI run, but only when the marker names the tag's commit and the folder verifies against its `SHA256SUMS-windows.txt`; otherwise it stops (delete both, then re-run). Without the marker it dispatches the CI run on the tag.

`vm-release.sh clean vX.Y.Z` removes the tag's output and the release build trees under `C:\Build\EchoDiar\release\`, keeps the NuGet cache, and prints the VM's `diskUsedGB` before and after. After a release, `scripts/clean-local.sh X.Y.Z` runs it for that tag and every older tag with a `.local-build` marker or a `.leg` file when `vm-release.sh clean-ready` passes (else it says why it skipped). It deletes an older tag's marker, log and `.leg` files only after that tag's clean succeeded. See the release guide, [docs/RELEASING.md, §3 Windows](../docs/RELEASING.md#3-windows), for the full steps.

## Testing in a Windows VM

Installing a CI artifact with `vm-install.ps1` is one way to test, with the steps below; [Local Windows build](#local-windows-build) builds and registers the app in the VM from the checkout instead. The Mac's `~/Downloads` shows up in the VM as `Z:\Downloads`.

1. Download the artifact as in [CI](#ci).
2. In an elevated (administrator) PowerShell, trust the dev certificate (`LocalMachine\TrustedPeople`), once per certificate:

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File Z:\Downloads\EchoDiar-win\<RUN>\vm-install.ps1 -Folder Z:\Downloads\EchoDiar-win\<RUN> -TrustCert
   ```

   An elevated session may not see the `Z:` drive. If the script says the folder is not reachable, copy the folder to `C:\EchoDiarQA\builds\<RUN>` and pass that path.
3. As the normal user, install and launch:

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File Z:\Downloads\EchoDiar-win\<RUN>\vm-install.ps1 -Folder Z:\Downloads\EchoDiar-win\<RUN> -Install -Launch
   ```

   `-Install` picks the `.msix` for the machine's architecture, stops a running EchoDiar, and installs over any earlier version.

Notes:

- The package declares a framework dependency on `Microsoft.VCLibs.140.00.UWPDesktop` (the MSVC runtime the Whisper.net and LLamaSharp natives need). Machines with Store apps usually have it. If the install fails for that dependency, put the framework `.appx` (Windows SDK, `ExtensionSDKs\Microsoft.VCLibs.Desktop`) in a `Dependencies\<arch>\` folder next to the `.msix`: `-Install` passes every package found there as a dependency. Current artifacts stage none.
- The first microphone use shows the Windows microphone consent dialog. Allow it once; afterwards it is controlled in Settings > Privacy & security > Microphone.
- [scripts/vm-install.ps1](scripts/vm-install.ps1) runs on Windows PowerShell 5.1 and exits non-zero with a message on every failure.

### QA fixtures

[scripts/qa-fixtures.sh](scripts/qa-fixtures.sh) runs on the Mac and writes `~/Downloads/EchoDiarQA/` (override with `ECHODIAR_QA_DIR`), which the VM sees as `Z:\Downloads\EchoDiarQA`:

- `sample.wav` (one voice) and `two-voice.wav` (two voices, at least 20 s), 16 kHz mono 16-bit.
- `models/`: `ggml-tiny.bin`, the pyannote segmentation `model.onnx` and the campplus speaker embedding `.onnx`, pinned to Hugging Face commits and SHA-256 checked. Files with the right hash are skipped on a re-run.

```sh
bash windows/scripts/qa-fixtures.sh
```

Play a fixture in the VM (for system audio capture):

```powershell
powershell -c "(New-Object Media.SoundPlayer 'Z:\Downloads\EchoDiarQA\two-voice.wav').PlaySync()"
```

### DEBUG harness

Debug builds (every CI package) accept headless harness arguments: no window opens and the app exits when done. The app has no execution alias (the package's only one is `echodiar-mcp.exe`), so run its exe inside the package with `Invoke-CommandInDesktopPackage`, which passes the arguments and keeps the package identity. It returns at once; the results are files under `Probes\`. Stop a running EchoDiar first:

```powershell
Get-Process EchoDiar* -ErrorAction SilentlyContinue | Stop-Process -Force
$pkg = Get-AppxPackage *EchoDiar*
function echodiar { Invoke-CommandInDesktopPackage -PackageFamilyName $pkg.PackageFamilyName -AppId App -Command (Join-Path $pkg.InstallLocation 'EchoDiar.App.exe') -Args ($args -join ' ') }
echodiar --capture-probe 10 all
echodiar --native-probe Z:\Downloads\EchoDiarQA\models
```

- `--capture-probe <seconds> <all|pid:N|exe:name.exe>`: records the mic and the system source (`all` = every process except EchoDiar's own, `pid:N` or `exe:name.exe` = that process tree) for that many seconds. Writes `Probes\<yyyyMMdd-HHmmss>\mic.caf`, `system.caf` and `probe-result.json`.
- `--native-probe <modelsDir>`: loads Whisper (`ggml-tiny.bin` on `sample.wav`), sherpa-onnx diarization (on `two-voice.wav`) and llama.cpp once each, with the WAV files read from `<modelsDir>\..` (the QA fixtures layout). Writes `Probes\native-<yyyyMMdd-HHmmss>.json`.
- `--screen-probe --target display|window:<title>|area:x,y,w,h --seconds N [--start-at S] [--screen-off-at S] [--screen-on-at S [--on-target <target>]] [--fps N] [--quality Q]`: records a screen video with the real recording engine, turning the screen off and on at those times. Writes `Probes\screen-<yyyyMMdd-HHmmss>\video.mp4` and `result.json`. Screen capture needs the interactive session, so in the VM write the arguments one per line into `Probes\screen-probe.args` and launch the app by its AUMID (`explorer.exe shell:AppsFolder\dinh.thi.EchoDiar_41vne1tfmpqjg!App` through `vmpal_exec`): a launch without `--` arguments runs the probe from that file and deletes it.
- `Probes\fake-camera`: while this marker file exists (or when the PC has no camera), a Debug build's camera bubble shows moving test frames (640x480) instead of a camera. A Release build never uses it.

`Probes\` is `%LOCALAPPDATA%\EchoDiar\Probes`. Every Debug launch also writes `Probes\hello.txt`, which checks that the data root is the real path.

## Data root

The library lives at the real `%LOCALAPPDATA%\EchoDiar`, with the same layout and JSON as macOS `~/Library/Application Support/EchoDiar` (`settings.json`, `Conversations\`, `Models\`, `RAG\`, `GlobalChat\`, plus `Probes\` in Debug). [Package.appxmanifest](src/EchoDiar.App/Package.appxmanifest) excludes that one folder from file write virtualization (flexible virtualization: `virtualization:ExcludedDirectory` `$(KnownFolder:LocalAppData)\EchoDiar`, which needs `rescap:unvirtualizedResources`), so the library survives uninstalling the app and other processes (Explorer, the Recycle Bin) see the real files. Every other AppData and HKCU write stays virtualized and goes away at uninstall; `PackageManifestTests` guards this, since the Store justification of the capability names that folder only.

`Logs\` under the data root holds `app.log`, the diagnostic log (Release builds too; past 2 MB it becomes `app.log.1`, then `app.log.2`), next to `crash.log`, `url.log` and `playback.log`. Settings > Diagnostics > Export logs zips them, redacted, with a system summary; not `crash.log`, whose raw exception text may quote titles and file names (`app.log` has each crash without it).

## Screen recording (Beta)

- Build flag: `EchoDiarScreenRecording` in [EchoDiar.App.csproj](src/EchoDiar.App/EchoDiar.App.csproj) (default `true`, defines `SCREEN_RECORDING`, read as `Features.ScreenRecording`). To roll back, build with `-p:EchoDiarScreenRecording=false`: it hides the capture entry points (the Record options, the picker, the screen and camera buttons, the floating indicator's and tray menu's screen items, Settings > Recording > Screen). Recorded videos still play, export and delete, and the card badge, size tint, live size and tray info stay.
- The video is HEVC when the PC has an HEVC encoder and decoder, otherwise H.264. Key presses are not recorded on Windows.
- `Logs\playback.log` under the data root (Release builds too): one line per seek, sample or correction with the video's drift from the audio (`drift=<ms>`); past about 1 MB it becomes `playback.log.1`. In the VM: `Get-Content "$env:LOCALAPPDATA\EchoDiar\Logs\playback.log" -Tail 40`.

## Dev signing certificate (one-time)

CI signs the MSIX with a self-signed dev certificate stored in two secrets of the GitHub environment `windows-dev-signing`, `WINDOWS_DEV_CERT_PFX` (the base64 PFX) and `WINDOWS_DEV_CERT_PASSWORD` ([docs/RELEASING.md, Protect the signing secrets](../docs/RELEASING.md#protect-the-signing-secrets)). They are not repository secrets. The certificate subject must be exactly `CN=EchoDiar Dev`, the `Publisher` of the manifest `Identity`, or signing fails. To create or rotate it, on the Mac:

```sh
cd "$(mktemp -d)"
openssl req -x509 -newkey rsa:3072 -sha256 -days 730 -nodes -subj "/CN=EchoDiar Dev" \
  -addext "basicConstraints=critical,CA:FALSE" -addext "keyUsage=critical,digitalSignature" \
  -addext "extendedKeyUsage=codeSigning" -keyout key.pem -out cert.pem

export PFX_PASSWORD="$(openssl rand -base64 24)"
mkdir -p ~/.config/echodiar
openssl pkcs12 -export -inkey key.pem -in cert.pem -out ~/.config/echodiar/windows-dev-cert.pfx -passout env:PFX_PASSWORD
chmod 600 ~/.config/echodiar/windows-dev-cert.pfx
rm key.pem cert.pem

# Keep the password in the Keychain (read it back with: security find-generic-password -s echodiar-windows-dev-cert -a ci -w)
security add-generic-password -U -s echodiar-windows-dev-cert -a ci -w "$PFX_PASSWORD"

base64 -i ~/.config/echodiar/windows-dev-cert.pfx | gh secret set WINDOWS_DEV_CERT_PFX --env windows-dev-signing
printf '%s' "$PFX_PASSWORD" | gh secret set WINDOWS_DEV_CERT_PASSWORD --env windows-dev-signing
unset PFX_PASSWORD
```

Check with `gh secret list --env windows-dev-signing` and:

```sh
PFX_PASSWORD="$(security find-generic-password -s echodiar-windows-dev-cert -a ci -w)" \
  openssl pkcs12 -in ~/.config/echodiar/windows-dev-cert.pfx -nokeys -passin env:PFX_PASSWORD | openssl x509 -noout -subject
```

The private key and the PFX never go in git. After a rotation, update the pin [packaging/dev-cert.sha256](packaging/dev-cert.sha256) (the lowercase SHA-256 of the new certificate's DER, e.g. `shasum -a 256 EchoDiarDev.cer` on a new CI artifact) and commit it: `release.sh --dev` refuses any other signer. Then run `vm-install.ps1 -TrustCert` again in every VM with the new `EchoDiarDev.cer`.

## Release signing certificate (one-time)

Releases are signed with a separate self-signed release certificate (subject `CN=Anh-Thi Dinh`, the `WINDOWS_PUBLIC_PUBLISHER` variable), never the dev one. Its PFX lives in `~/.config/echodiar/windows-release-cert.pfx` on your Mac, in the secrets of the protected GitHub environment `windows-release-signing` and in your offline backup, and its pin is `packaging/release-cert.sha256` (committed by that setup). Create it once, with the environment, the secrets, the variable and the `v*` tag ruleset, as in [docs/RELEASING.md, §3.0 One-time setup](../docs/RELEASING.md#30-one-time-setup); then `windows/scripts/release.sh --preflight` must pass. `/cf-ship` refuses to start until it does.

## Releasing and updating

[docs/RELEASING.md, §3 Windows](../docs/RELEASING.md#3-windows) has the full steps, the one-time setup and the rollback. macOS and Windows share one version and one GitHub Release `vX.Y.Z`. In short:

- `/cf-ship` (or `scripts/ship.sh`) ships macOS first. By default it builds and signs Windows locally in the Windows VM while macOS builds (see [Releases](#releases)). With `--remote` or the fallback, `release.sh` dispatches [.github/workflows/windows-release.yml](../.github/workflows/windows-release.yml) on the tag `vX.Y.Z` (the tag push does not run it), on the release channel: unsigned Release builds for x64 and ARM64, then a `sign` job (the only one with the release key) that signs both packages and bundles them into one signed `EchoDiar_X.Y.Z.0.msixbundle`, then an `assemble` job that stages the signed bundle and the public `EchoDiar.cer`, renders `EchoDiar.appinstaller` from [packaging/EchoDiar.appinstaller.template](packaging/EchoDiar.appinstaller.template) and writes `SHA256SUMS-windows.txt`: four files.
- The last ship step, [scripts/release.sh](scripts/release.sh) `--attach vX.Y.Z --yes`, uses the local build (its `.local-build` marker), or approves that run and downloads the four files into `release/windows/vX.Y.Z/`, checks them (signers against the pin), uploads the ones the release lacks (never overwriting) and commits the feed `windows/EchoDiar.appinstaller` on `main`. It is idempotent: when it fails, re-run it.
- New users install from the Microsoft Store (the [website](https://echodiar.coprimal.dev/docs.html#install-windows), README and release notes link only the Store). This self-signed bundle serves copies installed earlier by importing `EchoDiar.cer` and opening `EchoDiar.appinstaller`; the website tells them how to move to the Store ([docs.html#windows-warnings](https://echodiar.coprimal.dev/docs.html#windows-warnings)).
- Installed apps update through App Installer from `https://echodiar.coprimal.dev/windows/EchoDiar.appinstaller`, the feed committed on `main` and deployed by the Pages workflow. The website no longer reads it.
- Dev builds: `scripts/release.sh --dev --version 0.0.N` (N above the CI run number) builds the dev channel (tag `windows-v0.0.N-dev`, dev certificate) through the same jobs, and `--publish` creates a prerelease, never Latest. Its feed's Uri is that prerelease's own `EchoDiar.appinstaller` (App Installer always reads a feed from its Uri), so opening it installs that prerelease, and its installs check that same feed for updates.
- In the app, [Updater](src/EchoDiar.App/Services/Updater.cs) checks at launch and every 6 hours, only in a copy installed from an `.appinstaller` (a sideloaded `.msix`, like the CI builds above, never updates). An available update shows the toolbar's Update button; the tray menu has Check for updates…, and Settings > About shows the last check.
- To test an update in the VM without a release, [scripts/serve-update.sh](scripts/serve-update.sh) serves one signed package from `~/Downloads/EchoDiar-update/` with a rendered feed on port 8765 (only on the Mac's VM bridge address or the IPv4 `--host`; only the package, the feed and `EchoDiarDev.cer`; HTTP Range requests as App Installer makes them); install it in the VM with `Add-AppxPackage -AppInstallerFile http://<host>:8765/EchoDiar.appinstaller`.

## Constraints

- Never enable `PublishTrimmed` or NativeAOT for the App: Platform uses built-in COM interop (CsWin32 classic `[ComImport]` interfaces), which trimming and AOT break.
- Test projects use `xunit.v3.mtp-off`, not `xunit.v3`: the Microsoft Testing Platform runner of `xunit.v3` refuses `dotnet test` in VSTest mode on .NET 10, and the `--filter` syntax above needs VSTest.
- The App references the Windows App SDK component packages, never the `Microsoft.WindowsAppSDK` metapackage (see [CI](#ci)).

## Build cache

The macOS shared caches (the shared Cargo target dir, Xcode's DerivedData) do not apply here. .NET builds into each project's `bin/` and `obj/`, and NuGet uses its default per-user package cache (`~/.nuget/packages`, `%USERPROFILE%\.nuget\packages` on Windows). There is no repo `nuget.config`. Local Windows builds set `NUGET_PACKAGES` to their own package cache: `C:\Build\EchoDiar\nuget\` in the Windows VM and `C:\thi\nuget\` on the x64 build PC (see [Local Windows build](#local-windows-build)).
