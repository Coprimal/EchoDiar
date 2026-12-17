import EchoCore
import Foundation
import Testing

/// Guards the settings.json format contract. Every test uses its own temporary folder, never Application Support.
struct SettingsStoreTests {
    @Test func saveThenLoadRoundTrips() throws {
        try withTemporaryStore { store in
            let settings = AppSettings(
                launchAtLogin: true, defaultLanguage: "fr", defaultDiarizerModelID: "cloud:openai",
                pillWindowOffset: PillPosition(x: -40, y: -12))
            try store.save(settings)
            #expect(store.load() == settings)
        }
    }

    /// The default folder is stored as its id (the uppercase UUID string the C# app writes too) and reads back.
    @Test func defaultFolderRoundTrips() throws {
        try withTemporaryStore { store in
            let id = try #require(UUID(uuidString: "6F1C3A52-9B0E-4D8A-A1F7-2C5E8B9D0F13"))
            try store.save(AppSettings(defaultFolderID: id))
            let text = try String(contentsOf: store.fileURL, encoding: .utf8)
            #expect(text.contains(#""defaultFolderID" : "6F1C3A52-9B0E-4D8A-A1F7-2C5E8B9D0F13""#))
            #expect(store.load().defaultFolderID == id)
        }
    }

    /// A fresh Intel install (no local MLX) must default to the built-in Apple embedder, which needs no download.
    @Test func defaultEmbedderFollowsLocalMLX() {
        #expect(AppSettings.defaultEmbeddingModelID(localMLX: false) == "apple-nl")
        #expect(AppSettings.defaultEmbeddingModelID(localMLX: true) == "mlx-qwen3-embedding-0.6b")
    }

    @Test(arguments: [#"{"version":1}"#, "{}", #"{"customPrompts":{"chat":null}}"#])
    func fileMissingNewerKeysDecodesWithDefaults(json: String) throws {
        try withTemporaryStore { store in
            try Data(json.utf8).write(to: store.fileURL)
            // A file from an older build still has the availability and AI migrations to run, and the "What's new" tour
            // to show; a fresh install does not.
            #expect(store.load() == AppSettings(
                providerAvailabilityMigrated: false, aiSettingsMigrated: false, whatsNewSeen: 0))
            #expect(store.load().chatContextMessages == 10)
            #expect(store.load().ragEnabled == false)
            #expect(store.load().embeddingModelID == "mlx-qwen3-embedding-0.6b")
            #expect(store.load().modelIdleMinutes == 2)
            #expect(!store.load().diarization)
            #expect(store.load().transcribeWhileRecording)
            #expect(store.load().calendar.mode == .ask)
            #expect(store.load().calendar.stopAtEventEnd)
            #expect(store.load().calendar.stopAfterEndMinutes == 10)
            #expect(store.load().calendar.ownCalendarID == nil)
            #expect(store.load().rememberRecordingLanguage == false)
            #expect(store.load().lastRecordingLanguage == nil)
            #expect(store.load().libraryPageSize == 100)
            #expect(store.load().screenFPS == 15)
            #expect(store.load().screenQuality == 0.75)
            #expect(store.load().screenShowsCursor)
            #expect(!store.load().screenShowsClicks)
            #expect(store.load().screenTranscribes)
            #expect(store.load().screenSource == nil)
            #expect(store.load().transcriptVideoLayout == .stacked)
            #expect(!store.load().screenCamera)
            #expect(!store.load().screenKeyStrokes)
            #expect(!store.load().screenAllKeys)
            #expect(!store.load().screenRecordingEnabled)
            #expect(store.load().screenCameraBlur)
            #expect(store.load().menuBarRecordingInfo == .fileSize)
            #expect(!store.load().offlineMode)
            #expect(store.load().vocabulary.isEmpty)
            #expect(!store.load().callSpeakerNames)
            #expect(store.load().notesPosition == .panel)
            #expect(!store.load().notesPanelShown)
            #expect(store.load().notesPanelFraction == 0.6)
            #expect(store.load().customPrompts == CustomPrompts())
            #expect(store.load().defaultFolderID == nil)
            #expect(FileManager.default.fileExists(atPath: store.fileURL.path))

            // A custom prompt missing its text, or a feature missing, reads as off / empty.
            try Data(#"{"customPrompts":{"summary":{"isOn":true}}}"#.utf8).write(to: store.fileURL)
            #expect(store.load().customPrompts == CustomPrompts(summary: CustomPrompt(isOn: true, text: "")))
        }
    }

    /// Off or blank is the built-in prompt; the text is trimmed and cut to 4,000 UTF-8 bytes without splitting a
    /// scalar. The Windows `SettingsTests` mirror these inputs.
    @Test func customPromptActiveTrimsAndCaps() {
        #expect(CustomPrompt(isOn: false, text: "Hello").active == nil)
        #expect(CustomPrompt(isOn: true, text: " \n\t ").active == nil)
        #expect(CustomPrompt(isOn: true, text: "  Hello\n").active == "Hello")
        let cut = CustomPrompt(isOn: true, text: String(repeating: "é", count: 1_999) + "😀" + "tail").active
        #expect(cut == String(repeating: "é", count: 1_999))
        #expect(cut?.utf8.count == 3_998)
        let ascii = String(repeating: "a", count: CustomPrompt.maxBytes)
        #expect(CustomPrompt(isOn: true, text: ascii).active == ascii)
    }

    /// An upgraded file keeps its AI model for summaries and chat, and its API embedder's model on that provider (the
    /// preset's config is added when the provider was never saved); the migration runs once. Same file and keys as the
    /// Windows `SettingsTests.OldAISettingsMigrateOnce`.
    @Test(arguments: [true, false])
    func oldAISettingsMigrateOnce(providerSaved: Bool) throws {
        let saved = #"""
            {"id":"openai","kind":"openAICompatible","preset":"openai","displayName":"Work OpenAI",
             "baseURL":"https://api.openai.com/v1","authStyle":"bearer","defaultModel":"gpt-x"}
            """#
        let json = #"""
            {"version":1,"defaultAIProviderID":"anthropic","defaultAIModel":"claude-opus-5",
             "embeddingModelID":"api:openai","embeddingAPIModel":" text-embedding-3-small\n",
             "providers":[\#(providerSaved ? saved : "")]}
            """#
        try withTemporaryStore { store in
            try Data(json.utf8).write(to: store.fileURL)
            let old = store.load()
            #expect(!old.aiSettingsMigrated)

            let migrated = old.migratingAISettings()

            #expect(migrated.summaryAIProviderID == "anthropic")
            #expect(migrated.summaryAIModel == "claude-opus-5")
            #expect(migrated.chatAIProviderID == "anthropic")
            #expect(migrated.chatAIModel == "claude-opus-5")
            var provider = try #require(providerSaved ? old.providers.first : ProviderConfig.presets.first { $0.id == "openai" })
            provider.embeddingModel = "text-embedding-3-small"
            #expect(migrated.providers == [provider])
            #expect(migrated.aiSettingsMigrated)
            // The old keys stay as they were.
            #expect(migrated.defaultAIProviderID == "anthropic")
            #expect(migrated.defaultAIModel == "claude-opus-5")
            #expect(migrated.embeddingAPIModel == old.embeddingAPIModel)

            try store.save(migrated)
            let written = try #require(
                JSONSerialization.jsonObject(with: Data(contentsOf: store.fileURL)) as? [String: Any])
            #expect(written["summaryAIProviderID"] as? String == "anthropic")
            #expect(written["summaryAIModel"] as? String == "claude-opus-5")
            #expect(written["chatAIProviderID"] as? String == "anthropic")
            #expect(written["chatAIModel"] as? String == "claude-opus-5")
            #expect(written["aiSettingsMigrated"] as? Bool == true)
            let providers = try #require(written["providers"] as? [[String: Any]])
            #expect(providers.first?["embeddingModel"] as? String == "text-embedding-3-small")

            var read = store.load()
            #expect(read == migrated)
            // Runs once: a pick changed afterwards (back to Automatic) is not filled again.
            read.summaryAIProviderID = nil
            read.summaryAIModel = nil
            #expect(read.migratingAISettings() == read)
        }
    }

    /// An unknown calendar mode (another build) asks instead of discarding the whole file; skipped events survive a save.
    @Test func calendarUnknownModeAsksAndSkippedEventsRoundTrip() throws {
        try withTemporaryStore { store in
            try Data(#"{"calendar":{"mode":"bogus"}}"#.utf8).write(to: store.fileURL)
            #expect(store.load().calendar.mode == .ask)
            #expect(FileManager.default.fileExists(atPath: store.fileURL.path))

            let end = Date(timeIntervalSinceReferenceDate: 800_000_000)
            try store.save(AppSettings(calendar: CalendarScheduler.Configuration(skippedEvents: ["event-1": end])))
            #expect(store.load().calendar.skippedEvents == ["event-1": end])
        }
    }

    /// A hand-edited idle time outside the offered range would keep a model forever or reload it at every pause.
    @Test(arguments: [(0, 1), (500, 60)])
    func modelIdleMinutesIsClamped(written: Int, read: Int) throws {
        let settings = try JSONDecoder().decode(AppSettings.self, from: Data(#"{"modelIdleMinutes":\#(written)}"#.utf8))
        #expect(settings.modelIdleMinutes == read)
    }

    /// A hand-edited frame rate outside the offered ones falls back to 15; quality stays in the encoder's useful range.
    @Test(arguments: [
        (#"{"screenFPS":25}"#, 15, 0.75), (#"{"screenFPS":30}"#, 30, 0.75),
        (#"{"screenQuality":0.2}"#, 15, 0.4), (#"{"screenQuality":1.0}"#, 15, 0.95),
    ])
    func screenFPSAndQualityAreNormalized(json: String, fps: Int, quality: Double) throws {
        let settings = try JSONDecoder().decode(AppSettings.self, from: Data(json.utf8))
        #expect(settings.screenFPS == fps)
        #expect(settings.screenQuality == quality)
    }

    /// The remembered screen source keeps its display and, when picked, its area.
    @Test(arguments: [nil, CGRect(x: 10, y: 20, width: 640, height: 360)])
    func screenSourceRoundTrips(area: CGRect?) throws {
        try withTemporaryStore { store in
            let settings = AppSettings(screenSource: RememberedScreenSource(displayID: 69_734_208, area: area))
            try store.save(settings)
            #expect(store.load().screenSource == settings.screenSource)
        }
    }

    /// Playback plays both voices in both ears unless the user asked to split them.
    @Test(arguments: [#"{}"#, #"{"playbackChannels":"surround"}"#])
    func playbackChannelsDefaultsToMixed(json: String) throws {
        let settings = try JSONDecoder().decode(AppSettings.self, from: Data(json.utf8))
        #expect(settings.playbackChannels == .mixed)
    }

    @Test func playbackChannelsSplitRoundTrips() throws {
        let data = try JSONEncoder().encode(AppSettings(playbackChannels: .split))
        #expect(try JSONDecoder().decode(AppSettings.self, from: data).playbackChannels == .split)
    }

    /// The floating pill is medium unless the user picked another size.
    @Test(arguments: [#"{}"#, #"{"pillSize":"huge"}"#])
    func pillSizeDefaultsToMedium(json: String) throws {
        let settings = try JSONDecoder().decode(AppSettings.self, from: Data(json.utf8))
        #expect(settings.pillSize == .medium)
    }

    /// Summaries, chat answers and catch-ups are concise unless the user picked Full.
    @Test(arguments: [#"{}"#, #"{"summaryLength":"tiny","chatLength":"tiny","catchUpLength":"tiny"}"#])
    func answerLengthsDefaultToConcise(json: String) throws {
        let settings = try JSONDecoder().decode(AppSettings.self, from: Data(json.utf8))
        #expect([settings.summaryLength, settings.chatLength, settings.catchUpLength] == [.concise, .concise, .concise])
    }

    @Test func answerLengthsRoundTrip() throws {
        let data = try JSONEncoder().encode(
            AppSettings(summaryLength: .brief, chatLength: .full, catchUpLength: .concise))
        let settings = try JSONDecoder().decode(AppSettings.self, from: data)
        #expect([settings.summaryLength, settings.chatLength, settings.catchUpLength] == [.brief, .full, .concise])
    }

    /// "Video only" auto-delete is stored as `videoOnly`, not read back as the `audioOnly` fallback.
    @Test func autoDeleteModeVideoOnlyLoadsBack() throws {
        try withTemporaryStore { store in
            try Data(#"{"autoDeleteMode":"videoOnly"}"#.utf8).write(to: store.fileURL)
            #expect(store.load().autoDeleteMode.rawValue == "videoOnly")
        }
    }

    /// The transcript shows the video above the text unless the user hid it.
    @Test func transcriptVideoLayoutUnknownValueIsStacked() throws {
        let json = #"{"transcriptVideoLayout":"diagonal"}"#
        let settings = try JSONDecoder().decode(AppSettings.self, from: Data(json.utf8))
        #expect(settings.transcriptVideoLayout == .stacked)
    }

    /// The side-by-side layout is gone (the transcript shares the width with the AI panel): a stored one shows the
    /// video on top.
    @Test func transcriptVideoLayoutSideBySideLoadsAsStacked() throws {
        let json = #"{"transcriptVideoLayout":"sideBySide"}"#
        let settings = try JSONDecoder().decode(AppSettings.self, from: Data(json.utf8))
        #expect(settings.transcriptVideoLayout == .stacked)
    }

    /// Hidden is the one layout a user can pick that is not the default: it must survive a relaunch.
    @Test func transcriptVideoLayoutHiddenRoundTrips() throws {
        let data = try JSONEncoder().encode(AppSettings(transcriptVideoLayout: .hidden))
        #expect(try JSONDecoder().decode(AppSettings.self, from: data).transcriptVideoLayout == .hidden)
    }

    /// Notes shows as a panel unless the user picked the tab; a hand-edited split stays in `notesPanelFractionRange`.
    @Test(arguments: [
        (#"{"notesPosition":"sidebar","notesPanelFraction":5}"#, 0.8), (#"{"notesPanelFraction":-1}"#, 0.2),
    ])
    func notesSettingsAreNormalized(json: String, fraction: Double) throws {
        let settings = try JSONDecoder().decode(AppSettings.self, from: Data(json.utf8))
        #expect(settings.notesPosition == .panel)
        #expect(settings.notesPanelFraction == fraction)
    }

    /// The menu bar shows the file size while recording unless the user picked the icon alone or the elapsed time.
    @Test func menuBarRecordingInfoUnknownValueIsFileSize() throws {
        let json = #"{"menuBarRecordingDetail":"bitrate"}"#
        let settings = try JSONDecoder().decode(AppSettings.self, from: Data(json.utf8))
        #expect(settings.menuBarRecordingInfo == .fileSize)
    }

    /// Development builds wrote the old key with "iconOnly" before the default became the file size; it is ignored.
    @Test func menuBarRecordingInfoIgnoresTheOldKey() throws {
        let json = #"{"menuBarRecordingInfo":"iconOnly"}"#
        let settings = try JSONDecoder().decode(AppSettings.self, from: Data(json.utf8))
        #expect(settings.menuBarRecordingInfo == .fileSize)
    }

    @Test func menuBarRecordingInfoIconOnlyRoundTrips() throws {
        let data = try JSONEncoder().encode(AppSettings(menuBarRecordingInfo: .iconOnly))
        #expect(try JSONDecoder().decode(AppSettings.self, from: data).menuBarRecordingInfo == .iconOnly)
    }

    @Test func pillSizeLargeRoundTrips() throws {
        let data = try JSONEncoder().encode(AppSettings(pillSize: .large))
        #expect(try JSONDecoder().decode(AppSettings.self, from: data).pillSize == .large)
    }

    @Test func corruptFileFallsBackToDefaultsAndIsMovedAside() throws {
        try withTemporaryStore { store in
            let corrupt = Data("not json {".utf8)
            try corrupt.write(to: store.fileURL)

            #expect(store.load() == AppSettings())

            #expect(!FileManager.default.fileExists(atPath: store.fileURL.path))
            let names = try FileManager.default.contentsOfDirectory(atPath: store.directory.path)
            let aside = names.filter { $0.hasPrefix("settings.json.unreadable-") }
            #expect(aside.count == 1)
            let moved = try #require(aside.first)
            #expect(try Data(contentsOf: store.directory.appendingPathComponent(moved)) == corrupt)
        }
    }

    /// Runs `body` with a store in a fresh `tmp/<UUID>` folder, removed afterwards.
    private func withTemporaryStore(_ body: (SettingsStore) throws -> Void) throws {
        let directory = FileManager.default.temporaryDirectory
            .appendingPathComponent(UUID().uuidString, isDirectory: true)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: directory) }
        try body(SettingsStore(directory: directory))
    }
}
