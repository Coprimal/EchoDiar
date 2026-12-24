import Foundation

/// The clip and match rules of remembered speakers, without a model: which parts of a recording stand for a speaker,
/// how their vectors become one, and which remembered person that is.
///
/// The Windows port has the same rules (`VoiceMatching.cs`), and both run the cases of
/// `windows/tests/EchoDiar.Tests/Fixtures/voice-matching.json`. All arithmetic is in Double.
public enum VoiceMatching {
    /// A stretch of the system channel, in seconds from the start of the recording.
    public struct Clip: Equatable, Sendable {
        public var start: Double
        public var end: Double
        public var seconds: Double { end - start }

        public init(start: Double, end: Double) {
            self.start = start
            self.end = end
        }
    }

    public struct ClipLimits: Codable, Equatable, Sendable {
        public var maxClips: Int
        /// Of one clip.
        public var minSeconds: Double
        public var maxSeconds: Double
        /// Of all clips of a speaker together.
        public var minTotalSeconds: Double

        public static let standard = ClipLimits(
            maxClips: 16, minSeconds: 2, maxSeconds: 10, minTotalSeconds: 60)
    }

    /// The limits of one embedder; a value equal to its limit passes.
    public struct MatchLimits: Codable, Equatable, Sendable {
        public var similarity: Double
        /// Over the second-best person.
        public var margin: Double
        public var agreement: Double

        /// By embedder id, measured with `scripts/voice-calibration.py`. An embedder without limits matches nobody.
        public static let measured: [String: MatchLimits] = [
            "pyannote-community-1@df2625ac79a7ac6b65ad868fee6d80f320da4232#2":
                MatchLimits(similarity: 0.7936, margin: 0.3402, agreement: 0.7229),
            "3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced@0743f301363dec56491a490f6d6cbc9d67f9a3bf#2":
                MatchLimits(similarity: 0.8257, margin: 0.2561, agreement: 0.7338),
        ]

        public init(similarity: Double, margin: Double, agreement: Double) {
            self.similarity = similarity
            self.margin = margin
            self.agreement = agreement
        }
    }

    /// One speaker of a recording.
    public struct SpeakerVoice: Equatable, Sendable {
        /// Length 1.
        public var vector: [Float]
        /// How alike the speaker's clips are, 1 at most.
        public var agreement: Double

        public init(vector: [Float], agreement: Double) {
            self.vector = vector
            self.agreement = agreement
        }

        /// Several people share the speaker's label: it is neither remembered nor matched.
        public func isSeveralVoices(_ limits: MatchLimits) -> Bool { agreement < limits.agreement }
    }

    /// A remembered person.
    public struct Person: Equatable, Sendable {
        public struct Sample: Equatable, Sendable {
            public var embedder: String
            public var vector: [Float]

            public init(embedder: String, vector: [Float]) {
                self.embedder = embedder
                self.vector = vector
            }
        }

        public var id: String
        /// All of them count: the caller keeps only the newest 3 per embedder id.
        public var samples: [Sample]

        public init(id: String, samples: [Sample]) {
            self.id = id
            self.samples = samples
        }
    }

    // MARK: Clips

    /// The clips that stand for a speaker, sorted by start. Rules:
    /// - A segment is usable when it lasts at least `minSeconds` and overlaps no segment of `others`, the other
    ///   system speakers (touching ends are no overlap). An overlapped segment is dropped whole.
    /// - The recording is split into `maxClips` equal slices. A segment belongs to the slice of its midpoint,
    ///   `floor(midpoint * maxClips / duration)`, limited to the first and last slice.
    /// - The longest usable segment of each slice is taken, then the longest ones left, up to `maxClips`. The
    ///   longest ones alone could all be one dominant talker's, and hide that several people share the label.
    ///   Segments are ranked by their whole length; ties go to the earlier start.
    /// - A segment longer than `maxSeconds` gives its middle `maxSeconds`.
    /// - Without a duration there are no clips.
    public static func selectClips(segments: [Clip], others: [Clip], duration: Double) -> [Clip] {
        let limits = ClipLimits.standard
        guard duration > 0 else { return [] }
        let ranked = segments
            .filter { segment in
                segment.seconds >= limits.minSeconds
                    && !others.contains { $0.start < segment.end && segment.start < $0.end }
            }
            .sorted { $0.seconds != $1.seconds ? $0.seconds > $1.seconds : $0.start < $1.start }
        var usedSlices: Set<Double> = []
        var longestOfSlice: [Clip] = []
        var rest: [Clip] = []
        for segment in ranked {
            let position = ((segment.start + segment.end) / 2 * Double(limits.maxClips) / duration).rounded(.down)
            let slice = min(Double(limits.maxClips - 1), max(0, position))
            if usedSlices.insert(slice).inserted { longestOfSlice.append(segment) } else { rest.append(segment) }
        }
        return (longestOfSlice + rest).prefix(limits.maxClips)
            .map { segment in
                guard segment.seconds > limits.maxSeconds else { return segment }
                let middle = (segment.start + segment.end) / 2
                return Clip(start: middle - limits.maxSeconds / 2, end: middle + limits.maxSeconds / 2)
            }
            .sorted { $0.start < $1.start }
    }

    /// False = too little speech: under `minTotalSeconds` together. Ask again when the embedder has dropped clips.
    public static func isEnoughSpeech(_ clips: [Clip]) -> Bool {
        clips.reduce(0) { $0 + $1.seconds } >= ClipLimits.standard.minTotalSeconds
    }

    // MARK: Speaker vector

    /// One voice from the vectors of a speaker's clips, all of the same embedder. Rules:
    /// - Each vector is normalized to length 1; a zero or non-finite one is skipped.
    /// - The voice is their average, normalized again.
    /// - The agreement is the lower of two numbers. One is the cosine between a clip and the sum of the *other* clips,
    ///   averaged over all clips. The other shows two people who share the label about evenly, which the average
    ///   hides: for every two clips, all clips are divided by which of the two they are more alike (a tie goes to the
    ///   first). Of the divisions with at least two clips and a quarter of all clips on each side, it is the lowest
    ///   cosine between the sums of the two sides. A cosine with a sum that has no direction is 0.
    /// - Nil when fewer than two vectors are left, as nothing can agree, or when they cancel each other out.
    public static func combine(clipVectors: [[Float]]) -> SpeakerVoice? {
        let clips = clipVectors.compactMap { normalized($0.map(Double.init)) }
        guard clips.count >= 2, let vector = normalized(sum(clips)) else { return nil }
        var agreement = 0.0
        for index in clips.indices {
            var others = clips
            others.remove(at: index)
            agreement += cosine(clips[index], sum(others)) / Double(clips.count)
        }
        for second in clips.indices {
            for first in 0..<second {
                var sides: (first: [[Double]], second: [[Double]]) = ([], [])
                for clip in clips {
                    if dot(clip, clips[first]) >= dot(clip, clips[second]) {
                        sides.first.append(clip)
                    } else {
                        sides.second.append(clip)
                    }
                }
                let smaller = min(sides.first.count, sides.second.count)
                guard smaller >= 2, smaller * 4 >= clips.count else { continue }
                agreement = min(agreement, cosine(sum(sides.first), sum(sides.second)))
            }
        }
        return SpeakerVoice(vector: vector.map(Float.init), agreement: agreement)
    }

    // MARK: Match

    /// The id of the remembered person this speaker is, or nil. Rules:
    /// - Only samples of the current `embedder` id count, and a person is as alike as their best sample.
    /// - The best person must reach the similarity limit, and beat the second-best person by the margin, also when
    ///   that one is under the similarity limit. With one person who has such samples there is no margin.
    /// - A speaker that is several voices matches nobody.
    ///
    /// Each speaker is judged on its own, so one person can be the match of several speakers. The caller leaves out
    /// speakers that already have a name.
    public static func match(
        _ voice: SpeakerVoice, people: [Person], embedder: String, limits: MatchLimits
    ) -> String? {
        let ranked = ranking(voice.vector, people: people, embedder: embedder)
        guard !voice.isSeveralVoices(limits), let best = ranked.first, best.similarity >= limits.similarity
        else { return nil }
        if ranked.count > 1, best.similarity - ranked[1].similarity < limits.margin { return nil }
        return best.id
    }

    /// The ids of the people at or over the similarity limit, the most alike first (ties: the order of `people`).
    public static func peopleAlike(
        _ vector: [Float], people: [Person], embedder: String, limits: MatchLimits
    ) -> [String] {
        ranking(vector, people: people, embedder: embedder).filter { $0.similarity >= limits.similarity }.map(\.id)
    }

    /// Everyone with a sample of this embedder, the most alike first.
    private static func ranking(
        _ vector: [Float], people: [Person], embedder: String
    ) -> [(id: String, similarity: Double)] {
        var ranked: [(index: Int, id: String, similarity: Double)] = []
        for (index, person) in people.enumerated() {
            let similarities = person.samples.filter { $0.embedder == embedder }.map { similarity(vector, $0.vector) }
            if let best = similarities.max() { ranked.append((index, person.id, best)) }
        }
        ranked.sort { $0.similarity != $1.similarity ? $0.similarity > $1.similarity : $0.index < $1.index }
        return ranked.map { ($0.id, $0.similarity) }
    }

    /// The cosine of two vectors; 0 when they cannot be compared (another size, zero or non-finite).
    private static func similarity(_ a: [Float], _ b: [Float]) -> Double {
        a.count == b.count ? cosine(a.map(Double.init), b.map(Double.init)) : 0
    }

    private static func cosine(_ a: [Double], _ b: [Double]) -> Double {
        guard let first = normalized(a), let second = normalized(b) else { return 0 }
        return dot(first, second)
    }

    /// Nil for a zero or non-finite vector, which has no direction.
    private static func normalized(_ vector: [Double]) -> [Double]? {
        let length = dot(vector, vector).squareRoot()
        guard length > 0, length.isFinite else { return nil }
        return vector.map { $0 / length }
    }

    private static func dot(_ a: [Double], _ b: [Double]) -> Double {
        zip(a, b).reduce(0) { $0 + $1.0 * $1.1 }
    }

    private static func sum(_ vectors: [[Double]]) -> [Double] {
        vectors.dropFirst().reduce(vectors[0]) { zip($0, $1).map(+) }
    }
}
