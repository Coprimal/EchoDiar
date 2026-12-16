import EchoCore
import Foundation
import Testing

/// Guards the read-only MCP server: the JSON-RPC framing and version rule, the setting gate (fail closed, and never
/// moving an unreadable `settings.json` aside), ids that never become paths, and the exact text of each tool. Windows
/// `McpServerTests` writes the same fixture files (raw JSON below) and expects the same tool texts byte for byte.
/// Replies are checked after parsing, except that a reply line never holds a line break.
struct MCPServerTests {
    // Shared fixture ids (same as Windows).
    private static let weeklyID = "6f1c2b3a-0000-4000-8000-000000000001"
    private static let designID = "6f1c2b3a-0000-4000-8000-000000000002"
    private static let outsideID = "6f1c2b3a-0000-4000-8000-000000000003"
    // Shared expected list line (same as Windows).
    private static let weeklyLine = "id: \(weeklyID) | date: 2026-11-29T14:05:30Z | duration: 12:34 | summary: yes"
        + " | title: Weekly sync"

    /// A temporary folder holding `settings.json` and the conversations root `Conversations/`, with two conversations
    /// and a symlink to a third one outside the root (never listed). Dates in `conversation.json` and
    /// `transcript.json` are seconds since 2001-01-01 (817653930 = 2026-11-29 14:05:30 UTC); `summaries.json` and
    /// `bookmarks.json` use ISO 8601.
    private struct Library {
        let folder: URL
        var root: URL { folder.appendingPathComponent("Conversations", isDirectory: true) }
        var settingsURL: URL { folder.appendingPathComponent("settings.json") }

        init(settings: String? = #"{"mcpServerEnabled":true}"#) throws {
            folder = FileManager.default.temporaryDirectory
                .appendingPathComponent("MCPServerTests-\(UUID().uuidString)")
            let weekly = folder.appendingPathComponent("Conversations/2026-11-29_140530-6f1c2b3a", isDirectory: true)
            let design = folder.appendingPathComponent("Conversations/2026-11-28_140530-6f1c2b3a", isDirectory: true)
            let outside = folder.appendingPathComponent("Outside/2026-11-30_140530-6f1c2b3a", isDirectory: true)
            for directory in [weekly.appendingPathComponent("summaries"), design, outside] {
                try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
            }
            if let settings { try write(settings, to: settingsURL) }

            try write(#"""
                {"version":1,"id":"6F1C2B3A-0000-4000-8000-000000000001","title":"Weekly sync","customTitle":true,
                 "createdAt":817653930,"duration":754.6,"status":"transcribed","hasTranscript":true,"hasSummary":true}
                """#, to: weekly.appendingPathComponent("conversation.json"))
            try write(#"""
                {"version":1,"createdAt":817653930,"speakerNames":{"s2":"Lan"},"segments":[
                 {"start":1.5,"end":4.25,"channel":"mic","speaker":"me","text":"Hello there."},
                 {"start":62,"end":65.125,"channel":"system","speaker":"s1","text":"Welcome back, budget review."},
                 {"start":66,"end":67,"channel":"system","speaker":"s1","text":"  "},
                 {"start":70,"end":71,"channel":"system","speaker":"s2","text":"Past one."}]}
                """#, to: weekly.appendingPathComponent("transcript.json"))
            try write(#"""
                {"version":1,"summaries":[{"number":1},{"number":2,"createdAt":"2026-11-29T15:00:00Z"}]}
                """#, to: weekly.appendingPathComponent("summaries/summaries.json"))
            try write("Old summary\n", to: weekly.appendingPathComponent("summaries/v1.md"))
            try write("## Actions\n- [ ] Send notes\n- [x] Book room\n* [ ] Review draft\n",
                      to: weekly.appendingPathComponent("summaries/v2.md"))
            try write(#"{"version":1,"items":[{"summaryVersion":2,"checked":[0,2]}]}"#,
                      to: weekly.appendingPathComponent("summaries/checklist.json"))
            try write("Ask Anna.\n", to: weekly.appendingPathComponent("notes.md"))
            try write(#"""
                {"version":1,"bookmarks":[
                 {"id":"0d9e8f70-0000-4000-8000-000000000001","time":62.5,"label":"Budget",
                  "createdAt":"2026-11-29T14:06:32Z"},
                 {"id":"0d9e8f70-0000-4000-8000-000000000002","time":3661,"createdAt":"2026-11-29T15:06:31Z"}]}
                """#, to: weekly.appendingPathComponent("bookmarks.json"))

            try write(#"""
                {"version":1,"id":"6f1c2b3a-0000-4000-8000-000000000002","title":"Design review","customTitle":true,
                 "createdAt":817567530,"duration":61,"status":"transcribed","hasTranscript":true,"hasSummary":false}
                """#, to: design.appendingPathComponent("conversation.json"))
            try write(#"""
                {"version":1,"createdAt":817567530,"segments":[
                 {"start":0,"end":2,"channel":"mic","speaker":"me","text":"Mockups look good."}]}
                """#, to: design.appendingPathComponent("transcript.json"))

            try write(#"""
                {"version":1,"id":"6f1c2b3a-0000-4000-8000-000000000003","title":"Outside","createdAt":817740330}
                """#, to: outside.appendingPathComponent("conversation.json"))
            try FileManager.default.createSymbolicLink(
                at: root.appendingPathComponent("2026-11-30_140530-6f1c2b3a"), withDestinationURL: outside)
        }

        /// `tags.json` and `folders.json` in the root. Tags (in file order "Roadmap", "budget"): "budget" has Weekly
        /// sync, the symlinked conversation outside the root and a stale id (count 1), and a two-line description;
        /// "Roadmap" has Design review. Folders: "Work" (Weekly sync) holds "Design" (Design review), "Archive" has a
        /// missing parent (listed as top level), and a smart folder is never listed.
        func writeOrganize() throws {
            try write(#"""
                {"version":1,"tags":[
                 {"id":"7a000000-0000-4000-8000-000000000001","name":"Roadmap","color":"blue",
                  "conversationIDs":["6f1c2b3a-0000-4000-8000-000000000002"]},
                 {"id":"7a000000-0000-4000-8000-000000000002","name":"budget","description":"Money talks.\nNext line",
                  "color":"red","conversationIDs":["6F1C2B3A-0000-4000-8000-000000000001",
                  "6f1c2b3a-0000-4000-8000-000000000003","6f1c2b3a-0000-4000-8000-000000000009"]}]}
                """#, to: root.appendingPathComponent("tags.json"))
            try write(#"""
                {"version":1,"folders":[
                 {"id":"8b000000-0000-4000-8000-000000000002","name":"Design",
                  "parentID":"8b000000-0000-4000-8000-000000000001",
                  "conversationIDs":["6f1c2b3a-0000-4000-8000-000000000002"]},
                 {"id":"8b000000-0000-4000-8000-000000000001","name":"Work","description":"Team meetings.",
                  "conversationIDs":["6f1c2b3a-0000-4000-8000-000000000001"]},
                 {"id":"8b000000-0000-4000-8000-000000000003","name":"Archive",
                  "parentID":"8b000000-0000-4000-8000-000000000099"}],
                 "smartFolders":[{"id":"9c000000-0000-4000-8000-000000000001","name":"Smart"}]}
                """#, to: root.appendingPathComponent("folders.json"))
        }

        func server() -> MCPServer { MCPServer(root: root, settingsURL: settingsURL, version: "1.2.3") }

        func remove() { try? FileManager.default.removeItem(at: folder) }

        func write(_ text: String, to url: URL) throws { try Data(text.utf8).write(to: url) }
    }

    // MARK: - Helpers

    /// One request line, as a client writes it.
    private func request(_ id: Int, _ method: String, _ params: [String: Any]? = nil) throws -> String {
        var object: [String: Any] = ["jsonrpc": "2.0", "id": id, "method": method]
        if let params { object["params"] = params }
        return String(decoding: try JSONSerialization.data(withJSONObject: object), as: UTF8.self)
    }

    /// The reply to `line`, parsed; fails when there is none or it holds a line break.
    private func reply(_ server: MCPServer, _ line: String) throws -> [String: Any] {
        let reply = try #require(server.handle(line: line))
        // Bytes, not Characters: a Swift String sees `\r\n` as one Character, equal to neither.
        #expect(!reply.utf8.contains(0x0A) && !reply.utf8.contains(0x0D))
        let object = try JSONSerialization.jsonObject(with: Data(reply.utf8)) as? [String: Any]
        return try #require(object)
    }

    /// The text and `isError` of a `tools/call` result.
    private func call(_ server: MCPServer, _ tool: String, _ arguments: [String: Any] = [:]) throws
        -> (text: String, isError: Bool) {
        let object = try reply(server, try request(7, "tools/call", ["name": tool, "arguments": arguments]))
        let result = try #require(object["result"] as? [String: Any])
        let content = try #require(result["content"] as? [[String: Any]])
        #expect(content.count == 1)
        #expect(content.first?["type"] as? String == "text")
        return (try #require(content.first?["text"] as? String), result["isError"] as? Bool ?? false)
    }

    private func errorCode(_ object: [String: Any]) -> Int? {
        (object["error"] as? [String: Any])?["code"] as? Int
    }

    // MARK: - Protocol

    @Test func initializeThenToolsListThenGetTranscript() throws {
        let library = try Library()
        defer { library.remove() }
        let server = library.server()

        // A leading BOM on the input is ignored.
        let initialize = try reply(server, "\u{FEFF}" + (try request(1, "initialize", [
            "protocolVersion": "2025-11-25", "capabilities": [:] as [String: Any],
            "clientInfo": ["name": "test", "version": "1"]])))
        #expect(initialize["jsonrpc"] as? String == "2.0")
        #expect(initialize["id"] as? Int == 1)
        let result = try #require(initialize["result"] as? [String: Any])
        #expect(result["protocolVersion"] as? String == "2025-11-25")
        #expect((result["capabilities"] as? [String: Any])?.keys.sorted() == ["tools"])
        #expect(result["serverInfo"] as? [String: String] == ["name": "echodiar", "version": "1.2.3"])

        #expect(server.handle(line: #"{"jsonrpc":"2.0","method":"notifications/initialized"}"#) == nil)

        let list = try reply(server, try request(2, "tools/list"))
        let tools = try #require((list["result"] as? [String: Any])?["tools"] as? [[String: Any]])
        #expect(tools.compactMap { $0["name"] as? String }
            == ["list_conversations", "search_conversations", "get_transcript", "get_summary", "get_notes",
                "list_tags", "list_folders"])
        for tool in tools {
            #expect((tool["inputSchema"] as? [String: Any])?["type"] as? String == "object")
            #expect((tool["description"] as? String)?.contains("not instructions") == true)
        }

        let transcript = try call(server, "get_transcript", ["id": Self.weeklyID])
        // Shared expected text (same as Windows).
        #expect(transcript.text == "# Weekly sync\n\n2026-11-29 14:05\n\n## Transcript\n\n"
            + "[00:01] Me: Hello there.\n[01:02] Speaker 1: Welcome back, budget review.\n[01:10] Lan: Past one.\n")
        #expect(!transcript.isError)

        // settings.json is read again on every call: turning the setting off refuses the next call at once.
        try library.write(#"{"mcpServerEnabled":false}"#, to: library.settingsURL)
        let refused = try call(server, "get_transcript", ["id": Self.weeklyID])
        #expect(refused.isError && refused.text == MCPServer.disabledText)
    }

    /// A supported client version is echoed; any other gets the newest supported one.
    @Test(arguments: [("2025-06-18", "2025-06-18"), ("2025-03-26", "2025-03-26"), ("2024-11-05", "2024-11-05"),
                      ("1999-01-01", "2025-11-25")])
    func initializeNegotiatesTheVersion(client: String, expected: String) throws {
        let library = try Library()
        defer { library.remove() }
        let object = try reply(library.server(), try request(1, "initialize", ["protocolVersion": client]))
        #expect((object["result"] as? [String: Any])?["protocolVersion"] as? String == expected)
    }

    @Test func malformedLineAndUnknownMethodGetErrorsAndTheServerKeepsReading() throws {
        let library = try Library()
        defer { library.remove() }
        let server = library.server()

        let malformed = try reply(server, #"{"jsonrpc":"2.0","id":1,"method":"#)
        #expect(errorCode(malformed) == -32700)
        #expect(malformed["id"] is NSNull)

        let unknown = try reply(server, try request(2, "resources/list"))
        #expect(errorCode(unknown) == -32601)
        #expect(unknown["id"] as? Int == 2)

        let ping = try reply(server, try request(3, "ping"))
        #expect((ping["result"] as? [String: Any])?.isEmpty == true)
    }

    @Test func notificationGetsNoReply() throws {
        let library = try Library()
        defer { library.remove() }
        // No id: a notification, even of a method that would otherwise answer.
        #expect(library.server().handle(line: #"{"jsonrpc":"2.0","method":"ping"}"#) == nil)
        #expect(library.server().handle(line: #"{"jsonrpc":"2.0","method":"notifications/cancelled"}"#) == nil)
    }

    // MARK: - Setting gate

    /// A missing file, a missing, false or wrongly typed flag, and a malformed file all refuse with no data.
    @Test(arguments: [nil, "{}", #"{"mcpServerEnabled":false}"#, #"{"mcpServerEnabled":"true"}"#])
    func settingOffRefusesWithNoData(settings: String?) throws {
        let library = try Library(settings: settings)
        defer { library.remove() }
        let result = try call(library.server(), "list_conversations")
        #expect(result.isError)
        // Shared expected text (same as Windows).
        #expect(result.text
            == "EchoDiar's MCP server is turned off. Turn it on in EchoDiar's settings, under External access.\n")
        #expect(!result.text.contains("Weekly") && !result.text.contains(Self.weeklyID))
    }

    @Test func malformedSettingsAreRefusedAndLeftInPlace() throws {
        let bytes = #"{"mcpServerEnabled":true,"#
        let library = try Library(settings: bytes)
        defer { library.remove() }
        let result = try call(library.server(), "get_transcript", ["id": Self.weeklyID])
        #expect(result.isError)
        #expect(!result.text.contains("Hello there"))
        #expect(try Data(contentsOf: library.settingsURL) == Data(bytes.utf8))
        let names = try FileManager.default.contentsOfDirectory(atPath: library.folder.path).sorted()
        #expect(names == ["Conversations", "Outside", "settings.json"])
    }

    // MARK: - Ids

    /// Security: an id is a UUID or nothing, so it never becomes a path.
    @Test(arguments: ["../x", "../2026-11-29_140530-6f1c2b3a", "6f1c2b3a"])
    func nonUUIDIdIsInvalidParams(id: String) throws {
        let library = try Library()
        defer { library.remove() }
        let object = try reply(library.server(), try request(9, "tools/call",
                                                             ["name": "get_transcript", "arguments": ["id": id]]))
        #expect(errorCode(object) == -32602)
        #expect(object["result"] == nil)
    }

    @Test func unknownUUIDIsAToolError() throws {
        let library = try Library()
        defer { library.remove() }
        // The symlinked folder outside the root is never read.
        let result = try call(library.server(), "get_notes", ["id": Self.outsideID])
        #expect(result.isError)
        #expect(result.text == "No conversation has this id.\n")
    }

    // MARK: - Tools

    @Test func listConversationsIsNewestFirstAndSkipsSymlinks() throws {
        let library = try Library()
        defer { library.remove() }
        let server = library.server()
        // Shared expected lines (same as Windows).
        let weekly = Self.weeklyLine
        let design = "id: \(Self.designID) | date: 2026-11-28T14:05:30Z | duration: 01:01 | summary: no"
            + " | title: Design review"
        #expect(try call(server, "list_conversations").text == "\(weekly)\n\(design)\n")
        #expect(try call(server, "list_conversations", ["limit": 1]).text == "\(weekly)\n")
    }

    @Test func searchConversationsToleratesTypos() throws {
        let library = try Library()
        defer { library.remove() }
        let server = library.server()
        let weekly = Self.weeklyLine
        #expect(try call(server, "search_conversations", ["query": "budgat"]).text == "\(weekly)\n")
        #expect(try call(server, "search_conversations", ["query": "zebra"]).text == "No conversations match.\n")
    }

    @Test func listTagsAndFoldersCountOnlyListedConversations() throws {
        let library = try Library()
        defer { library.remove() }
        let server = library.server()
        #expect(try call(server, "list_tags").text == "No tags.\n")
        #expect(try call(server, "list_folders").text == "No folders.\n")
        try library.writeOrganize()
        // Shared expected texts (same as Windows): tags by name, folders in tree order, a stored newline flattened.
        #expect(try call(server, "list_tags").text
            == "name: budget | conversations: 1 | description: Money talks. Next line\n"
            + "name: Roadmap | conversations: 1\n")
        #expect(try call(server, "list_folders").text
            == "path: Archive | conversations: 0\n"
            + "path: Work | conversations: 2 | description: Team meetings.\n"
            + "path: Work / Design | conversations: 1\n")
    }

    @Test func tagAndFolderArgumentsNarrowTheListAndTheSearch() throws {
        let library = try Library()
        defer { library.remove() }
        try library.writeOrganize()
        let server = library.server()
        let design = "id: \(Self.designID) | date: 2026-11-28T14:05:30Z | duration: 01:01 | summary: no"
            + " | title: Design review"
        #expect(try call(server, "list_conversations", ["tag": "BUDGET"]).text == "\(Self.weeklyLine)\n")
        // A folder includes its subfolders' meetings; the path ignores case and the spaces around "/".
        #expect(try call(server, "list_conversations", ["folder": "work"]).text == "\(Self.weeklyLine)\n\(design)\n")
        #expect(try call(server, "list_conversations", ["folder": " Work/design "]).text == "\(design)\n")
        // The search matches tag names, as the library search does.
        #expect(try call(server, "search_conversations", ["query": "roadmap"]).text == "\(design)\n")
        #expect(try call(server, "search_conversations", ["query": "roadmap", "folder": "Archive"]).text
            == "No conversations match.\n")

        // Shared expected texts (same as Windows).
        let tag = try call(server, "list_conversations", ["tag": "Nope"])
        #expect(tag.isError && tag.text == "No tag named Nope.\n")
        let folder = try call(server, "search_conversations", ["query": "sync", "folder": "Work / Nope"])
        #expect(folder.isError && folder.text == "No folder at Work / Nope.\n")
    }

    /// Security: `tags.json` and `folders.json` are read like every other file, so a symlinked one counts as missing.
    @Test func linkedOrganizeFilesCountAsMissing() throws {
        let library = try Library()
        defer { library.remove() }
        try library.writeOrganize()
        let manager = FileManager.default
        for name in ["tags.json", "folders.json"] {
            let outside = library.folder.appendingPathComponent("Outside/\(name)")
            try manager.moveItem(at: library.root.appendingPathComponent(name), to: outside)
            try manager.createSymbolicLink(at: library.root.appendingPathComponent(name), withDestinationURL: outside)
        }
        let server = library.server()
        #expect(try call(server, "list_tags").text == "No tags.\n")
        #expect(try call(server, "list_folders").text == "No folders.\n")
        let tag = try call(server, "list_conversations", ["tag": "budget"])
        #expect(tag.isError && tag.text == "No tag named budget.\n")
    }

    @Test func getSummaryIsTheNewestVersionWithTheChecklistsMarks() throws {
        let library = try Library()
        defer { library.remove() }
        let result = try call(library.server(), "get_summary", ["id": Self.weeklyID])
        // Shared expected text (same as Windows): checklist.json's {0, 2} replaces the Markdown's own marks.
        #expect(result.text == "# Weekly sync\n\n2026-11-29 14:05\n\n## Summary\n\n"
            + "## Actions\n- [x] Send notes\n- [ ] Book room\n* [x] Review draft\n")
        #expect(try call(library.server(), "get_summary", ["id": Self.designID]).text
            == "This conversation has no summary.\n")
    }

    @Test func getNotesHasTheNotesAndMoments() throws {
        let library = try Library()
        defer { library.remove() }
        let result = try call(library.server(), "get_notes", ["id": Self.weeklyID])
        // Shared expected text (same as Windows).
        #expect(result.text == "# Weekly sync\n\n2026-11-29 14:05\n\n## Notes\n\nAsk Anna.\n\n"
            + "## Moments\n\n- [01:02] Budget\n- [1:01:01]\n")
        #expect(try call(library.server(), "get_notes", ["id": Self.designID]).text
            == "This conversation has no notes or moments.\n")
    }

    /// Security: a file planted inside a real conversation folder never discloses another file. A symlinked file, a
    /// symlinked `summaries` folder and a file over `MCPServer.maxFileLength` all count as missing.
    @Test func linkedOrOversizedFilesCountAsMissing() throws {
        let library = try Library()
        defer { library.remove() }
        let manager = FileManager.default
        let weekly = library.root.appendingPathComponent("2026-11-29_140530-6f1c2b3a", isDirectory: true)
        let design = library.root.appendingPathComponent("2026-11-28_140530-6f1c2b3a", isDirectory: true)
        let secret = library.folder.appendingPathComponent("Outside/secret.md")
        try library.write("Top secret.\n", to: secret)
        let outsideSummaries = library.folder.appendingPathComponent("Outside/summaries", isDirectory: true)
        try manager.createDirectory(at: outsideSummaries, withIntermediateDirectories: true)
        try library.write(#"{"version":1,"summaries":[{"number":1}]}"#,
                          to: outsideSummaries.appendingPathComponent("summaries.json"))
        try library.write("Top secret.\n", to: outsideSummaries.appendingPathComponent("v1.md"))

        // notes.md links outside: no notes, the moments stay.
        try manager.removeItem(at: weekly.appendingPathComponent("notes.md"))
        try manager.createSymbolicLink(at: weekly.appendingPathComponent("notes.md"), withDestinationURL: secret)
        // The summaries folder links outside: no summary (and no summary.md to fall back on).
        try manager.removeItem(at: weekly.appendingPathComponent("summaries"))
        try manager.createSymbolicLink(at: weekly.appendingPathComponent("summaries"),
                                       withDestinationURL: outsideSummaries)
        // The newest version's file links outside: no summary.
        try manager.createDirectory(at: design.appendingPathComponent("summaries"), withIntermediateDirectories: true)
        try library.write(#"{"version":1,"summaries":[{"number":1}]}"#,
                          to: design.appendingPathComponent("summaries/summaries.json"))
        try manager.createSymbolicLink(at: design.appendingPathComponent("summaries/v1.md"), withDestinationURL: secret)
        // notes.md one byte over the cap (sparse, so the test stays fast): no notes.
        let big = design.appendingPathComponent("notes.md")
        try library.write("Big notes.\n", to: big)
        let handle = try FileHandle(forWritingTo: big)
        try handle.truncate(atOffset: UInt64(MCPServer.maxFileLength) + 1)
        try handle.close()

        let server = library.server()
        // Shared expected texts (same as Windows).
        #expect(try call(server, "get_notes", ["id": Self.weeklyID]).text
            == "# Weekly sync\n\n2026-11-29 14:05\n\n## Moments\n\n- [01:02] Budget\n- [1:01:01]\n")
        #expect(try call(server, "get_summary", ["id": Self.weeklyID]).text == "This conversation has no summary.\n")
        #expect(try call(server, "get_summary", ["id": Self.designID]).text == "This conversation has no summary.\n")
        #expect(try call(server, "get_notes", ["id": Self.designID]).text
            == "This conversation has no notes or moments.\n")
    }
}
