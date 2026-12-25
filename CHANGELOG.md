# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [1.12.0] - 2026-12-24

### Added

- Merge a tag into another one, in the tag's menu in Settings > Organize > Tags: its meetings, smart folders and the current library filter move to the other tag, and the tag is deleted ([#12](https://github.com/Coprimal/EchoDiar/issues/12)).
- "Let AI create new tags", a switch in Settings > Organize > Tags, on by default. When off, Organize with AI only picks from your existing tags ([#12](https://github.com/Coprimal/EchoDiar/issues/12)).
- Remembered voices: tick "Remember this voice" when you name a speaker, and later transcriptions fill in the name when the voice clearly matches, with a mark you can confirm or correct. It is opt-in for each person, the voiceprint stays on your computer, and Settings > Transcription > Speakers lists, renames and deletes the remembered voices ([#13](https://github.com/Coprimal/EchoDiar/issues/13)).

### Fixed

- Organize with AI no longer saves placeholder tag names such as `<name>`, or the angle brackets some AI models put around names and titles ([#12](https://github.com/Coprimal/EchoDiar/issues/12)).
- Organize with AI no longer misses tags that an AI model separates with Chinese punctuation ([#12](https://github.com/Coprimal/EchoDiar/issues/12)).

## [1.11.0] - 2026-12-17

### Added

- Folders: nested folders (up to 3 levels), each with an optional description, and smart folders that save a filter. A new Folders tab in the sidebar shows the folder tree with the meetings that are not in a folder below it, by date. Move meetings by drag and drop or from their context menu.
- Tags: library-wide tags with a name, a description and a color, up to 5 per meeting, shown as colored badges on the cards and managed in Settings > Organize.
- A filter next to the search button, by tags, source app, folder and whether a meeting has a summary. It combines with the search and can be saved as a smart folder.
- Organize with AI: after a transcription, EchoDiar can name the meeting, tag it and put it in a folder, with a provider and model you pick in Settings > Organize. Each part has its own switch, all off by default, and "Organize with AI" in a meeting's menu does it on demand.
- A default folder for new meetings, in Settings > Organize > Folders: new recordings and imported audio go into it, unless the AI files meetings for you.
- AI apps connected through MCP can list tags and folders, and filter meetings by tag or folder.
- A guided setup for new users, in its own window: what each AI feature does, on this computer, in the cloud or off, whether data leaves the computer and what it costs, then providers and keys, the built-in models to download and pick, language, recording, calendar, summaries and chat, and first tags and folders. Every step can be skipped, and Settings > General > "Run setup again" opens it later.
- A short "What's new" tour after an update: the window dims around each new feature (folders and smart folders, the library filter, organizing with AI, the default folder, Settings search, the guided setup) with a note, and Back, Next and Skip. It shows once, and not after a fresh install.
- The .deb adds the EchoDiar apt repository, so EchoDiar updates with Software Updater or `apt upgrade` (Linux).

### Changed

- A Settings search result now scrolls to its row and highlights it (macOS); the highlight is stronger and works on every row (Windows and Linux).
- The "Folders" and "No Folder" headers in the sidebar stand out from the date headers.
- EchoDiar for Windows is now available only from the Microsoft Store; the self-signed installer and its update feed are retired (Windows).

## [1.10.0] - 2026-12-15

### Added

- EchoDiar for Linux (x86_64 and arm64), tested on Ubuntu 26.04 LTS with GNOME: the Windows app's features and the same library format, as an AppImage (x86_64, aarch64) that updates itself from a signed feed, or a .deb (amd64, arm64) that you update from the releases page. An optional GNOME helper extension, in Settings > General > GNOME helper, gives EchoDiar meeting window titles and clicks in screen recordings (log out and back in after enabling it). Share is not available on Linux. (Linux)
- The interface in Traditional Chinese (繁體中文), in Settings > General > App language.
- An Import Audio button in the toolbar, beside Record (macOS).
- Delete video in a conversation's menu, for several selected conversations and in Settings > Storage, as on the Mac; before, it was only in the transcript's bar (Windows).
- Import of AIFF audio files (Windows).
- Custom endpoints: extra headers sent with every request, a warning when an API key would travel over plain http, and a hint when the base URL may lack "/v1" (macOS).
- ⇧⌘C for Copy as prompt, in a conversation's Summary tab (macOS).
- The first-run Microphone step shows the input level (macOS).

### Changed

- Global Chat, while Library chat is off: the path to the setting is now text above a short "Open Settings" button, so it is no longer cut off in the sidebar (macOS and Windows).
- The Import Audio button has a file icon instead of an arrow that looked like Back (Windows).
- A local chat model stays loaded between the questions of a conversation, and follow-up questions no longer read the whole transcript again, so they are answered much sooner (Windows).

### Fixed

- The "Download a transcription model" panel no longer stays above the conversations when a cloud engine is the default (Windows).
- The first-run Microphone step says when no microphone could be opened, instead of only "Microphone access is on." (macOS and Windows).

## [1.9.0] - 2026-12-14

### Added

- A Brief summary length, below Concise: only the conclusions and the action items, one line each (macOS and Windows).
- Meeting detection for Tencent Meeting (and VooV Meeting), WeCom, Feishu / Lark and DingTalk, so they can be recorded automatically too (macOS and Windows).
- Calendar events with a Tencent Meeting, VooV Meeting, Feishu, Lark or DingTalk link count as meetings (macOS and Windows).
- Custom prompts: summaries, meeting chat, catch-ups, chat while recording and Library chat can each use your own system prompt, which fully replaces EchoDiar's, set in Settings > AI Settings (macOS and Windows).
- Diagnostic logs: EchoDiar keeps a log of what happens, with the app version, the system and the errors. Settings > Diagnostics shows the app and system details, with "Export logs…" to save a zip you can attach to a GitHub issue, "Show logs folder" and "Report an issue on GitHub". Paths, keys, titles and transcripts are kept out of it; look at the zip before you attach it to a public issue (macOS and Windows).

### Changed

- Concise summaries are shorter: at most 3 key points, one short sentence each (macOS and Windows).

### Fixed

- Screen recording works on Macs whose Intel video encoder refuses constant-quality HEVC: it falls back to an average bit rate (macOS).

## [1.8.5] - 2026-12-13

### Added

- More AI answer languages: 31 in all, including Simplified and Traditional Chinese. On Auto, the language menu of a conversation shows the language it stands for, such as "Auto · 简体中文" (macOS and Windows).
- Live captions show timestamps, like the saved transcript (macOS and Windows).

### Changed

- Transcription Settings and AI Settings link to AI Providers for the provider and model choice, and the duplicate Transcription tab under AI Settings is gone (macOS and Windows).

### Fixed

- Summaries and suggested prompts follow the transcript's language, headings included, also when the transcript has no detected language (Chinese, Simplified or Traditional, Japanese, Korean, Thai, Greek and Hebrew are then recognised by their script); catch-ups too when the recording's language is set ([#8](https://github.com/Coprimal/EchoDiar/issues/8)) (macOS and Windows).

## [1.8.4] - 2026-12-02

### Changed

- The `echodiar.exe` command alias is gone (Windows). `echodiar-mcp.exe` stays.
- No changes on macOS in this version.

### Fixed

- The Microsoft Store accepts the Windows package again: the MCP helper `echodiar-mcp.exe` is an alias of EchoDiar itself instead of a hidden app of its own. MCP client configs copied earlier keep working (Windows).

## [1.8.3] - 2026-12-01

### Added

- Notes format Markdown as you type: headings, bold, italic and strikethrough, inline code and code blocks, lists and task lists, quotes, tables and links. The Markdown marks show only on the line being edited. While typing in Notes, ⌘B, ⌘I and ⌘E (Ctrl+B, Ctrl+I and Ctrl+E on Windows) toggle bold, italic and code, Enter continues a list, clicking a task's box ticks it, and ⌘-click (Ctrl-click on Windows) opens a link. `notes.md` stays plain Markdown (macOS and Windows).

## [1.8.2] - 2026-12-01

### Changed

- The bar that shows while several conversations are selected is a strip under the sidebar header, with a line below it and plain text, instead of a card that looked like an entry. It slides down when it appears and up when it goes (macOS and Windows).
- A grip sits on its own band between the video and the transcript, to show that the split can be dragged (macOS and Windows).

## [1.8.1] - 2026-12-01

### Added

- Live realtime from the recording panel: start a realtime live transcript while recording (macOS and Windows).
- EchoDiar runs on Intel Macs as well as Apple silicon. On Intel the Qwen3 transcription model and MLX are not offered, and the other providers work as before (macOS).

### Changed

- The video pane is black edge to edge, like the recording-off frame, and the notes panel sits edge to edge on the input surface with the scroll bar flush right (macOS and Windows).

### Fixed

- Undo and Redo are in the Edit menu, so ⌘Z and ⇧⌘Z work (macOS).
- The transcript starts a clear gap below the moments chips, also while it is scrolled (macOS).
- The realtime offer stays available when a recording has no live transcript (macOS and Windows).

## [1.8.0] - 2026-11-30

### Added

- Offline mode (macOS and Windows): one switch that blocks every network use except the local machine. Cloud and CLI AI providers are unavailable while it is on, and the toolbar shows an "Offline" badge you can click to change it in Settings.
- Model downloads resume where they stopped after an interruption or a restart (macOS and Windows).
- Vocabulary in Settings > Transcription: names and terms the transcription should spell correctly, used by Whisper, by the respelling pass and by the AI summaries (macOS and Windows).
- Import Audio…: transcribe an existing audio file as a new conversation (macOS and Windows).
- Search is typo-tolerant, with a find bar in the transcript and a search field in the AI panel (macOS); the AI panel has a search button on Windows.
- Meeting detection reads the title of a browser tab, so Google Meet, Teams and Zoom calls in a browser are recognised by name (macOS and Windows).
- Speaker names from call apps: when the call app shows who is speaking, those names label the speakers (macOS).
- Faster local chat: the local model reuses the start of the conversation between questions instead of reading it again (macOS).
- Notes can sit in a panel instead of a tab: a Notes button in the AI panel header shows it under the Summary/Chat panel (beside it when the panes are stacked). It is resizable, the size and state are remembered, and Settings > General > Notes position switches back to the tab (macOS and Windows).
- Moments show as chips above the live transcript while recording: click one to scroll the captions to it, right-click to rename or delete (macOS and Windows).
- Install with Homebrew: `brew install --cask coprimal/tap/echodiar` (macOS).
- Screen recording, in Beta (Windows). Turn on "Record the screen too (Beta)" in the menu next to Record (off by default), and Record (Ctrl+R) first asks what to record, right on the screen: Entire screen, Window or Portion of the screen; Esc cancels. Windows draws its yellow border around what is captured, and an outline marks a portion. During a recording, the screen button in the toolbar, the floating indicator and the tray menu turn the screen on and off, with a black "Screen recording off" picture in the video where it was off. "No system audio" and "Transcribe this recording" work as on macOS. Key presses are not available on Windows.
- A camera bubble and click highlights for screen recordings (Windows): a round camera picture you can drag, drawn into the video and hidden from other apps' screen captures and shares, with "Blur background" (on by default) done on the PC by a bundled model, so nothing leaves the device. "Highlight clicks" marks mouse clicks.
- Settings > Recording > Screen: frame rate (15, 20, 30 or 60 fps; 60 asks first), quality (Smaller, Balanced or Sharper), cursor, clicks, camera bubble, blur and "Transcribe screen recordings"; and Settings > Recording > Microphone > "Tray icon while recording": the icon only, the elapsed time or the file size (the default), as the tray icon's tooltip and the first line of its menu (Windows).
- The Transcript tab plays the video beside the transcript in sync with the sound, with Show video and Hide video, "Export video…" (both, the microphone, the system audio or no sound) and "Delete video…". Videos are HEVC when the PC can record and play it, otherwise H.264 (Windows).
- Cards show a video badge and a size tint, and a running recording shows its live size and a "screen recorded" mark; the recording says why when the video stops early (window closed, low disk space, write error) or when camera access is off or blur is not available (Windows).
- The AI panel and the recording's Catch-up | Chat panel collapse beside the transcript (under it with Stack Panes) to a narrow rail, by their header's last button or by dragging the divider toward them; the rail's buttons open a tab, and Chat, Summarize and Catch up open the panel again (macOS and Windows).
- Summary templates: General, One-on-one, Standup, Interview, Sales call and Lecture, plus your own (a name and instructions) in Settings > AI Settings > Summary, with a template picker next to Summarize. Each summary version records its template, and the version menu shows it ("Custom" when the template no longer exists).
- Action items in new General summaries show as checkboxes. Ticking one is saved per summary version, and the conversation's own chat sees the ticked items (Global Chat does not).
- An AI title: after the first summary, a conversation that still has its default title gets a title written by the AI, with the provider that wrote the summary (not with the built-in on-device models).
- Saved prompts as chips above the chat box: Follow-up email, Recap for absentees and Next meeting agenda, plus your own in Settings > AI Settings > Chat > Saved prompts. Global Chat shows clickable example questions.
- Export from a conversation's right-click menu: Export > Markdown..., PDF... and Subtitles (SRT)..., and Share... (a Markdown file). Markdown and Share include your Notes and Moments; PDF and SRT do not.
- A Notes tab, during the recording and in the conversation, saved automatically. The next summary takes the notes into account as context (the transcript stays the source of truth); long notes are shortened to fit the model.
- Mark moment (Option+Command+K on macOS, Ctrl+Alt+K on Windows; global, can be changed or turned off in Settings > Shortcuts), also as a button on the recording page and in the floating indicator, and while paused. Moments show as chips above the transcript: click to play from there, right-click to rename or delete.
- Calendar attendees: a recording started from or linked to a calendar event keeps the display names of the invitees (never email addresses, at most 20). On macOS your own name is left out; on Windows the calendar does not say which invitee you are, so your own name may appear. Summaries and the conversation's chat get an "Invited:" line.
- Settings > External access: "Allow AI apps to read your library (MCP)", off by default. A read-only MCP server with tools to list conversations, search, get a transcript, a summary, and notes and moments. "Copy config for Claude Desktop" copies the config for the echodiar-mcp helper.
- URL scheme: echodiar://open?id=<conversation id> always works; echodiar://record/start, record/stop and record/toggle work only while "URL commands can start and stop recording" is on (off by default).
- App Intents (macOS): Start Recording, Stop Recording and Mark moment in Shortcuts and Spotlight/Siri. They are not affected by the URL commands switch.

### Changed

- Panel headers sit inside the cards, and the video, transcript and controls share one card. Header menus and buttons are as tall as the tabs track, and the panel header and bar controls are smaller (Windows).
- New General summaries write action items as `- [ ]` task lines.
- Summaries include your notes, and summaries and the conversation's chat (also Copy as prompt) include the calendar invitees' names, so both reach the AI provider you choose, also a cloud provider.
- The recording panel's header keeps Catch-up | Chat and its extra buttons in an overflow menu when it gets narrow (Windows).
- Settings sidebar uses the same flat panel and search field as the conversations sidebar, and permission descriptions use the small secondary style (macOS).
- A slightly larger, sharper EchoDiar logo at the start of the toolbar (macOS).

### Fixed

- Whisper's invented subtitle-credit lines (such as "Subtitles by ...") are dropped in more languages (macOS and Windows).
- You can select text across several lines in summaries, catch-ups and chat answers (macOS).
- At its narrowest, the AI panel header moves New chat, language and history into a ⋮ menu (macOS and Windows).
- Catch-up headings are written in the language of the answer.
- Settings > Transcription and Diarization models list the System tier first (macOS).
- The calendar permission text now says that attendee names reach summaries and chat (macOS).
- Settings pages no longer run past a maximized window (Windows).

## [1.7.1] - 2026-11-25

### Added

- The History panels of the AI chat search earlier chats by title and content.
- Tooltips on the icon-only tabs of the AI panel and the recording tabs (macOS).

### Changed

- Panel headers sit inside the cards, and the video, transcript and controls share one card. Header menus and buttons are as tall as the tabs track, and the panel header and bar controls are smaller (macOS).

### Fixed

- The transcript keeps responsive scrolling for mouse-wheel scrolls (macOS).

## [1.7.0] - 2026-11-25

### Added

- A conversation opens in two columns: the transcript beside the summary, chat and notes, with a draggable divider, or stacked on top of each other. Panel headers are compact and sit outside the cards on one row, and the transcript bar is smaller. A new Catch-up tab is part of the right-hand panel.
- The sidebar has a header with two tabs: Conversations and Global Chat (the chat across the whole library).
- macOS: screen recording. The chevron next to Record opens a small popover that stays open while you change options (Screen, System audio, Language) and closes on a click outside it or on Esc. Turn on "Record the screen too" (it asks for Screen Recording access the first time) and Record (⌘R) first asks what to record: Entire screen, Window or Portion of the screen. With several displays, the entire screen and a window are picked right on the screen (a camera pointer highlights the display or window under it; click to pick); for a portion, drag a rectangle on any screen. Esc cancels, and the recording starts at the pick. An outline marks what is recorded and follows a recorded window, also to another display. During a recording, the screen button in the record capsule (filled red while the screen is recorded; also in the floating indicator and the menu bar menu) turns the screen on and off as often as you like; turning it on asks what to record again. The video is one small HEVC file in the conversation's folder, on the same time line as the audio, and pauses with it; it covers the whole recording, with a black "Screen recording off" picture where the screen was not recorded. Recordings started from the calendar or a detected meeting start without the screen. If the video stops (low disk space, an error), the audio goes on and the recording says why.
- macOS: "Transcribe this recording" in the options popover is the same switch as "Transcribe screen recordings" in Settings > Recording > Screen. When it is off, the recording keeps its picture and sound but is not transcribed automatically, live or after Stop ("screen only"), and it stays off for later screen recordings until you turn it back on; "Transcribe" makes a transcript later. Recordings without a transcript are never deleted automatically.
- macOS: Settings > Recording > Screen: frame rate (15, 20, 30 or 60 fps; 60 asks first), quality (Smaller, Balanced or Sharper), show the cursor, highlight clicks, camera bubble, key presses and "Show all keys". For a meeting window on a Retina MacBook display, Smaller, Balanced and Sharper take about 2.4, 4.9 and 8.4 MB per minute at 15 fps, and 60 fps about 13 MB per minute; scrolling text takes more (about 16 MB per minute at 15 fps). The macOS Screenshot app records the same meeting window about 38 times larger than Balanced at 15 fps.
- macOS: a camera bubble and key presses for screen recordings, window recordings included: a round camera picture you can move, and the shortcuts you press at the bottom left of the screen, both recorded into the video. "Camera bubble" and "Key presses" are in the options popover (enabled while "Record the screen too" is on) and in Settings > Recording > Screen; during a recording, a camera bubble button next to the screen button shows or hides the bubble (enabled while the screen is recorded). "Blur background" (on by default) blurs everything behind you in the bubble; it is done on the Mac (Vision person segmentation) and no camera frame is stored or logged. With "Show all keys" off, only shortcuts with ⌘ or ⌃, and Option with special keys (arrows, Delete, Return, Tab, Esc, function keys, ...), are shown. Key presses are only drawn into the picture, never logged. Camera and Input Monitoring are asked for only when you turn their option on, and Settings > Recording > Screen > Permissions shows the state of each permission.
- macOS: the Transcript tab plays the video beside the transcript, in sync with the sound. A layout menu in the bottom bar puts the video on the left, on top, or hides it, the split between video and transcript can be dragged, a click on the video plays or pauses, and a click on a line's time seeks both. Where an older video started late or stopped early, the pane says "No screen recording at this point".
- macOS: "Export video…" saves the video as one MP4 with both channels, the microphone, the system audio or no sound, without re-encoding the picture.
- macOS: "Delete video…" for one or several conversations and in the Transcript tab, "Delete all video…" in Settings > Storage, and a Video row in the storage usage.
- macOS: cards in the library show a video badge, and the size on a card's second row is tinted by size (under 50 MB plain, 50 to 200 MB yellow, 200 MB to 1 GB orange, 1 GB or more red); a running recording shows its live size on its card and in its header. While a recording runs, the menu bar item can show the icon only, the elapsed time or the file size (the default), tinted the same way (Settings > Recording > Microphone > "Menu bar while recording").
- Windows: Settings > Storage shows the size of video files and has the three auto-delete modes. Windows does not record the screen yet.

### Changed

- Auto-delete has three modes: "Video only" (keeps audio, transcript, summary and chat), "Audio and video" (keeps transcript, summary and chat) and "Whole conversation". The former "Audio only" mode is now "Audio and video" and also deletes the video. With auto-delete on, switching to a mode that deletes more asks first.
- Deleting the audio or the transcripts never removes a video: a conversation with video but no audio keeps its folder and its video. "Delete transcripts" on a conversation with neither audio nor video still moves the whole conversation to the Trash (the Recycle Bin on Windows), as before.
- Windows: details it does not know in a recording's files, such as the video's settings and the "no transcript" mark written by the Mac app, are kept when it rewrites them.
- Going back to 1.6.1 or earlier: it reads "Video only" as "Audio only" and deletes the audio (to the Trash or the Recycle Bin); its "Delete transcripts" moves a conversation that has video but no audio to the Trash as a whole; and it does not know the "no transcript" mark of "screen only" recordings, so it could transcribe one.

### Fixed

- The screen and camera icons in the toolbar are dimmed while their buttons are disabled.
- Windows: Esc closes the sidebar search without the filter coming back, and the speaker chips fit the transcript column instead of being cut off.
- macOS: a recording no longer loses up to a second of silence at each pause and stop: the audio is filled with silence up to that moment, so the pause times and the video stay in step.

## [1.6.1] - 2026-11-23

### Added

- Catch-up: the newest catch-up is on top, and a search field filters the catch-ups and highlights the matches.
- Catch-up: the text of a catch-up card can be selected and copied (macOS).

### Fixed

- A transcript shows no play links when its audio is missing, and the app notices audio deleted outside the app.
- macOS: only one EchoDiar can run at a time, so prompts (such as permission requests) are no longer shown twice.

## [1.6.0] - 2026-11-21

### Added

- Library: conversations are in sections (Today, Previous 3 days, Last 7 days, Last 30 days, Older) and shown one page at a time, with a page bar at the bottom ("1–100 of 742"). Set "Entries per page" (50, 100, 200 or 500; 100 by default) in Settings > General > Library.
- A sidebar button hides or shows the library's sidebar. macOS: also View > Hide Sidebar (⌘B).
- Settings has its own search field.
- While recording, the live transcript sits next to a panel with two tabs, Catch-up and Chat. The panel's model menu picks the model for catch-ups and live chat, next to the language of summaries and answers. Catch-ups are listed oldest first. When the recording ends, the conversation opens on the matching tab (Catch-up opens Summary).
- Chat while recording, on the catch-up provider (on-device models can't be used until Stop). Its questions and answers are saved in the conversation's chat, marked "Live".
- Concise or Full length for summaries, chat answers, and catch-ups (with the chat while recording), each set in its tab of Settings > AI Settings. Concise, the default, asks for a few short bullets or sentences and keeps every decision and action item of a summary; Full keeps the previous length.

### Changed

- Library: search moved from the header to a field at the top of the sidebar; ⌘F (Ctrl+F on Windows) puts the cursor in it.
- A catch-up sums up only what is new since the last one, in more detail: what happened, in order with [mm:ss] times, what is happening right now, and new decisions, action items and open questions. "Re-summarize from the start each time" still makes every catch-up cover the whole meeting.
- Chats with providers that cache prompts, such as Anthropic, answer follow-up questions faster and for less.

## [1.5.6] - 2026-11-18

### Changed

- EchoDiar moved to Coprimal: source at github.com/Coprimal/EchoDiar, website and update feeds at echodiar.coprimal.dev. Older versions keep updating through the old addresses.

## [1.5.5] - 2026-11-18

### Added

- The mic follows the system mute: when the microphone is muted or its input volume is 0 in the system settings, EchoDiar records silence on the mic channel, and the mute button does nothing until the system unmutes it. A muted mic shows in yellow on the recording card and the floating pill.

## [1.5.4] - 2026-11-16

### Added

- macOS: when a new version is available, the menu bar icon gets a small green download badge, and its "Update Available…" item reads "Update to EchoDiar <version>…".

### Changed

- No changes on Windows in this version.

## [1.5.3] - 2026-11-09

### Added

- You can stop a transcription that is running; the conversation keeps what was transcribed so far.
- Library: press Delete to remove the selected conversation, and use the arrow keys to move through the list.

### Changed

- The microphone and system level meters sit on one row while recording.
- macOS: the menu bar waveform turns green while transcribing, tinted to match the menu bar's appearance.

### Fixed

- macOS: lower CPU use while recording, since the level meters are now drawn with Core Animation and the Apple Intelligence check is cached.
- Windows: pressing Space after moving with the arrow keys plays the selected conversation.

## [1.5.2] - 2026-11-06

### Changed

- The library's list of conversations sits on a panel with the same background as the detail's, and the entries on it are a step lighter so they stand out.
- macOS: the sidebar's scrollbar is thin and shows only while scrolling, instead of the wide always-visible one that mice bring.
- macOS: less empty space between the toolbar and the panels, in the library and in Settings.

## [1.5.1] - 2026-11-06

### Changed

- Settings are reorganised. "AI Providers" holds the local models (language, transcription, diarization, embedding), the cloud providers with their API keys, and the command-line tools. "AI Settings" picks what to use for chat, summaries, catch-up, transcription and library chat. Calendar has its own page, and Transcription is one page without sub-tabs.
- Chat and summaries each have their own default AI provider and model. Your current choice is kept for both.
- The Catch-ups bar stays pinned at the bottom of the Summary tab: a long summary no longer pushes it out of view, and expanding it splits the tab in two.
- Settings > Storage says that uninstalling EchoDiar keeps its data folder, and how to remove everything.
- Windows: only the EchoDiar data folder (%LOCALAPPDATA%\EchoDiar) is written outside the app package; other app data is removed at uninstall, as for any Store app.
- Windows: the default transcription engine is listed first.

### Fixed

- "Stop when the event ends" no longer stops a meeting that runs over while people are still talking: it asks only once the event is over and the recording has been silent for 1 min.
- The catch-up model row shows in Settings when the catch-up provider is Automatic.

## [1.5.0] - 2026-11-05

### Added

- An API Keys section in Settings holds every provider key in one place, with Test and a link to get a key. Custom OpenAI-compatible endpoints are set up there too.
- Four new cloud transcription providers: xAI, Speechmatics, Soniox and Gladia.
- Live transcript with a cloud engine: while recording, the live transcript can come from a local model (free and display only: the saved transcript still comes from the cloud after Stop) or from the provider's realtime stream (ElevenLabs, Deepgram, AssemblyAI, OpenAI, xAI, Speechmatics, Soniox or Gladia). Realtime costs money, with two live connections for the whole recording on top of the transcription after Stop, and it asks before it sends audio to a host you have not confirmed yet.
- "Use the realtime result as the transcript" saves the streamed transcript instead of uploading the recording again after Stop. Only the parts missed while the connection was down are sent after Stop.

### Changed

- A provider is available as soon as its key is saved; the on/off switches are gone. The Transcription model tab lists the speech-to-text APIs first, marks each provider with a saved key, and its API key button opens that provider in API Keys.

### Fixed

- Speakers keep their labels when a long recording is uploaded to a cloud provider in parts.
- A realtime-only model set as the transcription model now shows a warning, and transcription after Stop asks to pick another model instead of failing.
- An installed model could rarely show as not installed when it was checked from several places at once. (Windows)

## [1.4.0] - 2026-11-03

### Added

- Catch up while recording: a "Catch up" button summarizes the meeting so far from the live captions, mostly the last 5 minutes by default, or from the start with a new setting. Each catch-up shows as a card during the recording and is saved with the conversation, then listed read-only under "Catch-ups" in the Summary tab. It only uses a provider outside the app, set in Settings > AI > Catch-up, and says when data leaves the computer.
- Name a recording while it is recording, and edit the name at any time. The title is suggested from the calendar event that overlaps the recording.
- A notification when the meeting seems to end, with "Stop now" and "Keep recording"; it can be turned off in the recording settings.
- A summary, a chat and a transcription can run on different conversations at the same time, each with its own Stop button and activity badge in the sidebar. Cloud transcriptions also run in parallel.
- Transcript text can be selected across several messages, and live captions can be copied.
- The transcript bar shows the position and the total duration next to the media track, and has a Summarize button next to Re-transcribe.
- The menu bar and tray icon keep the logo while transcribing and show a small badge at the bottom right.

### Changed

- Stopping a job now stops only that job, not every running job.

### Fixed

- The active transcript line, the "play from here" menu and live selection work correctly in the Windows transcript. (Windows)

## [1.3.0] - 2026-10-30

### Added

- Live transcript with Apple Speech on macOS 26 and later: the transcript shows while recording and the recording is transcribed after Stop. (macOS)
- The live transcript shows the words still being decoded in grey, and says how many seconds it is behind when decoding falls behind.
- Pressing Record opens and selects the new recording at once.
- Models provided by the operating system are grouped under "System" in the Models settings.
- A two-row window header: the title bar on top, the toolbar below. (Windows)

### Changed

- The live transcript appears sooner: shorter chunks and earlier partial text.

### Fixed

- The live transcript shows one line per decoded chunk, no lines with only punctuation, and no lone "Merci" invented while others speak.
- Recording with Bluetooth headphones such as AirPods no longer switches them to their low-quality hands-free mode.
- The floating recording indicator is centred again. (Windows)

## [1.2.0] - 2026-10-29

### Added

- EchoDiar for Windows 11 (x64 and Arm64): a native app that records the microphone and system audio, transcribes on your PC with live transcription while recording, and keeps the same conversation library, AI panel and chat, Calendar page, floating recording indicator, tray icon and settings as the macOS app, in the same five languages. It reads and writes the same library format as the macOS app, installs with App Installer and updates itself. (Windows)

### Fixed

- Clicking a conversation in the list selects it at once and shows a loading pane until the conversation has loaded. (macOS)

## [1.1.0] - 2026-10-24

### Added

- Calendar triggers (Settings > Recording > Calendar), with any account added to macOS Calendar (iCloud, Google, Outlook/Exchange, CalDAV) and the optional Calendars permission. "When a meeting starts": Off, Ask (default: the floating indicator offers Record, Join or Not now), Wait for the call (records the meeting app as soon as the call starts) or Record at start (records all system audio and the microphone at the start time). Automatic modes start without asking only for events you organize, accepted or answered Maybe to, and events without invitees in the EchoDiar calendar or a calendar On My Mac; other events ask. Choose the calendars to watch, keep only events with a meeting link (Zoom, Google Meet, Microsoft Teams, Webex), and stop when the event ends plus a few minutes (10 by default, asked with a countdown). Works while EchoDiar runs, so Launch at login is recommended.
- A recording started from a calendar event is named after the event.
- A Calendar page (toolbar button next to Settings) lists the meetings of the next 7 days, updated automatically, with Join, Record and Skip, and the menu bar menu lists upcoming meetings.
- Create your own meetings from the Calendar page with "New Event…": title, date, start and end, an optional meeting link and Repeat (None, Daily, Weekdays, Weekly or Monthly, ending never or on a date). They go to an "EchoDiar" calendar (On My Mac when available, otherwise your default account, e.g. iCloud, which syncs those events like any other). "Edit…" changes or deletes them; for a repeating event, choose "This Event Only" or "This and Future Events" (only the latter when Repeat or End Repeat changed). Events in the EchoDiar calendar count even without a meeting link, and follow the same "When a meeting starts" mode.
- Settings > Transcription > General > "Remember last record language" (off by default): the language picked in the Record button's menu before recording is kept for the next recordings instead of the default language.
- Mute the microphone while recording: a mute button in the recording controls (also in the recording's context menu, the floating indicator and the menu bar menu) releases the microphone and writes silence on its channel, so the two channels stay in sync.
- The menu bar icon shows the state on the logo: a red dot while recording and an orange pause badge while paused.
- App language: Settings > General > "App language" switches the interface between English, Vietnamese, French, Spanish and Simplified Chinese (relaunch to apply).
- A welcome pane with the new logo whenever no conversation is selected, with an invitation to make your first recording when the library is empty.

### Changed

- The window has a single layout: the conversation list with the conversation beside it, replacing the compact layout.
- New app icon.
- Buttons in Settings and on the Calendar page are capsule-shaped.

### Fixed

- Whisper no longer invents text such as "Thank you" or "Merci" when the microphone is silent: speech is detected before a window is transcribed.
- Live transcription shows lines sooner: a chunk closes at a short pause once it is a few seconds long, and is cut after 12 seconds at most.

## [1.0.2] - 2026-10-21

### Added

- Transcribing a conversation again keeps the earlier transcripts as versions, which you can switch between from the transcript's versions menu.
- One-click update: once an update has downloaded in the background, a green Update button in the toolbar and an "Install Update and Relaunch" menu item install it and relaunch the app without any dialog. Both are hidden or disabled while recording.
- Check for Updates in the app menu.

### Fixed

- The pointer cursor now shows over the whole transcript line, not only its text.
- A bottom bar menu keeps its hover look while it is open.

## [1.0.1] - 2026-10-21

### Added

- Settings > General > Floating indicator > "Show it in screenshots and screen recordings": lets screenshots, screen recordings and screen sharing capture the floating indicator. Off by default, so the indicator stays out of them as before.

## [1.0.0] - 2026-10-21

### Added

- Record one meeting app (Google Meet in a browser, Teams, Zoom, ...) or all system audio, together with your microphone, on separate channels of the same file. Pause and resume, live level meters, and a menu bar icon that shows the recording state.
- Recordings are compressed to AAC after each session; the original is deleted only after the compressed file is checked (with "Delete audio after transcription", the uncompressed audio goes to the Trash instead). A recording interrupted by a crash is recovered and kept.
- A conversation library grouped by day, with rename, Reveal in Finder, delete to the Trash and size on disk, plus search (⌘F) over titles and transcripts.
- On-device transcription with WhisperKit, Parakeet, Qwen3-ASR or Apple Speech, with optional speaker separation (diarization) of the meeting audio ("Tell speakers apart", off by default: the meeting audio is then one speaker). A recording is transcribed from its uncompressed audio, then compressed. English, French and Vietnamese come first in every language menu. Models are downloaded only when you choose them.
- Transcribe while recording (on by default, Settings > Transcription): with WhisperKit or Parakeet, each channel's speech is transcribed as it comes, the live captions come from the same model, and the transcript is ready seconds after Stop instead of minutes. Other engines transcribe the whole recording after Stop. The model's memory is freed while a recording stays paused (after 2 minutes by default).
- A transcript view with playback: click a line to hear it.
- Optional cloud transcription with OpenAI-compatible services, ElevenLabs, Gemini, Deepgram and AssemblyAI. Audio is sent only after you agree for each destination, and API keys are stored in the Keychain.
- AI summaries and chat about a conversation, with Apple's on-device Foundation Models, local MLX models, local servers (LM Studio, Ollama, Jan, ...), cloud providers (OpenAI, Anthropic, Gemini, Mistral, OpenRouter, ...) or coding CLIs (Claude, Codex, OpenCode, Gemini). Answers cite timestamps that jump to that moment in the recording.
- Copy as prompt: copies the transcript and your question, ready to paste into any AI tool.
- Meeting detection that offers to record when a call starts (or starts on its own for the apps you choose), a floating recording indicator (small, medium or large) that can follow the meeting window, and auto-stop when the meeting ends.
- Storage settings that delete old recordings automatically (the whole conversation or only its audio).
- Global shortcuts to start and stop recording (⌥⌘R by default) and to pause and resume it (⌥⌘P by default).
- First-run onboarding with a consent reminder, the microphone prompt and a system audio test.
- Automatic update checks in the background; "Check for Updates…" in the menu bar menu.
- Ask across conversations (opt-in, Settings › RAG): ask about all your transcribed conversations from the sparkles button in the toolbar; answers cite the conversation and the moment, and a click opens it at that time. Conversations are indexed in the background on this Mac by default (Qwen3-Embedding, multilingual-e5, bge-m3 or Apple's built-in model), or with an embedding API after you agree for each destination; indexing pauses while recording.
