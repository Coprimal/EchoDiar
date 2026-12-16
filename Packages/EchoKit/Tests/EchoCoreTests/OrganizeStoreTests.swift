import EchoCore
import Foundation
import Testing

/// Guards `OrganizeStore`, the one writer of the user's `tags.json` and `folders.json`: the first change reads the
/// files before writing, an undecodable file is moved aside (never over an earlier backup) and a file that cannot be
/// read is never written. The C# twin (windows/tests/EchoDiar.Tests/Core/OrganizeStoreTests.cs) runs the same steps.
struct OrganizeStoreTests {
    @Test func storeKeepsTheUsersFiles() async throws {
        let fm = FileManager.default
        let root = fm.temporaryDirectory.appendingPathComponent("organize-\(UUID().uuidString)", isDirectory: true)
        try fm.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: root) }
        let tagsURL = root.appendingPathComponent(LibraryTags.fileName)
        let foldersURL = root.appendingPathComponent(LibraryFolders.fileName)

        // (a) A first change, with no load before it, keeps what the files hold and rewrites only the changed file.
        var tags = LibraryTags()
        _ = tags.create(name: "Kept")
        try tags.write(root: root)
        var folders = LibraryFolders()
        _ = folders.create(name: "Inbox")
        try folders.write(root: root)
        // Valid but not as the store writes it: a rewrite would drop the trailing newline.
        let foldersBytes = try Data(contentsOf: foldersURL) + Data("\n".utf8)
        try foldersBytes.write(to: foldersURL)

        try await OrganizeStore(root: root).mutate { _ = $0.tags.create(name: "Added") }

        #expect(try LibraryTags.read(root: root).tags.map(\.name) == ["Kept", "Added"])
        #expect(try Data(contentsOf: foldersURL) == foldersBytes)

        // (b) An undecodable tags.json is moved aside with its bytes and a fresh one is written; a second one later
        // goes to a timestamped backup and leaves the first backup as it was.
        let firstBad = Data("{ not json".utf8)
        try firstBad.write(to: tagsURL)
        try await OrganizeStore(root: root).mutate { _ = $0.tags.create(name: "Fresh") }
        let backup = root.appendingPathComponent("tags.unreadable.json")
        #expect(try Data(contentsOf: backup) == firstBad)
        #expect(try LibraryTags.read(root: root).tags.map(\.name) == ["Fresh"])

        let secondBad = Data("[still not tags]".utf8)
        try secondBad.write(to: tagsURL)
        try await OrganizeStore(root: root).mutate { _ = $0.tags.create(name: "Again") }
        #expect(try Data(contentsOf: backup) == firstBad)
        let stamped = try fm.contentsOfDirectory(atPath: root.path).filter {
            $0.hasPrefix("tags.unreadable-") && $0.hasSuffix(".json")
        }
        #expect(stamped.count == 1)
        if let name = stamped.first {
            #expect(try Data(contentsOf: root.appendingPathComponent(name)) == secondBad)
        }

        // (c) A folders.json that cannot be read (a directory in its place) is not moved aside and never written.
        try fm.removeItem(at: foldersURL)
        try fm.createDirectory(at: foldersURL, withIntermediateDirectories: false)
        let store = OrganizeStore(root: root)
        await #expect(throws: OrganizeStore.OrganizeError.self) {
            try await store.mutate { _ = $0.folders.create(name: "Lost") }
        }
        var isDirectory: ObjCBool = false
        #expect(fm.fileExists(atPath: foldersURL.path, isDirectory: &isDirectory) && isDirectory.boolValue)
        #expect(try fm.contentsOfDirectory(atPath: root.path).filter { $0.hasPrefix("folders.unreadable") }.isEmpty)

        // Once the file reads again, the same store loads it and writes it.
        try fm.removeItem(at: foldersURL)
        var back = LibraryFolders()
        _ = back.create(name: "Back")
        try back.write(root: root)
        try await store.mutate { _ = $0.folders.create(name: "New") }
        #expect(try LibraryFolders.read(root: root).folders.map(\.name) == ["Back", "New"])
    }
}
