import Foundation

/// The one reader and writer of `voices.json`, the voices the user chose to remember. It is beside `settings.json`,
/// not in the conversations root, which other programs can read through MCP. The file is read lazily, once, on the
/// first call. A missing file reads as nobody. One that does not decode is moved to `voices.unreadable.json`, in place
/// of an older one, so that no voice is kept under a name `deleteAll()` does not know. One that cannot be read at all
/// (I/O, permission, a directory in its place) is left where it is and never written; the next call reads it again.
///
/// Names and vectors are never logged. The Windows port (`VoiceStore.cs`) has the same rules and format.
public actor VoiceStore {
    static let fileName = "voices.json"
    static let unreadableFileName = "voices.unreadable.json"
    /// Per person and embedder id.
    static let maxSamples = 3

    /// A remembered person.
    public struct Person: Codable, Equatable, Identifiable, Sendable {
        public var id: String
        public var name: String
        /// The oldest first.
        public var samples: [Sample]

        /// The person as `VoiceMatching` takes it.
        public var voice: VoiceMatching.Person {
            VoiceMatching.Person(id: id, samples: samples.map { .init(embedder: $0.embedder, vector: $0.vector) })
        }
    }

    public struct Sample: Codable, Equatable, Sendable {
        public var embedder: String
        public var vector: [Float]
        public var createdAt: Date

        public init(embedder: String, vector: [Float], createdAt: Date = Date()) {
            self.embedder = embedder
            self.vector = vector
            self.createdAt = createdAt
        }
    }

    /// Taken when a "Remember" starts and handed back to save it, seconds later: a delete in between wins.
    public struct Ticket: Sendable {
        fileprivate let name: String
        /// Who had the name then: a rename may come before the save or the delete.
        fileprivate let personID: String?
        /// How many deletions there were.
        fileprivate let deletions: Int
    }

    public enum StoreError: LocalizedError {
        /// The name is empty or a default label ("Me", "Speaker 2").
        case invalidName
        /// The file could not be read (or did not decode and could not be moved aside), so it is never written.
        case blocked

        public var errorDescription: String? {
            switch self {
            case .invalidName: "A remembered voice needs a person's name."
            case .blocked: "\(VoiceStore.fileName) could not be read or moved aside; it is not written."
            }
        }
    }

    private struct File: Codable {
        var people: [Person]
    }

    private enum Deletion {
        case all
        case person(id: String, name: String)
    }

    private let directory: URL
    private var stored: [Person] = []
    private var loaded = false
    private var blocked = false
    /// Since the launch.
    private var deletions: [Deletion] = []

    /// `directory` is the folder of `SettingsStore.fileURL`.
    public init(directory: URL) {
        self.directory = directory
    }

    // MARK: Read

    public var people: [Person] {
        load()
        return stored
    }

    /// Whether a file could not be read or did not decode (set aside): it may hold voices, so "Delete all" makes sense
    /// with nobody in the list.
    public var hasUnreadableFile: Bool {
        load()
        return blocked || FileManager.default.fileExists(atPath: url(Self.unreadableFileName).path)
    }

    // MARK: Change

    /// Starts a "Remember" under `name`. Throws `invalidName`.
    public func ticket(for name: String) throws -> Ticket {
        let name = try Self.checked(name)
        load()
        return Ticket(
            name: name, personID: stored.first { Self.isSameName($0.name, name) }?.id, deletions: deletions.count)
    }

    /// Who else sounds like the sample, the most alike first: the people over the similarity limit, without the one the
    /// ticket is for.
    public func peopleAlike(_ sample: Sample, ticket: Ticket) -> [Person] {
        load()
        let target = Self.target(of: ticket, in: stored).map { stored[$0].id }
        let others = stored.filter { $0.id != target }
        return Self.idsAlike(sample, others).compactMap { id in others.first { $0.id == id } }
    }

    /// Adds the sample to the person who had the ticket's name (trimmed, any case), also when renamed since, else to
    /// whoever has it now, or to a new one. Throws `CancellationError` when cancelled before.
    ///
    /// The voices of the people `ids` move to that person: their samples over the similarity limit against `sample` go
    /// along, and a person is removed when none is left. Nobody else is touched.
    ///
    /// False = dropped: since the ticket, the user deleted one of these people, or everyone.
    public func remember(_ sample: Sample, ticket: Ticket, movingFrom ids: Set<String> = []) throws -> Bool {
        let isDropped = deletions.dropFirst(ticket.deletions).contains { deletion in
            switch deletion {
            case .all: true
            case .person(let deleted, let name):
                deleted == ticket.personID || ids.contains(deleted) || Self.isSameName(name, ticket.name)
            }
        }
        guard !isDropped else { return false }
        try Task.checkCancellation()
        try change { people in
            var added = [sample]
            for from in people.indices where ids.contains(people[from].id) {
                let alike = people[from].samples.filter { Self.isAlike($0, sample) }
                people[from].samples.removeAll { alike.contains($0) }
                added = alike + added
            }
            if let index = Self.target(of: ticket, in: people) {
                people[index].samples = Self.newest(people[index].samples + added)
            } else {
                people.append(Person(id: UUID().uuidString, name: ticket.name, samples: Self.newest(added)))
            }
            people.removeAll { ids.contains($0.id) && $0.samples.isEmpty }
        }
        return true
    }

    /// Renames the person; whoever has that name already is merged into them. Throws `invalidName`.
    public func rename(_ id: String, to name: String) throws {
        let name = try Self.checked(name)
        try change { people in
            guard let index = people.firstIndex(where: { $0.id == id }) else { return }
            let isMerged = { (person: Person) in person.id != id && Self.isSameName(person.name, name) }
            people[index].name = name
            people[index].samples = Self.newest(
                people[index].samples + people.filter(isMerged).flatMap(\.samples))
            people.removeAll(where: isMerged)
        }
    }

    public func delete(_ id: String) throws {
        // One left by a write that was cut off may hold this voice too.
        try removeTemporaryFiles()
        let name = people.first { $0.id == id }?.name
        try change { $0.removeAll { $0.id == id } }
        if let name { deletions.append(.person(id: id, name: name)) }
    }

    /// Removes every file that can hold a voice, also one that could not be read. Throws when one is left.
    public func deleteAll() throws {
        deletions.append(.all)
        // If a file cannot be removed, the next call shows what is left.
        loaded = false
        // Each is tried, also after a failure.
        let results = [
            Result { try remove(Self.fileName) }, Result { try remove(Self.unreadableFileName) },
            Result { try removeTemporaryFiles() },
        ]
        for result in results { try result.get() }
    }

    // MARK: Rules

    /// The name, trimmed.
    private static func checked(_ name: String) throws -> String {
        let name = name.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !name.isEmpty, !CallNames.isBuiltInLabel(name) else { throw StoreError.invalidName }
        return name
    }

    private static func isSameName(_ a: String, _ b: String) -> Bool {
        a.caseInsensitiveCompare(b) == .orderedSame
    }

    /// The index of the person the ticket's voice belongs to; nil = a new one.
    private static func target(of ticket: Ticket, in people: [Person]) -> Int? {
        people.firstIndex { $0.id == ticket.personID } ?? people.firstIndex { isSameName($0.name, ticket.name) }
    }

    private static func isAlike(_ old: Sample, _ new: Sample) -> Bool {
        !idsAlike(new, [Person(id: "", name: "", samples: [old])]).isEmpty
    }

    private static func idsAlike(_ sample: Sample, _ people: [Person]) -> [String] {
        guard let limits = VoiceMatching.MatchLimits.measured[sample.embedder] else { return [] }
        return VoiceMatching.peopleAlike(
            sample.vector, people: people.map(\.voice), embedder: sample.embedder, limits: limits)
    }

    /// The newest `maxSamples` of each embedder, the oldest first; of the same date, the later in the list is newer.
    private static func newest(_ samples: [Sample]) -> [Sample] {
        var counts: [String: Int] = [:]
        let sorted = samples.enumerated()
            .sorted { ($0.element.createdAt, $0.offset) < ($1.element.createdAt, $1.offset) }
            .map(\.element)
        return sorted.reversed().filter { sample in
            counts[sample.embedder, default: 0] += 1
            return counts[sample.embedder]! <= maxSamples
        }.reversed()
    }

    // MARK: Files

    private func url(_ name: String) -> URL { directory.appendingPathComponent(name) }

    private func load() {
        guard !loaded || blocked else { return }
        loaded = true
        stored = []
        do {
            stored = try JSONDecoder().decode(File.self, from: Data(contentsOf: url(Self.fileName))).people
            blocked = false
        } catch CocoaError.fileReadNoSuchFile {
            blocked = false
        } catch let error as DecodingError {
            // Only the type: the text of a decoding error can quote the file.
            do {
                try Self.move(url(Self.fileName), to: url(Self.unreadableFileName))
                blocked = false
                AppLog.error("voices", "\(Self.fileName) unreadable, moved to \(Self.unreadableFileName): \(type(of: error))")
            } catch let moveError {
                block("unreadable (\(type(of: error))) and not moved aside (\(AppLog.describe(moveError)))")
            }
        } catch {
            block("could not be read (\(AppLog.describe(error)))")
        }
    }

    private func block(_ reason: String) {
        if !blocked { AppLog.error("voices", "\(Self.fileName) \(reason): it is not written") }
        blocked = true
    }

    /// Applies `edit` to a copy and keeps it once it is written.
    private func change(_ edit: (inout [Person]) -> Void) throws {
        load()
        guard !blocked else { throw StoreError.blocked }
        var next = stored
        edit(&next)
        try write(next)
        stored = next
    }

    /// Atomic, and owner-only from the first byte, which `Data.write(options: .atomic)` does not promise.
    private func write(_ people: [Person]) throws {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        let data = try encoder.encode(File(people: people))
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let temporary = url(".\(Self.fileName).\(UUID().uuidString).tmp")
        let descriptor = open(temporary.path, O_WRONLY | O_CREAT | O_EXCL, 0o600)
        guard descriptor >= 0 else { throw Self.posixError() }
        do {
            let handle = FileHandle(fileDescriptor: descriptor, closeOnDealloc: true)
            try handle.write(contentsOf: data)
            try handle.close()
            try Self.move(temporary, to: url(Self.fileName))
        } catch {
            unlink(temporary.path)
            throw error
        }
    }

    private func removeTemporaryFiles() throws {
        guard FileManager.default.fileExists(atPath: directory.path) else { return }
        for name in try FileManager.default.contentsOfDirectory(atPath: directory.path)
        where name.hasPrefix(".\(Self.fileName).") && name.hasSuffix(".tmp") {
            try remove(name)
        }
    }

    /// A missing file is fine.
    private func remove(_ name: String) throws {
        if unlink(url(name).path) != 0, errno != ENOENT { throw Self.posixError() }
    }

    /// Replaces `target`, unlike `FileManager.moveItem`.
    private static func move(_ source: URL, to target: URL) throws {
        if Darwin.rename(source.path, target.path) != 0 { throw posixError() }
    }

    private static func posixError() -> POSIXError { POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
}
