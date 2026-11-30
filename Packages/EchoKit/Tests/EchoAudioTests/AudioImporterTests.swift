import AVFoundation
import EchoCore
import Foundation
import Testing
@testable import EchoAudio

/// An imported file must land as a finished recording (recorder-format CAF, session and conversation files) in its
/// final folder, and a failed import must leave nothing behind. Every test uses its own temporary root and source
/// folder, never Application Support.
struct AudioImporterTests {
    @Test func importsStereoWAVAsRecorderFormatCAF() async throws {
        try await withTemporaryDirectories { root, sources in
            let wav = sources.appendingPathComponent("Team call.wav")
            try writeStereoSine(to: wav, sampleRate: 44_100, seconds: 2)

            let conversation = try await AudioImporter.importFile(wav, into: root)

            let folder = conversation.folder
            #expect(folder.deletingLastPathComponent().standardizedFileURL == root.standardizedFileURL)
            let caf = try AVAudioFile(forReading: folder.appendingPathComponent("audio.caf"), commonFormat: .pcmFormatFloat32, interleaved: false)
            #expect(caf.fileFormat.channelCount == 2)
            #expect(caf.fileFormat.sampleRate == 16_000)
            #expect(caf.fileFormat.commonFormat == .pcmFormatInt16)
            let duration = Double(caf.length) / caf.fileFormat.sampleRate
            #expect(abs(duration - 2.0) <= 0.05)
            let peaks = try channelPeaks(of: caf)
            #expect(peaks[0] <= 1e-4)
            #expect(peaks[1] > 0.1)

            #expect(FileManager.default.fileExists(atPath: folder.appendingPathComponent(RecordingSession.fileName).path))
            #expect(FileManager.default.fileExists(atPath: folder.appendingPathComponent(Conversation.fileName).path))
            #expect(try RecordingSession.read(from: folder).title == "Team call")
            #expect(try Conversation.read(from: folder).title == "Team call")
            #expect(conversation.title == "Team call")
            #expect(try stagingEntries(in: root).isEmpty)
        }
    }

    @Test func unreadableFileThrowsAndLeavesNoFolder() async throws {
        try await withTemporaryDirectories { root, sources in
            let garbage = sources.appendingPathComponent("x.mp3")
            try Data((0..<4_096).map { UInt8(truncatingIfNeeded: $0 &* 37 &+ 11) }).write(to: garbage)

            await #expect(throws: (any Error).self) {
                _ = try await AudioImporter.importFile(garbage, into: root)
            }

            #expect(try FileManager.default.contentsOfDirectory(atPath: root.path).isEmpty)
        }
    }

    // MARK: - Helpers

    /// A 440 Hz sine at half scale on both channels.
    private func writeStereoSine(to url: URL, sampleRate: Double, seconds: Double) throws {
        let format = try #require(AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: sampleRate, channels: 2, interleaved: false))
        let frames = AVAudioFrameCount(sampleRate * seconds)
        let buffer = try #require(AVAudioPCMBuffer(pcmFormat: format, frameCapacity: frames))
        buffer.frameLength = frames
        for frame in 0..<Int(frames) {
            let sample = Float(0.5 * sin(2 * Double.pi * 440 * Double(frame) / sampleRate))
            buffer.floatChannelData![0][frame] = sample
            buffer.floatChannelData![1][frame] = sample
        }
        let settings: [String: Any] = [
            AVFormatIDKey: kAudioFormatLinearPCM,
            AVSampleRateKey: sampleRate,
            AVNumberOfChannelsKey: 2,
            AVLinearPCMBitDepthKey: 16,
            AVLinearPCMIsFloatKey: false,
            AVLinearPCMIsBigEndianKey: false,
        ]
        let file = try AVAudioFile(forWriting: url, settings: settings, commonFormat: .pcmFormatFloat32, interleaved: false)
        try file.write(from: buffer)
    }

    /// Peak absolute sample of each channel, in Float32 full scale.
    private func channelPeaks(of file: AVAudioFile) throws -> [Float] {
        let buffer = try #require(AVAudioPCMBuffer(pcmFormat: file.processingFormat, frameCapacity: AVAudioFrameCount(file.length)))
        try file.read(into: buffer)
        let frames = Int(buffer.frameLength)
        return (0..<Int(buffer.format.channelCount)).map { channel in
            let samples = buffer.floatChannelData![channel]
            return (0..<frames).reduce(Float(0)) { max($0, abs(samples[$1])) }
        }
    }

    private func stagingEntries(in root: URL) throws -> [String] {
        try FileManager.default.contentsOfDirectory(atPath: root.path).filter { $0.hasPrefix(AudioImporter.stagingPrefix) }
    }

    /// A conversations root and a separate source folder, so the root holds only what the import wrote.
    private func withTemporaryDirectories(_ body: (URL, URL) async throws -> Void) async throws {
        let base = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        let root = base.appendingPathComponent("Conversations", isDirectory: true)
        let sources = base.appendingPathComponent("Sources", isDirectory: true)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        try FileManager.default.createDirectory(at: sources, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: base) }
        try await body(root, sources)
    }
}
