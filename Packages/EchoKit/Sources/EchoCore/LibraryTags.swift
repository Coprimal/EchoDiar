import Foundation

/// One library tag: a name, a description (sent to the AI) and a palette color, with the meetings that carry it.
/// `id` and `name` are required when read; every other key is optional (`decodeIfPresent` + default).
public struct LibraryTag: Codable, Equatable, Identifiable, Sendable {
    public var id: UUID
    public var name: String
    /// Omitted from the file when empty.
    public var description: String
    /// A `LibraryTags.palette` key. An unknown key is kept as is (the apps draw it in a neutral color).
    public var color: String
    public var conversationIDs: [UUID]

    public init(
        id: UUID = UUID(), name: String, description: String = "", color: String, conversationIDs: [UUID] = []
    ) {
        self.id = id
        self.name = name
        self.description = description
        self.color = color
        self.conversationIDs = conversationIDs
    }

    private enum CodingKeys: String, CodingKey {
        case id, name, description, color, conversationIDs
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decode(UUID.self, forKey: .id)
        name = try c.decode(String.self, forKey: .name)
        description = try c.decodeIfPresent(String.self, forKey: .description) ?? ""
        color = try c.decodeIfPresent(String.self, forKey: .color) ?? ""
        conversationIDs = try c.decodeIfPresent([UUID].self, forKey: .conversationIDs) ?? []
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(id, forKey: .id)
        try c.encode(name, forKey: .name)
        if !description.isEmpty { try c.encode(description, forKey: .description) }
        try c.encode(color, forKey: .color)
        try c.encode(conversationIDs, forKey: .conversationIDs)
    }
}

/// The `tags.json` file format, version 1, in the Conversations root: the library's tags and their meetings. Written
/// like `conversation.json` (sorted keys, pretty-printed, atomic). A missing file reads as no tags; unknown keys are
/// skipped. A value type with pure operations; it never touches the disk except in `read` and `write`.
public struct LibraryTags: Codable, Equatable, Sendable {
    public static let fileName = "tags.json"
    /// The tag colors, in the order a new tag takes them.
    public static let palette = ["red", "blue", "green", "orange", "purple", "teal", "pink", "yellow", "brown", "slate"]
    public static let maxTagsPerConversation = 5
    public static let maxNameLength = 32
    public static let maxDescriptionLength = 120

    public var version = 1
    public var tags: [LibraryTag]

    public init(tags: [LibraryTag] = []) {
        self.tags = tags
    }

    private enum CodingKeys: String, CodingKey {
        case version, tags
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        version = try c.decodeIfPresent(Int.self, forKey: .version) ?? 1
        // A hand-edited or synced file gets the editing rules: names and descriptions normalized, a tag whose name is
        // empty once normalized skipped. Names that collide once normalized are kept (only a hand edit makes them).
        tags = try (c.decodeIfPresent([LibraryTag].self, forKey: .tags) ?? []).compactMap { tag in
            guard let name = Self.normalizedName(tag.name) else { return nil }
            var tag = tag
            tag.name = name
            tag.description = Self.normalizedDescription(tag.description)
            return tag
        }
    }

    // MARK: - Names

    /// A tag name as stored: whitespace collapsed to single spaces and trimmed, control characters and commas
    /// removed, in Unicode NFC, every leading `#` character dropped (not the keycap emoji), cut to `maxNameLength`
    /// characters. Nil when nothing is left. Running it again on its result gives the same result.
    public static func normalizedName(_ name: String) -> String? {
        var cleaned = String.UnicodeScalarView()
        for scalar in name.unicodeScalars {
            if CharacterSet.whitespacesAndNewlines.contains(scalar) {
                cleaned.append(" ")
            } else if scalar != ",", scalar.properties.generalCategory != .control {
                cleaned.append(scalar)
            }
        }
        var result = collapsed(String(cleaned).precomposedStringWithCanonicalMapping)
        while result.first == "#" { result = collapsed(String(result.dropFirst())) }
        result = collapsed(String(result.prefix(maxNameLength)))
        return result.isEmpty ? nil : result
    }

    /// Runs of spaces as one space, none at either end.
    private static func collapsed(_ text: String) -> String {
        text.split(separator: " ", omittingEmptySubsequences: true).joined(separator: " ")
    }

    /// Trimmed and cut to `maxDescriptionLength` characters.
    private static func normalizedDescription(_ description: String) -> String {
        let trimmed = description.trimmingCharacters(in: .whitespacesAndNewlines)
        return String(trimmed.prefix(maxDescriptionLength)).trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private static func sameName(_ a: String, _ b: String) -> Bool {
        a.caseInsensitiveCompare(b) == .orderedSame
    }

    /// The tag with this name (normalized), ignoring case.
    public func tag(named name: String) -> LibraryTag? {
        guard let name = Self.normalizedName(name) else { return nil }
        return tags.first { Self.sameName($0.name, name) }
    }

    // MARK: - Editing

    /// A new tag, or the existing one with the same name (ignoring case). `color` nil takes `nextColor()`. Nil when the
    /// name is empty once normalized.
    @discardableResult
    public mutating func create(name: String, description: String = "", color: String? = nil) -> LibraryTag? {
        guard let name = Self.normalizedName(name) else { return nil }
        if let existing = tags.first(where: { Self.sameName($0.name, name) }) { return existing }
        let tag = LibraryTag(name: name, description: Self.normalizedDescription(description), color: color ?? nextColor())
        tags.append(tag)
        return tag
    }

    /// The least-used palette key (tags per color; unknown keys do not count); ties go to palette order.
    public func nextColor() -> String {
        var uses = [String: Int]()
        for tag in tags { uses[tag.color, default: 0] += 1 }
        return Self.palette.min { (uses[$0] ?? 0) < (uses[$1] ?? 0) } ?? Self.palette[0]
    }

    /// False when the tag is unknown, the name is empty once normalized, or another tag has it (ignoring case).
    @discardableResult
    public mutating func rename(_ id: UUID, to name: String) -> Bool {
        guard let index = tags.firstIndex(where: { $0.id == id }), let name = Self.normalizedName(name),
              !tags.contains(where: { $0.id != id && Self.sameName($0.name, name) })
        else { return false }
        tags[index].name = name
        return true
    }

    public mutating func setDescription(_ id: UUID, to description: String) {
        guard let index = tags.firstIndex(where: { $0.id == id }) else { return }
        tags[index].description = Self.normalizedDescription(description)
    }

    public mutating func setColor(_ id: UUID, to color: String) {
        guard let index = tags.firstIndex(where: { $0.id == id }) else { return }
        tags[index].color = color
    }

    /// Removes the tag and its memberships.
    public mutating func delete(_ id: UUID) {
        tags.removeAll { $0.id == id }
    }

    // MARK: - Memberships

    /// Gives the tag to each conversation, except those that already have `maxTagsPerConversation` other tags: those
    /// are skipped and returned, in the given order. A conversation that already has this tag is left as is.
    @discardableResult
    public mutating func assign(_ tagID: UUID, to conversationIDs: [UUID]) -> [UUID] {
        guard let index = tags.firstIndex(where: { $0.id == tagID }) else { return [] }
        var skipped = [UUID]()
        for id in conversationIDs where !tags[index].conversationIDs.contains(id) && !skipped.contains(id) {
            if tagIDs(of: id).count >= Self.maxTagsPerConversation {
                skipped.append(id)
            } else {
                tags[index].conversationIDs.append(id)
            }
        }
        return skipped
    }

    public mutating func unassign(_ tagID: UUID, from conversationIDs: [UUID]) {
        guard let index = tags.firstIndex(where: { $0.id == tagID }) else { return }
        let removed = Set(conversationIDs)
        tags[index].conversationIDs.removeAll { removed.contains($0) }
    }

    /// The conversation's tags, in tag order.
    public func tagIDs(of conversationID: UUID) -> [UUID] {
        tags.filter { $0.conversationIDs.contains(conversationID) }.map(\.id)
    }

    /// Conversations with the tag, stale ids included.
    public func count(of tagID: UUID) -> Int {
        tags.first { $0.id == tagID }?.conversationIDs.count ?? 0
    }

    /// Conversations with the tag among `conversationIDs` only, so stale ids never inflate a count.
    public func count(of tagID: UUID, among conversationIDs: Set<UUID>) -> Int {
        tags.first { $0.id == tagID }?.conversationIDs.filter { conversationIDs.contains($0) }.count ?? 0
    }

    /// The delete path: removes these conversations from every tag.
    public mutating func removeConversations(_ ids: Set<UUID>) {
        for index in tags.indices { tags[index].conversationIDs.removeAll { ids.contains($0) } }
    }

    // MARK: - File

    /// Empty when the file is missing; throws when it is unreadable.
    public static func read(root: URL) throws -> LibraryTags {
        let url = root.appendingPathComponent(fileName)
        guard FileManager.default.fileExists(atPath: url.path) else { return LibraryTags() }
        return try JSONDecoder().decode(LibraryTags.self, from: Data(contentsOf: url))
    }

    /// Writes `tags.json` atomically into `root`.
    public func write(root: URL) throws {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try encoder.encode(self).write(to: root.appendingPathComponent(Self.fileName), options: .atomic)
    }
}
