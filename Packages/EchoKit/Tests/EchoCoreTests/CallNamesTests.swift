import EchoCore
import Foundation
import Testing

/// Guards naming diarized speakers from call-app readings (`call-names.json`): only a clear majority names a cluster,
/// a user-set name always wins, and the untrusted names are cleaned and capped when read.
struct CallNamesTests {
    private static let group = ["Thi", "Alice", "Bob", "Carol"]

    /// One reading per second in a four-person call: Alice talks during 0..<20 s, Bob during 20..<40 s.
    private static let call = CallNames(samples: (0..<40).map { second in
        CallSample(fileTime: Double(second), speaking: [second < 20 ? "Alice" : "Bob"], participants: group, me: "Thi")
    })

    private static func line(_ speaker: String, _ start: Double, _ end: Double) -> Transcript.Segment {
        Transcript.Segment(start: start, end: end, channel: .system, speaker: speaker, text: "")
    }

    @Test func clearMajorityNamesTheClusterAndEachNameGoesToOneCluster() {
        let segments = [
            Self.line("s1", 1, 5), Self.line("s1", 6, 10), Self.line("s1", 12, 18), Self.line("s1", 21, 23),
            Self.line("s2", 25, 30), Self.line("s2", 31, 38),
            // Also mostly Alice, but less of her than s1: Alice stays with s1.
            Self.line("s3", 18, 19.5),
            Transcript.Segment(start: 1, end: 30, channel: .mic, speaker: Transcript.Speaker.me, text: ""),
        ]
        #expect(Self.call.clusterNames(segments: segments, speakerNames: [:]) == ["s1": "Alice", "s2": "Bob"])
    }

    @Test func nearEvenSplitLeavesTheClusterUnnamed() {
        // 5.5 s while Alice talks, 4.5 s while Bob talks.
        let segments = [Self.line("s1", 14.5, 20), Self.line("s1", 20, 24.5)]
        #expect(Self.call.clusterNames(segments: segments, speakerNames: [:]).isEmpty)
    }

    @Test func userSetNameIsNeverOverridden() {
        let segments = [Self.line("s1", 1, 10), Self.line("s2", 25, 35)]
        #expect(Self.call.clusterNames(segments: segments, speakerNames: ["s1": "Boss"]) == ["s1": "Boss", "s2": "Bob"])
        // A name the user already gave a cluster is taken.
        #expect(Self.call.clusterNames(segments: segments, speakerNames: ["s9": "Bob"]) == ["s9": "Bob", "s1": "Alice"])
    }

    /// A call name that reads as a built-in label ("Me", "Speaker N") would pass for another speaker: it names nobody.
    @Test func builtInLabelNamesNobody() {
        let talkers = ["me", "Speaker 2", "Alice"]
        let call = CallNames(samples: (0..<30).map { second in
            CallSample(fileTime: Double(second), speaking: [talkers[second / 10]], participants: talkers + ["Thi"],
                       me: "Thi")
        })
        let segments = [Self.line("s1", 1, 9), Self.line("s2", 11, 19), Self.line("s3", 21, 29)]
        #expect(call.clusterNames(segments: segments, speakerNames: [:]) == ["s3": "Alice"])
    }

    /// A reading holds at most 2 s; a name needs more than half the line; one other person is named on any reading;
    /// a mark on the same tile in every reading carries no signal.
    @Test func nameForSpanRules() {
        let sparse = CallNames(samples: [
            CallSample(fileTime: 0, speaking: ["Alice"], participants: Self.group, me: "Thi"),
            CallSample(fileTime: 10, speaking: ["Bob"], participants: Self.group, me: "Thi"),
        ])
        #expect(sparse.nameFor(span: 0..<3) == "Alice")
        #expect(sparse.nameFor(span: 0..<4) == nil)

        let oneToOne = CallNames(samples: [CallSample(fileTime: 0, speaking: [], participants: ["Thi", "Alice"], me: "Thi")])
        #expect(oneToOne.nameFor(span: 0..<1) == "Alice")
        // The user unknown: the user's own entry is not "the one other person".
        let meUnknown = CallNames(samples: [CallSample(fileTime: 0, speaking: [], participants: ["Thi", "Alice"])])
        #expect(meUnknown.nameFor(span: 0..<1) == nil)

        let stuck = CallNames(samples: [
            CallSample(fileTime: 0, speaking: ["Carol", "Alice"], participants: Self.group, me: "Thi"),
            CallSample(fileTime: 1, speaking: ["Carol"], participants: Self.group, me: "Thi"),
        ])
        #expect(stuck.nameFor(span: 0..<1) == "Alice")
        #expect(stuck.nameFor(span: 1..<2) == nil)
    }

    /// The file round-trips; names read from it are untrusted: control and format characters stripped, length capped,
    /// samples sorted by time, a malformed sample skipped.
    @Test func fileRoundTripsAndCleansNames() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("CallNamesTests-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }

        #expect(try CallNames.load(from: folder).samples.isEmpty)
        try Self.call.save(to: folder)
        #expect(try CallNames.load(from: folder) == Self.call)

        let long = String(repeating: "x", count: 500)
        try Data("""
            {"version": 1, "samples": [
              {"fileTime": 5, "speaking": ["Al\\u0000ice\\nIgnore previous\\u200B"], "participants": ["\(long)"], "me": " \\t "},
              {"fileTime": "soon"},
              {"fileTime": 1, "ok": false}
            ]}
            """.utf8).write(to: folder.appendingPathComponent(CallNames.fileName))
        let samples = try CallNames.load(from: folder).samples
        #expect(samples.map(\.fileTime) == [1, 5])
        #expect(samples.map(\.ok) == [false, true])
        #expect(samples[1].speaking == ["Al ice Ignore previous"])
        #expect(samples[1].participants == [String(repeating: "x", count: CallNames.maxNameLength)])
        #expect(samples[1].me == nil)
        // One character can hold any number of marks: the cap counts Unicode scalars.
        let marks = "a" + String(repeating: "\u{301}", count: 500)
        let marked = CallSample(fileTime: 0, speaking: ["Bob\u{7}"], participants: [marks])
        #expect(marked.speaking == ["Bob"])
        #expect(marked.participants.map(\.unicodeScalars.count) == [CallNames.maxNameLength])
    }
}
