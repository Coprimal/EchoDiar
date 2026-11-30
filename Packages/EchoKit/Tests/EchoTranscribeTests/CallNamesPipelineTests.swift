@testable import EchoTranscribe
import AVFoundation
import EchoAI
import EchoCore
import Foundation
import Testing

/// `call-names.json` in the conversation folder names the system channel's speakers in `transcript.json`; a missing or
/// corrupt file leaves them unnamed and the job still succeeds. The fake cloud ASR labels two speakers.
struct CallNamesPipelineTests {
    @Test func callNamesNameTheSystemSpeakers() async throws {
        let transcript = try await Self.transcribe { folder in
            try CallNames(samples: [
                CallSample(fileTime: 0, speaking: ["Alice"], participants: ["Alice", "Bob", "Me"], me: "Me"),
                CallSample(fileTime: 1, speaking: ["Bob"], participants: ["Alice", "Bob", "Me"], me: "Me"),
            ]).save(to: folder)
        }

        let speakers = Dictionary(uniqueKeysWithValues: transcript.segments.map { ($0.text, $0.speaker) })
        #expect(transcript.speakerNames == [speakers["hello there"]!: "Alice", speakers["general kenobi"]!: "Bob"])
    }

    @Test func noCallNamesFileNamesNobody() async throws {
        let transcript = try await Self.transcribe { _ in }
        #expect(transcript.speakerNames.isEmpty)
    }

    @Test func aCorruptCallNamesFileNamesNobody() async throws {
        let transcript = try await Self.transcribe { folder in
            try Data("{not json".utf8).write(to: folder.appendingPathComponent(CallNames.fileName))
        }
        #expect(transcript.speakerNames.isEmpty)
    }

    /// Speakers off: the one lumped speaker is everyone, so it takes no call name, even from a one-on-one call.
    @Test func speakersOffNameNobody() async throws {
        let transcript = try await Self.transcribe(diarize: false) { folder in
            try CallNames(samples: [
                CallSample(fileTime: 0, speaking: [], participants: ["Alice", "Me"], me: "Me"),
                CallSample(fileTime: 1, speaking: [], participants: ["Alice", "Me"], me: "Me"),
            ]).save(to: folder)
        }
        #expect(transcript.speakerNames.isEmpty)
    }

    /// Transcribes a 2 s stereo recording, speakers on unless `diarize` is false, after `prepare` ran on its folder;
    /// the job must succeed.
    private static func transcribe(diarize: Bool = true, prepare: (URL) throws -> Void) async throws -> Transcript {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let session = RecordingSession(state: .stopped, audioFileName: "audio.caf")
        let folder = session.folder(in: root)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        try session.write(to: folder)
        try writeStereo(seconds: 2, to: folder.appendingPathComponent(session.audioFileName))
        try prepare(folder)
        let pipeline = TranscriptionPipeline(
            modelStore: ModelStore(root: root.appendingPathComponent("Models")), gate: ModelLoadGate(),
            deferWhenConstrained: false)
        let job = TranscriptionJob(conversationID: session.id, folder: folder, processNow: true, diarize: diarize)

        _ = try await pipeline.transcribe(
            job, cloud: CloudEngine(engineID: "cloud:fake", name: "Fake", model: "", transcriber: FakeTranscriber()))

        #expect(try Conversation.read(from: folder).status == .transcribed)
        return try Transcript.read(from: folder)
    }

    /// Returns two segments with distinct provider speaker labels.
    private final class FakeTranscriber: CloudTranscriber {
        func transcribe(file: URL, language: String?, diarize: Bool) async throws -> [CloudSegment] {
            [
                CloudSegment(start: 0, end: 0.8, text: "hello there", speaker: "A"),
                CloudSegment(start: 1, end: 1.8, text: "general kenobi", speaker: "B"),
            ]
        }
    }

    /// A 16 kHz stereo Float32 CAF: silent mic (ch0, skipped), a 440 Hz tone on the system channel (ch1).
    private static func writeStereo(seconds: Int, to url: URL) throws {
        let frames = seconds * 16_000
        let format = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: 16_000, channels: 2, interleaved: false)!
        let file = try AVAudioFile(forWriting: url, settings: format.settings, commonFormat: .pcmFormatFloat32, interleaved: false)
        let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(frames))!
        buffer.frameLength = buffer.frameCapacity
        for index in 0..<frames {
            buffer.floatChannelData![0][index] = 0
            buffer.floatChannelData![1][index] = Float(sin(Double(index) * 2 * .pi * 440 / 16_000) * 0.5)
        }
        try file.write(from: buffer)
    }
}
