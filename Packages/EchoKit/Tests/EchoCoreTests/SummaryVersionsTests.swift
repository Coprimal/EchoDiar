import EchoCore
import Foundation
import Testing

/// Guards the kept summaries: every summary is a numbered version in `summaries/`, `summary.md` is the newest, and
/// a summary saved before versions existed becomes version 1.
struct SummaryVersionsTests {
    private func makeConversation() throws -> Conversation {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("SummaryVersionsTests-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let conversation = Conversation(id: UUID(), title: "Weekly sync", createdAt: Date(), folder: folder)
        try conversation.write()
        return conversation
    }

    @Test func firstSummaryIsVersionOne() throws {
        let conversation = try makeConversation()
        defer { try? FileManager.default.removeItem(at: conversation.folder) }

        try conversation.writeSummary("First.", provider: "anthropic", model: "claude-sonnet")

        let versions = Conversation.readSummaryVersions(from: conversation.folder)
        #expect(versions.map(\.number) == [1])
        #expect(versions.first?.text == "First.")
        #expect(versions.first?.provider == "anthropic")
        #expect(versions.first?.model == "claude-sonnet")
        #expect(versions.first?.stopped == false)
        #expect(versions.first?.createdAt != nil)
        #expect(Conversation.readSummary(from: conversation.folder) == "First.")
        #expect(try Conversation.read(from: conversation.folder).hasSummary)
    }

    @Test func resummarizingKeepsEveryVersion() throws {
        let conversation = try makeConversation()
        defer { try? FileManager.default.removeItem(at: conversation.folder) }

        try conversation.writeSummary("First.", provider: "anthropic", model: "claude-sonnet")
        try conversation.writeSummary("Second, cut", provider: "mlx", model: "qwen", stopped: true)

        let versions = Conversation.readSummaryVersions(from: conversation.folder)
        #expect(versions.map(\.number) == [1, 2])
        #expect(versions.map(\.text) == ["First.", "Second, cut"])
        #expect(versions.map(\.stopped) == [false, true])
        #expect(versions.last?.model == "qwen")
        #expect(Conversation.readSummary(from: conversation.folder) == "Second, cut")
    }

    @Test func summaryFromBeforeVersionsIsVersionOne() throws {
        let conversation = try makeConversation()
        defer { try? FileManager.default.removeItem(at: conversation.folder) }
        try Data("Old.".utf8).write(to: conversation.folder.appendingPathComponent(Conversation.summaryFileName))

        let before = Conversation.readSummaryVersions(from: conversation.folder)
        #expect(before.map(\.number) == [1])
        #expect(before.first?.text == "Old.")
        #expect(before.first?.model == nil)

        try conversation.writeSummary("New.", provider: "anthropic", model: "claude-sonnet")

        let after = Conversation.readSummaryVersions(from: conversation.folder)
        #expect(after.map(\.number) == [1, 2])
        #expect(after.map(\.text) == ["Old.", "New."])
        #expect(after.first?.model == nil)
        #expect(Conversation.readSummary(from: conversation.folder) == "New.")
    }

    // MARK: - Checklist

    /// The shared checklist sample. The Windows twin (`MarkdownParserTests`) copies this sample and the three
    /// expectations below verbatim, so both apps give the same task ordinals. It covers a CRLF and a lone CR line
    /// end, a nested task (spaces, then a tab), the `*` and `+` bullets, `[X]`, and lines that are not tasks: a
    /// numbered `1. [ ]`, a `•` bullet, two spaces after the bullet, and a task with no text.
    static let checklistSample: String =
        "## Action items\n"
        + "- [ ] Send the deck\r\n"
        + "  - [x] Book the room\n"
        + "\t* [ ] Call Lan\r"
        + "+ [X] Ship on Friday\n"
        + "1. [ ] Numbered, not a task\n"
        + "• [ ] Dot bullet, not a task\n"
        + "-  [ ] Two spaces, not a task\n"
        + "- [x] \n"
        + "- [ ] Last one"
    /// The task texts, in ordinal order (0, 1, …).
    static let checklistSampleTexts = ["Send the deck", "Book the room", "Call Lan", "Ship on Friday", "Last one"]
    /// The ordinals the Markdown itself checks (`[x]` / `[X]`).
    static let checklistSampleChecked = [1, 3]
    /// `Checklist.marked(checklistSample, checked: [0, 3])`: only the markers change, line ends stay.
    static let checklistSampleMarked03: String =
        "## Action items\n"
        + "- [x] Send the deck\r\n"
        + "  - [ ] Book the room\n"
        + "\t* [ ] Call Lan\r"
        + "+ [x] Ship on Friday\n"
        + "1. [ ] Numbered, not a task\n"
        + "• [ ] Dot bullet, not a task\n"
        + "-  [ ] Two spaces, not a task\n"
        + "- [x] \n"
        + "- [ ] Last one"

    @Test func checklistSampleGivesTheSharedOrdinals() {
        let tasks = Checklist.tasks(in: Self.checklistSample)
        #expect(tasks.map(\.ordinal) == Array(0..<Self.checklistSampleTexts.count))
        #expect(tasks.map(\.text) == Self.checklistSampleTexts)
        #expect(tasks.filter(\.checked).map(\.ordinal) == Self.checklistSampleChecked)
        #expect(Checklist().checked(version: 1, markdown: Self.checklistSample) == Set(Self.checklistSampleChecked))
        #expect(Checklist.marked(Self.checklistSample, checked: [0, 3]) == Self.checklistSampleMarked03)
    }

    /// Checks belong to one summary version: a new version starts from its own Markdown, the old one keeps its
    /// ticks; a set writes the chosen state, so doing it twice changes nothing. The version also keeps the template
    /// it was made with.
    @Test func checksStayWithTheirSummaryVersion() throws {
        let conversation = try makeConversation()
        defer { try? FileManager.default.removeItem(at: conversation.folder) }

        try conversation.writeSummary(Self.checklistSample, template: "standard")
        for _ in 0..<2 {
            let afterSet = try Checklist.set(
                version: 1, ordinal: 0, checked: true, markdown: Self.checklistSample, in: conversation.folder)
            #expect(afterSet == [0, 1, 3])
        }
        let second = "- [ ] Send the deck\n- [ ] Call Lan"
        try conversation.writeSummary(second)

        let versions = Conversation.readSummaryVersions(from: conversation.folder)
        #expect(versions.map(\.template) == ["standard", nil])
        let checklist = try Checklist.read(from: conversation.folder)
        #expect(checklist.checked(version: 1, markdown: Self.checklistSample) == [0, 1, 3])
        #expect(checklist.checked(version: 2, markdown: second).isEmpty)
        #expect(FileManager.default.fileExists(atPath: conversation.folder
            .appendingPathComponent(Conversation.summariesFolderName)
            .appendingPathComponent(Checklist.fileName).path))

        // Only summaries/ is ever created, never a missing conversation folder.
        let missing = conversation.folder.appendingPathComponent("missing", isDirectory: true)
        #expect(throws: (any Error).self) {
            try Checklist.set(version: 1, ordinal: 0, checked: true, markdown: Self.checklistSample, in: missing)
        }
        #expect(!FileManager.default.fileExists(atPath: missing.path))
        // An unreadable file throws and stays as it is, so other versions' checks are never lost.
        let file = conversation.folder.appendingPathComponent(Conversation.summariesFolderName)
            .appendingPathComponent(Checklist.fileName)
        let corrupt = Data("not json".utf8)
        try corrupt.write(to: file)
        #expect(throws: (any Error).self) {
            try Checklist.set(version: 1, ordinal: 0, checked: false, markdown: Self.checklistSample,
                              in: conversation.folder)
        }
        #expect(try Data(contentsOf: file) == corrupt)
    }

    @Test func noSummaryHasNoVersions() throws {
        let conversation = try makeConversation()
        defer { try? FileManager.default.removeItem(at: conversation.folder) }

        #expect(Conversation.readSummaryVersions(from: conversation.folder).isEmpty)
    }
}
