import CoreML
import EchoCore
import FluidAudio
import Foundation

/// What a voice embedder heard in one clip.
public enum ClipVoice: Equatable, Sendable {
    /// The clip's one voice: finite, not zero, not normalized.
    case vector([Float])
    /// More than one speaker is heard, so the clip stands for nobody.
    case severalVoices
    case noVoice
}

/// Turns clips of speech into vectors that are alike when the voice is the same.
public protocol VoiceEmbedder: Sendable {
    /// Vectors are compared only when their embedder ids are equal.
    var id: String { get }
    /// One result per clip (16 kHz mono samples), in order. Loads the model once for all clips and frees it before
    /// returning. Runs outside `ModelLoadGate` (see its header), so the app makes one call at a time.
    func embed(clips: [[Float]]) async throws -> [ClipVoice]
}

/// Why a speaker of a recording has no voice.
public enum MissingVoice: String, Error, Codable, Sendable {
    /// The speaker's clips miss the clip limits, so none was embedded.
    case tooLittleSpeech
    /// The clips left after the embedder miss them, and it dropped at least one for several voices.
    case severalVoices
    case noVoice
}

/// One speaker of a recording: the clips that stand for them, also those the embedder then dropped, and their voice.
public struct HeardSpeaker: Equatable, Sendable {
    public var clips: [VoiceMatching.Clip]
    public var voice: Result<VoiceMatching.SpeakerVoice, MissingVoice>

    public init(clips: [VoiceMatching.Clip], voice: Result<VoiceMatching.SpeakerVoice, MissingVoice>) {
        self.clips = clips
        self.voice = voice
    }
}

extension VoiceEmbedder {
    /// The voices of the speakers `labels` of a recording (nil = all), in one `embed` call for all their clips, or none
    /// when nobody has enough speech. `channelURL` is the system channel (mono 16 kHz), of which only the clips are
    /// read. `segments` are the system segments of every speaker by label, also of those not in `labels`: a clip must
    /// not overlap them.
    public func voices(
        of labels: Set<String>? = nil, segments: [String: [VoiceMatching.Clip]], channelURL: URL, duration: Double
    ) async throws -> [String: HeardSpeaker] {
        let speakers = (labels ?? Set(segments.keys)).sorted().map { label in
            (label: label, clips: VoiceMatching.selectClips(
                segments: segments[label] ?? [], others: segments.filter { $0.key != label }.flatMap(\.value),
                duration: duration))
        }
        let samples = try speakers.map(\.clips).filter(VoiceMatching.isEnoughSpeech).joined()
            .map { try MonoAudio.read(channelURL, from: $0.start, to: $0.end) }
        var heard = samples.isEmpty ? [] : try await embed(clips: samples)[...]
        var result: [String: HeardSpeaker] = [:]
        for (label, clips) in speakers {
            guard VoiceMatching.isEnoughSpeech(clips) else {
                result[label] = HeardSpeaker(clips: clips, voice: .failure(.tooLittleSpeech))
                continue
            }
            result[label] = HeardSpeaker(clips: clips, voice: Self.voice(of: clips, heard: heard.prefix(clips.count)))
            heard = heard.dropFirst(clips.count)
        }
        return result
    }

    private static func voice(
        of clips: [VoiceMatching.Clip], heard: ArraySlice<ClipVoice>
    ) -> Result<VoiceMatching.SpeakerVoice, MissingVoice> {
        var left: [VoiceMatching.Clip] = []
        var vectors: [[Float]] = []
        for case (let clip, .vector(let vector)) in zip(clips, heard) {
            left.append(clip)
            vectors.append(vector)
        }
        guard VoiceMatching.isEnoughSpeech(left) else {
            return .failure(heard.contains(.severalVoices) ? .severalVoices : .noVoice)
        }
        return VoiceMatching.combine(clipVectors: vectors).map { .success($0) } ?? .failure(.noVoice)
    }
}

/// The WeSpeaker embedding (256 values) of the installed pyannote Community-1 model, through FluidAudio's offline
/// diarizer. The folder comes from a `ModelStore`, which sets `ModelHub.offlineMode`: without it, FluidAudio deletes
/// the model folder after a failed load.
public struct PyannoteVoiceEmbedder: VoiceEmbedder {
    public static let entryID = "pyannote-community-1"
    /// Raise it by hand whenever the clip selection (`VoiceMatching.selectClips`), the tiling or the averaging
    /// (`VoiceMatching.combine`) changes: vectors from before are then never compared with new ones.
    static let processing = 2

    public let id = "\(entryID)@\(ModelCatalog.entry(id: entryID)?.revision ?? "")#\(processing)"
    /// `Models/pyannote-community-1/`.
    public let folder: URL

    public init(folder: URL) {
        self.folder = folder
    }

    public func embed(clips: [[Float]]) async throws -> [ClipVoice] {
        var config = OfflineDiarizerConfig()
        // One window per clip: the default ratio adds windows whose tails are zeros.
        config.segmentation.stepRatio = 1
        config.clustering.numSpeakers = 1
        config.exposeChunkEmbeddings = true
        let manager = OfflineDiarizerManager(config: config)
        // Never `prepareModels`, as in `SpeakerDiarizer`: it purges the folder after a failed load.
        // Not on the GPU, as by default: that takes ten times the memory (about 490 MB) and is no faster.
        let units = MLModelConfiguration()
        units.computeUnits = .cpuAndNeuralEngine
        manager.initialize(models: try await OfflineDiarizerModels.load(from: folder, configuration: units))
        var voices: [ClipVoice] = []
        for clip in clips {
            try Task.checkCancellation()
            voices.append(try await Self.voice(of: clip, manager: manager, windowSamples: config.samplesPerWindow))
        }
        return voices
    }

    private static func voice(
        of clip: [Float], manager: OfflineDiarizerManager, windowSamples: Int
    ) async throws -> ClipVoice {
        guard !clip.isEmpty else { return .noVoice }
        // Repeated to fill the window, never padded: the features are centered on the window's mean, which zeros
        // would shift.
        let window = (0..<windowSamples).map { clip[$0 % clip.count] }
        let entries: [ChunkEmbedding]
        do {
            entries = try await manager.process(audio: window).chunkEmbeddings ?? []
        } catch OfflineDiarizationError.noSpeechDetected {
            return .noVoice
        }
        // One entry per speaker heard alone for at least a fifth of the window.
        if entries.count > 1 { return .severalVoices }
        guard let vector = entries.first?.embedding256,
            vector.allSatisfy(\.isFinite), vector.contains(where: { $0 != 0 })
        else { return .noVoice }
        return .vector(vector)
    }
}
