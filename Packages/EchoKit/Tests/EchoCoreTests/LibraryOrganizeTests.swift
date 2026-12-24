import EchoCore
import Foundation
import Testing

/// Guards the library organize files (`tags.json`, `folders.json`): the per-meeting tag cap, how a new tag picks its
/// color, and the folder tree's moves, deletes and depth limit. The C# twin
/// (windows/tests/EchoDiar.Tests/Core/LibraryOrganizeTests.cs) runs the same cases.
struct LibraryOrganizeTests {
    /// A sixth tag is refused for the meeting that already has five, in the same call that gives it to another meeting.
    @Test func assigningASixthTagSkipsOnlyTheFullMeeting() throws {
        var library = LibraryTags()
        let full = UUID()
        let empty = UUID()
        let five = (1...5).compactMap { library.create(name: "Tag \($0)") }
        for tag in five { library.assign(tag.id, to: [full]) }
        let created = library.create(name: "Tag 6")
        let sixth = try #require(created)

        let skipped = library.assign(sixth.id, to: [full, empty])

        #expect(skipped == [full])
        #expect(library.tagIDs(of: full) == five.map(\.id))
        #expect(library.tagIDs(of: empty) == [sixth.id])
    }

    /// A new tag takes the least-used palette key; among equally used keys, the earliest in palette order.
    @Test func newTagTakesTheLeastUsedPaletteColor() {
        var library = LibraryTags()
        for (index, color) in (LibraryTags.palette + ["red"]).enumerated() {
            library.create(name: "Tag \(index)", color: color)
        }
        #expect(library.tags.count == LibraryTags.palette.count + 1)
        // Every key once, red twice: blue is the first of the least used.
        let next = library.create(name: "Next")
        #expect(next?.color == "blue")
        // Now red and blue twice: green.
        let after = library.create(name: "After")
        #expect(after?.color == "green")
    }

    /// A meeting is in at most one folder: moving it into B takes it out of A.
    @Test func movingAMeetingIntoAFolderTakesItOutOfItsOldFolder() throws {
        var library = LibraryFolders()
        let createdA = library.create(name: "A", parentID: nil)
        let createdB = library.create(name: "B", parentID: nil)
        let a = try #require(createdA)
        let b = try #require(createdB)
        let meeting = UUID()

        library.moveConversations([meeting], to: a.id)
        library.moveConversations([meeting], to: b.id)

        #expect(library.folderID(of: meeting) == b.id)
        #expect(library.conversationIDs(in: a.id, among: [meeting]).isEmpty)
        #expect(library.conversationIDs(in: b.id, among: [meeting]) == [meeting])
    }

    /// Deleting a folder unfiles its own meetings and moves its subfolder up one level with its meetings; the moved-up
    /// subfolder takes the first free ` (n)` suffix when its new siblings already use its name.
    @Test func deletingAFolderUnfilesItsMeetingsAndMovesItsSubfolderUp() throws {
        var library = LibraryFolders()
        let createdClients = library.create(name: "Clients", parentID: nil)
        let clients = try #require(createdClients)
        let createdAcme = library.create(name: "Acme", parentID: clients.id)
        let acme = try #require(createdAcme)
        let topLevelAcme = library.create(name: "Acme", parentID: nil)
        #expect(topLevelAcme != nil)
        let own = UUID()
        let nested = UUID()
        library.moveConversations([own], to: clients.id)
        library.moveConversations([nested], to: acme.id)

        library.delete(clients.id)

        #expect(library.folderID(of: own) == nil)
        #expect(library.folderID(of: nested) == acme.id)
        #expect(library.depth(of: acme.id) == 1)
        #expect(library.path(of: acme.id) == "Acme (2)")
    }

    /// Folders nest at most three levels: a fourth level is refused, both when created and when a two-level subtree
    /// is moved under a depth-2 folder.
    @Test func foldersNestAtMostThreeLevels() throws {
        var library = LibraryFolders()
        let createdA = library.create(name: "A", parentID: nil)
        let a = try #require(createdA)
        let createdB = library.create(name: "B", parentID: a.id)
        let b = try #require(createdB)
        let createdC = library.create(name: "C", parentID: b.id)
        let c = try #require(createdC)
        let fourthLevel = library.create(name: "D", parentID: c.id)
        #expect(fourthLevel == nil)

        let createdX = library.create(name: "X", parentID: nil)
        let x = try #require(createdX)
        let createdY = library.create(name: "Y", parentID: x.id)
        let y = try #require(createdY)

        let movedUnderB = library.move(x.id, under: b.id)
        #expect(!movedUnderB)
        #expect(library.depth(of: y.id) == 2)
        let movedUnderA = library.move(x.id, under: a.id)
        #expect(movedUnderA)
        #expect(library.path(of: y.id) == "A / X / Y")
    }

    /// A hand-edited `tags.json` / `folders.json` reads with the editing rules: names normalized (control characters,
    /// newlines, a leading `#` and commas for tags, `/` for folders, the 32-character tag cap), descriptions trimmed and
    /// tag descriptions cut to 120; an entry whose name is empty once normalized is skipped, its child folder top-level.
    @Test func readingNormalizesHandEditedNamesAndDescriptions() throws {
        let long = String(repeating: "d", count: 200)
        let tagsJSON = #"""
        {"tags": [
          {"id": "00000000-0000-0000-0000-000000000001", "color": "mauve", "description": "\n  \#(long) \n",
           "name": "  #Weekly\nsync,\u0007 xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx"},
          {"id": "00000000-0000-0000-0000-000000000002", "color": "red", "name": " \t# "}
        ]}
        """#
        let foldersJSON = #"""
        {"folders": [
          {"id": "00000000-0000-0000-0000-000000000011", "name": " \u0001/ "},
          {"id": "00000000-0000-0000-0000-000000000012", "name": "Clients/Acme\u0001\nTeam", "description": "\n Notes \n",
           "parentID": "00000000-0000-0000-0000-000000000011"}
        ], "smartFolders": [
          {"id": "00000000-0000-0000-0000-000000000021", "name": "Open\titems"},
          {"id": "00000000-0000-0000-0000-000000000022", "name": "//"}
        ]}
        """#

        let tags = try JSONDecoder().decode(LibraryTags.self, from: Data(tagsJSON.utf8)).tags
        let library = try JSONDecoder().decode(LibraryFolders.self, from: Data(foldersJSON.utf8))

        #expect(tags.map(\.name) == ["Weekly sync " + String(repeating: "x", count: 20)])
        #expect(tags.first?.description == String(repeating: "d", count: 120))
        #expect(tags.first?.color == "mauve")
        #expect(library.folders.map(\.name) == ["ClientsAcme Team"])
        #expect(library.folders.first?.description == "Notes")
        #expect(library.folders.first?.parentID == nil)
        #expect(library.smartFolders.map(\.name) == ["Open items"])
    }

    /// A tag name normalizes to a fixed point: every leading `#` goes (not the keycap emoji `#️⃣`), so a name the app
    /// stores reads back unchanged and never turns empty or into another tag's name on the next read.
    @Test func tagNameNormalizesTheSameTwice() throws {
        for name in ["##work", "# # work", "#️⃣ Ideas", "#" + String(repeating: "a", count: 40)] {
            let once = try #require(LibraryTags.normalizedName(name))
            #expect(LibraryTags.normalizedName(once) == once)
        }
        #expect(LibraryTags.normalizedName("##work") == "work")
        #expect(LibraryTags.normalizedName("#️⃣ Ideas") == "#️⃣ Ideas")
        #expect(LibraryTags.normalizedName("##") == nil)
        #expect(LibraryTags.normalizedName("# #") == nil)

        var library = LibraryTags()
        let refused = library.create(name: "# #")
        #expect(refused == nil)
        let created = library.create(name: "##work")
        let work = try #require(created)
        let again = library.create(name: "#work")
        #expect(again?.id == work.id)
        let read = try JSONDecoder().decode(LibraryTags.self, from: JSONEncoder().encode(library))
        #expect(read.tags.map(\.name) == ["work"])
    }

    /// A filter on a tag and a folder matches a meeting with the tag in a subfolder of that folder, not one with the tag in
    /// another folder; a filter whose tag ids are all unknown matches nothing.
    @Test func filterMatchesTagsAndSubfoldersAndNothingForUnknownTags() throws {
        var organize = Organize()
        let createdTag = organize.tags.create(name: "Client")
        let tag = try #require(createdTag)
        let createdParent = organize.folders.create(name: "Clients", parentID: nil)
        let parent = try #require(createdParent)
        let createdChild = organize.folders.create(name: "Acme", parentID: parent.id)
        let child = try #require(createdChild)
        let createdOther = organize.folders.create(name: "Internal", parentID: nil)
        let other = try #require(createdOther)
        let folder = URL(fileURLWithPath: "/tmp")
        let inChild = Conversation(id: UUID(), createdAt: Date(), folder: folder)
        let inOther = Conversation(id: UUID(), createdAt: Date(), folder: folder)
        organize.tags.assign(tag.id, to: [inChild.id, inOther.id])
        organize.folders.moveConversations([inChild.id], to: child.id)
        organize.folders.moveConversations([inOther.id], to: other.id)

        let filter = LibraryFilter(tagIDs: [UUID(), tag.id], folder: .folder(parent.id))
        #expect(filter.matches(inChild, in: organize))
        #expect(!filter.matches(inOther, in: organize))

        let unknownTags = LibraryFilter(tagIDs: [UUID()])
        #expect(!unknownTags.matches(inChild, in: organize))
    }

    /// A new meeting goes into the default folder: none when it is unset, when it is no longer a folder, or while the
    /// AI files meetings after transcription.
    @Test func newMeetingGoesIntoTheDefaultFolderUnlessTheAIFilesIt() throws {
        var library = LibraryFolders()
        let created = library.create(name: "Work", parentID: nil)
        let work = try #require(created)

        #expect(library.folderForNewMeeting(settings: AppSettings()) == nil)
        #expect(library.folderForNewMeeting(settings: AppSettings(defaultFolderID: work.id)) == work.id)
        let aiFiles = AppSettings(organizeFilesMeetings: true, defaultFolderID: work.id)
        #expect(library.folderForNewMeeting(settings: aiFiles) == nil)
        #expect(library.folderForNewMeeting(settings: AppSettings(defaultFolderID: UUID())) == nil)
    }

    /// Deleting the default folder clears the setting; deleting its parent keeps it, as the folder moves up one level.
    @Test func deletingTheDefaultFolderClearsItButDeletingItsParentKeepsIt() throws {
        var library = LibraryFolders()
        let createdParent = library.create(name: "Clients", parentID: nil)
        let parent = try #require(createdParent)
        let createdChild = library.create(name: "Acme", parentID: parent.id)
        let child = try #require(createdChild)
        let settings = AppSettings(defaultFolderID: child.id)

        library.delete(parent.id)
        let afterParent = settings.clearingDefaultFolder(ifIn: [parent.id])
        #expect(afterParent.defaultFolderID == child.id)
        #expect(library.folderForNewMeeting(settings: afterParent) == child.id)

        library.delete(child.id)
        let afterChild = afterParent.clearingDefaultFolder(ifIn: [child.id])
        #expect(afterChild.defaultFolderID == nil)
        #expect(afterChild == AppSettings())
    }

    /// Merging a tag moves its meetings (also one that already has five tags) and its smart folders to the target, once
    /// each, and deletes it; the target keeps its own fields. Into itself, or with an unknown id, nothing changes.
    @Test func mergingATagMovesItsMeetingsAndSmartFoldersToTheTarget() throws {
        var organize = Organize()
        let createdTarget = organize.tags.create(name: "Hiring", description: "Interviews", color: "teal")
        let target = try #require(createdTarget)
        let createdSource = organize.tags.create(name: "Recruiting", description: "Candidates", color: "red")
        let source = try #require(createdSource)
        let others = (1...4).compactMap { organize.tags.create(name: "Tag \($0)") }
        let full = UUID()
        let both = UUID()
        for tag in [source] + others { organize.tags.assign(tag.id, to: [full]) }
        for tag in [target, source] { organize.tags.assign(tag.id, to: [both]) }
        let sourceAndTarget = LibraryFilter(tagIDs: [source.id, others[0].id, target.id])
        organize.folders.saveSmartFolder(name: "Both", filter: sourceAndTarget)
        organize.folders.saveSmartFolder(name: "Source", filter: LibraryFilter(tagIDs: [source.id]))

        let before = organize
        let intoItself = organize.mergeTag(source.id, into: source.id)
        let fromUnknown = organize.mergeTag(UUID(), into: target.id)
        let intoUnknown = organize.mergeTag(source.id, into: UUID())
        #expect(!intoItself && !fromUnknown && !intoUnknown)
        #expect(organize == before)

        let merged = organize.mergeTag(source.id, into: target.id)

        #expect(merged)
        #expect(organize.tags.tagIDs(of: full) == [target.id] + others.map(\.id))
        #expect(organize.tags.tagIDs(of: both) == [target.id])
        #expect(organize.folders.smartFolders.map(\.filter.tagIDs) == [[target.id, others[0].id], [target.id]])
        #expect(organize.tags.tags.map(\.id) == [target.id] + others.map(\.id))
        let kept = try #require(organize.tags.tags.first)
        #expect(kept.name == "Hiring" && kept.description == "Interviews" && kept.color == "teal")
        #expect(Set(kept.conversationIDs) == [full, both] && kept.conversationIDs.count == 2)
    }

    /// A merge whose `folders.json` cannot be written leaves `tags.json` as it was, so it can be repeated.
    @Test func aMergeThatCannotWriteTheFoldersKeepsBothTags() async throws {
        let fm = FileManager.default
        let root = fm.temporaryDirectory.appendingPathComponent("organize-\(UUID().uuidString)", isDirectory: true)
        defer { try? fm.removeItem(at: root) }
        let store = OrganizeStore(root: root)
        let (source, target) = try await store.mutate { organize in
            let createdSource = organize.tags.create(name: "Recruiting")
            let source = try #require(createdSource)
            let createdTarget = organize.tags.create(name: "Hiring")
            let target = try #require(createdTarget)
            organize.folders.saveSmartFolder(name: "Source", filter: LibraryFilter(tagIDs: [source.id]))
            return (source.id, target.id)
        }
        // A directory in its place: the write fails.
        let foldersURL = root.appendingPathComponent(LibraryFolders.fileName)
        try fm.removeItem(at: foldersURL)
        try fm.createDirectory(at: foldersURL, withIntermediateDirectories: false)

        await #expect(throws: (any Error).self) {
            try await store.mutate { $0.mergeTag(source, into: target) }
        }
        #expect(try LibraryTags.read(root: root).tags.map(\.id) == [source, target])

        try fm.removeItem(at: foldersURL)
        let merged = try await store.mutate { $0.mergeTag(source, into: target) }
        #expect(merged)
        #expect(try LibraryTags.read(root: root).tags.map(\.id) == [target])
        #expect(try LibraryFolders.read(root: root).smartFolders.map(\.filter.tagIDs) == [[target]])
    }
}
