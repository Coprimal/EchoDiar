<div align="center">

<img src="assets/logo_square_512.png" width="128" alt="EchoDiar icon">

# EchoDiar

**Record any meeting on your computer, see who said what, and ask AI about it.**

[![Latest release](https://img.shields.io/github/v/release/Coprimal/EchoDiar)](https://github.com/Coprimal/EchoDiar/releases/latest)
[![License: AGPLv3](https://img.shields.io/badge/license-AGPLv3-blue)](LICENSE)
![macOS 15+](https://img.shields.io/badge/macOS-15%2B-blue)
![Windows 11](https://img.shields.io/badge/Windows-11-blue)
![Linux: Ubuntu 26.04](https://img.shields.io/badge/Linux-Ubuntu%2026.04-blue)

[Website](https://echodiar.coprimal.dev) · [Download](https://github.com/Coprimal/EchoDiar/releases/latest) · [Docs](https://echodiar.coprimal.dev/docs.html) · [Changelog](CHANGELOG.md)

<img src="assets/poster.jpg" width="100%" alt="EchoDiar on macOS and Windows: a meeting with its screen recording, transcript and summary, and a live chat while recording">

</div>

## Features

- **Record** a meeting app (Meet, Teams, Zoom, ...) or all system audio, plus your microphone.
- **Screen recording** (macOS; Windows and Linux in Beta, on Linux through GNOME's screen-share dialog): a display, a window or a region, as a small video beside the transcript.
- **Transcribe on device** (WhisperKit, Parakeet, Qwen3-ASR, Apple Speech) with speakers and live captions, or with a cloud provider of your choice.
- **AI summaries and chat** with local or cloud models; answers cite timestamps you can click.
- **Notes, moments and templates**: your own notes, formatted as Markdown while you type, and marked moments next to the transcript, summary templates with checkable action items, saved chat prompts, and export to Markdown, PDF or SRT.
- **External access** (off by default): a read-only MCP server for AI apps such as Claude Desktop, `echodiar://` links, and App Intents on macOS.
- **Meeting detection and calendar triggers** that offer to record and stop when the call ends.
- **A searchable library** with auto-delete, global shortcuts (⌥⌘R, ⌥⌘P) and automatic updates.

More in the [docs](https://echodiar.coprimal.dev/docs.html).

## Install

- **macOS 15+ (Apple Silicon or Intel):** download the `.dmg` from [Releases](https://github.com/Coprimal/EchoDiar/releases/latest) and drag EchoDiar to `/Applications`, or run `brew install --cask coprimal/tap/echodiar` ([Homebrew](https://brew.sh)).
- **Windows 11 (x64, Arm64):** get it from the [Microsoft Store](https://apps.microsoft.com/detail/9N5X564S1F2D?mode=direct). Installed it earlier with `EchoDiar.cer`? [Move to the Store](https://echodiar.coprimal.dev/docs.html#windows-warnings): your recordings and keys stay.
- **Linux (x86_64, arm64):** download from [Releases](https://github.com/Coprimal/EchoDiar/releases/latest) either the AppImage (`EchoDiar-<version>-<x86_64|aarch64>.AppImage`: `chmod +x` it and run it; it updates itself) or the .deb (`sudo apt install ./echodiar_<version>_<amd64|arm64>.deb`; from EchoDiar 1.11.0 it adds the EchoDiar apt repository, so updates come through Software Updater or `sudo apt update && sudo apt upgrade`). Tested on Ubuntu 26.04 LTS with GNOME (arm64). The optional GNOME helper extension (Settings › General › GNOME helper; log out and back in after enabling it) lets EchoDiar read meeting window titles and show clicks in screen recordings. See the [Linux install docs](https://echodiar.coprimal.dev/docs.html#install-linux) and [linux/README.md](linux/README.md).

## Privacy

- Local-first: recordings, transcripts and chats stay on your computer. No account, no analytics.
- Audio or text goes to a cloud provider only when you choose one. API keys are stored in the Keychain (macOS), Credential Manager (Windows) or your login keyring (Linux).
- Calendar attendees' display names (no email addresses; on Windows and Linux this may include your own name) go into the AI prompts of that conversation (its summaries, its chat and Copy as prompt), and your notes go into its summaries, so both reach the AI provider you choose.
- MCP access for other AI apps is read-only and off by default.
- Permissions (Microphone, System Audio; optionally Screen Recording, Camera, Calendars, ...) are asked only when a feature needs them.

Always tell the other participants that you are recording.

## Reporting a bug

1. In EchoDiar, open **Settings › Diagnostics** and click **Export logs**. The zip holds a system summary and the app's logs (on macOS also recent crash reports), with no recordings, transcripts, titles or keys. Look inside before you share it.
2. Click **Report an issue on GitHub**: it opens the [bug report form](https://github.com/Coprimal/EchoDiar/issues/new?template=bug_report.yml) with the environment filled in.
3. Describe what happened and attach the zip.

The logs stay on your computer, in `~/Library/Application Support/EchoDiar/Logs` on macOS, `%LOCALAPPDATA%\EchoDiar\Logs` on Windows and `~/.local/share/EchoDiar/Logs` on Linux.

## Development

```sh
brew install xcodegen
scripts/dev.sh   # generate the project, build Debug, launch
```

See [CONTRIBUTING.md](CONTRIBUTING.md). Releases are maintainer-only.

Linux contributors: see [linux/README.md](linux/README.md).

## License

© 2026 [Coprimal](https://coprimal.dev). Licensed under the GNU Affero General Public License v3.0 (AGPL-3.0), see [LICENSE](LICENSE).
