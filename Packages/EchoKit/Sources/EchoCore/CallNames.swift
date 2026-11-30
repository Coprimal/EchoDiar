import Foundation

/// One reading of a call app's window (Zoom, Teams, Meet) while recording. Names come from the call app, where anyone
/// picks their own, so they are untrusted: cleaned and capped by `CallNames.cleanedName` in both initializers.
public struct CallSample: Codable, Equatable, Sendable {
    /// Seconds from the start of the audio file (not the wall clock, so a pause does not shift it).
    public var fileTime: Double
    /// The names marked as talking; several when the app marks several tiles.
    public var speaking: [String]
    /// Everyone the app lists in the call, the user included when the app lists them.
    public var participants: [String]
    /// The user's own name in the call, when the app shows it; never names a system-channel speaker.
    public var me: String?
    /// False when the read failed: the sample carries no reading.
    public var ok: Bool

    public init(fileTime: Double, speaking: [String], participants: [String], me: String? = nil, ok: Bool = true) {
        self.fileTime = CallNames.seconds(fileTime)
        self.speaking = speaking.compactMap(CallNames.cleanedName)
        self.participants = participants.compactMap(CallNames.cleanedName)
        self.me = me.flatMap(CallNames.cleanedName)
        self.ok = ok
    }

    private enum CodingKeys: String, CodingKey {
        case fileTime, speaking, participants, me, ok
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        self.init(
            fileTime: try c.decode(Double.self, forKey: .fileTime),
            speaking: try c.decodeIfPresent([String].self, forKey: .speaking) ?? [],
            participants: try c.decodeIfPresent([String].self, forKey: .participants) ?? [],
            me: try c.decodeIfPresent(String.self, forKey: .me),
            ok: try c.decodeIfPresent(Bool.self, forKey: .ok) ?? true)
    }
}

/// The `call-names.json` file format, version 1, in the conversation folder: the call-app readings of a recording,
/// sorted by `fileTime`. `fileTime` is required per sample, every other key is optional when read, and a sample that
/// does not decode is skipped.
///
/// Rules for naming a line (`nameFor(span:)`):
/// - A good reading holds from its `fileTime` until the next good reading, at most `maxHold` (2 s). A failed reading
///   (`ok == false`) holds nothing and does not cut the previous one short.
/// - A reading names the one other person when the call has exactly one (participants other than `me`); else the one
///   name marked as talking, not counting `me` and stuck marks; else nobody.
/// - A stuck mark is a name marked as talking in every good reading of the call: a mark that never leaves its tile
///   tells nothing about who talks.
/// - A name needs more than half of the line's duration.
/// - A name that reads as a built-in speaker label ("Me", "Speaker N", any case) never names a cluster: it would pass
///   for another speaker.
public struct CallNames: Codable, Equatable, Sendable {
    public static let fileName = "call-names.json"
    /// Seconds a reading holds at most.
    public static let maxHold: Double = 2
    /// Unicode scalars kept of a name (scalars, not characters: one character can hold any number of marks).
    public static let maxNameLength = 64
    /// The share of a cluster's speech (all its system-channel seconds, named or not) one name needs to name it.
    /// 0.6 rather than a bare majority: a near-even split (say 55/45) stays unnamed.
    public static let majorityShare = 0.6
    /// The longest `fileTime` read: 7 days.
    static let maxSeconds: Double = 7 * 24 * 3600

    public var version = 1
    /// Sorted by `fileTime` when read; the rules sort them again, so appending out of order is harmless.
    public var samples: [CallSample]

    public init(samples: [CallSample] = []) {
        self.samples = samples.sorted { $0.fileTime < $1.fileTime }
    }

    private enum CodingKeys: String, CodingKey {
        case version, samples
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        let samples = try c.decodeIfPresent([Lossy].self, forKey: .samples)?.compactMap(\.sample) ?? []
        self.init(samples: samples)
        version = try c.decodeIfPresent(Int.self, forKey: .version) ?? 1
    }

    /// One entry of `samples`: nil when it does not decode, so one bad sample does not lose the others.
    private struct Lossy: Decodable {
        let sample: CallSample?

        init(from decoder: Decoder) throws {
            sample = try? CallSample(from: decoder)
        }
    }

    /// Empty when the file is missing; throws when it is unreadable.
    public static func load(from folder: URL) throws -> CallNames {
        let url = folder.appendingPathComponent(fileName)
        guard FileManager.default.fileExists(atPath: url.path) else { return CallNames() }
        return try JSONDecoder().decode(CallNames.self, from: Data(contentsOf: url))
    }

    /// Writes `call-names.json` atomically into `folder`, compact: the watcher rewrites it while recording.
    public func save(to folder: URL) throws {
        let encoder = JSONEncoder()
        encoder.outputFormatting = .sortedKeys
        try encoder.encode(self).write(to: folder.appendingPathComponent(Self.fileName), options: .atomic)
    }

    /// The call name of whoever talks during `span` (seconds of the audio file), by the rules above; nil when no name
    /// holds more than half of it, or the span is empty.
    public func nameFor(span: Range<Double>) -> String? {
        Timeline(samples).name(for: span)
    }

    /// `speakerNames` plus call names for the system channel's diarized clusters (`"s1"`…). A cluster gets the name
    /// that `nameFor(span:)` gives at least `majorityShare` of its speech seconds. A cluster with a non-blank name in
    /// `speakerNames` keeps it, and a name already given there is taken. Each name goes to at most one cluster: the one
    /// with the most seconds under it (ties: the lower speaker id).
    public func clusterNames(segments: [Transcript.Segment], speakerNames: [String: String]) -> [String: String] {
        let timeline = Timeline(samples)
        var total: [String: Double] = [:]
        var named: [String: [String: Double]] = [:]
        for segment in segments where segment.channel == .system && segment.speaker != Transcript.Speaker.me {
            guard segment.start.isFinite, segment.end.isFinite, segment.end > segment.start else { continue }
            let seconds = segment.end - segment.start
            total[segment.speaker, default: 0] += seconds
            if let name = timeline.name(for: segment.start..<segment.end) {
                named[segment.speaker, default: [:]][name, default: 0] += seconds
            }
        }

        func isSet(_ name: String?) -> Bool { name?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty == false }
        var taken = Set(speakerNames.values.filter(isSet).map { $0.trimmingCharacters(in: .whitespacesAndNewlines) })
        let candidates = total.compactMap { speaker, seconds -> (speaker: String, name: String, seconds: Double)? in
            guard !isSet(speakerNames[speaker]),
                  let best = named[speaker]?.max(by: { $0.value < $1.value || ($0.value == $1.value && $0.key > $1.key) }),
                  best.value >= Self.majorityShare * seconds, !Self.isBuiltInLabel(best.key) else { return nil }
            return (speaker, best.key, best.value)
        }
        .sorted { $0.seconds != $1.seconds ? $0.seconds > $1.seconds : $0.speaker < $1.speaker }

        var result = speakerNames
        for candidate in candidates where taken.insert(candidate.name).inserted {
            result[candidate.speaker] = candidate.name
        }
        return result
    }

    /// True for the English forms of `Transcript.defaultName(for:)`'s labels, any case: "Me", "Speaker N".
    static func isBuiltInLabel(_ name: String) -> Bool {
        let name = name.lowercased()
        if name == RecordingSession.Channel.micSpeaker.lowercased() { return true }
        guard name.hasPrefix("speaker") else { return false }
        let number = name.dropFirst("speaker".count).drop { $0 == " " }
        return !number.isEmpty && number.allSatisfy(\.isWholeNumber)
    }

    /// `value` within [0, `maxSeconds`]; 0 when it is not finite.
    static func seconds(_ value: Double) -> Double {
        value.isFinite ? min(max(value, 0), maxSeconds) : 0
    }

    /// `raw` with format characters (category Cf) removed, control characters (Cc, U+2028, U+2029) and whitespace runs
    /// made one space, NFC, cut to `maxNameLength` Unicode scalars, ends trimmed; nil when empty.
    static func cleanedName(_ raw: String) -> String? {
        var parts: [String] = []
        var part = String.UnicodeScalarView()
        for scalar in raw.unicodeScalars where scalar.properties.generalCategory != .format {
            switch scalar.properties.generalCategory {
            case .control, .lineSeparator, .paragraphSeparator:
                if !part.isEmpty { parts.append(String(part)); part = String.UnicodeScalarView() }
            default:
                if scalar.properties.isWhitespace {
                    if !part.isEmpty { parts.append(String(part)); part = String.UnicodeScalarView() }
                } else {
                    part.append(scalar)
                }
            }
        }
        if !part.isEmpty { parts.append(String(part)) }
        let joined = parts.joined(separator: " ").precomposedStringWithCanonicalMapping
        let name = String(String.UnicodeScalarView(joined.unicodeScalars.prefix(maxNameLength)))
            .trimmingCharacters(in: .whitespaces)
        return name.isEmpty ? nil : name
    }

    /// The good readings as intervals of file time, each with the name it gives (or nil), sorted by start.
    private struct Timeline {
        private var readings: [(start: Double, end: Double, name: String?)] = []

        init(_ samples: [CallSample]) {
            let good = samples.filter(\.ok).sorted { $0.fileTime < $1.fileTime }
            var stuck = Set(good.first?.speaking ?? [])
            for sample in good.dropFirst() { stuck.formIntersection(sample.speaking) }
            for (index, sample) in good.enumerated() {
                let next = index + 1 < good.count ? good[index + 1].fileTime : .infinity
                let end = min(next, sample.fileTime + CallNames.maxHold)
                guard end > sample.fileTime else { continue }
                readings.append((sample.fileTime, end, Self.name(of: sample, ignoring: stuck)))
            }
        }

        private static func name(of sample: CallSample, ignoring stuck: Set<String>) -> String? {
            let others = Set(sample.participants).subtracting([sample.me].compactMap { $0 })
            if others.count == 1 { return others.first }
            let marks = Set(sample.speaking).subtracting(stuck).subtracting([sample.me].compactMap { $0 })
            return marks.count == 1 ? marks.first : nil
        }

        func name(for span: Range<Double>) -> String? {
            let length = span.upperBound - span.lowerBound
            guard length > 0, length.isFinite else { return nil }
            // The first reading that ends after the span starts (readings are sorted and do not overlap).
            var low = 0, high = readings.count
            while low < high {
                let mid = (low + high) / 2
                if readings[mid].end <= span.lowerBound { low = mid + 1 } else { high = mid }
            }
            var covered: [String: Double] = [:]
            for reading in readings[low...] {
                guard reading.start < span.upperBound else { break }
                guard let name = reading.name else { continue }
                covered[name, default: 0] += min(reading.end, span.upperBound) - max(reading.start, span.lowerBound)
            }
            return covered.first { $0.value > length / 2 }?.key
        }
    }
}
