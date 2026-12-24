@testable import EchoTranscribe
import AVFoundation
import EchoAI
import EchoCore
import Foundation
import Synchronization
import Testing

/// Remembered voices through the pipeline: "Remember" on a transcript, and the name in the next one. The fake embedder
/// tells the voices apart by how loud a clip is. The C# twin is in windows/tests/EchoDiar.Tests/Transcribe/PipelineTests.cs.
final class VoicePipelineTests {
    private static let seconds = 120
    /// The speakers take turns of 10 s, so each has just enough speech.
    private static let alice: Float = 0.5, bob: Float = 0.25, me: Float = 0.1

    private let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
    private let store: VoiceStore
    private let embedder = FakeEmbedder()

    init() {
        store = VoiceStore(directory: root.appendingPathComponent("Settings"))
    }

    deinit { try? FileManager.default.removeItem(at: root) }

    /// With `streamed`, a cloud realtime stream gave the transcript, so the job itself never extracts the system channel.
    @Test(arguments: [false, true])
    func aRememberedVoiceNamesItsSpeakerAndMarksIt(streamed: Bool) async throws {
        let recording = try makeRecording()
        let first = try await transcribe(recording, streamed: streamed)
        #expect(first.speakerNames.isEmpty)
        #expect(first.modelID == (streamed ? "rt-model" : nil))
        guard case .saved = try await remember("s1", as: "Alice", in: recording, first) else {
            Issue.record("not saved")
            return
        }

        let second = try await transcribe(recording, streamed: streamed)
        #expect(second.speakerNames == ["s1": "Alice"])
        #expect(second.recognizedSpeakers == ["s1"])

        // Speakers off: the one speaker is everyone.
        let calls = embedder.calls
        let lumped = try await transcribe(recording, streamed: streamed, diarize: false)
        #expect(lumped.speakerNames.isEmpty && lumped.recognizedSpeakers.isEmpty)
        #expect(embedder.calls == calls)
    }

    @Test func withoutRememberedVoicesTheEmbedderIsNeverCalled() async throws {
        let transcript = try await transcribe(try makeRecording())
        #expect(transcript.speakerNames.isEmpty)
        #expect(embedder.calls == 0)
    }

    @Test func aFailingEmbedderLeavesTheTranscriptUnnamed() async throws {
        try await seed("Alice", [1, 0, 0])
        embedder.fails = true
        let recording = try makeRecording()
        let transcript = try await transcribe(recording)
        #expect(embedder.calls == 1)
        #expect(Set(transcript.segments.map(\.speaker)) == ["s1", "s2"])
        #expect(transcript.speakerNames.isEmpty && transcript.recognizedSpeakers.isEmpty && transcript.notes.isEmpty)
        #expect(try Conversation.read(from: recording.folder).status == .transcribed)
    }

    /// The first file is the user's own microphone, whose voice must never be stored as somebody else's.
    @Test func twoMonoFilesGiveTheVoiceOfTheSystemFile() async throws {
        let recording = try makeRecording(twoFiles: true)
        let segments = Self.turns.map {
            Transcript.Segment(start: $0.start, end: $0.end, channel: .system, speaker: $0.speaker == "A" ? "s1" : "s2", text: "")
        }
        guard case .saved = try await remember("s1", as: "Alice", in: recording, Transcript(segments: segments)) else {
            Issue.record("not saved")
            return
        }
        #expect(await store.people.map { $0.samples.map(\.vector) } == [[[1, 0, 0]]])
    }

    @Test func aVoiceMovedToACorrectedNameIsRecognizedUnderIt() async throws {
        let recording = try makeRecording()
        let first = try await transcribe(recording)
        _ = try await remember("s1", as: "Alcie", in: recording, first)
        guard case .soundsLike(let pending) = try await remember("s1", as: "Alice", in: recording, first) else {
            Issue.record("not asked")
            return
        }
        #expect(pending.personName == "Alcie")
        #expect(await store.people.map(\.name) == ["Alcie"])
        guard case .saved = try await pipeline().rememberVoice(pending, samePerson: true) else {
            Issue.record("not saved")
            return
        }
        #expect(await store.people.map(\.name) == ["Alice"])
        #expect(try await transcribe(recording).speakerNames == ["s1": "Alice"])
    }

    /// Everybody alike is asked about, the most alike first, and only the people who are the same person move.
    @Test func differentPeopleKeepTheirVoices() async throws {
        try await seed("Bea", [0.9, 0.4, 0])
        try await seed("Cara", [0.95, 0.3, 0])
        let cara = try #require(await store.people.last)
        let recording = try makeRecording()
        var result = try await remember("s1", as: "Alice", in: recording, try await transcribe(recording))
        let calls = embedder.calls
        for (name, samePerson) in [("Cara", false), ("Bea", true)] {
            guard case .soundsLike(let pending) = result else {
                Issue.record("not asked about \(name)")
                return
            }
            #expect(pending.personName == name)
            #expect(await store.people.map(\.name) == ["Bea", "Cara"])
            result = try await pipeline().rememberVoice(pending, samePerson: samePerson)
        }
        guard case .saved = result else {
            Issue.record("not saved")
            return
        }
        #expect(embedder.calls == calls)
        let people = await store.people
        #expect(people.map(\.name) == ["Cara", "Alice"])
        #expect(people.first == cara)
        #expect(people.last?.samples.map(\.vector) == [[0.9, 0.4, 0], [1, 0, 0]])
    }

    // MARK: Helpers

    private struct Recording {
        let session: RecordingSession
        let folder: URL
        let systemFileName: String?
    }

    private static let turns = (0..<seconds / 10).map {
        CloudSegment(
            start: Double($0 * 10), end: Double($0 * 10 + 10), text: "words \($0)", speaker: $0 % 2 == 0 ? "A" : "B")
    }

    private func pipeline() -> TranscriptionPipeline {
        TranscriptionPipeline(
            modelStore: ModelStore(root: root.appendingPathComponent("Models")), gate: ModelLoadGate(),
            deferWhenConstrained: false, voiceStore: store, voiceEmbedder: { [embedder] in embedder })
    }

    private func seed(_ name: String, _ vector: [Float]) async throws {
        let sample = VoiceStore.Sample(embedder: embedder.id, vector: vector)
        #expect(try await store.remember(sample, ticket: store.ticket(for: name)))
    }

    private func remember(
        _ speaker: String, as name: String, in recording: Recording, _ transcript: Transcript
    ) async throws -> RememberVoiceResult {
        try await pipeline().rememberVoice(
            folder: recording.folder, systemFileName: recording.systemFileName, speaker: speaker,
            segments: transcript.segments, name: name)
    }

    private func transcribe(
        _ recording: Recording, streamed: Bool = true, diarize: Bool = true
    ) async throws -> Transcript {
        let prior = PriorTranscription(
            engineID: "cloud:fake", mic: [],
            system: Self.turns.map { RawSegment(start: $0.start, end: $0.end, text: $0.text, speaker: $0.speaker) },
            micGaps: [], systemGaps: [], duration: Double(Self.seconds), modelID: "rt-model")
        let job = TranscriptionJob(
            conversationID: recording.session.id, folder: recording.folder, processNow: true, diarize: diarize,
            prior: streamed ? prior : nil)
        _ = try await pipeline().transcribe(
            job, cloud: CloudEngine(engineID: "cloud:fake", name: "Fake", model: "", transcriber: FakeTranscriber()))
        return try Transcript.read(from: recording.folder)
    }

    /// Alice and Bob on the system channel. The microphone is silent, or "me" all the time in a file of its own.
    private func makeRecording(twoFiles: Bool = false) throws -> Recording {
        let session = RecordingSession(state: .stopped, audioFileName: twoFiles ? "audio-mic.caf" : "audio.caf")
        let folder = session.folder(in: root)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try session.write(to: folder)
        let system = Self.turns.map { $0.speaker == "A" ? Self.alice : Self.bob }
        let audio = folder.appendingPathComponent(session.audioFileName)
        if twoFiles {
            try Self.write([system.map { _ in Self.me }], to: audio)
            try Self.write([system], to: folder.appendingPathComponent("audio-system.caf"))
        } else {
            try Self.write([system.map { _ in 0 }, system], to: audio)
        }
        return Recording(session: session, folder: folder, systemFileName: twoFiles ? "audio-system.caf" : nil)
    }

    /// A 16 kHz Float32 CAF; each channel has the given level in each turn.
    private static func write(_ channels: [[Float]], to url: URL) throws {
        let format = AVAudioFormat(
            commonFormat: .pcmFormatFloat32, sampleRate: 16_000, channels: AVAudioChannelCount(channels.count),
            interleaved: false)!
        let file = try AVAudioFile(
            forWriting: url, settings: format.settings, commonFormat: .pcmFormatFloat32, interleaved: false)
        let turnFrames = 160_000
        let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(turnFrames))!
        buffer.frameLength = buffer.frameCapacity
        for turn in channels[0].indices {
            for (channel, levels) in channels.enumerated() {
                buffer.floatChannelData![channel].update(repeating: levels[turn], count: turnFrames)
            }
            try file.write(from: buffer)
        }
    }

    /// Labels the two speakers when asked to.
    private struct FakeTranscriber: CloudTranscriber {
        func transcribe(file: URL, language: String?, diarize: Bool) async throws -> [CloudSegment] {
            VoicePipelineTests.turns.map {
                CloudSegment(start: $0.start, end: $0.end, text: $0.text, speaker: diarize ? $0.speaker : nil)
            }
        }
    }

    private final class FakeEmbedder: VoiceEmbedder {
        struct Failure: Error {}

        /// A measured one: its similarity limit is about 0.79.
        let id = "pyannote-community-1@df2625ac79a7ac6b65ad868fee6d80f320da4232#2"
        private let state = Mutex((calls: 0, fails: false))
        var calls: Int { state.withLock { $0.calls } }
        var fails: Bool {
            get { state.withLock { $0.fails } }
            set { state.withLock { $0.fails = newValue } }
        }

        func embed(clips: [[Float]]) async throws -> [ClipVoice] {
            try state.withLock {
                $0.calls += 1
                if $0.fails { throw Failure() }
            }
            return clips.map { clip in
                let level = clip.reduce(0, +) / Float(clip.count)
                if abs(level - VoicePipelineTests.alice) < 0.05 { return .vector([1, 0, 0]) }
                return .vector(abs(level - VoicePipelineTests.bob) < 0.05 ? [0, 1, 0] : [0, 0, 1])
            }
        }
    }
}
