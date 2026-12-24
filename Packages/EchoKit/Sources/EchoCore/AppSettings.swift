import Foundation

/// The settings file format, version 1. Every key is optional when read, so files written by older builds
/// still decode; new fields must follow the same `decodeIfPresent` + default rule.
public struct AppSettings: Codable, Equatable, Sendable {
    public var version = 1
    public var launchAtLogin: Bool
    /// A language code, or "auto" to detect it.
    public var defaultLanguage: String
    /// Languages picked for recordings and re-transcriptions, most recent first, at most 5.
    public var recentLanguages: [String]
    /// Start recordings in the language last picked from the record button's menu instead of `defaultLanguage`.
    public var rememberRecordingLanguage: Bool
    /// The language last picked from the record button's menu while `rememberRecordingLanguage` is on (a code or
    /// "auto"); kept, but ignored, once it is turned off.
    public var lastRecordingLanguage: String?
    /// Total AAC bitrate of the compressed 2-channel `audio.m4a`.
    public var compressionBitrateKbps: Int
    /// Keep the uncompressed CAF next to the m4a after compression.
    public var keepUncompressedAudio: Bool
    /// How the transcript plays the 2-channel recording (mic left, system right).
    public var playbackChannels: PlaybackChannels
    /// Set by "Done" in the first-run onboarding window.
    public var onboardingCompleted: Bool
    /// Minutes a loaded on-device model may go unused before it is freed: the recording transcriber's model while a
    /// recording stays paused. Every other model is freed as soon as its job ends.
    public var modelIdleMinutes: Int
    /// Catalog id of the ASR engine for new transcriptions, or a cloud engine id (`cloud:<provider id>`); nil = the
    /// catalog default.
    public var defaultASRModelID: String?
    /// Default diarization model: a catalog diarization id or a cloud engine id (`cloud:<provider id>`); nil = the
    /// catalog default.
    public var defaultDiarizerModelID: String?
    /// Configured AI providers; their API keys are in the Keychain, never here.
    public var providers: [ProviderConfig]
    /// Destinations (`<provider id>@<scheme://host[:port]>`) whose one-time "audio leaves this Mac" confirmation for
    /// cloud transcription was accepted; a changed base URL asks again (older bare provider ids no longer match).
    public var cloudSTTConfirmed: [String]
    /// AI tab provider: a `ProviderConfig` id or an LLM catalog entry id (Foundation Models, MLX); nil = none picked.
    public var defaultAIProviderID: String?
    /// Model for `defaultAIProviderID`; nil = that config's `defaultModel`.
    public var defaultAIModel: String?
    /// Summary provider: a `ProviderConfig` id or an LLM catalog entry id (Foundation Models, MLX); nil = Automatic.
    public var summaryAIProviderID: String?
    /// Model for `summaryAIProviderID`; nil = that config's `defaultModel`.
    public var summaryAIModel: String?
    /// Chat provider: a `ProviderConfig` id or an LLM catalog entry id (Foundation Models, MLX); nil = Automatic.
    public var chatAIProviderID: String?
    /// Model for `chatAIProviderID`; nil = that config's `defaultModel`.
    public var chatAIModel: String?
    /// Organize provider (meeting titles, tags, folders after transcription): a `ProviderConfig` id or an LLM catalog
    /// entry id (Foundation Models, MLX); nil = none picked (organizing never runs).
    public var organizeAIProviderID: String?
    /// Model for `organizeAIProviderID`; nil = that config's `defaultModel`.
    public var organizeAIModel: String?
    /// After transcription, the Organize model names the meeting.
    public var organizeNamesMeetings: Bool
    /// An AI title starts with the meeting's date.
    public var organizeTitleDate: Bool
    /// After transcription, the Organize model tags the meeting.
    public var organizeTagsMeetings: Bool
    /// The Organize model may create tags; off = it picks only existing ones.
    public var organizeCreatesTags: Bool
    /// After transcription, the Organize model files the meeting in a folder.
    public var organizeFilesMeetings: Bool
    /// The folder every new meeting (recording or imported file) goes into; nil = none (unfiled). Ignored while
    /// `organizeFilesMeetings` is on. See `LibraryFolders.folderForNewMeeting(settings:)`.
    public var defaultFolderID: UUID?
    /// Catch-up provider while recording: a `ProviderConfig` id outside the app (never an in-app model); empty =
    /// automatic (the AI tab provider when it is not in-app, else the first configured one).
    public var catchUpProviderID: String
    /// Model for the catch-up provider; empty = automatic (that provider's model).
    public var catchUpModel: String
    /// Each catch-up summarizes the recording from the start, instead of building on the previous one.
    public var catchUpFromStart: Bool
    /// Length of summaries.
    public var summaryLength: AnswerLength
    /// The user's own summary templates (built-ins are in code, `SummaryTemplate.builtIns`).
    public var summaryTemplates: [SummaryTemplate]
    /// The template a summary is made with unless another is picked: a built-in or user template id.
    public var defaultSummaryTemplateID: String
    /// The user's own saved prompts, shown as chips above the Chat tab's question (the built-ins are in the app).
    public var savedPrompts: [SavedPrompt]
    /// Length of answers in the Chat tab and Library chat.
    public var chatLength: AnswerLength
    /// Length of catch-ups and of answers in the Chat tab while recording.
    public var catchUpLength: AnswerLength
    /// The user's own system prompts, one per AI feature, each replacing the built-in one while on.
    public var customPrompts: CustomPrompts
    /// Summary language: "auto" (the transcript's dominant language), "en", "fr", "vi" or another BCP-47 code.
    public var summaryLanguage: String
    /// Earlier chat messages sent with each question; 0 = the whole chat.
    public var chatContextMessages: Int
    /// Global chat over every transcribed conversation (opt-in); builds and keeps the embedding index.
    public var ragEnabled: Bool
    /// Embedder of the index: an embedding catalog id, `"apple-nl"`, or `"api:<provider id>"`.
    public var embeddingModelID: String
    /// Model name sent to an API embedder (`api:<provider id>`).
    public var embeddingAPIModel: String
    /// Destinations (`<provider id>@<scheme://host[:port]>`) whose one-time "transcripts leave this Mac" confirmation
    /// for cloud embeddings was accepted; a changed base URL asks again.
    public var cloudEmbeddingConfirmed: [String]
    /// Core Audio UID of the recording microphone; nil = the system default input (also used when it is gone).
    public var micDeviceUID: String?
    /// Watch known meeting apps' mic use and offer to record them.
    public var meetingDetection: Bool
    /// What a detected meeting app does, by `MeetingApp.appBundleID`; a missing entry asks.
    public var perAppBehavior: [String: MeetingBehavior]
    /// Where the floating pill was dragged, by display UUID.
    public var pillPositions: [String: PillPosition]
    /// "Show floating indicator" while recording; prompts show either way.
    public var showPill: Bool
    /// Hide the recording pill while an EchoDiar window is key.
    public var hidePillWhenAppActive: Bool
    /// Let screenshots, screen recordings and screen sharing capture the pill; off keeps it out of all of them.
    public var showPillInScreenCaptures: Bool
    /// Keep the pill at the meeting window's top-right corner (needs Accessibility).
    public var attachPillToWindow: Bool
    /// Where the attached pill was dragged, from the meeting window's top-right corner; nil = just inside it.
    public var pillWindowOffset: PillPosition?
    /// Size of the recording pill.
    public var pillSize: PillSize
    /// Auto-stop thresholds.
    public var endMonitor: MeetingEndMonitor.Configuration
    /// Post an OS notification with "Stop now" / "Keep recording" when the meeting-ended prompt shows.
    public var endPromptNotification: Bool
    /// Calendar auto-record: trigger mode, watched calendars, event-end stop and skipped occurrences.
    public var calendar: CalendarScheduler.Configuration
    /// What losing the recording microphone does.
    public var routeChangeBehavior: RouteChangeBehavior
    /// Queue the batch transcription when a recording stops (after compression).
    public var autoTranscribe: Bool
    /// Transcribe speech chunks during the recording with the local engine, so only what was missed is left at Stop.
    public var transcribeWhileRecording: Bool
    /// Expected number of speakers on the system channel for diarization, 1...20; nil = detect.
    public var speakerCountHint: Int?
    /// "Tell speakers apart": diarize the system channel; off = one "Speaker 1" for the meeting audio.
    public var diarization: Bool
    /// Wait while the Mac is hot or in Low Power Mode before a transcription job starts.
    public var deferTranscriptionWhenConstrained: Bool
    /// Move old transcribed conversations (or their audio) to the Trash daily, see `RetentionPolicy`.
    public var autoDeleteEnabled: Bool
    /// Age in days, 1...3650, after which auto-delete applies.
    public var autoDeleteAfterDays: Int
    public var autoDeleteMode: RetentionMode
    /// Move the audio to the Trash once a transcription succeeds; transcript, summary and chat stay.
    public var deleteAudioAfterTranscription: Bool
    /// The library's Delete moves a conversation to the Trash without asking first.
    public var deleteWithoutConfirmation: Bool
    /// Global record start/stop shortcut, in Carbon terms for `RegisterEventHotKey`.
    public var globalHotKey: HotKey
    public var globalHotKeyEnabled: Bool
    /// Global pause/resume shortcut, same terms as `globalHotKey`.
    public var globalPauseHotKey: HotKey
    public var globalPauseHotKeyEnabled: Bool
    /// Global Mark moment shortcut, same terms as `globalHotKey`.
    public var globalMarkHotKey: HotKey
    public var globalMarkHotKeyEnabled: Bool
    /// Cloud provider ids that automatic picks (first usable AI provider, automatic catch-up, ...) skip; an explicit
    /// pick or a saved key removes the id. Filled by `migratingProviderAvailability()`.
    public var autoExcludedProviderIDs: Set<String>
    /// `migratingProviderAvailability()` ran. A fresh install (the init's default) has nothing to migrate, so new
    /// users get automatic picks once they save a key; a file from an older build (key missing) decodes as false.
    public var providerAvailabilityMigrated: Bool
    /// `migratingAISettings()` ran. A fresh install (the init's default) has nothing to migrate; a file from an older
    /// build (key missing) decodes as false.
    public var aiSettingsMigrated: Bool
    /// The `WhatsNew.revision` last seen (the tour was finished or skipped). A fresh install (the init's default) has
    /// nothing to see; a file from an older build (key missing) decodes as 0.
    public var whatsNewSeen: Int
    /// What the live transcript shows while recording when the default transcription engine is a cloud one.
    public var cloudLiveSource: CloudLiveSource
    /// Catalog id of the local model for `cloudLiveSource == .local` (display only); nil = the catalog default.
    public var cloudLiveModelID: String?
    /// With `cloudLiveSource == .realtime`, keep the realtime transcript as the final one instead of a cloud batch.
    public var realtimeAsFinal: Bool
    /// Conversations per page in the library sidebar; offered sizes are `LibraryPaging.sizeOptions`.
    public var libraryPageSize: Int
    /// The conversation's and the recording's two panes are stacked (the transcript on top) instead of side by side.
    public var stackedPanes: Bool
    /// Where Notes shows in the conversation's and the recording's AI panel: its own card next to the panel, or a tab.
    public var notesPosition: NotesPosition
    /// The Notes card is shown (`notesPosition == .panel` only).
    public var notesPanelShown: Bool
    /// Summary/Chat's share of the split it has with the Notes card, in `notesPanelFractionRange`.
    public var notesPanelFraction: Double
    /// Screen recording frame rate, one of `screenFPSOptions`; any other value reads as 15.
    public var screenFPS: Int
    /// Screen recording encoder quality, in `screenQualityRange`.
    public var screenQuality: Double
    /// Draw the pointer in screen recordings.
    public var screenShowsCursor: Bool
    /// Highlight clicks in screen recordings.
    public var screenShowsClicks: Bool
    /// Transcribe screen recordings; false = "screen only": the next screen recording gets the "no transcript" mark.
    public var screenTranscribes: Bool
    /// The display last picked for a screen recording, marked in the source chooser (older versions also kept an
    /// area); nil = none picked yet.
    public var screenSource: RememberedScreenSource?
    /// Where the transcript shows a conversation's video.
    public var transcriptVideoLayout: TranscriptVideoLayout
    /// Show the camera bubble in screen recordings.
    public var screenCamera: Bool
    /// Show modifier shortcuts in a floating HUD during display/area screen recordings.
    public var screenKeyStrokes: Bool
    /// Show every key in the keystroke HUD, including plain typing; off by default for privacy.
    public var screenAllKeys: Bool
    /// Record starts a screen recording too: Record opens the screen source chooser first.
    public var screenRecordingEnabled: Bool
    /// Blur the background behind the person in the camera bubble (processed in memory, never stored).
    public var screenCameraBlur: Bool
    /// What the menu bar item shows next to its icon while a recording runs.
    public var menuBarRecordingInfo: MenuBarRecordingInfo
    /// Offline mode: nothing leaves the machine, only loopback hosts are reached (`NetworkPolicy`).
    public var offlineMode: Bool
    /// Custom vocabulary: names and terms used as a transcription prompt, to respell transcripts and as a spelling
    /// line in AI prompts (`Vocabulary`).
    public var vocabulary: [String]
    /// Name the system channel's diarized speakers from the call app's window (Zoom, Meet, Teams) while recording.
    public var callSpeakerNames: Bool
    /// The MCP helper may answer tool calls (it re-reads only this key from the file on every call; off by default).
    public var mcpServerEnabled: Bool
    /// `echodiar://record/start|stop|toggle` may start and stop recordings (`echodiar://open` always works).
    public var urlRecordingCommandsEnabled: Bool

    public static let defaultEmbeddingModelID: String = defaultEmbeddingModelID(localMLX: PlatformFeatures.localMLX)

    /// The MLX embedder where local MLX runs, else the built-in Apple embedder (no download).
    public static func defaultEmbeddingModelID(localMLX: Bool) -> String {
        localMLX ? "mlx-qwen3-embedding-0.6b" : "apple-nl"
    }

    public init(
        launchAtLogin: Bool = false,
        defaultLanguage: String = "auto",
        recentLanguages: [String] = [],
        rememberRecordingLanguage: Bool = false,
        lastRecordingLanguage: String? = nil,
        compressionBitrateKbps: Int = 64,
        keepUncompressedAudio: Bool = false,
        playbackChannels: PlaybackChannels = .mixed,
        onboardingCompleted: Bool = false,
        modelIdleMinutes: Int = 2,
        defaultASRModelID: String? = nil,
        defaultDiarizerModelID: String? = nil,
        providers: [ProviderConfig] = [],
        cloudSTTConfirmed: [String] = [],
        defaultAIProviderID: String? = nil,
        defaultAIModel: String? = nil,
        summaryAIProviderID: String? = nil,
        summaryAIModel: String? = nil,
        chatAIProviderID: String? = nil,
        chatAIModel: String? = nil,
        organizeAIProviderID: String? = nil,
        organizeAIModel: String? = nil,
        organizeNamesMeetings: Bool = false,
        organizeTitleDate: Bool = false,
        organizeTagsMeetings: Bool = false,
        organizeCreatesTags: Bool = true,
        organizeFilesMeetings: Bool = false,
        defaultFolderID: UUID? = nil,
        catchUpProviderID: String = "",
        catchUpModel: String = "",
        catchUpFromStart: Bool = false,
        summaryLength: AnswerLength = .concise,
        summaryTemplates: [SummaryTemplate] = [],
        defaultSummaryTemplateID: String = SummaryTemplate.generalID,
        savedPrompts: [SavedPrompt] = [],
        chatLength: AnswerLength = .concise,
        catchUpLength: AnswerLength = .concise,
        customPrompts: CustomPrompts = CustomPrompts(),
        summaryLanguage: String = "auto",
        chatContextMessages: Int = 10,
        ragEnabled: Bool = false,
        embeddingModelID: String = AppSettings.defaultEmbeddingModelID,
        embeddingAPIModel: String = "",
        cloudEmbeddingConfirmed: [String] = [],
        micDeviceUID: String? = nil,
        meetingDetection: Bool = true,
        perAppBehavior: [String: MeetingBehavior] = [:],
        pillPositions: [String: PillPosition] = [:],
        showPill: Bool = true,
        hidePillWhenAppActive: Bool = false,
        showPillInScreenCaptures: Bool = false,
        attachPillToWindow: Bool = false,
        pillWindowOffset: PillPosition? = nil,
        pillSize: PillSize = .medium,
        endMonitor: MeetingEndMonitor.Configuration = MeetingEndMonitor.Configuration(),
        endPromptNotification: Bool = true,
        calendar: CalendarScheduler.Configuration = CalendarScheduler.Configuration(),
        routeChangeBehavior: RouteChangeBehavior = .ask,
        autoTranscribe: Bool = true,
        transcribeWhileRecording: Bool = true,
        speakerCountHint: Int? = nil,
        diarization: Bool = false,
        deferTranscriptionWhenConstrained: Bool = true,
        autoDeleteEnabled: Bool = false,
        autoDeleteAfterDays: Int = 90,
        autoDeleteMode: RetentionMode = .audioOnly,
        deleteAudioAfterTranscription: Bool = false,
        deleteWithoutConfirmation: Bool = false,
        globalHotKey: HotKey = .defaultRecord,
        globalHotKeyEnabled: Bool = true,
        globalPauseHotKey: HotKey = .defaultPause,
        globalPauseHotKeyEnabled: Bool = true,
        globalMarkHotKey: HotKey = .defaultMark,
        globalMarkHotKeyEnabled: Bool = true,
        autoExcludedProviderIDs: Set<String> = [],
        providerAvailabilityMigrated: Bool = true,
        aiSettingsMigrated: Bool = true,
        whatsNewSeen: Int = WhatsNew.revision,
        cloudLiveSource: CloudLiveSource = .off,
        cloudLiveModelID: String? = nil,
        realtimeAsFinal: Bool = false,
        libraryPageSize: Int = 100,
        stackedPanes: Bool = false,
        notesPosition: NotesPosition = .panel,
        notesPanelShown: Bool = false,
        notesPanelFraction: Double = 0.6,
        screenFPS: Int = 15,
        screenQuality: Double = 0.75,
        screenShowsCursor: Bool = true,
        screenShowsClicks: Bool = false,
        screenTranscribes: Bool = true,
        screenSource: RememberedScreenSource? = nil,
        transcriptVideoLayout: TranscriptVideoLayout = .stacked,
        screenCamera: Bool = false,
        screenKeyStrokes: Bool = false,
        screenAllKeys: Bool = false,
        screenRecordingEnabled: Bool = false,
        screenCameraBlur: Bool = true,
        menuBarRecordingInfo: MenuBarRecordingInfo = .fileSize,
        offlineMode: Bool = false,
        vocabulary: [String] = [],
        callSpeakerNames: Bool = false,
        mcpServerEnabled: Bool = false,
        urlRecordingCommandsEnabled: Bool = false
    ) {
        self.launchAtLogin = launchAtLogin
        self.defaultLanguage = defaultLanguage
        self.recentLanguages = recentLanguages
        self.rememberRecordingLanguage = rememberRecordingLanguage
        self.lastRecordingLanguage = lastRecordingLanguage
        self.compressionBitrateKbps = compressionBitrateKbps
        self.keepUncompressedAudio = keepUncompressedAudio
        self.playbackChannels = playbackChannels
        self.onboardingCompleted = onboardingCompleted
        self.modelIdleMinutes = modelIdleMinutes
        self.defaultASRModelID = defaultASRModelID
        self.defaultDiarizerModelID = defaultDiarizerModelID
        self.providers = providers
        self.cloudSTTConfirmed = cloudSTTConfirmed
        self.defaultAIProviderID = defaultAIProviderID
        self.defaultAIModel = defaultAIModel
        self.summaryAIProviderID = summaryAIProviderID
        self.summaryAIModel = summaryAIModel
        self.chatAIProviderID = chatAIProviderID
        self.chatAIModel = chatAIModel
        self.organizeAIProviderID = organizeAIProviderID
        self.organizeAIModel = organizeAIModel
        self.organizeNamesMeetings = organizeNamesMeetings
        self.organizeTitleDate = organizeTitleDate
        self.organizeTagsMeetings = organizeTagsMeetings
        self.organizeCreatesTags = organizeCreatesTags
        self.organizeFilesMeetings = organizeFilesMeetings
        self.defaultFolderID = defaultFolderID
        self.catchUpProviderID = catchUpProviderID
        self.catchUpModel = catchUpModel
        self.catchUpFromStart = catchUpFromStart
        self.summaryLength = summaryLength
        self.summaryTemplates = summaryTemplates
        self.defaultSummaryTemplateID = defaultSummaryTemplateID
        self.savedPrompts = savedPrompts
        self.chatLength = chatLength
        self.catchUpLength = catchUpLength
        self.customPrompts = customPrompts
        self.summaryLanguage = summaryLanguage
        self.chatContextMessages = chatContextMessages
        self.ragEnabled = ragEnabled
        self.embeddingModelID = embeddingModelID
        self.embeddingAPIModel = embeddingAPIModel
        self.cloudEmbeddingConfirmed = cloudEmbeddingConfirmed
        self.micDeviceUID = micDeviceUID
        self.meetingDetection = meetingDetection
        self.perAppBehavior = perAppBehavior
        self.pillPositions = pillPositions
        self.showPill = showPill
        self.hidePillWhenAppActive = hidePillWhenAppActive
        self.showPillInScreenCaptures = showPillInScreenCaptures
        self.attachPillToWindow = attachPillToWindow
        self.pillWindowOffset = pillWindowOffset
        self.pillSize = pillSize
        self.endMonitor = endMonitor
        self.endPromptNotification = endPromptNotification
        self.calendar = calendar
        self.routeChangeBehavior = routeChangeBehavior
        self.autoTranscribe = autoTranscribe
        self.transcribeWhileRecording = transcribeWhileRecording
        self.speakerCountHint = speakerCountHint
        self.diarization = diarization
        self.deferTranscriptionWhenConstrained = deferTranscriptionWhenConstrained
        self.autoDeleteEnabled = autoDeleteEnabled
        self.autoDeleteAfterDays = autoDeleteAfterDays
        self.autoDeleteMode = autoDeleteMode
        self.deleteAudioAfterTranscription = deleteAudioAfterTranscription
        self.deleteWithoutConfirmation = deleteWithoutConfirmation
        self.globalHotKey = globalHotKey
        self.globalHotKeyEnabled = globalHotKeyEnabled
        self.globalPauseHotKey = globalPauseHotKey
        self.globalPauseHotKeyEnabled = globalPauseHotKeyEnabled
        self.globalMarkHotKey = globalMarkHotKey
        self.globalMarkHotKeyEnabled = globalMarkHotKeyEnabled
        self.autoExcludedProviderIDs = autoExcludedProviderIDs
        self.providerAvailabilityMigrated = providerAvailabilityMigrated
        self.aiSettingsMigrated = aiSettingsMigrated
        self.whatsNewSeen = whatsNewSeen
        self.cloudLiveSource = cloudLiveSource
        self.cloudLiveModelID = cloudLiveModelID
        self.realtimeAsFinal = realtimeAsFinal
        self.libraryPageSize = libraryPageSize
        self.stackedPanes = stackedPanes
        self.notesPosition = notesPosition
        self.notesPanelShown = notesPanelShown
        self.notesPanelFraction = Self.clamped(notesPanelFraction, to: Self.notesPanelFractionRange)
        self.screenFPS = screenFPS
        self.screenQuality = screenQuality
        self.screenShowsCursor = screenShowsCursor
        self.screenShowsClicks = screenShowsClicks
        self.screenTranscribes = screenTranscribes
        self.screenSource = screenSource
        self.transcriptVideoLayout = transcriptVideoLayout
        self.screenCamera = screenCamera
        self.screenKeyStrokes = screenKeyStrokes
        self.screenAllKeys = screenAllKeys
        self.screenRecordingEnabled = screenRecordingEnabled
        self.screenCameraBlur = screenCameraBlur
        self.menuBarRecordingInfo = menuBarRecordingInfo
        self.offlineMode = offlineMode
        self.vocabulary = vocabulary
        self.callSpeakerNames = callSpeakerNames
        self.mcpServerEnabled = mcpServerEnabled
        self.urlRecordingCommandsEnabled = urlRecordingCommandsEnabled
    }

    public static let autoDeleteDaysRange = 1...3650
    public static let speakerCountHintRange = 1...20
    /// Chat context sizes offered in Settings, besides 0 (the whole chat).
    public static let chatContextOptions = [4, 10, 20, 50]
    /// Idle times offered in Settings; a hand-edited value is clamped to `modelIdleMinutesRange`.
    public static let modelIdleMinutesOptions = [1, 2, 5, 10]
    public static let modelIdleMinutesRange = 1...60
    /// Screen recording frame rates offered in Settings; a hand-edited other value reads as 15.
    public static let screenFPSOptions = [15, 20, 30, 60]
    public static let screenQualityRange = 0.4...0.95
    public static let notesPanelFractionRange = 0.2...0.8

    private enum CodingKeys: String, CodingKey {
        case version, launchAtLogin, defaultLanguage, recentLanguages, compressionBitrateKbps, keepUncompressedAudio
        case rememberRecordingLanguage, lastRecordingLanguage
        case playbackChannels, onboardingCompleted, modelIdleMinutes
        case defaultASRModelID, defaultDiarizerModelID, providers
        case cloudSTTConfirmed, defaultAIProviderID, defaultAIModel, summaryLanguage, chatContextMessages
        case summaryAIProviderID, summaryAIModel, chatAIProviderID, chatAIModel
        case organizeAIProviderID, organizeAIModel, organizeNamesMeetings, organizeTitleDate, organizeTagsMeetings
        case organizeCreatesTags, organizeFilesMeetings, defaultFolderID
        case catchUpProviderID, catchUpModel, catchUpFromStart, summaryLength, chatLength, catchUpLength
        case summaryTemplates, defaultSummaryTemplateID, savedPrompts, customPrompts
        case ragEnabled, embeddingModelID, embeddingAPIModel, cloudEmbeddingConfirmed
        case micDeviceUID, meetingDetection, perAppBehavior, pillPositions, showPill, hidePillWhenAppActive
        case showPillInScreenCaptures, attachPillToWindow, pillWindowOffset, pillSize, endMonitor, routeChangeBehavior
        case calendar, endPromptNotification
        case autoTranscribe, transcribeWhileRecording, speakerCountHint, diarization, deferTranscriptionWhenConstrained
        case autoDeleteEnabled, autoDeleteAfterDays, autoDeleteMode, deleteAudioAfterTranscription
        case deleteWithoutConfirmation, globalHotKey, globalHotKeyEnabled, globalPauseHotKey, globalPauseHotKeyEnabled
        case globalMarkHotKey, globalMarkHotKeyEnabled
        case autoExcludedProviderIDs, providerAvailabilityMigrated, aiSettingsMigrated, whatsNewSeen
        case cloudLiveSource, cloudLiveModelID, realtimeAsFinal
        case libraryPageSize, stackedPanes
        case notesPosition, notesPanelShown, notesPanelFraction
        case screenFPS, screenQuality, screenShowsCursor, screenShowsClicks, screenTranscribes, screenSource
        case transcriptVideoLayout
        case screenCamera, screenKeyStrokes, screenAllKeys, screenRecordingEnabled
        case screenCameraBlur, offlineMode, vocabulary, callSpeakerNames
        case mcpServerEnabled, urlRecordingCommandsEnabled
        // Stored under a new name: development builds wrote "menuBarRecordingInfo": "iconOnly" before the default
        // became the file size, and that stale value must not stick.
        case menuBarRecordingInfo = "menuBarRecordingDetail"
    }

    public init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        version = try container.decodeIfPresent(Int.self, forKey: .version) ?? 1
        launchAtLogin = try container.decodeIfPresent(Bool.self, forKey: .launchAtLogin) ?? false
        defaultLanguage = try container.decodeIfPresent(String.self, forKey: .defaultLanguage) ?? "auto"
        recentLanguages = try container.decodeIfPresent([String].self, forKey: .recentLanguages) ?? []
        rememberRecordingLanguage = try container.decodeIfPresent(
            Bool.self, forKey: .rememberRecordingLanguage) ?? false
        lastRecordingLanguage = try container.decodeIfPresent(String.self, forKey: .lastRecordingLanguage)
        compressionBitrateKbps = try container.decodeIfPresent(Int.self, forKey: .compressionBitrateKbps) ?? 64
        keepUncompressedAudio = try container.decodeIfPresent(Bool.self, forKey: .keepUncompressedAudio) ?? false
        playbackChannels = try container.decodeIfPresent(PlaybackChannels.self, forKey: .playbackChannels) ?? .mixed
        onboardingCompleted = try container.decodeIfPresent(Bool.self, forKey: .onboardingCompleted) ?? false
        modelIdleMinutes = Self.clamped(
            try container.decodeIfPresent(Int.self, forKey: .modelIdleMinutes) ?? 2, to: Self.modelIdleMinutesRange)
        defaultASRModelID = try container.decodeIfPresent(String.self, forKey: .defaultASRModelID)
        defaultDiarizerModelID = try container.decodeIfPresent(String.self, forKey: .defaultDiarizerModelID)
        providers = try container.decodeIfPresent([ProviderConfig].self, forKey: .providers) ?? []
        cloudSTTConfirmed = try container.decodeIfPresent([String].self, forKey: .cloudSTTConfirmed) ?? []
        defaultAIProviderID = try container.decodeIfPresent(String.self, forKey: .defaultAIProviderID)
        defaultAIModel = try container.decodeIfPresent(String.self, forKey: .defaultAIModel)
        summaryAIProviderID = try container.decodeIfPresent(String.self, forKey: .summaryAIProviderID)
        summaryAIModel = try container.decodeIfPresent(String.self, forKey: .summaryAIModel)
        chatAIProviderID = try container.decodeIfPresent(String.self, forKey: .chatAIProviderID)
        chatAIModel = try container.decodeIfPresent(String.self, forKey: .chatAIModel)
        organizeAIProviderID = try container.decodeIfPresent(String.self, forKey: .organizeAIProviderID)
        organizeAIModel = try container.decodeIfPresent(String.self, forKey: .organizeAIModel)
        organizeNamesMeetings = try container.decodeIfPresent(Bool.self, forKey: .organizeNamesMeetings) ?? false
        organizeTitleDate = try container.decodeIfPresent(Bool.self, forKey: .organizeTitleDate) ?? false
        organizeTagsMeetings = try container.decodeIfPresent(Bool.self, forKey: .organizeTagsMeetings) ?? false
        organizeCreatesTags = try container.decodeIfPresent(Bool.self, forKey: .organizeCreatesTags) ?? true
        organizeFilesMeetings = try container.decodeIfPresent(Bool.self, forKey: .organizeFilesMeetings) ?? false
        defaultFolderID = try container.decodeIfPresent(UUID.self, forKey: .defaultFolderID)
        catchUpProviderID = try container.decodeIfPresent(String.self, forKey: .catchUpProviderID) ?? ""
        catchUpModel = try container.decodeIfPresent(String.self, forKey: .catchUpModel) ?? ""
        catchUpFromStart = try container.decodeIfPresent(Bool.self, forKey: .catchUpFromStart) ?? false
        summaryLength = try container.decodeIfPresent(AnswerLength.self, forKey: .summaryLength) ?? .concise
        summaryTemplates = try container.decodeIfPresent([SummaryTemplate].self, forKey: .summaryTemplates) ?? []
        defaultSummaryTemplateID = try container.decodeIfPresent(String.self, forKey: .defaultSummaryTemplateID)
            ?? SummaryTemplate.generalID
        savedPrompts = try container.decodeIfPresent([SavedPrompt].self, forKey: .savedPrompts) ?? []
        chatLength = try container.decodeIfPresent(AnswerLength.self, forKey: .chatLength) ?? .concise
        catchUpLength = try container.decodeIfPresent(AnswerLength.self, forKey: .catchUpLength) ?? .concise
        customPrompts = try container.decodeIfPresent(CustomPrompts.self, forKey: .customPrompts) ?? CustomPrompts()
        summaryLanguage = try container.decodeIfPresent(String.self, forKey: .summaryLanguage) ?? "auto"
        chatContextMessages = try container.decodeIfPresent(Int.self, forKey: .chatContextMessages) ?? 10
        ragEnabled = try container.decodeIfPresent(Bool.self, forKey: .ragEnabled) ?? false
        embeddingModelID = try container.decodeIfPresent(String.self, forKey: .embeddingModelID)
            ?? Self.defaultEmbeddingModelID
        embeddingAPIModel = try container.decodeIfPresent(String.self, forKey: .embeddingAPIModel) ?? ""
        cloudEmbeddingConfirmed = try container.decodeIfPresent([String].self, forKey: .cloudEmbeddingConfirmed) ?? []
        micDeviceUID = try container.decodeIfPresent(String.self, forKey: .micDeviceUID)
        meetingDetection = try container.decodeIfPresent(Bool.self, forKey: .meetingDetection) ?? true
        perAppBehavior = try container.decodeIfPresent([String: MeetingBehavior].self, forKey: .perAppBehavior) ?? [:]
        pillPositions = try container.decodeIfPresent([String: PillPosition].self, forKey: .pillPositions) ?? [:]
        showPill = try container.decodeIfPresent(Bool.self, forKey: .showPill) ?? true
        hidePillWhenAppActive = try container.decodeIfPresent(Bool.self, forKey: .hidePillWhenAppActive) ?? false
        showPillInScreenCaptures = try container.decodeIfPresent(Bool.self, forKey: .showPillInScreenCaptures) ?? false
        attachPillToWindow = try container.decodeIfPresent(Bool.self, forKey: .attachPillToWindow) ?? false
        pillWindowOffset = try container.decodeIfPresent(PillPosition.self, forKey: .pillWindowOffset)
        pillSize = try container.decodeIfPresent(PillSize.self, forKey: .pillSize) ?? .medium
        endMonitor = try container.decodeIfPresent(MeetingEndMonitor.Configuration.self, forKey: .endMonitor)
            ?? MeetingEndMonitor.Configuration()
        endPromptNotification = try container.decodeIfPresent(Bool.self, forKey: .endPromptNotification) ?? true
        calendar = try container.decodeIfPresent(CalendarScheduler.Configuration.self, forKey: .calendar)
            ?? CalendarScheduler.Configuration()
        routeChangeBehavior = try container.decodeIfPresent(RouteChangeBehavior.self, forKey: .routeChangeBehavior) ?? .ask
        autoTranscribe = try container.decodeIfPresent(Bool.self, forKey: .autoTranscribe) ?? true
        transcribeWhileRecording = try container.decodeIfPresent(Bool.self, forKey: .transcribeWhileRecording) ?? true
        speakerCountHint = try container.decodeIfPresent(Int.self, forKey: .speakerCountHint)
            .map { Self.clamped($0, to: Self.speakerCountHintRange) }
        diarization = try container.decodeIfPresent(Bool.self, forKey: .diarization) ?? false
        deferTranscriptionWhenConstrained = try container.decodeIfPresent(
            Bool.self, forKey: .deferTranscriptionWhenConstrained) ?? true
        autoDeleteEnabled = try container.decodeIfPresent(Bool.self, forKey: .autoDeleteEnabled) ?? false
        autoDeleteAfterDays = Self.clamped(
            try container.decodeIfPresent(Int.self, forKey: .autoDeleteAfterDays) ?? 90, to: Self.autoDeleteDaysRange)
        autoDeleteMode = try container.decodeIfPresent(RetentionMode.self, forKey: .autoDeleteMode) ?? .audioOnly
        deleteAudioAfterTranscription = try container.decodeIfPresent(
            Bool.self, forKey: .deleteAudioAfterTranscription) ?? false
        deleteWithoutConfirmation = try container.decodeIfPresent(Bool.self, forKey: .deleteWithoutConfirmation) ?? false
        // A shortcut without ⌘, ⌥ or ⌃ (a hand-edited file) would take a key away from typing everywhere.
        let hotKey = try container.decodeIfPresent(HotKey.self, forKey: .globalHotKey) ?? .defaultRecord
        globalHotKey = hotKey.hasCommandModifier ? hotKey : .defaultRecord
        globalHotKeyEnabled = try container.decodeIfPresent(Bool.self, forKey: .globalHotKeyEnabled) ?? true
        let pauseHotKey = try container.decodeIfPresent(HotKey.self, forKey: .globalPauseHotKey) ?? .defaultPause
        globalPauseHotKey = pauseHotKey.hasCommandModifier ? pauseHotKey : .defaultPause
        globalPauseHotKeyEnabled = try container.decodeIfPresent(Bool.self, forKey: .globalPauseHotKeyEnabled) ?? true
        let markHotKey = try container.decodeIfPresent(HotKey.self, forKey: .globalMarkHotKey) ?? .defaultMark
        globalMarkHotKey = markHotKey.hasCommandModifier ? markHotKey : .defaultMark
        globalMarkHotKeyEnabled = try container.decodeIfPresent(Bool.self, forKey: .globalMarkHotKeyEnabled) ?? true
        autoExcludedProviderIDs = try container.decodeIfPresent(
            Set<String>.self, forKey: .autoExcludedProviderIDs) ?? []
        providerAvailabilityMigrated = try container.decodeIfPresent(
            Bool.self, forKey: .providerAvailabilityMigrated) ?? false
        aiSettingsMigrated = try container.decodeIfPresent(Bool.self, forKey: .aiSettingsMigrated) ?? false
        whatsNewSeen = try container.decodeIfPresent(Int.self, forKey: .whatsNewSeen) ?? 0
        cloudLiveSource = try container.decodeIfPresent(CloudLiveSource.self, forKey: .cloudLiveSource) ?? .off
        cloudLiveModelID = try container.decodeIfPresent(String.self, forKey: .cloudLiveModelID)
        realtimeAsFinal = try container.decodeIfPresent(Bool.self, forKey: .realtimeAsFinal) ?? false
        libraryPageSize = try container.decodeIfPresent(Int.self, forKey: .libraryPageSize) ?? 100
        stackedPanes = try container.decodeIfPresent(Bool.self, forKey: .stackedPanes) ?? false
        notesPosition = try container.decodeIfPresent(NotesPosition.self, forKey: .notesPosition) ?? .panel
        notesPanelShown = try container.decodeIfPresent(Bool.self, forKey: .notesPanelShown) ?? false
        notesPanelFraction = Self.clamped(
            try container.decodeIfPresent(Double.self, forKey: .notesPanelFraction) ?? 0.6,
            to: Self.notesPanelFractionRange)
        let fps = try container.decodeIfPresent(Int.self, forKey: .screenFPS) ?? 15
        screenFPS = Self.screenFPSOptions.contains(fps) ? fps : 15
        screenQuality = Self.clamped(
            try container.decodeIfPresent(Double.self, forKey: .screenQuality) ?? 0.75, to: Self.screenQualityRange)
        screenShowsCursor = try container.decodeIfPresent(Bool.self, forKey: .screenShowsCursor) ?? true
        screenShowsClicks = try container.decodeIfPresent(Bool.self, forKey: .screenShowsClicks) ?? false
        screenTranscribes = try container.decodeIfPresent(Bool.self, forKey: .screenTranscribes) ?? true
        screenSource = try container.decodeIfPresent(RememberedScreenSource.self, forKey: .screenSource)
        transcriptVideoLayout =
            try container.decodeIfPresent(TranscriptVideoLayout.self, forKey: .transcriptVideoLayout) ?? .stacked
        screenCamera = try container.decodeIfPresent(Bool.self, forKey: .screenCamera) ?? false
        screenKeyStrokes = try container.decodeIfPresent(Bool.self, forKey: .screenKeyStrokes) ?? false
        screenAllKeys = try container.decodeIfPresent(Bool.self, forKey: .screenAllKeys) ?? false
        screenRecordingEnabled = try container.decodeIfPresent(Bool.self, forKey: .screenRecordingEnabled) ?? false
        screenCameraBlur = try container.decodeIfPresent(Bool.self, forKey: .screenCameraBlur) ?? true
        menuBarRecordingInfo =
            try container.decodeIfPresent(MenuBarRecordingInfo.self, forKey: .menuBarRecordingInfo) ?? .fileSize
        offlineMode = try container.decodeIfPresent(Bool.self, forKey: .offlineMode) ?? false
        vocabulary = try container.decodeIfPresent([String].self, forKey: .vocabulary) ?? []
        callSpeakerNames = try container.decodeIfPresent(Bool.self, forKey: .callSpeakerNames) ?? false
        mcpServerEnabled = try container.decodeIfPresent(Bool.self, forKey: .mcpServerEnabled) ?? false
        urlRecordingCommandsEnabled =
            try container.decodeIfPresent(Bool.self, forKey: .urlRecordingCommandsEnabled) ?? false
    }

    /// One-time move to "key saved = available" for cloud providers (settings only, no Keychain read). Every cloud
    /// provider whose effective config (the saved one, else its preset) is not enabled loses its references, which
    /// fell back to local while it was off and would otherwise switch to the cloud silently, and joins
    /// `autoExcludedProviderIDs`. Unchanged once `providerAvailabilityMigrated`.
    public func migratingProviderAvailability() -> AppSettings {
        guard !providerAvailabilityMigrated else { return self }
        var settings = self
        let saved = Dictionary(providers.map { ($0.id, $0) }, uniquingKeysWith: { first, _ in first })
        let ids = ProviderConfig.presets.map(\.id) + providers.map(\.id).filter { id in
            !ProviderConfig.presets.contains { $0.id == id }
        }
        for id in ids {
            guard let config = saved[id] ?? ProviderConfig.presets.first(where: { $0.id == id }),
                  config.isCloud, !config.enabled else { continue }
            // The "cleared" values are each field's default, as when the reference is invalid.
            if defaultASRModelID == "cloud:" + id { settings.defaultASRModelID = nil }
            if defaultDiarizerModelID == "cloud:" + id { settings.defaultDiarizerModelID = nil }
            if defaultAIProviderID == id { settings.defaultAIProviderID = nil }
            if catchUpProviderID == id { settings.catchUpProviderID = "" }
            if embeddingModelID == "api:" + id { settings.embeddingModelID = Self.defaultEmbeddingModelID }
            settings.autoExcludedProviderIDs.insert(id)
        }
        settings.providerAvailabilityMigrated = true
        return settings
    }

    /// One-time move to the per-purpose AI picks and the per-provider embedding model. `defaultAIProviderID` /
    /// `defaultAIModel` fill both the summary and the chat pair (each only while it is unset), and an API embedder's
    /// `embeddingAPIModel` moves to its provider's `embeddingModel`, adding the preset's config when the provider has
    /// none saved. The old keys stay as they are. Unchanged once `aiSettingsMigrated`.
    public func migratingAISettings() -> AppSettings {
        guard !aiSettingsMigrated else { return self }
        var settings = self
        if summaryAIProviderID == nil && summaryAIModel == nil {
            settings.summaryAIProviderID = defaultAIProviderID
            settings.summaryAIModel = defaultAIModel
        }
        if chatAIProviderID == nil && chatAIModel == nil {
            settings.chatAIProviderID = defaultAIProviderID
            settings.chatAIModel = defaultAIModel
        }
        // "api:" is the app's `AppModel.apiEmbedderPrefix`; a local embedder's leftover `embeddingAPIModel` is ignored.
        let model = embeddingAPIModel.trimmingCharacters(in: .whitespacesAndNewlines)
        if embeddingModelID.hasPrefix("api:"), !model.isEmpty {
            let id = String(embeddingModelID.dropFirst("api:".count))
            if !settings.providers.contains(where: { $0.id == id }),
               let preset = ProviderConfig.presets.first(where: { $0.id == id }) {
                settings.providers.append(preset)
            }
            if let index = settings.providers.firstIndex(where: { $0.id == id }) {
                settings.providers[index].embeddingModel = model
            }
        }
        settings.aiSettingsMigrated = true
        return settings
    }

    /// The settings once the setup wizard ends. Only the first time marks the "What's new" tour as seen: running setup
    /// again leaves a pending tour pending.
    public func completingOnboarding() -> AppSettings {
        var settings = self
        if !onboardingCompleted { settings.whatsNewSeen = WhatsNew.revision }
        settings.onboardingCompleted = true
        return settings
    }

    /// The settings once these folders are deleted: `defaultFolderID` back to nil when it is one of them, else
    /// unchanged. Folders and settings live in different stores, so the app calls it after a successful folder delete,
    /// with the deleted folder's id only: `LibraryFolders.delete(_:)` moves the subfolders up, they stay valid.
    public func clearingDefaultFolder(ifIn deletedIDs: Set<UUID>) -> AppSettings {
        guard let defaultFolderID, deletedIDs.contains(defaultFolderID) else { return self }
        var settings = self
        settings.defaultFolderID = nil
        return settings
    }

    private static func clamped<T: Comparable>(_ value: T, to range: ClosedRange<T>) -> T {
        min(max(value, range.lowerBound), range.upperBound)
    }
}

/// What a detected meeting app does.
public enum MeetingBehavior: String, Codable, Sendable {
    /// The pill asks "Record?".
    case ask
    /// Recording starts on its own (the pill still shows).
    case always
    /// No prompt.
    case ignore
}

/// What losing the recording microphone (AirPods disconnect) does; the mic moves to the default input either way.
public enum RouteChangeBehavior: String, Codable, Sendable {
    /// The pill asks to stop, with a countdown.
    case ask
    case `continue`
    case stop
}

/// How the transcript plays a recording's mic (left) and system (right) channels.
public enum PlaybackChannels: String, Codable, Sendable {
    /// Both voices in both ears.
    case mixed
    /// My voice in the left ear, the others in the right, as recorded.
    case split

    /// An unrecognized raw value (written by another build) falls back to `mixed`.
    public init(from decoder: Decoder) throws {
        self = PlaybackChannels(rawValue: try decoder.singleValueContainer().decode(String.self)) ?? .mixed
    }
}

/// Where the live transcript comes from while recording with a cloud default transcription engine.
public enum CloudLiveSource: String, Codable, Sendable {
    /// No live transcript.
    case off
    /// A local model, display only; the cloud batch still writes the transcript.
    case local
    /// The default provider's realtime WebSocket.
    case realtime

    /// An unrecognized raw value (written by another build) falls back to `off`.
    public init(from decoder: Decoder) throws {
        self = CloudLiveSource(rawValue: try decoder.singleValueContainer().decode(String.self)) ?? .off
    }
}

/// What auto-delete moves to the Trash.
public enum RetentionMode: String, Codable, Sendable {
    /// The video files only; audio, transcript, summary and chat stay.
    case videoOnly
    /// "Audio and video": the audio and video files; transcript, summary and chat stay. The raw value predates video.
    case audioOnly
    /// The whole conversation folder.
    case wholeConversation

    /// How much the mode deletes: `videoOnly` < `audioOnly` < `wholeConversation`.
    public var rank: Int {
        switch self {
        case .videoOnly: 0
        case .audioOnly: 1
        case .wholeConversation: 2
        }
    }

    /// An unrecognized raw value (written by another build) falls back to `audioOnly`, which keeps the transcript.
    public init(from decoder: Decoder) throws {
        self = RetentionMode(rawValue: try decoder.singleValueContainer().decode(String.self)) ?? .audioOnly
    }
}

/// A global keyboard shortcut in Carbon terms: a virtual key code (`kVK_*`) and a Carbon modifier mask
/// (`cmdKey` 1 << 8, `shiftKey` 1 << 9, `optionKey` 1 << 11, `controlKey` 1 << 12).
public struct HotKey: Codable, Equatable, Sendable {
    public var keyCode: UInt32
    public var modifiers: UInt32

    /// ⌥⌘R: `kVK_ANSI_R` with `optionKey | cmdKey`.
    public static let defaultRecord = HotKey(keyCode: 0x0F, modifiers: 1 << 11 | 1 << 8)
    /// ⌥⌘P: `kVK_ANSI_P` with `optionKey | cmdKey`.
    public static let defaultPause = HotKey(keyCode: 0x23, modifiers: 1 << 11 | 1 << 8)
    /// ⌥⌘K: `kVK_ANSI_K` with `optionKey | cmdKey`.
    public static let defaultMark = HotKey(keyCode: 0x28, modifiers: 1 << 11 | 1 << 8)

    public init(keyCode: UInt32, modifiers: UInt32) {
        self.keyCode = keyCode
        self.modifiers = modifiers
    }

    /// Has ⌘, ⌥ or ⌃: a shortcut with ⇧ alone (or none) would take a key away from typing everywhere.
    public var hasCommandModifier: Bool {
        modifiers & (1 << 8 | 1 << 11 | 1 << 12) != 0
    }
}

/// How long AI summaries, catch-ups and answers are: `concise` short (the default), `full` as before.
public enum AnswerLength: String, Codable, Sendable, CaseIterable {
    case concise
    case full
    /// Only the conclusions and action items, one line each. Only summaries offer it; chat and catch-up treat it as
    /// `concise`.
    case brief

    /// An unrecognized raw value (written by another build) falls back to `concise`, the default.
    public init(from decoder: Decoder) throws {
        self = AnswerLength(rawValue: try decoder.singleValueContainer().decode(String.self)) ?? .concise
    }
}

/// How large the recording pill is drawn; `small` is the original size.
public enum PillSize: String, Codable, Sendable {
    case small
    case medium
    case large

    /// An unrecognized raw value (written by another build) falls back to `medium`.
    public init(from decoder: Decoder) throws {
        self = PillSize(rawValue: try decoder.singleValueContainer().decode(String.self)) ?? .medium
    }
}

/// Where the transcript shows a conversation's video.
public enum TranscriptVideoLayout: String, Codable, Sendable, CaseIterable {
    /// The video above the transcript.
    case stacked
    /// No video.
    case hidden

    /// An unrecognized raw value (written by another build) falls back to `stacked`, the default. So does the former
    /// `sideBySide` (the video left of the transcript), gone since the transcript shares the width with the AI panel.
    public init(from decoder: Decoder) throws {
        self = TranscriptVideoLayout(rawValue: try decoder.singleValueContainer().decode(String.self)) ?? .stacked
    }
}

/// Where Notes shows in the AI panel.
public enum NotesPosition: String, Codable, Sendable, CaseIterable {
    /// Its own card next to Summary/Chat, shown with a toggle.
    case panel
    /// A tab beside Summary and Chat.
    case tab

    /// An unrecognized raw value (written by another build) falls back to `panel`, the default.
    public init(from decoder: Decoder) throws {
        self = NotesPosition(rawValue: try decoder.singleValueContainer().decode(String.self)) ?? .panel
    }
}

/// What the menu bar item shows next to its icon while a recording runs.
public enum MenuBarRecordingInfo: String, Codable, Sendable, CaseIterable {
    /// The icon alone.
    case iconOnly
    /// The recording's elapsed time.
    case elapsedTime
    /// The size of the recording's files on disk so far.
    case fileSize

    /// An unrecognized raw value (written by another build) falls back to `fileSize`, the default.
    public init(from decoder: Decoder) throws {
        self = MenuBarRecordingInfo(rawValue: try decoder.singleValueContainer().decode(String.self)) ?? .fileSize
    }
}

/// A prompt the user saved, sent as a Chat tab question with one click. Kept in `AppSettings.savedPrompts` as
/// `{"id", "name", "prompt"}` (the Windows twin uses the same JSON names); ids are UUID strings, so they never collide
/// with a built-in id.
public struct SavedPrompt: Codable, Hashable, Sendable, Identifiable {
    public var id: String
    public var name: String
    public var prompt: String

    /// `id`: a new UUID string by default (a new saved prompt).
    public init(id: String = UUID().uuidString, name: String, prompt: String) {
        self.id = id
        self.name = name
        self.prompt = prompt
    }
}

/// The user's own system prompt for one AI feature, kept in `AppSettings.customPrompts` as `{"isOn", "text"}` (the
/// Windows twin uses the same JSON names). A missing or null key reads as off / empty.
public struct CustomPrompt: Codable, Equatable, Sendable {
    /// The longest prompt sent, in UTF-8 bytes (about 1,000 tokens): more would overflow a 4,096-token model's final
    /// summary reduce.
    public static let maxBytes = 4_000

    public var isOn: Bool
    public var text: String

    public init(isOn: Bool = false, text: String = "") {
        self.isOn = isOn
        self.text = text
    }

    public init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        isOn = try container.decodeIfPresent(Bool.self, forKey: .isOn) ?? false
        text = try container.decodeIfPresent(String.self, forKey: .text) ?? ""
    }

    /// The system message that replaces the built-in one: the trimmed text, cut to `maxBytes` UTF-8 bytes on a
    /// Unicode scalar boundary (as the Windows twin cuts on a `Rune`); nil (the built-in prompt) when off or blank.
    public var active: String? {
        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard isOn, !trimmed.isEmpty else { return nil }
        var bytes = 0
        var end = trimmed.unicodeScalars.startIndex
        for scalar in trimmed.unicodeScalars {
            bytes += UTF8.width(scalar)
            guard bytes <= Self.maxBytes else { break }
            end = trimmed.unicodeScalars.index(after: end)
        }
        return String(trimmed.unicodeScalars[..<end])
    }
}

/// The user's own system prompts, one per AI feature, kept in `AppSettings.customPrompts` as `{"summary", "chat",
/// "catchUp", "liveChat", "library"}` (the Windows twin uses the same JSON names). A missing or null feature reads as
/// off / empty.
public struct CustomPrompts: Codable, Equatable, Sendable {
    /// Summaries: the single pass and the final reduce of a long recording.
    public var summary: CustomPrompt
    /// Questions in the Chat tab, and the Chat tab's chips.
    public var chat: CustomPrompt
    public var catchUp: CustomPrompt
    /// Questions in the Chat tab while recording.
    public var liveChat: CustomPrompt
    /// Library chat.
    public var library: CustomPrompt

    public init(
        summary: CustomPrompt = CustomPrompt(),
        chat: CustomPrompt = CustomPrompt(),
        catchUp: CustomPrompt = CustomPrompt(),
        liveChat: CustomPrompt = CustomPrompt(),
        library: CustomPrompt = CustomPrompt()
    ) {
        self.summary = summary
        self.chat = chat
        self.catchUp = catchUp
        self.liveChat = liveChat
        self.library = library
    }

    public init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        summary = try container.decodeIfPresent(CustomPrompt.self, forKey: .summary) ?? CustomPrompt()
        chat = try container.decodeIfPresent(CustomPrompt.self, forKey: .chat) ?? CustomPrompt()
        catchUp = try container.decodeIfPresent(CustomPrompt.self, forKey: .catchUp) ?? CustomPrompt()
        liveChat = try container.decodeIfPresent(CustomPrompt.self, forKey: .liveChat) ?? CustomPrompt()
        library = try container.decodeIfPresent(CustomPrompt.self, forKey: .library) ?? CustomPrompt()
    }
}

/// The pill's top-right corner, in points from the top-right corner of its display's visible frame (x, y ≤ 0) or,
/// for `pillWindowOffset`, of the meeting window.
public struct PillPosition: Codable, Equatable, Sendable {
    public var x: Double
    public var y: Double

    public init(x: Double, y: Double) {
        self.x = x
        self.y = y
    }
}

/// The display (and optional area) last picked for a screen recording. EchoCore cannot import EchoScreen, so the app
/// converts it to and from `ScreenSource`.
public struct RememberedScreenSource: Codable, Equatable, Sendable {
    /// The `CGDirectDisplayID`.
    public var displayID: UInt32
    /// The recorded area in display-local points; nil = the whole display.
    public var area: CGRect?

    public init(displayID: UInt32, area: CGRect? = nil) {
        self.displayID = displayID
        self.area = area
    }
}

/// The single place for macOS 26 feature gates. Call sites still need `if #available(macOS 26, *)` for the
/// compiler; these flags add the DEBUG `--force-fallbacks` override on top, so pre-26 paths can be checked on 26+.
public enum PlatformFeatures {
    public static let forceFallbacks: Bool = {
        #if DEBUG
        return ProcessInfo.processInfo.arguments.contains("--force-fallbacks")
        #else
        return false
        #endif
    }()

    public static var liquidGlass: Bool { macOS26 }
    public static var speechAnalyzer: Bool { macOS26 }
    public static var foundationModels: Bool { macOS26 }

    /// Local MLX models (LLM and embeddings) run only on Apple Silicon: MLX is untested on Intel GPUs, so the
    /// Intel slice offers cloud LLMs only. A hardware fact, so `--force-fallbacks` does not change it.
    public static let localMLX: Bool = {
        #if arch(arm64)
        return true
        #else
        return false
        #endif
    }()

    private static var macOS26: Bool {
        if #available(macOS 26, *) { return !forceFallbacks }
        return false
    }
}
