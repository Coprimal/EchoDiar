import Accelerate
import AudioToolbox
import AVFoundation
import Darwin
import EchoCore
import Foundation
import Synchronization

public enum AudioImporterError: Error, Sendable, Equatable {
    /// `AVAudioFile` cannot open or read the source (`NSError.code`).
    case unreadable(code: Int)
    /// The source decodes to no audio.
    case empty
    case converterUnavailable(sampleRate: Double, channels: Int)
    /// `NSError.code` of the failed `AVAudioConverter.convert`.
    case conversion(code: Int)
    case createFile(OSStatus)
    case setClientFormat(OSStatus)
    case write(OSStatus)
    case close(OSStatus)
}

/// Imports an audio file (anything `AVAudioFile` reads: mp3, m4a, wav, aiff, …) as a new conversation laid out like a
/// finished recording, so compression and transcription treat it as one: `audio.caf` in the recorder's format
/// (2-channel Int16 16 kHz, see `ChannelWriter`) with ch0 "Me" silent and ch1 every source channel averaged to mono,
/// a `stopped` `session.json` and a `ready` `conversation.json`.
///
/// The folder is built as `.import-<uuid>` in the conversations root (hidden: the library scan, launch recovery and
/// the compression sweep skip it) and renamed to the session's `folderName` once complete. On any failure, including
/// Task cancellation between chunks, the hidden folder is deleted. Hidden folders left by a crash are deleted at the
/// start of the next import; those of imports still running in this process are kept, so imports may run concurrently.
public enum AudioImporter {
    public static let stagingPrefix = ".import-"

    private static let chunkFrames: AVAudioFrameCount = 8_192
    /// Staging folder names of the imports running in this process.
    private static let running = Mutex(Set<String>())

    /// The recorder's file format, as `ChannelWriter` writes it.
    private static var fileFormat: AudioStreamBasicDescription {
        let channels = UInt32(ChannelWriter.channelCount)
        return AudioStreamBasicDescription(
            mSampleRate: ChannelWriter.sampleRate,
            mFormatID: kAudioFormatLinearPCM,
            mFormatFlags: kAudioFormatFlagIsSignedInteger | kAudioFormatFlagIsPacked,
            mBytesPerPacket: 2 * channels,
            mFramesPerPacket: 1,
            mBytesPerFrame: 2 * channels,
            mChannelsPerFrame: channels,
            mBitsPerChannel: 16,
            mReserved: 0
        )
    }

    /// Decodes `url` off the main thread into a new conversation folder in `root` and returns its conversation, with
    /// `folder` set to the final folder. Title: the file name without its extension. `createdAt` (and the session's
    /// `startedAt`, hence the folder name): the time of the import, not the file's date, so the import lists as the
    /// newest conversation. `language` is the session's language marker at 0, as a recording's.
    @concurrent
    public static func importFile(
        _ url: URL, into root: URL = RecordingSession.conversationsRoot, language: String = "auto"
    ) async throws -> Conversation {
        let fm = FileManager.default
        try fm.createDirectory(at: root, withIntermediateDirectories: true)
        let stagingName = stagingPrefix + UUID().uuidString.lowercased()
        running.withLock { _ = $0.insert(stagingName) }
        defer { running.withLock { _ = $0.remove(stagingName) } }
        removeStale(in: root)

        let staging = root.appendingPathComponent(stagingName, isDirectory: true)
        do {
            try fm.createDirectory(at: staging, withIntermediateDirectories: false)
            let name = url.deletingPathExtension().lastPathComponent.trimmingCharacters(in: .whitespacesAndNewlines)
            let session = RecordingSession(
                state: .stopped,
                languageMarkers: [.init(fileTime: 0, language: language)],
                audioFileName: AudioCompressor.cafFileName,
                title: name.isEmpty ? nil : name
            )
            let duration = try decode(url, to: staging.appendingPathComponent(session.audioFileName))
            try session.write(to: staging)
            var conversation = Conversation(session: session, folder: staging, duration: duration)
            // The file name is a default title, not the user's: the AI (or the first summary) may replace it.
            conversation.customTitle = false
            conversation.sizeBytes = LibraryStore.sizeOnDisk(of: staging)
            try conversation.write()
            try Task.checkCancellation()
            let folder = session.folder(in: root)
            try fm.moveItem(at: staging, to: folder)
            conversation.folder = folder
            return conversation
        } catch {
            try? fm.removeItem(at: staging)
            throw error
        }
    }

    /// Deletes `.import-*` entries of `root` that no running import owns (left by a crash).
    private static func removeStale(in root: URL) {
        let names = (try? FileManager.default.contentsOfDirectory(atPath: root.path)) ?? []
        let live = running.withLock { $0 }
        for name in names where name.hasPrefix(stagingPrefix) && !live.contains(name) {
            try? FileManager.default.removeItem(at: root.appendingPathComponent(name, isDirectory: true))
        }
    }

    // MARK: - Decoding

    /// Streams `source` chunk by chunk into a recorder-format CAF at `destination`: channels averaged to mono,
    /// resampled to 16 kHz, written on the system channel; the mic channel stays silent. Returns the seconds written.
    private static func decode(_ source: URL, to destination: URL) throws -> Double {
        let file: AVAudioFile
        do {
            file = try AVAudioFile(forReading: source, commonFormat: .pcmFormatFloat32, interleaved: false)
        } catch {
            throw AudioImporterError.unreadable(code: (error as NSError).code)
        }
        let format = file.processingFormat
        let channels = Int(format.channelCount)
        let outputCapacity = AVAudioFrameCount((Double(chunkFrames) * ChannelWriter.sampleRate / max(format.sampleRate, 1)).rounded(.up)) + 64
        guard channels > 0, format.sampleRate > 0,
              let monoFormat = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: format.sampleRate, channels: 1, interleaved: false),
              let outputFormat = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: ChannelWriter.sampleRate, channels: 1, interleaved: false),
              let converter = AVAudioConverter(from: monoFormat, to: outputFormat),
              let input = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: chunkFrames),
              let mono = AVAudioPCMBuffer(pcmFormat: monoFormat, frameCapacity: chunkFrames),
              let output = AVAudioPCMBuffer(pcmFormat: outputFormat, frameCapacity: outputCapacity) else {
            throw AudioImporterError.converterUnavailable(sampleRate: format.sampleRate, channels: channels)
        }

        var fileFormat = Self.fileFormat
        var created: ExtAudioFileRef?
        var status = ExtAudioFileCreateWithURL(destination as CFURL, kAudioFileCAFType, &fileFormat, nil, AudioFileFlags.eraseFile.rawValue, &created)
        guard status == noErr, let caf = created else { throw AudioImporterError.createFile(status) }
        var isOpen = true
        defer { if isOpen { ExtAudioFileDispose(caf) } }
        status = ExtAudioFileSetProperty(caf, kExtAudioFileProperty_ClientDataFormat, UInt32(MemoryLayout<AudioStreamBasicDescription>.size), &fileFormat)
        guard status == noErr else { throw AudioImporterError.setClientFormat(status) }

        var writer = Writer(file: caf, capacity: Int(outputCapacity))
        var finished = false
        while !finished {
            try Task.checkCancellation()
            input.frameLength = 0
            if file.framePosition < file.length {
                do {
                    try file.read(into: input, frameCount: chunkFrames)
                } catch {
                    throw AudioImporterError.unreadable(code: (error as NSError).code)
                }
            }
            finished = input.frameLength == 0
            mixDown(input, into: mono)
            try convert(mono, with: converter, into: output, end: finished) { try writer.write(output) }
        }

        isOpen = false
        status = ExtAudioFileDispose(caf)
        guard status == noErr else { throw AudioImporterError.close(status) }
        let fd = open(destination.path, O_RDONLY)
        if fd >= 0 {
            fsync(fd)
            close(fd)
        }
        guard writer.framesWritten > 0 else { throw AudioImporterError.empty }
        return Double(writer.framesWritten) / ChannelWriter.sampleRate
    }

    /// `mono` = the average of every channel of `input`.
    private static func mixDown(_ input: AVAudioPCMBuffer, into mono: AVAudioPCMBuffer) {
        let frames = Int(input.frameLength)
        mono.frameLength = input.frameLength
        guard frames > 0 else { return }
        let source = input.floatChannelData!
        let out = mono.floatChannelData![0]
        let count = Int(input.format.channelCount)
        let length = vDSP_Length(frames)
        out.update(from: source[0], count: frames)
        guard count > 1 else { return }
        for channel in 1..<count { vDSP_vadd(out, 1, source[channel], 1, out, 1, length) }
        var scale = 1 / Float(count)
        vDSP_vsmul(out, 1, &scale, out, 1, length)
    }

    /// Feeds `pending` to the converter and hands each filled `output` to `write`. `end` also flushes its tail.
    private static func convert(
        _ pending: AVAudioPCMBuffer, with converter: AVAudioConverter, into output: AVAudioPCMBuffer, end: Bool,
        write: () throws -> Void
    ) throws {
        var consumed = pending.frameLength == 0
        while true {
            output.frameLength = 0
            var error: NSError?
            let status = converter.convert(to: output, error: &error) { _, inputStatus in
                if !consumed {
                    consumed = true
                    inputStatus.pointee = .haveData
                    return pending
                }
                inputStatus.pointee = end ? .endOfStream : .noDataNow
                return nil
            }
            if output.frameLength > 0 { try write() }
            switch status {
            case .haveData:
                continue
            case .inputRanDry, .endOfStream:
                return
            case .error:
                throw AudioImporterError.conversion(code: error?.code ?? -1)
            @unknown default:
                throw AudioImporterError.conversion(code: -1)
            }
        }
    }

    /// Writes 16 kHz mono Float32 blocks as interleaved Int16 frames: ch0 zeros, ch1 the block.
    private struct Writer {
        let file: ExtAudioFileRef
        private(set) var framesWritten: Int64 = 0
        private var scaled: [Float]
        private var interleaved: [Int16]

        init(file: ExtAudioFileRef, capacity: Int) {
            self.file = file
            scaled = [Float](repeating: 0, count: capacity)
            interleaved = [Int16](repeating: 0, count: capacity * ChannelWriter.channelCount)
        }

        mutating func write(_ block: AVAudioPCMBuffer) throws {
            let frames = Int(block.frameLength)
            let channels = ChannelWriter.channelCount
            let length = vDSP_Length(frames)
            let file = self.file
            let status = scaled.withUnsafeMutableBufferPointer { scaledBuffer in
                interleaved.withUnsafeMutableBufferPointer { output in
                    let tmp = scaledBuffer.baseAddress!
                    let out = output.baseAddress!
                    var gain: Float = 32_767
                    var low: Float = -32_768
                    var high: Float = 32_767
                    vDSP_vsmul(block.floatChannelData![0], 1, &gain, tmp, 1, length)
                    vDSP_vclip(tmp, 1, &low, &high, tmp, 1, length)
                    vDSP_vfixr16(tmp, 1, out + RecordingSession.Channel.system, vDSP_Stride(channels), length)
                    var list = AudioBufferList(
                        mNumberBuffers: 1,
                        mBuffers: AudioBuffer(
                            mNumberChannels: UInt32(channels),
                            mDataByteSize: UInt32(frames * channels * MemoryLayout<Int16>.size),
                            mData: UnsafeMutableRawPointer(out)
                        )
                    )
                    return ExtAudioFileWrite(file, UInt32(frames), &list)
                }
            }
            guard status == noErr else { throw AudioImporterError.write(status) }
            framesWritten += Int64(frames)
        }
    }
}
