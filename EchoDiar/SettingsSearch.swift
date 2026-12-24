import EchoCore
import SwiftUI

/// A Settings row or group the search can find: its label as shown in the form, words users may type instead, and
/// where it lives (the sidebar section and, for sections with inner tabs, the raw id of that tab).
struct SettingsSearchItem: Identifiable {
    let title: LocalizedStringResource
    var keywords: [String] = []
    let tab: SettingsTab
    var subTab: String?
    /// The group of AI Providers › Local AI the row is in.
    var localAIGroup: LocalAIGroup?
    /// False for a row its section hides for now: never matched.
    var isShown = true
    /// The key of the row to scroll to and highlight (`AppModel.settingsHighlight`), for a row that is not always built
    /// (in a collapsed group); nil = the title's key.
    var anchor: String?

    var id: String { "\(tab)/\(subTab ?? "-")/\(title.key)" }

    /// True when `term` (trimmed, not empty) is in the title, a keyword, the section title or the inner tab title, or
    /// each of its words is, in any order (`SearchText.matches`); a word may be a typo away when `typos`.
    func matches(_ term: String, typos: Bool = false) -> Bool {
        let term = term.trimmingCharacters(in: .whitespacesAndNewlines)
        guard isShown, !term.isEmpty else { return false }
        let texts = [String(localized: title), String(localized: tab.label.title), subTabTitle].compactMap { $0 } + keywords
        return SearchText.matches(term, in: texts, typos: typos)
    }

    /// The rows matching `term`, with typos only when none matches without them (`SearchText.filter`).
    @MainActor static func matching(_ term: String) -> [SettingsSearchItem] {
        SearchText.filter(all, term) { $0.matches(term, typos: $1) }
    }

    /// "Recording › Auto-stop › Stop when the app is quiet for", with the inner tab in between when there is one and it
    /// is not the title itself; the section alone ("Calendar") when the title is the section's, in a section without tabs.
    var path: String {
        let tabTitle = String(localized: tab.label.title)
        let title = String(localized: title)
        let subTab = subTabTitle == title ? nil : subTabTitle
        let shown = subTabTitle == nil && title == tabTitle ? nil : title
        return [tabTitle, subTab, shown].compactMap { $0 }.joined(separator: " › ")
    }

    /// The title of the inner tab `subTab`, as the toolbar shows it.
    var subTabTitle: String? {
        guard let subTab, let title = tab.subTabs.first(where: { $0.id == subTab })?.title else { return nil }
        return String(localized: title)
    }

    /// Every searchable row, in the order of the sidebar and of each section's tabs.
    @MainActor static let all: [SettingsSearchItem] = [
        // General
        .init(title: "Launch at login", keywords: ["startup", "login item", "open at login"], tab: .general),
        .init(title: "App language", keywords: ["language", "locale", "interface", "relaunch"], tab: .general),
        .init(title: "Offline mode", keywords: ["offline", "network", "internet", "airplane", "no connection", "privacy"],
              tab: .general),
        .init(title: "Show floating indicator while recording", keywords: ["pill", "overlay", "floating"], tab: .general),
        .init(title: "Hide it while an EchoDiar window is in front",
              keywords: ["floating indicator", "pill", "hide"], tab: .general),
        .init(title: "Indicator size", keywords: ["floating indicator", "pill", "small", "medium", "large"],
              tab: .general),
        .init(title: "Delete conversations without confirmation", keywords: ["confirm", "trash", "library"], tab: .general),
        .init(title: "Entries per page", keywords: ["page", "pagination", "sidebar", "list", "library"], tab: .general),
        .init(title: "Notes position", keywords: ["notes", "panel", "tab", "layout"], tab: .general),
        .init(title: "Copy consent message", keywords: ["consent", "privacy", "tell people"], tab: .general),
        .init(title: "Run setup again", keywords: ["permissions", "welcome", "setup", "wizard"], tab: .general),

        // Recording
        .init(title: "Microphone", keywords: ["input device", "mic", "audio input"], tab: .recording, subTab: "microphone"),
        .init(title: "When the microphone disconnects", keywords: ["unplug", "headphones", "route change"],
              tab: .recording, subTab: "microphone"),
        .init(title: "Menu bar while recording",
              keywords: ["status item", "menu bar", "elapsed time", "timer", "file size", "icon"],
              tab: .recording, subTab: "microphone"),
        .init(title: "Detect meetings", keywords: ["auto record", "meeting apps"] + MeetingApps.known.map(\.name),
              tab: .recording, subTab: "meetings"),
        .init(title: "Attach the indicator to the meeting window", keywords: ["pill", "anchor", "accessibility"],
              tab: .recording, subTab: "meetings"),
        .init(title: "Web meetings in a browser",
              keywords: ["meet", "teams", "zoom", "browser", "web", "accessibility"]
              + WebMeetingService.allCases.map(\.displayName),
              tab: .recording, subTab: "meetings"),
        .init(title: "Name speakers from Zoom, Teams and Meet",
              keywords: ["speaker names", "participants", "call", "accessibility"],
              tab: .recording, subTab: "meetings", isShown: CallAppMarkers.anyShipped),
        .init(title: "Stop when the app is quiet for", keywords: ["auto-stop", "inactive", "idle"],
              tab: .recording, subTab: "autoStop"),
        .init(title: "Stop when the call seems over for", keywords: ["auto-stop", "call ended", "hang up"],
              tab: .recording, subTab: "autoStop"),
        .init(title: "Stop after silence of", keywords: ["auto-stop", "quiet", "silent"],
              tab: .recording, subTab: "autoStop"),
        .init(title: "Stop after a recording length of", keywords: ["auto-stop", "maximum duration", "time limit"],
              tab: .recording, subTab: "autoStop"),
        .init(title: "Notify when a meeting seems to end",
              keywords: ["auto-stop", "notification", "alert", "banner", "meeting end"],
              tab: .recording, subTab: "autoStop"),
        .init(title: "Transcribe automatically", keywords: ["auto transcribe", "after stop"],
              tab: .recording, subTab: "afterRecording"),
        .init(title: "Tell speakers apart", keywords: ["diarization", "speakers", "who spoke"],
              tab: .recording, subTab: "afterRecording"),
        .init(title: "Number of other speakers", keywords: ["speaker count", "diarization", "people"],
              tab: .recording, subTab: "afterRecording"),
        .init(title: "Wait when the Mac is hot or in Low Power Mode", keywords: ["battery", "thermal", "defer"],
              tab: .recording, subTab: "afterRecording"),
        .init(title: "Frame rate", keywords: ["fps", "frames per second", "60 fps", "video", "screen recording"],
              tab: .recording, subTab: "screen"),
        .init(title: "Quality", keywords: ["video quality", "file size", "MB", "smaller", "balanced", "sharper",
                                          "screen recording"],
              tab: .recording, subTab: "screen"),
        .init(title: "Transcribe screen recordings", keywords: ["screen only", "video", "no transcript"],
              tab: .recording, subTab: "screen"),
        .init(title: "Show the cursor", keywords: ["pointer", "mouse", "video", "screen recording"],
              tab: .recording, subTab: "screen"),
        .init(title: "Highlight clicks", keywords: ["mouse clicks", "pointer", "video", "screen recording"],
              tab: .recording, subTab: "screen"),
        .init(title: "Camera bubble", keywords: ["webcam", "camera", "face", "overlay", "video"],
              tab: .recording, subTab: "screen"),
        .init(title: "Blur background", keywords: ["blur", "background", "portrait", "camera"],
              tab: .recording, subTab: "screen"),
        .init(title: "Key presses", keywords: ["keystrokes", "keyboard", "shortcuts", "input monitoring", "overlay"],
              tab: .recording, subTab: "screen"),
        .init(title: "Show all keys", keywords: ["keystrokes", "typing", "keyboard", "key presses"],
              tab: .recording, subTab: "screen"),
        .init(title: "Screen Recording", keywords: ["screen recording permission", "permission", "privacy", "access",
                                                    "allow", "screen capture"],
              tab: .recording, subTab: "screen"),
        .init(title: "Camera", keywords: ["camera permission", "permission", "privacy", "access", "allow", "webcam"],
              tab: .recording, subTab: "screen"),
        .init(title: "Input Monitoring", keywords: ["input monitoring permission", "permission", "privacy", "access",
                                                    "allow", "keystrokes", "key presses"],
              tab: .recording, subTab: "screen"),

        // Calendar
        .init(title: "Calendar", keywords: ["calendar access", "iCloud", "Google", "Outlook", "Exchange", "events",
                                            "schedule", "privacy"],
              tab: .calendar),
        .init(title: "When a meeting starts",
              keywords: ["calendar", "auto record", "event", "schedule", "wait for the call", "record at start"],
              tab: .calendar),
        .init(title: "Watched calendars", keywords: ["calendar", "iCloud", "Google", "Outlook", "Exchange", "account"],
              tab: .calendar),
        .init(title: "Only events with a meeting link",
              keywords: [
                  "calendar", "event", "Zoom", "Google Meet", "Microsoft Teams", "Webex", "Tencent Meeting", "VooV Meeting",
                  "Feishu", "Lark", "DingTalk", "link",
              ],
              tab: .calendar),
        .init(title: "Stop when the event ends", keywords: ["calendar", "auto-stop", "event end", "meeting end"],
              tab: .calendar),

        // Transcription
        .init(title: "Default language", keywords: ["language", "English", "French", "Vietnamese"],
              tab: .transcription),
        .init(title: "Remember last record language",
              keywords: ["language", "remember", "last", "record", "chevron", "menu"],
              tab: .transcription),
        .init(title: "Transcribe while recording",
              keywords: ["live transcript", "captions", "real-time", "subtitles", "WhisperKit", "Parakeet", "Apple Speech"],
              tab: .transcription),
        .init(title: "Free unused models after", keywords: ["memory", "RAM", "idle", "unload", "pause"],
              tab: .transcription),
        .init(title: "Delete audio after transcription", keywords: ["remove audio", "trash", "save space"],
              tab: .transcription),
        .init(title: "Default transcription model",
              keywords: ["default engine", "Whisper", "Parakeet", "Apple Speech", "cloud", "speech to text"]
              + speechToTextNames, tab: .transcription),
        .init(title: "While recording",
              keywords: ["live transcript", "cloud live", "realtime", "real-time", "streaming", "captions"]
              + realtimeNames, tab: .transcription),
        .init(title: "Live with a local model",
              keywords: ["live transcript", "cloud live", "while recording", "WhisperKit", "Parakeet", "live model"],
              tab: .transcription),
        .init(title: "Live with \("…") realtime",
              keywords: ["live transcript", "cloud live", "realtime", "real-time", "streaming", "while recording",
                         "WebSocket"] + realtimeNames,
              tab: .transcription, anchor: "Live with realtime"),
        .init(title: "Realtime model", keywords: ["realtime", "streaming", "live model", "while recording"]
              + realtimeNames, tab: .transcription),
        .init(title: "Use the realtime result as the transcript",
              keywords: ["use as final", "realtime", "streaming", "live transcript", "gap fill", "no upload"]
              + realtimeNames, tab: .transcription),
        .init(title: "Vocabulary",
              keywords: ["vocabulary", "terms", "names", "spelling", "glossary", "custom words"],
              tab: .transcription),
        .init(title: "Tell speakers apart", keywords: ["diarization", "speakers", "who spoke"], tab: .transcription),
        .init(title: "Number of other speakers", keywords: ["speaker count", "diarization", "people"],
              tab: .transcription),
        .init(title: "Default diarization model",
              keywords: ["diarization", "speakers", "speaker model", "pyannote", "Nemotron", "cloud"],
              tab: .transcription),
        .init(title: "Remembered voices",
              keywords: ["voice", "speaker", "recognize", "voiceprint", "remember", "forget", "delete", "names", "people"],
              tab: .transcription),

        // AI Providers
        .init(title: "Language models",
              keywords: ["LLM", "MLX", "Apple Foundation Models", "local", "summary", "chat"],
              tab: .providers, subTab: "localAI", localAIGroup: .languageModels,
              isShown: LocalAIGroup.languageModels.isShown),
        .init(title: "Transcription models",
              keywords: ["download", "Whisper", "speech to text", "local", "fast", "balanced", "quality"],
              tab: .providers, subTab: "localAI", localAIGroup: .transcription),
        .init(title: "Diarization models", keywords: ["speaker model", "speakers", "pyannote", "Nemotron", "download"],
              tab: .providers, subTab: "localAI", localAIGroup: .diarization),
        .init(title: "Embedding models", keywords: ["embedder", "Qwen3", "E5", "BGE-M3", "RAG", "download"],
              tab: .providers, subTab: "localAI", localAIGroup: .embedding,
              isShown: LocalAIGroup.embedding.isShown),
        .init(title: "Local hosts", keywords: ["scan", "custom URL", "server"] + presetNames(.local),
              tab: .providers, subTab: "localAI", localAIGroup: .localHosts),
        .init(title: "Language models", keywords: ["API key", "key", "Keychain", "cloud", "provider", "LLM", "model"]
              + presetNames(.openAICompatible) + presetNames(.anthropic), tab: .providers, subTab: "cloud"),
        .init(title: "Speech-to-text APIs", keywords: ["API key", "key", "Keychain", "cloud transcription"]
              + speechToTextNames, tab: .providers, subTab: "cloud"),
        .init(title: "Cloud transcription engines", keywords: ["upload", "API", "default engine", "xAI"]
              + speechToTextNames, tab: .providers, subTab: "cloud", anchor: "Speech-to-text APIs"),
        .init(title: "Cloud diarization",
              keywords: ["OpenAI", "ElevenLabs", "Deepgram", "AssemblyAI", "Gemini", "xAI", "Speechmatics", "Soniox",
                         "Gladia", "speakers", "cloud"],
              tab: .providers, subTab: "cloud", anchor: "Speech-to-text APIs"),
        .init(title: "Custom OpenAI-compatible endpoints",
              keywords: ["API key", "key", "custom endpoint", "add endpoint", "base URL", "authentication",
                         "headers", "model"],
              tab: .providers, subTab: "cloud"),
        .init(title: "CLIs", keywords: ["subscription", "command line", "terminal"] + presetNames(.cli),
              tab: .providers, subTab: "cli"),

        // AI Settings
        .init(title: "Chat model", keywords: ["chat", "questions", "LLM", "default model", "library chat"],
              tab: .aiSettings, subTab: "chat"),
        .init(title: "Chat context", keywords: ["chat", "history", "context", "messages", "memory"],
              tab: .aiSettings, subTab: "chat"),
        .init(title: "Answer length", keywords: ["chat", "concise", "full", "short", "detail", "verbose"],
              tab: .aiSettings, subTab: "chat"),
        .init(title: "AI answer language", keywords: ["language", "output language", "answers", "summaries"],
              tab: .aiSettings, subTab: "chat"),
        .init(title: "Custom prompt", keywords: customPromptWords + ["chat", "questions"],
              tab: .aiSettings, subTab: "chat"),
        .init(title: "Summary model", keywords: ["summary", "summaries", "LLM", "default model"],
              tab: .aiSettings, subTab: "summary"),
        .init(title: "Summary length", keywords: ["summary", "brief", "concise", "full", "short", "detail", "verbose"],
              tab: .aiSettings, subTab: "summary"),
        .init(title: "Default template", keywords: ["template", "templates", "summary", "sections", "meeting type"],
              tab: .aiSettings, subTab: "summary"),
        .init(title: "Your templates", keywords: ["template", "templates", "custom template", "add template",
                                                  "edit template", "instructions", "summary"],
              tab: .aiSettings, subTab: "summary"),
        .init(title: "AI answer language", keywords: ["language", "output language", "answers", "summaries"],
              tab: .aiSettings, subTab: "summary"),
        .init(title: "Custom prompt", keywords: customPromptWords + ["summary", "summaries"],
              tab: .aiSettings, subTab: "summary"),
        .init(title: "Catch-up", keywords: ["catch up", "live summary", "recording", "meeting so far"],
              tab: .aiSettings, subTab: "catchUp"),
        .init(title: "Catch-up provider", keywords: ["catch up", "live summary", "cloud", "CLI", "local server", "live chat"],
              tab: .aiSettings, subTab: "catchUp"),
        .init(title: "Catch-up model", keywords: ["catch up", "live summary", "LLM"],
              tab: .aiSettings, subTab: "catchUp"),
        .init(title: "Catch-up length",
              keywords: ["catch up", "live chat", "concise", "full", "short", "detail", "verbose"],
              tab: .aiSettings, subTab: "catchUp"),
        .init(title: "Re-summarize from the start each time",
              keywords: ["catch up", "incremental", "whole recording", "from start"],
              tab: .aiSettings, subTab: "catchUp"),
        .init(title: "Custom catch-up prompt", keywords: customPromptWords + ["catch up", "live summary"],
              tab: .aiSettings, subTab: "catchUp"),
        .init(title: "Custom live chat prompt",
              keywords: customPromptWords + ["live chat", "questions", "while recording"],
              tab: .aiSettings, subTab: "catchUp"),
        .init(title: "Ask across conversations", keywords: ["RAG", "global chat", "library", "search", "index"],
              tab: .aiSettings, subTab: "library"),
        .init(title: "Embedding model", keywords: ["embedder", "Qwen3", "E5", "BGE-M3", "Apple", "API", "RAG"],
              tab: .aiSettings, subTab: "library"),
        .init(title: "Rebuild index", keywords: ["reindex", "index status", "indexed conversations", "RAG"],
              tab: .aiSettings, subTab: "library"),
        .init(title: "Custom prompt", keywords: customPromptWords + ["library chat", "RAG"],
              tab: .aiSettings, subTab: "library"),

        // Organize
        .init(title: "Organize model", keywords: organizeWords + ["LLM", "model", "provider"],
              tab: .organize, subTab: "ai"),
        .init(title: "Name meetings after transcription", keywords: organizeWords, tab: .organize, subTab: "ai"),
        .init(title: "Add the date to the title", keywords: organizeWords + ["date"], tab: .organize, subTab: "ai"),
        .init(title: "Tag meetings after transcription", keywords: organizeWords, tab: .organize, subTab: "ai"),
        .init(title: "Put meetings in a folder after transcription", keywords: organizeWords,
              tab: .organize, subTab: "ai"),
        .init(title: "Tags", keywords: organizeWords + ["color", "description"], tab: .organize, subTab: "tags"),
        .init(title: "Let AI create new tags", keywords: organizeWords + ["new", "existing"],
              tab: .organize, subTab: "tags"),
        .init(title: "Folders", keywords: organizeWords + ["subfolder", "description"],
              tab: .organize, subTab: "folders"),
        .init(title: "Default folder", keywords: organizeWords + ["default", "new", "recording", "import"],
              tab: .organize, subTab: "folders"),
        .init(title: "Smart folders", keywords: organizeWords + ["filter", "saved filter"],
              tab: .organize, subTab: "folders"),

        // Storage
        .init(title: "Total", keywords: ["disk space", "usage", "size", "storage used"], tab: .storage, subTab: "usage"),
        .init(title: "Largest conversations", keywords: ["biggest", "size"], tab: .storage, subTab: "usage"),
        .init(title: "Data folder", keywords: ["Finder", "location", "path", "open in Finder"],
              tab: .storage, subTab: "usage"),
        .init(title: "Free space", keywords: ["delete audio", "clean up", "transcribed"], tab: .storage, subTab: "audio"),
        .init(title: "Delete audio after transcription", keywords: ["remove audio", "trash", "save space"],
              tab: .storage, subTab: "audio"),
        .init(title: "Compression bitrate", keywords: ["kbps", "quality", "compress"], tab: .storage, subTab: "audio"),
        .init(title: "Keep uncompressed audio", keywords: ["CAF", "original", "lossless"],
              tab: .storage, subTab: "audio"),
        .init(title: "Playback", keywords: ["stereo", "mono", "left", "right", "ear", "headphones", "channels"],
              tab: .storage, subTab: "audio"),
        .init(title: "Auto-delete old conversations", keywords: ["retention", "clean up", "trash", "older than", "days"],
              tab: .storage, subTab: "autoDelete"),

        // Shortcuts
        .init(title: "Global record shortcut", keywords: ["hotkey", "keyboard", "record from any app"], tab: .shortcuts),
        .init(title: "Global pause shortcut", keywords: ["hotkey", "keyboard", "pause", "resume"], tab: .shortcuts),
        .init(title: "Global mark moment shortcut", keywords: ["hotkey", "keyboard", "bookmark", "moment"], tab: .shortcuts),
        .init(title: "In EchoDiar", keywords: ["keyboard shortcuts", "keys"]
              + ShortcutsSettingsView.inAppShortcuts.flatMap { [$0.action.key, String(localized: $0.action)] },
              tab: .shortcuts),

        // External access
        .init(title: "Allow AI apps to read your library (MCP)",
              keywords: ["MCP", "Model Context Protocol", "AI apps", "Claude Desktop", "external access", "read only",
                         "integration", "config"],
              tab: .externalAccess),
        .init(title: "URL commands can start and stop recording",
              keywords: ["URL", "URL scheme", "echodiar://", "deep link", "link", "automation", "script", "record"],
              tab: .externalAccess),

        // Diagnostics
        .init(title: "Environment",
              keywords: ["diagnostics", "version", "system info", "copy", "bug", "report issue"], tab: .diagnostics),
        .init(title: "Export logs…",
              keywords: ["diagnostics", "logs", "export logs", "crash", "crash reports", "bug", "zip"],
              tab: .diagnostics),
        .init(title: "Show logs folder", keywords: ["diagnostics", "logs", "Finder"], tab: .diagnostics),
        .init(title: "Report an issue on GitHub", keywords: ["diagnostics", "bug", "report issue", "crash", "GitHub"],
              tab: .diagnostics),

        // About
        .init(title: "Version", keywords: ["about", "build", "update"], tab: .about),
        .init(title: "Check for Updates…", keywords: ["update", "updates", "Sparkle", "last check", "new version"],
              tab: .about),
        .init(title: "Licensed under AGPL-3.0", keywords: ["license", "open source"], tab: .about),
        .init(title: "github.com/Coprimal/EchoDiar", keywords: ["GitHub", "source code", "repository"], tab: .about),

        // Acknowledgements
        .init(title: "Open-source software", keywords: ["acknowledgements", "credits", "licenses", "libraries"]
              + Acknowledgement.all.map(\.name), tab: .acknowledgements),
    ]

    private static func presetNames(_ kind: ProviderConfig.Kind) -> [String] {
        ProviderConfig.presets.filter { $0.kind == kind }.map(\.displayName)
    }

    private static var speechToTextNames: [String] { presetNames(.speechToText) }

    /// The cloud engines with a realtime stream ("Live with <Provider> realtime").
    private static let realtimeNames = ["ElevenLabs", "Deepgram", "AssemblyAI", "OpenAI", "xAI", "Speechmatics",
                                        "Soniox", "Gladia"]

    /// The words for every "Custom prompt" section of AI Settings.
    private static let customPromptWords = ["system prompt", "instructions", "custom prompt", "override", "own prompt"]

    /// The words for every row of Organize.
    private static let organizeWords = ["tag", "label", "folder", "AI", "rename", "title", "auto"]
}

/// The settings matching the search, as surface rows on the window background; a click opens the row's section and
/// inner tab and clears the search.
struct SettingsSearchResults: View {
    let model: AppModel
    @Binding var query: String

    var body: some View {
        let items = SettingsSearchItem.matching(query)
        Group {
            if items.isEmpty {
                Text("No settings match \"\(query.trimmingCharacters(in: .whitespacesAndNewlines))\"")
                    .foregroundStyle(.secondary)
                    .multilineTextAlignment(.center)
                    .padding(.horizontal, 20)
                    .padding(.vertical, 16)
                    .modifier(GlassCard(cornerRadius: 20))
                    .padding(12)
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                ScrollView {
                    LazyVStack(spacing: 8) {
                        ForEach(items) { item in
                            Button { open(item) } label: { row(item) }
                                .buttonStyle(.plain)
                        }
                    }
                    .padding(12)
                }
            }
        }
        .background(WindowGlass().ignoresSafeArea())
    }

    private func row(_ item: SettingsSearchItem) -> some View {
        HStack(spacing: 10) {
            Image(systemName: item.tab.label.icon)
                .foregroundStyle(.secondary)
                .frame(width: 18)
            Text(item.path)
                .lineLimit(1)
                .truncationMode(.middle)
            Spacer(minLength: 8)
            Image(systemName: "chevron.right")
                .font(.caption)
                .foregroundStyle(.tertiary)
        }
        .padding(.horizontal, 14)
        .padding(.vertical, 10)
        .contentShape(Rectangle())
        .modifier(GlassCard())
    }

    private func open(_ item: SettingsSearchItem) {
        model.openSettings(tab: item.tab, subTab: item.subTab, highlight: item.anchor ?? item.title.key)
        if let group = item.localAIGroup { model.settingsLocalAIGroup = group }
        query = ""
    }
}
