import Foundation

/// The library's tags and folders, as `OrganizeStore` holds them.
public struct Organize: Equatable, Sendable {
    public var tags: LibraryTags
    public var folders: LibraryFolders

    public init(tags: LibraryTags = LibraryTags(), folders: LibraryFolders = LibraryFolders()) {
        self.tags = tags
        self.folders = folders
    }

    /// Moves the source's meetings (stale ids too) and its place in every smart folder's filter to the target, then
    /// deletes the source. The target keeps its name, description and color. False when both are the same tag or one is
    /// unknown.
    @discardableResult
    public mutating func mergeTag(_ source: UUID, into target: UUID) -> Bool {
        guard source != target, let from = tags.tags.first(where: { $0.id == source }),
              let index = tags.tags.firstIndex(where: { $0.id == target })
        else { return false }
        // Not `assign`: it counts the source tag too, so it would skip a meeting that already has five tags.
        for id in from.conversationIDs where !tags.tags[index].conversationIDs.contains(id) {
            tags.tags[index].conversationIDs.append(id)
        }
        for smart in folders.smartFolders.indices {
            folders.smartFolders[smart].filter.replaceTag(source, with: target)
        }
        tags.delete(source)
        return true
    }
}

/// The one writer of `tags.json` and `folders.json` in the conversations root. The files are read lazily, once, on the
/// first call (`load`, `snapshot`, `mutate` or `removeConversations`), on the actor, off the main thread, so a change
/// never runs on the empty pre-load state. A missing file reads as empty. One that does not decode is moved aside to
/// `tags.unreadable.json` / `folders.unreadable.json` (or `tags.unreadable-<yyyyMMdd-HHmmss>.json` when that name is
/// taken: a backup is never replaced) and the store starts empty for it. One that cannot be read at all (I/O,
/// permission, a directory in its place) is left where it is and never written; the next call reads it again.
public actor OrganizeStore {
    public let root: URL
    private var state = Organize()
    private var loaded = false
    /// Files that could not be read, or did not decode and could not be moved aside: writing them would replace the
    /// user's file. Every call reads them again.
    private var blocked: Set<String> = []
    private var continuations: [UUID: AsyncStream<Organize>.Continuation] = [:]

    public enum OrganizeError: Error {
        /// The file could not be read (or did not decode and could not be moved aside), so it is never written.
        case blocked(String)
    }

    public init(root: URL = RecordingSession.conversationsRoot) {
        self.root = root
    }

    /// Reads the files if they have not been read yet, and the blocked ones again. Every other call does the same
    /// first, so calling this at launch only warms the store.
    public func load() {
        let first = !loaded
        loaded = true
        if first || blocked.contains(LibraryTags.fileName) {
            state.tags = read(LibraryTags.fileName, LibraryTags.read(root:), empty: LibraryTags())
        }
        if first || blocked.contains(LibraryFolders.fileName) {
            state.folders = read(LibraryFolders.fileName, LibraryFolders.read(root:), empty: LibraryFolders())
        }
    }

    /// The current tags and folders, read from disk on first use.
    public var snapshot: Organize {
        load()
        return state
    }

    /// A stream of the tags and folders, emitted after every change that was written. Each call returns its own stream.
    public func changes() -> AsyncStream<Organize> {
        let (stream, continuation) = AsyncStream.makeStream(of: Organize.self, bufferingPolicy: .bufferingNewest(1))
        let key = UUID()
        continuations[key] = continuation
        continuation.onTermination = { [weak self] _ in
            Task { await self?.removeContinuation(key) }
        }
        return stream
    }

    /// Applies `change` to a copy, writes (atomically) only the file(s) that changed, keeps each file's change once it
    /// is written, then emits. A write failure throws and its file keeps its previous state. Nothing changed: nothing
    /// is written or emitted.
    @discardableResult
    public func mutate<T: Sendable>(_ change: @Sendable (inout Organize) throws -> T) throws -> T {
        load()
        var next = state
        let result = try change(&next)
        try commit(next)
        return result
    }

    /// The delete path, for conversations the app deleted: removes them from every tag and folder.
    public func removeConversations(_ ids: Set<UUID>) throws {
        try mutate { organize in
            organize.tags.removeConversations(ids)
            organize.folders.removeConversations(ids)
        }
    }

    private func commit(_ next: Organize) throws {
        var changed = false
        defer { if changed { emit() } }
        // Folders before tags, for a merge: if the second write fails, both tags still exist and the merge can be
        // repeated. The other way round, the source tag would already be gone.
        if next.folders != state.folders {
            try write(LibraryFolders.fileName) { try next.folders.write(root: root) }
            state.folders = next.folders
            changed = true
        }
        if next.tags != state.tags {
            try write(LibraryTags.fileName) { try next.tags.write(root: root) }
            state.tags = next.tags
            changed = true
        }
    }

    private func write(_ fileName: String, _ perform: () throws -> Void) throws {
        guard !blocked.contains(fileName) else { throw OrganizeError.blocked(fileName) }
        // The root may not exist yet (no recording so far).
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        try perform()
    }

    /// The file's value; empty when it is missing, when it does not decode (then moved aside and logged) or when it
    /// cannot be read (then blocked, logged once, and read again on the next call).
    private func read<Value>(_ fileName: String, _ decode: (URL) throws -> Value, empty: Value) -> Value {
        do {
            let value = try decode(root)
            blocked.remove(fileName)
            return value
        } catch let error as DecodingError {
            let url = root.appendingPathComponent(fileName)
            do {
                let aside = backupURL(for: fileName)
                // Fails when the name is taken, so a backup is never replaced.
                try FileManager.default.moveItem(at: url, to: aside)
                blocked.remove(fileName)
                AppLog.error("organize", "\(fileName) unreadable, moved to \(aside.lastPathComponent): \(AppLog.describe(error))")
            } catch let moveError {
                block(fileName, "\(fileName) unreadable (\(AppLog.describe(error))) and not moved aside "
                    + "(\(AppLog.describe(moveError))): it is not written")
            }
            return empty
        } catch {
            block(fileName, "\(fileName) could not be read (\(AppLog.describe(error))): it is not written")
            return empty
        }
    }

    private func block(_ fileName: String, _ message: String) {
        if blocked.insert(fileName).inserted { AppLog.error("organize", message) }
    }

    /// `tags.unreadable.json`, or `tags.unreadable-<yyyyMMdd-HHmmss>.json` (UTC, then `-2`, `-3`, ...) when taken.
    private func backupURL(for fileName: String) -> URL {
        let fm = FileManager.default
        let base = (fileName as NSString).deletingPathExtension + ".unreadable"
        let plain = root.appendingPathComponent(base + ".json")
        guard fm.fileExists(atPath: plain.path) else { return plain }
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.timeZone = TimeZone(identifier: "UTC")
        formatter.dateFormat = "yyyyMMdd-HHmmss"
        let stamped = base + "-" + formatter.string(from: Date())
        var url = root.appendingPathComponent(stamped + ".json")
        var counter = 2
        while fm.fileExists(atPath: url.path) {
            url = root.appendingPathComponent("\(stamped)-\(counter).json")
            counter += 1
        }
        return url
    }

    private func emit() {
        for continuation in continuations.values { continuation.yield(state) }
    }

    private func removeContinuation(_ key: UUID) {
        continuations[key] = nil
    }
}
