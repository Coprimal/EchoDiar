import Darwin
import Foundation
import Testing
@testable import EchoAudio

/// A live transcript started mid-recording: the sink attached to a running writer gets every block from the file
/// position it was handed, and a stopped writer attaches nothing.
struct AttachLiveSinkTests {
    @Test func attachedSinkGetsEveryBlockFromItsOffset() throws {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent("\(UUID().uuidString).caf")
        defer { try? FileManager.default.removeItem(at: url) }
        let writer = try ChannelWriter(fileURL: url)
        let mic = RingBuffer(capacityFrames: 16_000, sampleRate: 16_000)
        let system = RingBuffer(capacityFrames: 16_000, sampleRate: 16_000)
        let format = ChannelWriter.SourceFormat(sampleRate: 16_000, channels: 1)
        try writer.start(micRing: mic, systemRing: system, micFormat: format, systemFormat: format)
        let tone = (0..<8_000).map { Float(sin(Double($0) * 2 * .pi * 440 / 16_000) * 0.5) }
        mic.write(tone, count: tone.count, hostTime: mach_absolute_time())
        Thread.sleep(forTimeInterval: 0.6)
        // Paused, the file position stands still: the offset handed to the factory is the one in the stats.
        writer.pause()
        let received = Received()
        var offset: Int64?
        let attached = writer.attachLiveSink { framesWritten in
            offset = framesWritten
            return { _, frames, channels in
                received.frames += frames
                received.channels = channels
            }
        }
        #expect(attached)
        let from = try #require(offset)
        #expect(from > 0)
        #expect(from == writer.stats.framesWritten)
        writer.resume()
        Thread.sleep(forTimeInterval: 0.6)
        try writer.stop()
        #expect(writer.stats.failure == nil)
        #expect(received.frames > 0)
        #expect(Int64(received.frames) == writer.stats.framesWritten - from)
        #expect(received.channels == ChannelWriter.channelCount)

        var called = false
        #expect(!writer.attachLiveSink { _ in
            called = true
            return nil
        })
        #expect(!called)
    }

    /// What the sink got, on the writer queue; read after `stop`.
    private final class Received {
        var frames = 0
        var channels = 0
    }
}
