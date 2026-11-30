import EchoCore
import Foundation
import Testing

/// Guards `notes.md` reading (the same string as Windows from the same bytes) and the `bookmarks.json` changes: order
/// at an equal time, unknown ids, and a corrupt file that a change never overwrites. Windows `NotesAndBookmarksTests`
/// uses the same inputs and expectations.
struct NotesAndBookmarksTests {
    private func makeFolder() throws -> URL {
        let folder = FileManager.default.temporaryDirectory
            .appendingPathComponent("NotesAndBookmarksTests-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        return folder
    }

    @Test func notesReadLikeWindows() throws {
        let folder = try makeFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        // Shared input (same as Windows): a UTF-8 BOM, then text with an invalid byte (0xFF).
        let bytes: [UInt8] = [0xEF, 0xBB, 0xBF] + Array("Ghi ch\u{FA} ".utf8) + [0xFF] + Array(" ok\n".utf8)
        try Data(bytes).write(to: folder.appendingPathComponent(Conversation.notesFileName))

        let notes = Conversation.readNotes(from: folder)
        #expect(Array(notes.unicodeScalars) == Array("Ghi ch\u{FA} \u{FFFD} ok\n".unicodeScalars))
        #expect(Conversation.readNotes(from: folder.appendingPathComponent("missing")) == "")
    }

    @Test func bookmarkChangesKeepTheOrderAndSkipUnknownIDs() throws {
        let folder = try makeFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let url = folder.appendingPathComponent(Conversation.bookmarksFileName)

        try Conversation.appendBookmark(time: 5, label: "first", in: folder)
        try Conversation.appendBookmark(time: 5, label: "second", in: folder)
        try Conversation.appendBookmark(time: 2, label: "earlier", in: folder)
        #expect(Conversation.readBookmarks(from: folder).map(\.label) == ["earlier", "first", "second"])

        let before = try Data(contentsOf: url)
        try Conversation.renameBookmark(id: UUID(), label: "renamed", in: folder)
        try Conversation.deleteBookmark(id: UUID(), in: folder)
        #expect(try Data(contentsOf: url) == before)
    }

    @Test func corruptBookmarksAreNeverOverwritten() throws {
        let folder = try makeFolder()
        defer { try? FileManager.default.removeItem(at: folder) }
        let url = folder.appendingPathComponent(Conversation.bookmarksFileName)
        let corrupt = Data("{\"version\":1,\"bookmarks\":[{".utf8)
        try corrupt.write(to: url)

        #expect(throws: (any Error).self) { try Conversation.appendBookmark(time: 1, label: "new", in: folder) }
        #expect(throws: (any Error).self) { try Conversation.renameBookmark(id: UUID(), label: "renamed", in: folder) }
        #expect(throws: (any Error).self) { try Conversation.deleteBookmark(id: UUID(), in: folder) }
        #expect(try Data(contentsOf: url) == corrupt)
    }
}
