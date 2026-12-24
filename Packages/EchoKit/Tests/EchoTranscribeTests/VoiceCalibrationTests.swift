@testable import EchoTranscribe
import EchoCore
import FluidAudio
import Foundation
import Testing

/// Measures remembered speakers on whole meetings with the installed models, which it only reads. Opt-in:
/// `ECHODIAR_VOICE_CORPUS` names the corpus folder, and `ECHODIAR_VOICE_MODE` is
/// - `corpus`: writes the result files that `scripts/voice-calibration.py` scores. Its header describes the folder and
///   the files. Files that are already there are kept, so an interrupted run goes on where it stopped.
/// - `embed-only`: picks and embeds the clips of those results over and over until the file `stop` appears in the
///   folder, to measure the time and memory of that step alone.
///
/// The progress also goes to `swift.log` in the folder. `VoiceCalibrationTests.cs` does the same for Windows and Linux.
/// The output holds counts and times only, as own calls have real names: such a call is a number, and of its errors
/// only the type is printed.
struct VoiceCalibrationTests {
    /// Raise it by hand whenever this harness changes what it writes, or the diarizer or the merger change: result files
    /// with another number are made again from the audio.
    private static let harness = 1
    private static let stack = "swift"
    /// Its segments are saved once and used by both stacks.
    private static let asrID = "whisperkit-turbo-632"
    private static let environment = ProcessInfo.processInfo.environment
    private static let corpus = environment["ECHODIAR_VOICE_CORPUS"].map { URL(fileURLWithPath: $0, isDirectory: true) }

    /// The audio folders, and `lumped`: the clean audio without a diarizer.
    private static let conditions = ["clean", "opus", "m4a", "array", "lumped"]

    // Not a guard: it measures, and fails when it could not measure everything.
    @Test(.enabled(if: corpus != nil))
    func measure() async throws {
        let corpus = try #require(Self.corpus)
        // The store comes before any FluidAudio or WhisperKit load: its init sets `offlineMode`, without which
        // FluidAudio deletes the user's installed model after a failed load.
        let store = ModelStore()
        try #require(ModelHub.offlineMode)
        let modelIDs = [Self.asrID, PyannoteVoiceEmbedder.entryID]
        for id in modelIDs { try #require(store.isInstalled(id), "\(id) is not installed") }
        let before = modelIDs.map { Self.contents(of: store.root.appendingPathComponent($0)) }
        Self.log("model folders before: \(before)")
        defer { #expect(modelIDs.map { Self.contents(of: store.root.appendingPathComponent($0)) } == before) }

        let embedder = PyannoteVoiceEmbedder(folder: try #require(store.folder(for: PyannoteVoiceEmbedder.entryID)))
        switch Self.environment["ECHODIAR_VOICE_MODE"] {
        case "corpus":
            // Always the same path: macOS compiles Whisper for the Neural Engine again (two minutes) for a new one.
            let work = FileManager.default.temporaryDirectory
                .appendingPathComponent("EchoDiar-voice-calibration", isDirectory: true)
            try? FileManager.default.removeItem(at: work)
            try FileManager.default.createDirectory(at: work, withIntermediateDirectories: true)
            defer { try? FileManager.default.removeItem(at: work) }
            let diarizer = SpeakerDiarizer(entryID: PyannoteVoiceEmbedder.entryID, folder: embedder.folder)
            let engine = try Self.engine(store: store, work: work)
            var problems = try await Self.measureMeetings(
                corpus, engine: engine, diarizer: diarizer, embedder: embedder, work: work)
            problems += await Self.measureOwnCalls(corpus, embedder: embedder, work: work)
            #expect(problems.isEmpty, "not measured: \(problems.joined(separator: "; "))")
        case "embed-only":
            try await Self.embedOnly(corpus, embedder: embedder)
        default:
            Issue.record("ECHODIAR_VOICE_MODE must be corpus or embed-only")
        }
    }

    // MARK: corpus

    private struct ASRFile: Codable {
        var engine: String
        var segments: [RawSegment]
    }

    private struct ResultFile: Codable {
        struct Speaker: Codable {
            var segments: [[Double]]
            var speechSeconds: Double
            var clips: [[Double]]
            var agreement: Double?
            var vector: [Float]?
            var reason: MissingVoice?

            /// Written out for the nulls, which the script wants and the synthesized one leaves out.
            func encode(to encoder: any Encoder) throws {
                var container = encoder.container(keyedBy: CodingKeys.self)
                try container.encode(segments, forKey: .segments)
                try container.encode(speechSeconds, forKey: .speechSeconds)
                try container.encode(clips, forKey: .clips)
                try container.encode(agreement, forKey: .agreement)
                try container.encode(vector, forKey: .vector)
                try container.encode(reason, forKey: .reason)
            }
        }

        var embedder: String
        var harness: Int
        var clipLimits: VoiceMatching.ClipLimits
        var condition: String
        var meeting: String
        var speakers: [String: Speaker]
    }

    /// Every meeting of the splits in every condition; returns what is missing or failed.
    private static func measureMeetings(
        _ corpus: URL, engine: WhisperKitEngine, diarizer: SpeakerDiarizer, embedder: PyannoteVoiceEmbedder, work: URL
    ) async throws -> [String] {
        let splits = try read([String: [String]].self, from: corpus.appendingPathComponent("splits.json"))
        let meetings = ["tune", "test", "reserve"].flatMap { splits[$0] ?? [] }
        var problems: [String] = []
        var skipped = 0
        for (index, meeting) in meetings.enumerated() {
            for condition in conditions {
                let name = "\(condition)/\(meeting)"
                let result = corpus.appendingPathComponent("results/\(stack)/\(name).json")
                let audio = corpus.appendingPathComponent(
                    "audio/\(condition == "lumped" ? "clean" : condition)/\(meeting).caf")
                guard FileManager.default.fileExists(atPath: audio.path) else {
                    problems.append("\(name) has no audio")
                    continue
                }
                if isCurrent(result, embedder: embedder) {
                    skipped += 1
                    continue
                }
                do {
                    let asr = try await segments(of: meeting, corpus: corpus, engine: engine, work: work)
                    let channel = try extract(audio, work: work)
                    defer { try? FileManager.default.removeItem(at: channel) }
                    let start = ContinuousClock.now
                    var segments = savedSegments(result)
                    if segments == nil {
                        // Without turns, everything is s1, as in the app when it does not tell speakers apart.
                        let turns = condition == "lumped" ? [] : try await diarizer.diarize(channelURL: channel) { _ in }
                        segments = systemSegments(
                            TranscriptMerger.merge(mic: [], system: asr, turns: turns, languageMarkers: []))
                    }
                    let diarized = seconds(since: start)
                    let summary = try await writeResult(
                        to: result, condition: condition, meeting: meeting, segments: segments ?? [:], channel: channel,
                        embedder: embedder)
                    log("\(index + 1)/\(meetings.count) \(name): diarized in \(diarized) s, \(summary)")
                } catch {
                    problems.append("\(name): \(error)")
                }
            }
        }
        log("meetings: \(skipped) result files were already there, \(problems.count) could not be made")
        return problems
    }

    /// The saved transcripts of the user's own calls; returns what failed, by number.
    private static func measureOwnCalls(_ corpus: URL, embedder: PyannoteVoiceEmbedder, work: URL) async -> [String] {
        let root = corpus.appendingPathComponent("own-calls", isDirectory: true)
        // As the script lists them; an unfinished import starts with a dot.
        let calls = ((try? FileManager.default.contentsOfDirectory(
            at: root, includingPropertiesForKeys: nil, options: .skipsHiddenFiles)) ?? [])
            .filter { $0.hasDirectoryPath && $0.lastPathComponent != "results" }
            .sorted { $0.lastPathComponent < $1.lastPathComponent }
        var problems: [String] = []
        for (index, call) in calls.enumerated() {
            let name = "own call \(index + 1) of \(calls.count)"
            let result = root.appendingPathComponent("results/\(stack)/\(call.lastPathComponent).json")
            if isCurrent(result, embedder: embedder) {
                log("\(name): already there")
                continue
            }
            do {
                let transcript = try Transcript.read(from: call)
                let channel = try extract(call.appendingPathComponent("system.caf"), work: work)
                defer { try? FileManager.default.removeItem(at: channel) }
                let summary = try await writeResult(
                    to: result, condition: "own", meeting: call.lastPathComponent,
                    segments: systemSegments(transcript.segments), channel: channel, embedder: embedder)
                log("\(name): \(summary)")
            } catch {
                problems.append("\(name): \(type(of: error))")
            }
        }
        return problems
    }

    /// The meeting's saved ASR segments, transcribed from the clean audio the first time.
    private static func segments(
        of meeting: String, corpus: URL, engine: WhisperKitEngine, work: URL
    ) async throws -> [RawSegment] {
        let file = corpus.appendingPathComponent("asr/\(meeting).json")
        if FileManager.default.fileExists(atPath: file.path) { return try read(ASRFile.self, from: file).segments }
        let channel = try extract(corpus.appendingPathComponent("audio/clean/\(meeting).caf"), work: work)
        defer { try? FileManager.default.removeItem(at: channel) }
        let start = ContinuousClock.now
        let segments = try await engine.transcribe(
            channelURL: channel, languageRanges: LanguageRange.ranges(from: [])) { _ in }
        try write(ASRFile(engine: engine.entry.id, segments: segments), to: file)
        log("\(meeting): transcribed in \(seconds(since: start)) s, \(Int(try MonoAudio.duration(of: channel))) s of "
            + "audio, \(segments.count) segments")
        return segments
    }

    private static func systemSegments(_ transcript: [Transcript.Segment]) -> [String: [VoiceMatching.Clip]] {
        Dictionary(grouping: transcript.filter { $0.channel == .system }, by: \.speaker)
            .mapValues { $0.map { VoiceMatching.Clip(start: $0.start, end: $0.end) } }
    }

    /// The speakers' segments of a result that is no longer current. Other clip limits or another embedder change
    /// nothing before the clips, so the long diarization is not repeated.
    private static func savedSegments(_ file: URL) -> [String: [VoiceMatching.Clip]]? {
        guard let result = try? read(ResultFile.self, from: file), result.harness == harness else { return nil }
        return result.speakers.mapValues { $0.segments.map { VoiceMatching.Clip(start: $0[0], end: $0[1]) } }
    }

    /// Finds the voices in the system segments by speaker and writes the result file; returns a line of counts.
    private static func writeResult(
        to file: URL, condition: String, meeting: String, segments: [String: [VoiceMatching.Clip]], channel: URL,
        embedder: PyannoteVoiceEmbedder
    ) async throws -> String {
        let duration = try MonoAudio.duration(of: channel)
        let start = ContinuousClock.now
        let heard = try await embedder.voices(segments: segments, channelURL: channel, duration: duration)
        let embedded = seconds(since: start)
        var speakers: [String: ResultFile.Speaker] = [:]
        var reasons: [String: Int] = [:]
        for (label, speaker) in heard {
            var voice: VoiceMatching.SpeakerVoice?
            var reason: MissingVoice?
            switch speaker.voice {
            case .success(let found): voice = found
            case .failure(let missing):
                reason = missing
                reasons[missing.rawValue, default: 0] += 1
            }
            let own = segments[label] ?? []
            speakers[label] = ResultFile.Speaker(
                segments: own.map { [$0.start, $0.end] }, speechSeconds: own.reduce(0) { $0 + $1.seconds },
                clips: speaker.clips.map { [$0.start, $0.end] }, agreement: voice?.agreement, vector: voice?.vector,
                reason: reason)
        }
        try write(
            ResultFile(
                embedder: embedder.id, harness: harness, clipLimits: .standard, condition: condition, meeting: meeting,
                speakers: speakers),
            to: file)
        return "embedded in \(embedded) s, \(Int(duration)) s of audio, \(speakers.count) labels, "
            + "\(speakers.count - reasons.values.reduce(0, +)) with a voice"
            + reasons.sorted { $0.key < $1.key }.map { ", \($0.value) \($0.key)" }.joined()
    }

    private static func isCurrent(_ file: URL, embedder: PyannoteVoiceEmbedder) -> Bool {
        guard let result = try? read(ResultFile.self, from: file) else { return false }
        return result.embedder == embedder.id && result.harness == harness && result.clipLimits == .standard
    }

    /// The engine on a folder of links to the model's files: when WhisperKit cannot read a tokenizer it downloads one
    /// into its model folder, and that must not be the user's.
    private static func engine(store: ModelStore, work: URL) throws -> WhisperKitEngine {
        let folder = try #require(store.folder(for: asrID))
        let links = work.appendingPathComponent(asrID, isDirectory: true)
        try FileManager.default.createDirectory(at: links, withIntermediateDirectories: true)
        for name in try FileManager.default.contentsOfDirectory(atPath: folder.path) {
            try FileManager.default.createSymbolicLink(
                at: links.appendingPathComponent(name), withDestinationURL: folder.appendingPathComponent(name))
        }
        return WhisperKitEngine(entry: try #require(ModelCatalog.entry(id: asrID)), folder: links)
    }

    /// The corpus has Int16 files, the engines take Float32 ones. The caller deletes the copy.
    private static func extract(_ audio: URL, work: URL) throws -> URL {
        let channel = work.appendingPathComponent("\(UUID().uuidString).caf")
        _ = try MonoAudio.extract(channel: 0, of: audio, to: channel)
        return channel
    }

    // MARK: embed-only

    private struct EmbedOnlyFile: Codable {
        var embedder: String
        var harness: Int
        var meetings: Int
        var secondsMedian: Double
        var secondsMax: Double
        /// Of the process footprint (Activity Monitor's Memory), over its value before the first model load.
        var peakMemoryGrowthMB: Double
    }

    private static func embedOnly(_ corpus: URL, embedder: PyannoteVoiceEmbedder) async throws {
        let stop = corpus.appendingPathComponent("stop")
        try? FileManager.default.removeItem(at: stop)
        let results = corpus.appendingPathComponent("results/\(stack)/clean", isDirectory: true)
        let files = ((try? FileManager.default.contentsOfDirectory(at: results, includingPropertiesForKeys: nil)) ?? [])
            .filter { $0.pathExtension == "json" }
            .sorted { $0.lastPathComponent < $1.lastPathComponent }
        try #require(!files.isEmpty, "no result files of the clean condition: run the corpus mode first")
        let meetings = try files.map { file in
            let result = try read(ResultFile.self, from: file)
            // Read as it is, not extracted first: writing the copy would add to the load this measures.
            let audio = corpus.appendingPathComponent("audio/clean/\(result.meeting).caf")
            let segments = result.speakers.mapValues { speaker in
                speaker.segments.map { VoiceMatching.Clip(start: $0[0], end: $0[1]) }
            }
            return (audio: audio, duration: try MonoAudio.duration(of: audio), segments: segments)
        }

        let baseline = footprint().now
        var times: [Double] = []
        log("embedding the clips of \(meetings.count) meetings until the file stop appears")
        repeat {
            let meeting = meetings[times.count % meetings.count]
            let start = ContinuousClock.now
            _ = try await embedder.voices(
                segments: meeting.segments, channelURL: meeting.audio, duration: meeting.duration)
            times.append(seconds(since: start))
        } while !FileManager.default.fileExists(atPath: stop.path)
        times.sort()
        let summary = EmbedOnlyFile(
            embedder: embedder.id, harness: harness, meetings: times.count, secondsMedian: times[times.count / 2],
            secondsMax: times[times.count - 1],
            peakMemoryGrowthMB: (Double(footprint().peak - baseline) / 1_048_576 * 10).rounded() / 10)
        try write(summary, to: corpus.appendingPathComponent("embed-only/\(stack).json"))
        log("\(summary)")
    }

    /// The process footprint and its highest value so far, which the kernel keeps, in bytes.
    private static func footprint() -> (now: Int64, peak: Int64) {
        var info = task_vm_info_data_t()
        var count = mach_msg_type_number_t(MemoryLayout<task_vm_info_data_t>.size / MemoryLayout<natural_t>.size)
        let status = withUnsafeMutablePointer(to: &info) {
            $0.withMemoryRebound(to: integer_t.self, capacity: Int(count)) {
                task_info(mach_task_self_, task_flavor_t(TASK_VM_INFO), $0, &count)
            }
        }
        #expect(status == KERN_SUCCESS)
        return (Int64(info.phys_footprint), info.ledger_phys_footprint_peak)
    }

    // MARK: Files

    private struct FolderContents: Equatable, CustomStringConvertible {
        var files = 0
        var bytes = 0
        var description: String { "\(files) files, \(bytes) bytes" }
    }

    private static func contents(of folder: URL) -> FolderContents {
        let keys: Set<URLResourceKey> = [.isRegularFileKey, .fileSizeKey]
        var contents = FolderContents()
        guard let files = FileManager.default.enumerator(at: folder, includingPropertiesForKeys: Array(keys)) else {
            return contents
        }
        for case let file as URL in files {
            guard let values = try? file.resourceValues(forKeys: keys), values.isRegularFile == true else { continue }
            contents.files += 1
            contents.bytes += values.fileSize ?? 0
        }
        return contents
    }

    private static func read<T: Decodable>(_ type: T.Type, from file: URL) throws -> T {
        try JSONDecoder().decode(type, from: Data(contentsOf: file))
    }

    private static func write(_ value: some Encodable, to file: URL) throws {
        let encoder = JSONEncoder()
        encoder.outputFormatting = .sortedKeys
        try FileManager.default.createDirectory(at: file.deletingLastPathComponent(), withIntermediateDirectories: true)
        // Atomic: written under another name, then renamed.
        try encoder.encode(value).write(to: file, options: .atomic)
    }

    private static func seconds(since start: ContinuousClock.Instant) -> Double {
        ((ContinuousClock.now - start) / .milliseconds(1)).rounded() / 1000
    }

    private static func log(_ line: String) {
        print("VoiceCalibration: \(line)")
        // `swift test` can hold back what is printed for minutes.
        guard let corpus, let file = fopen(corpus.appendingPathComponent("\(stack).log").path, "a") else { return }
        fputs("\(Date().ISO8601Format()) \(line)\n", file)
        fclose(file)
    }
}
