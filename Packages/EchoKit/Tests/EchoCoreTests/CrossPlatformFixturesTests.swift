import AVFoundation
@testable import EchoCore
import Foundation
import Testing

/// File-format contract with the Windows port (`windows/`): the macOS encoders write `macos-written.json`, which the
/// C# models must round-trip, and the EchoCore types read the Windows-written JSON and CAF fixtures.
struct CrossPlatformFixturesTests {
    private static let writing = ProcessInfo.processInfo.environment["ECHODIAR_WRITE_FIXTURES"] == "1"
    private static let vietnamese = "Xin chào, cuộc họp"
    /// Calendar invitees: display names only, one with Vietnamese diacritics.
    private static let attendees = ["Nguyễn Thị Hương", "Anna Berg"]
    private static let conversationID = UUID(uuidString: "6F1C2A9E-3B4D-4E5F-8A7B-1C2D3E4F5A6B")!
    private static let chatID = UUID(uuidString: "0A1B2C3D-4E5F-4061-8273-94A5B6C7D8E9")!
    private static let catchUpID = UUID(uuidString: "5B0E3C1A-7D2F-4E8B-9A61-2C4D6E8F0A1B")!
    private static let bookmarkIDs = [
        UUID(uuidString: "9C8B7A6D-5E4F-4A3B-8C2D-1E0F9A8B7C6D")!,
        UUID(uuidString: "D1E2F3A4-B5C6-4D7E-8F90-A1B2C3D4E5F6")!,
    ]
    private static let tagIDs = [
        UUID(uuidString: "7A1B2C3D-4E5F-4A6B-8C7D-9E0F1A2B3C4D")!,
        UUID(uuidString: "E1F2A3B4-C5D6-4E7F-9A0B-1C2D3E4F5A6B")!,
    ]
    private static let parentFolderID = UUID(uuidString: "3C4D5E6F-7A8B-4C9D-8E0F-1A2B3C4D5E6F")!
    private static let childFolderID = UUID(uuidString: "8F9E0D1C-2B3A-4F5E-9D6C-7B8A9F0E1D2C")!
    private static let smartFolderID = UUID(uuidString: "B2C3D4E5-F6A7-4B8C-9D0E-F1A2B3C4D5E6")!
    /// The smart folder's filter, every field set.
    private static let smartFilter = LibraryFilter(
        tagIDs: tagIDs, sourceApps: ["Zoom", "Microsoft Teams"], folder: .folder(parentFolderID), hasSummary: true)
    /// 2026-10-21T09:30:15.25Z: fractional, and exact as a double (and in .NET ticks).
    private static let at = Date(timeIntervalSinceReferenceDate: 814_267_815.25)
    /// The same instant as ISO 8601 stores it, truncated to whole seconds.
    private static let atSeconds = Date(timeIntervalSinceReferenceDate: 814_267_815)

    /// `windows/tests/EchoDiar.Tests/Fixtures` in this checkout.
    private static func fixtures(_ file: String = #filePath) throws -> URL {
        // <root>/Packages/EchoKit/Tests/EchoCoreTests/<file>
        var root = URL(fileURLWithPath: file)
        for _ in 0..<5 { root.deleteLastPathComponent() }
        let folder = root.appendingPathComponent("windows/tests/EchoDiar.Tests/Fixtures", isDirectory: true)
        try #require(FileManager.default.fileExists(atPath: folder.appendingPathComponent("windows-written.json").path))
        return folder
    }

    private static func makeFolder() throws -> URL {
        let folder = FileManager.default.temporaryDirectory
            .appendingPathComponent("CrossPlatformFixturesTests-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        return folder
    }

    // MARK: - macOS → Windows

    /// Writes each file kind with the app's own encoder into `macos-written.json`, keyed by file name.
    @Test(.enabled(if: writing))
    func writesMacOSJsonFixture() throws {
        let folder = try Self.makeFolder()
        defer { try? FileManager.default.removeItem(at: folder) }

        try Self.conversation(folder: folder).write()
        try Self.transcript.write(to: folder)
        try Self.session.write(to: folder)
        try Self.chat.write(to: folder)
        try Self.tags.write(root: folder)
        try Self.folders.write(root: folder)
        var files: [String: Data] = [:]
        for name in [
            Conversation.fileName, Transcript.fileName, RecordingSession.fileName, ChatLog.fileName,
            LibraryTags.fileName, LibraryFolders.fileName,
        ] {
            files[name] = try Data(contentsOf: folder.appendingPathComponent(name))
        }
        files[ChatArchive.indexFileName] = try ChatArchive.Index(chats: [
            ChatArchive.Entry(id: Self.chatID, title: Self.vietnamese, archivedAt: Self.atSeconds, messageCount: 2),
        ]).encoded()
        files[Conversation.summaryIndexFileName] = try SummaryIndex(summaries: [
            SummaryVersion(
                number: 1, createdAt: Self.at, provider: "anthropic", model: "claude-sonnet-5-5", stopped: true,
                template: "standard", text: ""),
        ]).encoded()
        // `summaries/checklist.json` in a conversation folder; keyed by its bare name here.
        files[Checklist.fileName] = try Checklist(items: [
            Checklist.Entry(summaryVersion: 1, checked: [3, 0]),
            Checklist.Entry(summaryVersion: 2, checked: []),
        ]).encoded()
        files[CatchUpLog.fileName] = try CatchUpLog(catchUps: [
            CatchUp(
                id: Self.catchUpID, createdAt: Self.at, elapsed: 1234.5, throughLineID: 87, throughTime: 1220,
                fullPass: true, text: "## Now\n- " + Self.vietnamese, provider: "openai", model: "gpt-5-mini",
                stopped: true),
        ]).encoded()
        // Sorted by time; the second one has no label, so its key is omitted.
        files[Conversation.bookmarksFileName] = try BookmarkList(bookmarks: [
            Bookmark(id: Self.bookmarkIDs[0], time: 12.5, label: Self.vietnamese, createdAt: Self.at),
            Bookmark(id: Self.bookmarkIDs[1], time: 3725.25, createdAt: Self.at.addingTimeInterval(60)),
        ]).encoded()

        // Spliced as text, not re-serialized, so the bytes stay the encoders' own.
        let entries = try files.keys.sorted().map { name in
            let json = try #require(String(data: files[name]!, encoding: .utf8))
            return "  \"\(name)\" : " + json.replacingOccurrences(of: "\n", with: "\n  ")
        }
        let output = try Self.fixtures().appendingPathComponent("macos-written.json")
        try Data(("{\n" + entries.joined(separator: ",\n") + "\n}\n").utf8).write(to: output, options: .atomic)

        let written = try JSONSerialization.jsonObject(with: Data(contentsOf: output)) as? [String: Any]
        #expect(written?.keys.sorted() == files.keys.sorted())
        for name in [Conversation.fileName, RecordingSession.fileName] {
            #expect((written?[name] as? [String: Any])?["attendees"] as? [String] == Self.attendees)
        }
        #expect((written?[Conversation.fileName] as? [String: Any])?["aiTitled"] as? Bool == true)
    }

    /// The session's calendar invitees reach the conversation built from it; without any, neither file has the key,
    /// and files written before the key existed read as none.
    @Test
    func attendeesCopyFromTheSessionAndAreOmittedWhenEmpty() throws {
        let folder = try Self.makeFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        var session = RecordingSession(state: .stopped)
        session.attendees = Self.attendees
        #expect(Conversation(session: session, folder: folder, duration: 1).attendees == Self.attendees)

        session.attendees = []
        try session.write(to: folder)
        try Conversation(session: session, folder: folder, duration: 1).write()
        for name in [Conversation.fileName, RecordingSession.fileName] {
            let json = try String(contentsOf: folder.appendingPathComponent(name), encoding: .utf8)
            #expect(!json.contains("attendees"))
        }

        let old = #"{"id":"6F1C2A9E-3B4D-4E5F-8A7B-1C2D3E4F5A6B","pid":42,"createdAt":800000000,"startedAt":800000000}"#
        #expect(try JSONDecoder().decode(RecordingSession.self, from: Data(old.utf8)).attendees.isEmpty)
        #expect(try JSONDecoder().decode(Conversation.self, from: Data(old.utf8)).attendees.isEmpty)
    }

    /// A malformed `attendees` never fails the file: non-string and null names are skipped, a value that is not a
    /// list reads as none, and the cleaned list is what is written back. The Windows twin is in FileFormatTests.cs.
    @Test
    func attendeesDecodeLeniently() throws {
        func json(_ attendees: String) -> Data {
            Data(#"{"id":"6F1C2A9E-3B4D-4E5F-8A7B-1C2D3E4F5A6B","pid":42,"createdAt":800000000,"startedAt":800000000,"title":"T","attendees":\#(attendees)}"#.utf8)
        }
        func written(_ value: some Encodable) throws -> Any? {
            (try JSONSerialization.jsonObject(with: JSONEncoder().encode(value)) as? [String: Any])?["attendees"]
        }

        let session = try JSONDecoder().decode(RecordingSession.self, from: json(#"["A", null, 3, "B"]"#))
        let conversation = try JSONDecoder().decode(Conversation.self, from: json(#"["A", null, 3, "B"]"#))
        #expect(session.title == "T" && conversation.title == "T")
        #expect(session.attendees == ["A", "B"] && conversation.attendees == ["A", "B"])
        #expect(try written(session) as? [String] == ["A", "B"])
        #expect(try written(conversation) as? [String] == ["A", "B"])

        let wrongSession = try JSONDecoder().decode(RecordingSession.self, from: json(#""x""#))
        let wrongConversation = try JSONDecoder().decode(Conversation.self, from: json(#""x""#))
        #expect(wrongSession.title == "T" && wrongConversation.title == "T")
        #expect(wrongSession.attendees.isEmpty && wrongConversation.attendees.isEmpty)
        #expect(try written(wrongSession) == nil)
        #expect(try written(wrongConversation) == nil)
    }

    private static func conversation(folder: URL) -> Conversation {
        var conversation = Conversation(
            id: conversationID, title: vietnamese, customTitle: true, aiTitled: true, createdAt: at, duration: 61.5,
            sourceAppName: "Zoom", sourceBundleID: "us.zoom.xos", status: .transcribed, hasTranscript: true,
            hasSummary: true, sizeBytes: 1_234_567, folder: folder)
        conversation.skipsTranscription = true
        conversation.attendees = attendees
        return conversation
    }

    private static let transcript = Transcript(
        segments: [
            Transcript.Segment(
                id: UUID(uuidString: "11111111-2222-4333-8444-555555555555")!, start: 0.5, end: 2.75, channel: .mic,
                speaker: Transcript.Speaker.me, text: vietnamese, language: "vi"),
            Transcript.Segment(
                id: UUID(uuidString: "66666666-7777-4888-9999-AAAAAAAAAAAA")!, start: 3, end: 4.25, channel: .system,
                speaker: Transcript.Speaker.system(2), text: "Hello", language: "en"),
        ],
        speakerNames: ["s2": "Lan"], recognizedSpeakers: ["s2"], engineID: "whisper",
        modelID: "openai_whisper-small", engineFallback: "parakeet",
        notes: [Transcript.diarizationMissingNote], createdAt: at)

    private static var session: RecordingSession {
        var session = RecordingSession(
            id: conversationID, pid: 4242, state: .stopped, startedAt: at,
            sourceApps: [.init(name: "Zoom", bundleIDs: ["us.zoom.xos"], pids: [1234, 5678])], tapMode: .perApp,
            globalTapFallback: true, micDeviceName: "MacBook Pro Microphone", outputDeviceName: "MacBook Pro Speakers",
            languageMarkers: [.init(fileTime: 0, language: "vi")], probe: true)
        session.pauses = [.init(fileTime: 12.5, start: at.addingTimeInterval(-30), end: at)]
        session.endReason = "user"
        session.title = vietnamese
        session.video = .init(fileName: "video.mp4", source: .window, fps: 30, quality: 0.75, width: 2880, height: 1800)
        session.skipsTranscription = true
        session.attendees = attendees
        return session
    }

    /// One Vietnamese tag with a description, one with a color key neither app knows (kept as is) and no description.
    private static let tags = LibraryTags(tags: [
        LibraryTag(
            id: tagIDs[0], name: "Khách hàng", description: vietnamese, color: "teal",
            conversationIDs: [conversationID]),
        LibraryTag(id: tagIDs[1], name: "Roadmap", color: "chartreuse", conversationIDs: [conversationID]),
    ])

    /// A top-level folder, a subfolder with a description and the meeting, and a smart folder with every filter field.
    private static let folders = LibraryFolders(
        folders: [
            LibraryFolder(id: parentFolderID, name: "Dự án"),
            LibraryFolder(
                id: childFolderID, name: "Sao Mai", description: vietnamese, parentID: parentFolderID,
                conversationIDs: [conversationID]),
        ],
        smartFolders: [SmartFolder(id: smartFolderID, name: "Tóm tắt Zoom", filter: smartFilter)])

    private static let chat = ChatLog(title: vietnamese, messages: [
        ChatLog.Message(role: .user, text: vietnamese, timestamp: at),
        // The "/" checks Swift's `\/` escape on the Windows side.
        ChatLog.Message(
            role: .assistant, text: "Ship on Friday [00:05] / Thứ Sáu.", provider: "anthropic",
            model: "claude-sonnet-5-5", timestamp: at.addingTimeInterval(5),
            references: [ChatLog.Reference(number: 1, conversationID: conversationID, title: vietnamese)]),
        ChatLog.Message(role: .user, text: "Live: " + vietnamese, timestamp: at.addingTimeInterval(10), live: true),
    ])

    // MARK: - Windows → macOS

    /// The EchoCore types read every file kind the Windows port writes.
    @Test(.disabled(if: writing))
    func readsWindowsJsonFixture() throws {
        let data = try Data(contentsOf: Self.fixtures().appendingPathComponent("windows-written.json"))
        let root = try #require(try JSONSerialization.jsonObject(with: data) as? [String: Any])
        func entry(_ name: String) throws -> Data {
            try JSONSerialization.data(withJSONObject: #require(root[name]))
        }

        let conversation = try JSONDecoder().decode(Conversation.self, from: entry(Conversation.fileName))
        #expect(conversation.id == Self.conversationID)
        #expect(conversation.title == Self.vietnamese)
        #expect(conversation.status == .transcribed)
        #expect(conversation.attendees == Self.attendees)
        #expect(conversation.aiTitled)
        Self.expectDate(conversation.createdAt, Self.at)

        var transcript = try JSONDecoder().decode(Transcript.self, from: entry(Transcript.fileName))
        #expect(transcript.segments.map(\.id.uuidString) == [
            "11111111-2222-4333-8444-555555555555", "66666666-7777-4888-9999-AAAAAAAAAAAA",
        ])
        #expect(transcript.segments.map(\.channel) == [.mic, .system])
        #expect(transcript.segments.map(\.speaker) == ["me", "s2"])
        #expect(transcript.segments.first?.text == Self.vietnamese)
        #expect(transcript.speakerNames == ["s2": "Lan"])
        #expect(transcript.recognizedSpeakers == ["s2"])
        Self.expectDate(transcript.createdAt, Self.at)
        // Omitted when empty; a file without the key reads as none.
        transcript.recognizedSpeakers = []
        let unmarked = try JSONEncoder().encode(transcript)
        #expect(!String(decoding: unmarked, as: UTF8.self).contains("recognizedSpeakers"))
        #expect(try JSONDecoder().decode(Transcript.self, from: unmarked).recognizedSpeakers.isEmpty)

        let session = try JSONDecoder().decode(RecordingSession.self, from: entry(RecordingSession.fileName))
        #expect(session.id == Self.conversationID)
        #expect(session.state == .stopped)
        #expect(session.tapMode == .perApp)
        #expect(session.title == Self.vietnamese)
        #expect(session.attendees == Self.attendees)
        #expect(session.video == .init(
            fileName: "video.mp4", source: .window, fps: 15, quality: 0.75, width: 1280, height: 720))
        Self.expectDate(session.startedAt, Self.at)
        let pause = try #require(session.pauses.first)
        Self.expectDate(pause.start, Self.at.addingTimeInterval(-30))
        Self.expectDate(try #require(pause.end), Self.at)

        let chat = try ChatLog.decode(entry(ChatLog.fileName))
        #expect(chat.title == Self.vietnamese)
        #expect(chat.messages.map(\.role) == [.user, .assistant, .user])
        #expect(chat.messages.first?.text == Self.vietnamese)
        #expect(chat.messages.first { $0.role == .assistant }?.references?.first?.conversationID == Self.conversationID)
        #expect(chat.messages.contains { $0.live == true })
        Self.expectDate(try #require(chat.messages.first?.timestamp), Self.atSeconds)

        let chats = try ChatArchive.Index.decode(entry(ChatArchive.indexFileName)).chats
        #expect(chats.map(\.id) == [Self.chatID])
        #expect(chats.first?.title == Self.vietnamese)
        Self.expectDate(try #require(chats.first?.archivedAt), Self.atSeconds)

        let summaries = try SummaryIndex.decode(entry(Conversation.summaryIndexFileName)).summaries
        #expect(summaries.map(\.number) == [1])
        #expect(summaries.first?.stopped == true)
        #expect(summaries.first?.template == "standard")
        Self.expectDate(try #require(summaries.first?.createdAt), Self.atSeconds)

        // Written sorted on both apps; v2's empty set overrides its Markdown's own [x].
        let checklist = try Checklist.decode(entry(Checklist.fileName))
        #expect(checklist.items == [
            Checklist.Entry(summaryVersion: 1, checked: [0, 3]), Checklist.Entry(summaryVersion: 2, checked: []),
        ])
        #expect(checklist.checked(version: 2, markdown: "- [x] Done").isEmpty)

        let catchUps = try CatchUpLog.decode(entry(CatchUpLog.fileName)).catchUps
        #expect(catchUps.map(\.id) == [Self.catchUpID])
        #expect(catchUps.first?.throughLineID == 87)
        #expect(catchUps.first?.text == "## Now\n- " + Self.vietnamese)
        #expect(catchUps.first?.stopped == true)
        Self.expectDate(try #require(catchUps.first?.createdAt), Self.atSeconds)

        // Sorted by time; the second one has no label key.
        let bookmarks = try BookmarkList.decode(entry(Conversation.bookmarksFileName)).bookmarks
        try #require(bookmarks.count == 2)
        #expect(bookmarks.map(\.id) == Self.bookmarkIDs)
        #expect(bookmarks.map(\.time) == [12.5, 3725.25])
        #expect(bookmarks.map(\.label) == [Self.vietnamese, nil])
        Self.expectDate(bookmarks[0].createdAt, Self.atSeconds)
        Self.expectDate(bookmarks[1].createdAt, Self.atSeconds.addingTimeInterval(60))

        // The unknown color key is kept; the second tag has no description key.
        let tags = try JSONDecoder().decode(LibraryTags.self, from: entry(LibraryTags.fileName)).tags
        #expect(tags.map(\.id) == Self.tagIDs)
        #expect(tags.map(\.name) == ["Khách hàng", "Roadmap"])
        #expect(tags.map(\.description) == [Self.vietnamese, ""])
        #expect(tags.map(\.color) == ["teal", "chartreuse"])
        #expect(tags.map(\.conversationIDs) == [[Self.conversationID], [Self.conversationID]])

        let folders = try JSONDecoder().decode(LibraryFolders.self, from: entry(LibraryFolders.fileName))
        #expect(folders.folders.map(\.id) == [Self.parentFolderID, Self.childFolderID])
        #expect(folders.folders.map(\.parentID) == [nil, Self.parentFolderID])
        #expect(folders.folders.map(\.description) == ["", Self.vietnamese])
        #expect(folders.folders.map(\.conversationIDs) == [[], [Self.conversationID]])
        #expect(folders.path(of: Self.childFolderID) == "Dự án / Sao Mai")
        #expect(folders.smartFolders.map(\.id) == [Self.smartFolderID])
        #expect(folders.smartFolders.first?.name == "Tóm tắt Zoom")
        #expect(folders.smartFolders.first?.filter == Self.smartFilter)
    }

    private static func expectDate(
        _ date: Date, _ expected: Date, sourceLocation: SourceLocation = #_sourceLocation
    ) {
        #expect(abs(date.timeIntervalSince(expected)) < 1e-3, sourceLocation: sourceLocation)
    }

    /// AVAudioFile reads the Windows CAF writer's file as 16 kHz 2-channel PCM: a wrong format flag (endianness,
    /// float/int) would turn the 440 Hz sine into noise or swap it with the silent channel.
    @Test(.disabled(if: writing))
    func readsWindowsSineCaf() throws {
        let file = try AVAudioFile(forReading: Self.fixtures().appendingPathComponent("windows-sine.caf"))
        #expect(file.fileFormat.sampleRate == 16_000)
        #expect(file.fileFormat.channelCount == 2)
        #expect(file.length == 16_000)

        let buffer = try #require(AVAudioPCMBuffer(pcmFormat: file.processingFormat, frameCapacity: 16_000))
        try file.read(into: buffer)
        let channels = try #require(buffer.floatChannelData)
        let mic = UnsafeBufferPointer(start: channels[0], count: Int(buffer.frameLength))
        let system = UnsafeBufferPointer(start: channels[1], count: Int(buffer.frameLength))

        let micPeak = mic.map(abs).max() ?? 0
        #expect(micPeak >= 0.45 && micPeak <= 0.55)
        let crossings = zip(mic, mic.dropFirst()).filter { ($0 < 0) != ($1 < 0) }.count
        #expect(abs(crossings - 880) <= 20)
        #expect((system.map(abs).max() ?? 0) < 0.001)
    }

    /// `ECHODIAR_DECODE_FOLDER`: a real conversation folder recorded on Windows. Only read, never written.
    private static let decodeFolder = ProcessInfo.processInfo.environment["ECHODIAR_DECODE_FOLDER"]
        .map { URL(fileURLWithPath: ($0 as NSString).expandingTildeInPath, isDirectory: true) }

    /// The app's readers decode a real Windows folder, and its audio has speech on the system channel: a Float32/Int16
    /// or endianness mistake reads as clipped noise (RMS above 0.5).
    @Test(.enabled(if: decodeFolder != nil))
    func decodesRealWindowsFolder() throws {
        let folder = try #require(Self.decodeFolder)
        _ = try Conversation.read(from: folder)
        _ = try Transcript.read(from: folder)
        let session = try RecordingSession.read(from: folder)

        let url = try #require(ConversationFiles.audioURL(in: folder, fileName: session.audioFileName))
        let file = try AVAudioFile(forReading: url)
        let duration = Double(file.length) / file.fileFormat.sampleRate
        #expect(duration > 0)
        try #require(file.processingFormat.channelCount >= 2)

        let frames = AVAudioFrameCount(min(file.length, AVAudioFramePosition(file.processingFormat.sampleRate * 10)))
        let buffer = try #require(AVAudioPCMBuffer(pcmFormat: file.processingFormat, frameCapacity: frames))
        try file.read(into: buffer, frameCount: frames)
        let channels = try #require(buffer.floatChannelData)
        let mic = UnsafeBufferPointer(start: channels[0], count: Int(buffer.frameLength))
        let system = UnsafeBufferPointer(start: channels[1], count: Int(buffer.frameLength))
        func rms(_ samples: UnsafeBufferPointer<Float>) -> Float {
            (samples.reduce(0) { $0 + $1 * $1 } / Float(max(samples.count, 1))).squareRoot()
        }
        let micRMS = rms(mic), systemRMS = rms(system)
        print("decodesRealWindowsFolder: \(session.audioFileName) duration \(duration) s, "
            + "\(file.fileFormat.channelCount) ch, mic RMS \(micRMS), system RMS \(systemRMS)")

        #expect(systemRMS > 0.01 && systemRMS < 0.5)
        #expect(mic.allSatisfy { $0.isFinite })
        #expect(micRMS < 0.5)
    }
}
