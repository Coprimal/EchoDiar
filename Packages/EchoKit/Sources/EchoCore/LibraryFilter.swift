import Foundation

/// A filter's folder condition: in a folder (subfolders included), or in no folder. Stored as
/// `{"kind": "folder", "id": "<UUID>"}` or `{"kind": "unfiled"}`; another kind, or `folder` without an id, does not read.
public enum FolderCondition: Codable, Equatable, Hashable, Sendable {
    case folder(UUID)
    case unfiled

    private enum CodingKeys: String, CodingKey {
        case kind, id
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        switch try c.decode(String.self, forKey: .kind) {
        case "folder": self = .folder(try c.decode(UUID.self, forKey: .id))
        case "unfiled": self = .unfiled
        default:
            throw DecodingError.dataCorruptedError(
                forKey: .kind, in: c, debugDescription: "Unknown folder condition kind.")
        }
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        switch self {
        case .folder(let id):
            try c.encode("folder", forKey: .kind)
            try c.encode(id, forKey: .id)
        case .unfiled:
            try c.encode("unfiled", forKey: .kind)
        }
    }
}

/// The library list's filter, also a smart folder's saved condition. Every field is optional: an empty or nil field is no
/// condition, and it is omitted from the file. `matches(_:in:)` evaluates it against the library's tags and folders.
public struct LibraryFilter: Codable, Equatable, Hashable, Sendable {
    /// Any of these tags.
    public var tagIDs: [UUID]
    /// Any of these source apps, ignoring case.
    public var sourceApps: [String]
    public var folder: FolderCondition?
    public var hasSummary: Bool?

    public init(tagIDs: [UUID] = [], sourceApps: [String] = [], folder: FolderCondition? = nil, hasSummary: Bool? = nil) {
        self.tagIDs = tagIDs
        self.sourceApps = sourceApps
        self.folder = folder
        self.hasSummary = hasSummary
    }

    /// No condition at all: matches every meeting.
    public var isEmpty: Bool {
        tagIDs.isEmpty && sourceApps.isEmpty && folder == nil && hasSummary == nil
    }

    /// True when the conversation meets every condition (AND); an empty filter matches everything. Tags: any of
    /// `tagIDs`, unknown ids ignored, so a condition whose ids are all unknown matches nothing. Source apps: any of,
    /// ignoring case; a conversation without one never matches. Folder: in that folder or a subfolder (an unknown folder
    /// matches nothing), or in no folder for `.unfiled`.
    public func matches(_ conversation: Conversation, in organize: Organize) -> Bool {
        let id = conversation.id
        if !tagIDs.isEmpty {
            let wanted = Set(tagIDs)
            guard organize.tags.tags.contains(where: { wanted.contains($0.id) && $0.conversationIDs.contains(id) })
            else { return false }
        }
        if !sourceApps.isEmpty {
            guard let app = conversation.sourceAppName,
                  sourceApps.contains(where: { $0.caseInsensitiveCompare(app) == .orderedSame })
            else { return false }
        }
        switch folder {
        case nil: break
        case .unfiled:
            guard organize.folders.folderID(of: id) == nil else { return false }
        case .folder(let folderID):
            guard !organize.folders.conversationIDs(in: folderID, among: [id]).isEmpty else { return false }
        }
        if let hasSummary, hasSummary != conversation.hasSummary { return false }
        return true
    }

    /// Puts `target` in the place of `source` among `tagIDs`, once. Unchanged when `source` is not there.
    public mutating func replaceTag(_ source: UUID, with target: UUID) {
        guard tagIDs.contains(source) else { return }
        var seen = Set<UUID>()
        tagIDs = tagIDs.map { $0 == source ? target : $0 }.filter { seen.insert($0).inserted }
    }

    private enum CodingKeys: String, CodingKey {
        case tagIDs, sourceApps, folder, hasSummary
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        tagIDs = try c.decodeIfPresent([UUID].self, forKey: .tagIDs) ?? []
        sourceApps = try c.decodeIfPresent([String].self, forKey: .sourceApps) ?? []
        folder = try c.decodeIfPresent(FolderCondition.self, forKey: .folder)
        hasSummary = try c.decodeIfPresent(Bool.self, forKey: .hasSummary)
    }

    public func encode(to encoder: Encoder) throws {
        var c = encoder.container(keyedBy: CodingKeys.self)
        if !tagIDs.isEmpty { try c.encode(tagIDs, forKey: .tagIDs) }
        if !sourceApps.isEmpty { try c.encode(sourceApps, forKey: .sourceApps) }
        try c.encodeIfPresent(folder, forKey: .folder)
        try c.encodeIfPresent(hasSummary, forKey: .hasSummary)
    }
}
