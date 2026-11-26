import Foundation

/// A plain copy of one accessibility element of a call app's window and its children, so the roster parsers run on any
/// platform and in tests. Every string comes from the call app, where anyone picks their own name: untrusted.
public struct AXSnapshot: Equatable, Sendable {
    public var role: String
    public var title: String?
    public var description: String?
    public var identifier: String?
    /// `AXDOMClassList`: the CSS classes of a web page's element; empty outside browsers.
    public var domClassList: [String]
    public var children: [AXSnapshot]

    public init(
        role: String, title: String? = nil, description: String? = nil, identifier: String? = nil,
        domClassList: [String] = [], children: [AXSnapshot] = []
    ) {
        self.role = role
        self.title = title
        self.description = description
        self.identifier = identifier
        self.domClassList = domClassList
        self.children = children
    }
}

/// What marks talking, the roster and the user in one call app's accessibility tree. Each app's value ships empty:
/// the markers are only encoded after inspecting the live apps' trees, and with no markers nobody is found or named.
public struct CallAppMarkers: Equatable, Sendable {
    /// Label endings that mark a tile as talking, separator included.
    public var talkingSuffixes: [String]
    /// CSS classes in `AXDOMClassList` that mark a tile as talking.
    public var talkingClasses: [String]
    /// Titles, descriptions or identifiers of the elements whose children are the call's tiles or roster rows.
    public var rosterNames: [String]
    /// Label endings that mark the user's own tile, separator included.
    public var meSuffixes: [String]
    /// Words that are never names: a label made only of them names nobody, and one ending a label (a status word,
    /// separator included) is cut from the name.
    public var nonNames: [String]

    public init(
        talkingSuffixes: [String] = [], talkingClasses: [String] = [], rosterNames: [String] = [],
        meSuffixes: [String] = [], nonNames: [String] = []
    ) {
        self.talkingSuffixes = talkingSuffixes
        self.talkingClasses = talkingClasses
        self.rosterNames = rosterNames
        self.meSuffixes = meSuffixes
        self.nonNames = nonNames
    }

    public static let zoom = CallAppMarkers()
    public static let meet = CallAppMarkers()
    public static let teams = CallAppMarkers()

    /// True once any call app's markers are encoded: until then the speaker-names setting is hidden, as it does nothing.
    public static var anyShipped: Bool { [zoom, meet, teams].contains { $0 != CallAppMarkers() } }
}

/// One reading of a call app's tree: who is marked as talking, who is in the call, and the user.
public struct CallRoster: Equatable, Sendable {
    public var speaking: [String] = []
    public var participants: [String] = []
    public var me: String?
    /// False when the walk hit a bound: a cut-off roster must not pass for the whole call.
    public var complete = true

    public init(speaking: [String] = [], participants: [String] = [], me: String? = nil, complete: Bool = true) {
        self.speaking = speaking
        self.participants = participants
        self.me = me
        self.complete = complete
    }

    /// The reading as a `call-names.json` sample at `fileTime`; an incomplete reading is a failed one.
    public func sample(fileTime: Double) -> CallSample {
        CallSample(fileTime: fileTime, speaking: speaking, participants: participants, me: me, ok: complete)
    }
}

/// Reads a call app's tree with that app's `CallAppMarkers` (`.zoom`, `.meet`, `.teams`). One walk serves the
/// three apps' structures, which differ only in their markers:
/// - Tiles or roster rows: every child of an element named in `rosterNames` is one person. Its name is the first label
///   (description, else title) in its subtree that is left with a name once the marker and never-name endings are cut.
/// - A talking mark on one tile, anywhere in the tree: a label ending in a talking suffix, or a talking class in
///   `AXDOMClassList`; the name comes from that element's own subtree.
/// - The user's tile: its label ends in a "me" suffix. It stays in `participants` under the same name as `me`. Anyone
///   can end their name with that suffix: when two or more names claim it, `me` is nil and none of them is marked as
///   talking (so the user's own name is never taken for a talking remote speaker).
/// The walk is bounded (`maxDepth`, `maxNodes`): past a bound the reading is incomplete, never a partial roster.
public enum CallRosterParsers {
    /// Levels below the root read; deeper elements make the reading incomplete.
    static let maxDepth = 64
    /// Elements read in all, tiles' subtrees included; more make the reading incomplete.
    static let maxNodes = 10_000
    /// UTF-8 bytes of a label read; a longer label names nobody.
    static let maxLabelBytes = 512

    public static func read(_ root: AXSnapshot, markers: CallAppMarkers) -> CallRoster {
        var walk = Walk(markers: markers)
        walk.run(root)
        let claims = walk.meClaims.names
        let me = claims.count == 1 ? claims.first : nil
        let speaking = claims.count > 1 ? walk.speaking.names.filter { !claims.contains($0) } : walk.speaking.names
        return CallRoster(speaking: speaking, participants: walk.participants.names, me: me, complete: walk.complete)
    }

    /// Names in first-seen order, each once.
    private struct OrderedNames {
        private(set) var names: [String] = []
        private var seen: Set<String> = []

        mutating func add(_ name: String) {
            if seen.insert(name).inserted { names.append(name) }
        }
    }

    private struct Walk {
        let talkingSuffixes: [String]
        let talkingClasses: Set<String>
        let rosterNames: [String]
        let meSuffixes: [String]
        let nonNames: [String]
        var speaking = OrderedNames()
        var participants = OrderedNames()
        /// The names whose tile carries a "me" suffix.
        var meClaims = OrderedNames()
        var complete = true
        private var budget = CallRosterParsers.maxNodes

        init(markers: CallAppMarkers) {
            // A blank marker would match every label.
            func kept(_ values: [String]) -> [String] {
                values.filter { !$0.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
            }
            talkingSuffixes = kept(markers.talkingSuffixes)
            talkingClasses = Set(kept(markers.talkingClasses))
            rosterNames = kept(markers.rosterNames).map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            meSuffixes = kept(markers.meSuffixes)
            nonNames = kept(markers.nonNames)
        }

        /// Takes one element from the budget; false (and incomplete) once it is spent.
        private mutating func spend() -> Bool {
            guard budget > 0 else { complete = false; return false }
            budget -= 1
            return true
        }

        mutating func run(_ root: AXSnapshot) {
            var stack: [(node: AXSnapshot, depth: Int)] = [(root, 0)]
            while let (node, depth) = stack.popLast() {
                guard spend() else { return }
                if isRoster(node) {
                    // Its children are read as tiles, not walked again.
                    for child in node.children {
                        let tile = read(tile: child, depth: depth + 1)
                        guard complete else { return }
                        if let name = tile.name {
                            participants.add(name)
                            if tile.talking { speaking.add(name) }
                            if tile.me { meClaims.add(name) }
                        }
                    }
                    continue
                }
                if isTalking(node) {
                    let tile = read(tile: node, depth: depth)
                    if let name = tile.name {
                        speaking.add(name)
                        if tile.me { meClaims.add(name) }
                    }
                }
                guard depth < CallRosterParsers.maxDepth else {
                    if !node.children.isEmpty { complete = false }
                    continue
                }
                // Reversed so the children come off the stack in tree order.
                stack.append(contentsOf: node.children.reversed().map { ($0, depth + 1) })
            }
        }

        private func isRoster(_ node: AXSnapshot) -> Bool {
            guard !rosterNames.isEmpty else { return false }
            return [node.title, node.description, node.identifier].contains { value in
                guard let value = value?.trimmingCharacters(in: .whitespacesAndNewlines) else { return false }
                return rosterNames.contains { $0.caseInsensitiveCompare(value) == .orderedSame }
            }
        }

        private func isTalking(_ node: AXSnapshot) -> Bool {
            node.domClassList.contains(where: talkingClasses.contains) || parse(label(of: node)).talking
        }

        /// One person's tile or row: the first name in its subtree, and whether any element in it marks talking or the
        /// user. Its elements count against the budget.
        private mutating func read(tile: AXSnapshot, depth: Int) -> (name: String?, talking: Bool, me: Bool) {
            var result: (name: String?, talking: Bool, me: Bool) = (nil, false, false)
            var stack: [(node: AXSnapshot, depth: Int)] = [(tile, depth)]
            while let (node, depth) = stack.popLast() {
                guard spend() else { break }
                let parsed = parse(label(of: node))
                if result.name == nil { result.name = parsed.name }
                if parsed.talking || node.domClassList.contains(where: talkingClasses.contains) {
                    result.talking = true
                }
                if parsed.me { result.me = true }
                guard depth < CallRosterParsers.maxDepth else {
                    if !node.children.isEmpty { complete = false }
                    continue
                }
                stack.append(contentsOf: node.children.reversed().map { ($0, depth + 1) })
            }
            return result
        }

        /// The description, else the title; nil when both are blank or the label is too long to be a tile's.
        private func label(of node: AXSnapshot) -> String? {
            for value in [node.description, node.title] {
                guard let value, !value.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { continue }
                return value.utf8.count <= CallRosterParsers.maxLabelBytes ? value : nil
            }
            return nil
        }

        /// Cuts talking, "me" and never-name endings off `label` in any order (case-insensitive), then cleans what is
        /// left as a name: nil when nothing is left.
        private func parse(_ label: String?) -> (name: String?, talking: Bool, me: Bool) {
            guard var rest = label else { return (nil, false, false) }
            var talking = false, me = false
            func cut(_ suffixes: [String]) -> Bool {
                // Trailing whitespace would hide an ending.
                while rest.last?.isWhitespace == true { rest.removeLast() }
                for suffix in suffixes {
                    if let range = rest.range(of: suffix, options: [.caseInsensitive, .anchored, .backwards]) {
                        rest.removeSubrange(range)
                        return true
                    }
                }
                return false
            }
            while true {
                if cut(talkingSuffixes) { talking = true } else if cut(meSuffixes) { me = true }
                else if !cut(nonNames) { break }
            }
            return (CallNames.cleanedName(rest), talking, me)
        }
    }
}
