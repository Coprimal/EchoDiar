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

<img src="assets/poster.jpg" width="100%" alt="EchoDiar on macOS, Windows and Linux: a meeting with its screen recording and summary, a live chat while recording, and a chat about a past meeting">

</div>

## Features

- **Record** a meeting app (Meet, Teams, Zoom, ...) or all system audio, plus your microphone.
- **Screen recording** (macOS; Windows and Linux in Beta, on Linux through GNOME's screen-share dialog): a display, a window or a region, as a small video beside the transcript.
- **Transcribe on device** (WhisperKit, Parakeet, Qwen3-ASR, Apple Speech) with speakers and live captions, or with a cloud provider of your choice.
- **Remembered voices** (opt-in per person): name a speaker once, and EchoDiar fills in the name in later meetings when the voice clearly matches. Voiceprints stay on your computer.
- **AI summaries and chat** with local or cloud models; answers cite timestamps you can click.
- **Notes, moments and templates**: your own notes, formatted as Markdown while you type, and marked moments next to the transcript, summary templates with checkable action items, saved chat prompts, and export to Markdown, PDF or SRT.
- **External access** (off by default): a read-only MCP server for AI apps such as Claude Desktop, `echodiar://` links, and App Intents on macOS.
- **Meeting detection and calendar triggers** that offer to record and stop when the call ends.
- **A searchable library** with auto-delete, global shortcuts (⌥⌘R, ⌥⌘P) and automatic updates.

More in the [docs](https://echodiar.coprimal.dev/docs.html).

## Install

- **macOS 15+ (Apple Silicon or Intel):** download the `.dmg` from [Releases](https://github.com/Coprimal/EchoDiar/releases/latest) and drag EchoDiar to `/Applications`, or run `brew install --cask coprimal/tap/echodiar` ([Homebrew](https://brew.sh)).
- **Windows 11 (x64, Arm64):** get it from the [Microsoft Store](https://apps.microsoft.com/detail/9N5X564S1F2D?mode=direct).
- **Linux (Ubuntu 22.04+, x86_64 or arm64):** install with apt, then EchoDiar updates through Software Updater:

  ```sh
  sudo wget -qO /etc/apt/keyrings/echodiar-archive-keyring.pgp \
    https://apt.coprimal.dev/echodiar/echodiar-archive-keyring.pgp
  sudo wget -qO /etc/apt/sources.list.d/echodiar.sources \
    https://apt.coprimal.dev/echodiar/echodiar.sources
  sudo apt update && sudo apt install echodiar
  ```

  Another distro? Get the AppImage from [Releases](https://github.com/Coprimal/EchoDiar/releases/latest) (`chmod +x` it and run it; it updates itself). See the [Linux install docs](https://echodiar.coprimal.dev/docs.html#install-linux) and [linux/README.md](linux/README.md).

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

## More apps from Coprimal

[FlyPad](https://flypad.coprimal.dev) · [Histq](https://histq.coprimal.dev) · [Dblore](https://dblore.coprimal.dev) · [Dotlore](https://dotlore.coprimal.dev) · [PopGuy](https://popguy.coprimal.dev) · [Memlore](https://memlore.app) · [Xpense](https://xpense.coprimal.dev) · [LocalChat](https://localchat.coprimal.dev) · [Coding Friend](https://cf.coprimal.dev) · [face-grouper](https://github.com/Coprimal/face-grouper) · [CmdTab](https://github.com/Coprimal/CmdTab) · [SimpleMapper](https://github.com/Coprimal/SimpleMapper) · [OpenDisplay](https://github.com/Coprimal/OpenDisplay) · [FastMoji](https://github.com/Coprimal/FastMoji) · [SegDown](https://github.com/Coprimal/SegDown) · [Quick Clear](https://github.com/Coprimal/quick-clear-chrome)
