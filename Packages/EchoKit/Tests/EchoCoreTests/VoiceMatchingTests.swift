import EchoCore
import Foundation
import Testing

/// The clip and match rules of remembered speakers, shared with the Windows port: every case, named after the
/// behavior it guards, is in `windows/tests/EchoDiar.Tests/Fixtures/voice-matching.json`.
struct VoiceMatchingTests {
    private struct Fixture: Decodable {
        struct ClipCase: Decodable {
            var name: String
            var duration: Double
            var segments: [[Double]]
            var others: [[Double]]
            var clips: [[Double]]
            var enough: Bool
        }
        struct VectorCase: Decodable {
            struct Expected: Decodable {
                var vector: [Float]
                var agreement: Double
            }
            var name: String
            var clips: [[Float]]
            var expected: Expected?
        }
        struct MatchCase: Decodable {
            struct Person: Decodable {
                struct Sample: Decodable {
                    var embedder: String
                    var vector: [Float]
                }
                var id: String
                var samples: [Sample]
            }
            struct Speaker: Decodable {
                var vector: [Float]
                var agreement: Double
                var person: String?
                var alike: [String]
            }
            var name: String
            var embedder: String
            var limits: VoiceMatching.MatchLimits
            var people: [Person]
            var speakers: [Speaker]
        }
        var clipLimits: VoiceMatching.ClipLimits
        /// The measured limits per embedder id.
        var matchLimits: [String: VoiceMatching.MatchLimits]
        var clipCases: [ClipCase]
        var vectorCases: [VectorCase]
        var matchCases: [MatchCase]
    }

    private static func fixture(_ file: String = #filePath) throws -> Fixture {
        // <root>/Packages/EchoKit/Tests/EchoCoreTests/<file>
        var root = URL(fileURLWithPath: file)
        for _ in 0..<5 { root.deleteLastPathComponent() }
        let url = root.appendingPathComponent("windows/tests/EchoDiar.Tests/Fixtures/voice-matching.json")
        return try JSONDecoder().decode(Fixture.self, from: Data(contentsOf: url))
    }

    private static func close(_ a: [Double], _ b: [Double]) -> Bool {
        a.count == b.count && zip(a, b).allSatisfy { abs($0 - $1) <= 0.000001 }
    }

    @Test func limitsEqualTheFixture() throws {
        let fixture = try Self.fixture()
        #expect(fixture.clipLimits == VoiceMatching.ClipLimits.standard)
        #expect(fixture.matchLimits == VoiceMatching.MatchLimits.measured)
    }

    @Test func clipsMatchEveryFixtureCase() throws {
        let cases = try Self.fixture().clipCases
        #expect(!cases.isEmpty)
        for item in cases {
            let clips = VoiceMatching.selectClips(
                segments: item.segments.map { .init(start: $0[0], end: $0[1]) },
                others: item.others.map { .init(start: $0[0], end: $0[1]) },
                duration: item.duration)
            #expect(Self.close(clips.flatMap { [$0.start, $0.end] }, item.clips.flatMap { $0 }), "\(item.name): \(clips)")
            #expect(VoiceMatching.isEnoughSpeech(clips) == item.enough, "\(item.name)")
        }
    }

    @Test func speakerVectorsMatchEveryFixtureCase() throws {
        let cases = try Self.fixture().vectorCases
        #expect(!cases.isEmpty)
        for item in cases {
            let voice = VoiceMatching.combine(clipVectors: item.clips)
            #expect((voice == nil) == (item.expected == nil), "\(item.name)")
            guard let voice, let expected = item.expected else { continue }
            #expect(Self.close(voice.vector.map(Double.init), expected.vector.map(Double.init)), "\(item.name): \(voice)")
            #expect(abs(voice.agreement - expected.agreement) <= 0.000001, "\(item.name): \(voice)")
        }
    }

    /// JSON has no NaN or infinity, so this rule cannot be in the fixture.
    @Test func nonFiniteClipVectorsAreSkipped() {
        let voice = VoiceMatching.combine(clipVectors: [[1, 0], [.nan, 0], [0, .infinity], [1, 0]])
        #expect(voice == VoiceMatching.SpeakerVoice(vector: [1, 0], agreement: 1))
    }

    @Test func matchesMatchEveryFixtureCase() throws {
        let cases = try Self.fixture().matchCases
        #expect(!cases.isEmpty)
        for item in cases {
            let people = item.people.map { person in
                VoiceMatching.Person(
                    id: person.id, samples: person.samples.map { .init(embedder: $0.embedder, vector: $0.vector) })
            }
            for (index, speaker) in item.speakers.enumerated() {
                let voice = VoiceMatching.SpeakerVoice(vector: speaker.vector, agreement: speaker.agreement)
                let match = VoiceMatching.match(voice, people: people, embedder: item.embedder, limits: item.limits)
                #expect(match == speaker.person, "\(item.name), speaker \(index)")
                let alike = VoiceMatching.peopleAlike(
                    speaker.vector, people: people, embedder: item.embedder, limits: item.limits)
                #expect(alike == speaker.alike, "\(item.name), speaker \(index)")
            }
        }
    }
}
