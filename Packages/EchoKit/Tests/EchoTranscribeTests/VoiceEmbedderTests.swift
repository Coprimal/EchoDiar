@testable import EchoTranscribe
import EchoCore
import FluidAudio
import Foundation
import Testing

struct VoiceEmbedderTests {
    // Guards that a new model revision or processing number is measured again: without limits nobody is ever recognized.
    @Test func hasMeasuredLimits() {
        let embedder = PyannoteVoiceEmbedder(folder: URL(fileURLWithPath: "/"))
        #expect(VoiceMatching.MatchLimits.measured[embedder.id] != nil)
    }

    /// The real embedder on the installed model, which it only reads. Opt-in: `ECHODIAR_VOICE_SMOKE=1`.
    // Guards that the embedder gives a usable vector per clip, and that vectors tell the fixture's two voices apart.
    @Test(.enabled(if: ProcessInfo.processInfo.environment["ECHODIAR_VOICE_SMOKE"] == "1"))
    func tellsTheTwoVoicesApart() async throws {
        // The store comes before any FluidAudio load: its init sets `offlineMode`, without which FluidAudio deletes
        // the user's installed model after a failed load.
        let store = ModelStore()
        try #require(ModelHub.offlineMode)
        let embedder = PyannoteVoiceEmbedder(folder: try #require(store.folder(for: PyannoteVoiceEmbedder.entryID)))
        // One voice speaks at 1.0-4.1 s, the other at 4.7-8.1 s.
        let clips = try [(4.7, 6.4), (6.4, 8.1), (1.0, 4.1)].map {
            try MonoAudio.read(Self.fixture(), from: $0.0, to: $0.1)
        }

        let start = ContinuousClock.now
        let voices = try await embedder.embed(clips: clips)
        let elapsed = ContinuousClock.now - start

        let vectors = voices.compactMap { voice -> [Float]? in
            if case .vector(let vector) = voice { vector } else { nil }
        }
        try #require(vectors.count == clips.count, "\(voices)")
        #expect(vectors.allSatisfy { $0.count == 256 && $0.allSatisfy(\.isFinite) })
        // The agreement of two vectors is their cosine.
        let same = try #require(VoiceMatching.combine(clipVectors: [vectors[0], vectors[1]])).agreement
        let different = try #require(VoiceMatching.combine(clipVectors: [vectors[0], vectors[2]])).agreement
        print("VoiceSmoke: \(embedder.id): same voice \(same), two voices \(different), \(clips.count) clips in \(elapsed)")
        #expect(same > different)
    }

    private static func fixture(file: String = #filePath) -> URL {
        // <root>/Packages/EchoKit/Tests/EchoTranscribeTests/<file>
        var root = URL(fileURLWithPath: file)
        for _ in 0..<5 { root.deleteLastPathComponent() }
        return root.appendingPathComponent("windows/tests/EchoDiar.Tests/Fixtures/two-voice-16k.wav")
    }
}
