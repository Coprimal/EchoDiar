import EchoCore
import Testing

/// Guards reading call-app rosters from accessibility trees: markers decide everything, so the shipped (empty) markers
/// name nobody, and a walk cut off by its bounds is a failed reading. Every marker here is made up.
struct CallRosterParsersTests {
    private static let markers = CallAppMarkers(
        talkingSuffixes: [", Speaking-X"], talkingClasses: ["talk-x"], rosterNames: ["Roster-X"],
        meSuffixes: [" (Me-X)"], nonNames: [", Muted-X", "Options-X"])

    private static func node(
        _ role: String, title: String? = nil, description: String? = nil, classes: [String] = [],
        _ children: [AXSnapshot] = []
    ) -> AXSnapshot {
        AXSnapshot(role: role, title: title, description: description, domClassList: classes, children: children)
    }

    /// Tiles whose description holds the name plus status words, in a container found by its description.
    private static let tiles = node("AXWindow", [
        node("AXGroup", description: "Roster-X", [
            node("AXGroup", description: "Alice, Muted-X, Speaking-X"),
            node("AXGroup", description: "Thi (Me-X), Muted-X"),
            node("AXGroup", description: "Bob"),
        ]),
    ])

    /// A roster of rows, the name in a child; a row of never-name labels names nobody.
    private static let rows = node("AXWindow", [
        node("AXList", title: "Roster-X", [
            node("AXRow", [node("AXCell", [node("AXStaticText", title: "Carol")])]),
            node("AXRow", [node("AXButton", description: "Options-X")]),
            node("AXRow", [node("AXButton", description: "Options-X"), node("AXStaticText", title: "Dave")]),
        ]),
    ])

    /// A web page whose talking tiles carry a CSS class, outside any roster container; the user's tile among them.
    private static let page = node("AXWebArea", [
        node("AXGroup", classes: ["tile", "talk-x"], [node("AXStaticText", title: "Erin")]),
        node("AXGroup", classes: ["tile"], [node("AXStaticText", title: "Frank")]),
        node("AXGroup", classes: ["talk-x"], [node("AXStaticText", title: "Thi (Me-X)")]),
    ])

    @Test func tilesGiveNamesWithoutStatusWordsAndMarkTalkingAndMe() {
        let roster = CallRosterParsers.read(Self.tiles, markers: Self.markers)
        #expect(roster == CallRoster(speaking: ["Alice"], participants: ["Alice", "Thi", "Bob"], me: "Thi"))
        #expect(roster.sample(fileTime: 3)
            == CallSample(fileTime: 3, speaking: ["Alice"], participants: ["Alice", "Thi", "Bob"], me: "Thi"))
    }

    @Test func rosterRowsTakeTheNameFromAChildAndSkipNeverNames() {
        #expect(CallRosterParsers.read(Self.rows, markers: Self.markers) == CallRoster(participants: ["Carol", "Dave"]))
    }

    @Test func cssClassMarksOneTileAsTalking() {
        #expect(CallRosterParsers.read(Self.page, markers: Self.markers)
            == CallRoster(speaking: ["Erin", "Thi"], me: "Thi"))
    }

    /// Anyone can end their call name with the "me" suffix. Two names claiming it leave `me` unknown and neither marked
    /// as talking, so in a one-on-one call the remote speaker is never given the user's name.
    @Test func spoofedMeMarkerNamesNobody() {
        func call(userTalking: Bool) -> AXSnapshot {
            Self.node("AXWindow", [
                Self.node("AXGroup", description: "Roster-X", [
                    Self.node("AXGroup", description: "Mallory (Me-X)"),
                    Self.node("AXGroup", description: "Thi (Me-X)" + (userTalking ? ", Speaking-X" : "")),
                ]),
            ])
        }
        let readings = [true, false, true].map { CallRosterParsers.read(call(userTalking: $0), markers: Self.markers) }
        #expect(readings[0] == CallRoster(participants: ["Mallory", "Thi"]))

        let names = CallNames(samples: readings.enumerated().map { $0.element.sample(fileTime: Double($0.offset)) })
        let remote = Transcript.Segment(start: 0, end: 3, channel: .system, speaker: "s1", text: "")
        #expect(names.clusterNames(segments: [remote], speakerNames: [:]).isEmpty)
    }

    @Test func shippedMarkersFindNobody() {
        for markers in [CallAppMarkers.zoom, .meet, .teams, CallAppMarkers()] {
            for tree in [Self.tiles, Self.rows, Self.page] {
                #expect(CallRosterParsers.read(tree, markers: markers) == CallRoster())
            }
        }
    }

    /// Trees are large and untrusted: a walk cut off by its depth or node bound is not a complete roster.
    @Test func overBoundTreeIsAFailedReading() {
        var deep = Self.node("AXGroup", description: "Roster-X", [Self.node("AXGroup", description: "Alice")])
        for _ in 0..<1000 { deep = Self.node("AXGroup", [deep]) }
        let wide = Self.node("AXGroup", description: "Roster-X",
                             (0..<50_000).map { Self.node("AXGroup", description: "P\($0)") })

        for tree in [deep, wide] {
            let roster = CallRosterParsers.read(tree, markers: Self.markers)
            #expect(!roster.complete)
            #expect(!roster.sample(fileTime: 0).ok)
        }
    }
}
