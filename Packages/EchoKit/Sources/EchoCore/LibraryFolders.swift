import Foundation

/// One library folder: a name, a description (sent to the AI), an optional parent folder, and the meetings filed in it.
/// `id` and `name` are required when read; every other key is optional (`decodeIfPresent` + default).
public struct LibraryFolder: Codable, Equatable, Identifiable, Sendable {
    public var id: UUID
    public var name: String
    /// Omitted from the file when empty.
    public var description: String
    /// Nil for a top-level folder, and then omitted from the file.
    public var parentID: UUID?
    public var conversationIDs: [UUID]

    public init(
        id: UUID = UUID(), name: String, description: String = "", parentID: UUID? = nil, conversationIDs: [UUID] = []
    ) {
        self.id = id
        self.name = name
        self.description = description
        self.parentID = parentID
        self.conversationIDs = conversationIDs
    }

    private enum CodingKeys: String, CodingKey {
        case id, name, description, parentID, conversationIDs
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decode(UUID.self, forKey: .id)
        name = try c.decode(String.self, forKey: .name)
        description = try c.decodeIfPresent(String.self, forKey: .description) ?? ""
        parentID = try c.decodeIfPresent(UUID.self, forKey: .parentID)
        conversationIDs = try c.decodeIfPresent([UUID].self, forKey: .conversationIDs) ?? []
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        try c.encode(id, forKey: .id)
        try c.encode(name, forKey: .name)
        if !description.isEmpty { try c.encode(description, forKey: .description) }
        try c.encodeIfPresent(parentID, forKey: .parentID)
        try c.encode(conversationIDs, forKey: .conversationIDs)
    }
}

/// A saved filter shown as a folder. `id` and `name` are required when read; a missing filter is the empty filter.
public struct SmartFolder: Codable, Equatable, Identifiable, Sendable {
    public var id: UUID
    public var name: String
    public var filter: LibraryFilter

    public init(id: UUID = UUID(), name: String, filter: LibraryFilter = LibraryFilter()) {
        self.id = id
        self.name = name
        self.filter = filter
    }

    private enum CodingKeys: String, CodingKey {
        case id, name, filter
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        id = try c.decode(UUID.self, forKey: .id)
        name = try c.decode(String.self, forKey: .name)
        filter = try c.decodeIfPresent(LibraryFilter.self, forKey: .filter) ?? LibraryFilter()
    }
}

/// The `folders.json` file format, version 1, in the Conversations root: the folder tree with its meetings, and the smart
/// folders. Written like `tags.json` (sorted keys, pretty-printed, atomic). A missing file reads as no folders; unknown
/// keys are skipped. Sibling names are unique (ignoring case), so a folder's `path(of:)` identifies it. A value type with
/// pure operations; it never touches the disk except in `read` and `write`.
public struct LibraryFolders: Codable, Equatable, Sendable {
    public static let fileName = "folders.json"
    /// A top-level folder is depth 1.
    public static let maxDepth = 3
    public static let pathSeparator = " / "

    public var version = 1
    public var folders: [LibraryFolder]
    public var smartFolders: [SmartFolder]

    public init(folders: [LibraryFolder] = [], smartFolders: [SmartFolder] = []) {
        self.folders = folders
        self.smartFolders = smartFolders
    }

    private enum CodingKeys: String, CodingKey {
        case version, folders, smartFolders
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        version = try c.decodeIfPresent(Int.self, forKey: .version) ?? 1
        // A hand-edited or synced file gets the editing rules: names normalized, descriptions trimmed, an entry whose
        // name is empty once normalized skipped (the children of a skipped folder become top-level). Names that collide
        // once normalized are kept (only a hand edit makes them).
        var skipped = Set<UUID>()
        folders = try (c.decodeIfPresent([LibraryFolder].self, forKey: .folders) ?? []).compactMap { folder in
            guard let name = Self.normalizedName(folder.name) else {
                skipped.insert(folder.id)
                return nil
            }
            var folder = folder
            folder.name = name
            folder.description = folder.description.trimmingCharacters(in: .whitespacesAndNewlines)
            return folder
        }
        for index in folders.indices where folders[index].parentID.map(skipped.contains) == true {
            folders[index].parentID = nil
        }
        smartFolders = try (c.decodeIfPresent([SmartFolder].self, forKey: .smartFolders) ?? []).compactMap { smart in
            guard let name = Self.normalizedName(smart.name) else { return nil }
            var smart = smart
            smart.name = name
            return smart
        }
    }

    // MARK: - Names

    /// A folder or smart-folder name as stored: whitespace collapsed to single spaces and trimmed, control characters
    /// and `/` removed (paths join names with " / "), in Unicode NFC. Nil when nothing is left.
    public static func normalizedName(_ name: String) -> String? {
        var cleaned = String.UnicodeScalarView()
        for scalar in name.unicodeScalars {
            if CharacterSet.whitespacesAndNewlines.contains(scalar) {
                cleaned.append(" ")
            } else if scalar != "/", scalar.properties.generalCategory != .control {
                cleaned.append(scalar)
            }
        }
        let result = String(cleaned).precomposedStringWithCanonicalMapping
            .split(separator: " ", omittingEmptySubsequences: true).joined(separator: " ")
        return result.isEmpty ? nil : result
    }

    private static func sameName(_ a: String, _ b: String) -> Bool {
        a.caseInsensitiveCompare(b) == .orderedSame
    }

    /// True when a folder under `parentID`, other than `except`, has the name (ignoring case).
    private func nameTaken(_ name: String, under parentID: UUID?, except: UUID? = nil) -> Bool {
        folders.contains { $0.id != except && $0.parentID == parentID && Self.sameName($0.name, name) }
    }

    /// `name`, or `name (2)`, `name (3)`, … : the first one no folder under `parentID` other than `except` has.
    private func freeName(_ name: String, under parentID: UUID?, except: UUID) -> String {
        guard nameTaken(name, under: parentID, except: except) else { return name }
        var suffix = 2
        while nameTaken("\(name) (\(suffix))", under: parentID, except: except) { suffix += 1 }
        return "\(name) (\(suffix))"
    }

    // MARK: - Tree

    private func index(of id: UUID) -> Int? {
        folders.firstIndex { $0.id == id }
    }

    /// The folder and its parents, top-level first. Empty for an unknown id. A parent cycle in a hand-edited file
    /// stops at the first repeat.
    private func ancestry(of id: UUID) -> [LibraryFolder] {
        var chain = [LibraryFolder]()
        var seen = Set<UUID>()
        var next: UUID? = id
        while let current = next, seen.insert(current).inserted, let folder = folders.first(where: { $0.id == current }) {
            chain.append(folder)
            next = folder.parentID
        }
        return chain.reversed()
    }

    /// 1 for a top-level folder, 0 for an unknown id.
    public func depth(of id: UUID) -> Int {
        ancestry(of: id).count
    }

    /// The names from the top-level folder down, joined with " / ". Nil for an unknown id.
    public func path(of id: UUID) -> String? {
        let chain = ancestry(of: id)
        return chain.isEmpty ? nil : chain.map(\.name).joined(separator: Self.pathSeparator)
    }

    /// Every folder below this one, depth-first in folder order; the folder itself is not included.
    public func descendants(of id: UUID) -> [UUID] {
        var result = [UUID]()
        var seen: Set<UUID> = [id]
        func visit(_ parentID: UUID) {
            for folder in folders where folder.parentID == parentID && seen.insert(folder.id).inserted {
                result.append(folder.id)
                visit(folder.id)
            }
        }
        visit(id)
        return result
    }

    // MARK: - Editing

    /// A new folder under `parentID` (nil = top level). Nil when the name is empty once normalized, the parent is
    /// unknown, the folder would be deeper than `maxDepth`, or a sibling already has the name (ignoring case).
    @discardableResult
    public mutating func create(name: String, parentID: UUID? = nil) -> LibraryFolder? {
        guard let name = Self.normalizedName(name) else { return nil }
        if let parentID, index(of: parentID) == nil || depth(of: parentID) >= Self.maxDepth { return nil }
        guard !nameTaken(name, under: parentID) else { return nil }
        let folder = LibraryFolder(name: name, parentID: parentID)
        folders.append(folder)
        return folder
    }

    /// False when the folder is unknown, the name is empty once normalized, or a sibling has it (ignoring case).
    @discardableResult
    public mutating func rename(_ id: UUID, to name: String) -> Bool {
        guard let index = index(of: id), let name = Self.normalizedName(name),
              !nameTaken(name, under: folders[index].parentID, except: id)
        else { return false }
        folders[index].name = name
        return true
    }

    /// Trimmed.
    public mutating func setDescription(_ id: UUID, to description: String) {
        guard let index = index(of: id) else { return }
        folders[index].description = description.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    /// Moves the folder, with its subfolders and meetings, under `parentID` (nil = top level). False when either folder
    /// is unknown, the parent is the folder or one of its subfolders, the subtree would end deeper than `maxDepth`, or
    /// the new parent already has a child with the folder's name (ignoring case).
    @discardableResult
    public mutating func move(_ id: UUID, under parentID: UUID?) -> Bool {
        guard let index = index(of: id) else { return false }
        let subtree = descendants(of: id)
        if let parentID, parentID == id || subtree.contains(parentID) || self.index(of: parentID) == nil { return false }
        let ownDepth = depth(of: id)
        let height = (subtree.map { depth(of: $0) }.max() ?? ownDepth) - ownDepth + 1
        let parentDepth = parentID.map { depth(of: $0) } ?? 0
        guard parentDepth + height <= Self.maxDepth, !nameTaken(folders[index].name, under: parentID, except: id)
        else { return false }
        folders[index].parentID = parentID
        return true
    }

    /// Removes the folder. Its meetings become unfiled; its subfolders move up one level (to its parent) with their
    /// meetings, a subfolder whose name a new sibling has taking the first free ` (2)`, ` (3)`, … suffix. Smart folders
    /// filtered on it lose that folder condition.
    public mutating func delete(_ id: UUID) {
        guard let index = index(of: id) else { return }
        let parentID = folders[index].parentID
        folders.remove(at: index)
        for child in folders.indices where folders[child].parentID == id {
            folders[child].name = freeName(folders[child].name, under: parentID, except: folders[child].id)
            folders[child].parentID = parentID
        }
        for smart in smartFolders.indices where smartFolders[smart].filter.folder == .folder(id) {
            smartFolders[smart].filter.folder = nil
        }
    }

    // MARK: - Memberships

    /// Files the meetings in the folder, taking them out of any other one (a meeting is in at most one folder). Nil
    /// unfiles them. An unknown folder changes nothing.
    public mutating func moveConversations(_ ids: [UUID], to folderID: UUID?) {
        var target: Int?
        if let folderID {
            guard let index = index(of: folderID) else { return }
            target = index
        }
        let moved = Set(ids)
        for index in folders.indices { folders[index].conversationIDs.removeAll { moved.contains($0) } }
        guard let target else { return }
        for id in ids where !folders[target].conversationIDs.contains(id) {
            folders[target].conversationIDs.append(id)
        }
    }

    /// The meeting's folder, nil when it is unfiled.
    public func folderID(of conversationID: UUID) -> UUID? {
        folders.first { $0.conversationIDs.contains(conversationID) }?.id
    }

    /// The folder a new meeting (recording or imported file) is filed in: the settings' `defaultFolderID`. Nil when it
    /// is unset or no longer a folder here, and while `organizeFilesMeetings` is on (the AI files the meeting after
    /// transcription).
    public func folderForNewMeeting(settings: AppSettings) -> UUID? {
        guard !settings.organizeFilesMeetings, let id = settings.defaultFolderID, index(of: id) != nil
        else { return nil }
        return id
    }

    /// The meetings in the folder and its subfolders among `conversationIDs` only, so stale ids never inflate a count.
    /// Empty for an unknown folder.
    public func conversationIDs(in folderID: UUID, among conversationIDs: Set<UUID>) -> Set<UUID> {
        guard index(of: folderID) != nil else { return [] }
        let tree = Set([folderID] + descendants(of: folderID))
        var result = Set<UUID>()
        for folder in folders where tree.contains(folder.id) {
            result.formUnion(folder.conversationIDs.filter { conversationIDs.contains($0) })
        }
        return result
    }

    /// The delete path: removes these conversations from every folder.
    public mutating func removeConversations(_ ids: Set<UUID>) {
        for index in folders.indices { folders[index].conversationIDs.removeAll { ids.contains($0) } }
    }

    // MARK: - Smart folders

    /// A new smart folder. Nil when the name is empty once normalized.
    @discardableResult
    public mutating func saveSmartFolder(name: String, filter: LibraryFilter) -> SmartFolder? {
        guard let name = Self.normalizedName(name) else { return nil }
        let smart = SmartFolder(name: name, filter: filter)
        smartFolders.append(smart)
        return smart
    }

    /// False when the smart folder is unknown or the name is empty once normalized.
    @discardableResult
    public mutating func renameSmartFolder(_ id: UUID, to name: String) -> Bool {
        guard let index = smartFolders.firstIndex(where: { $0.id == id }), let name = Self.normalizedName(name)
        else { return false }
        smartFolders[index].name = name
        return true
    }

    public mutating func updateSmartFolder(id: UUID, filter: LibraryFilter) {
        guard let index = smartFolders.firstIndex(where: { $0.id == id }) else { return }
        smartFolders[index].filter = filter
    }

    public mutating func deleteSmartFolder(_ id: UUID) {
        smartFolders.removeAll { $0.id == id }
    }

    // MARK: - File

    /// Empty when the file is missing; throws when it is unreadable.
    public static func read(root: URL) throws -> LibraryFolders {
        let url = root.appendingPathComponent(fileName)
        guard FileManager.default.fileExists(atPath: url.path) else { return LibraryFolders() }
        return try JSONDecoder().decode(LibraryFolders.self, from: Data(contentsOf: url))
    }

    /// Writes `folders.json` atomically into `root`.
    public func write(root: URL) throws {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try encoder.encode(self).write(to: root.appendingPathComponent(Self.fileName), options: .atomic)
    }
}
