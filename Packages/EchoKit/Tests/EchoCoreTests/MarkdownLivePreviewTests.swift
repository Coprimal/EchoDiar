@testable import EchoCore
import Foundation
import Testing

/// The live-preview contract shared with the Windows port: every `parse` vector of
/// `windows/tests/EchoDiar.Tests/Fixtures/markdown-live-preview.json`, which the C# parser reads too.
struct MarkdownLivePreviewTests {
    private typealias Preview = MarkdownLivePreview

    private struct Vector {
        var name: String
        var input: String
        var expected: Preview.Result
    }

    /// `windows/tests/EchoDiar.Tests/Fixtures/markdown-live-preview.json` in this checkout.
    private static func fixture(_ file: String = #filePath) throws -> [String: Any] {
        // <root>/Packages/EchoKit/Tests/EchoCoreTests/<file>
        var root = URL(fileURLWithPath: file)
        for _ in 0..<5 { root.deleteLastPathComponent() }
        let url = root.appendingPathComponent("windows/tests/EchoDiar.Tests/Fixtures/markdown-live-preview.json")
        try #require(FileManager.default.fileExists(atPath: url.path))
        return try #require(try JSONSerialization.jsonObject(with: Data(contentsOf: url)) as? [String: Any])
    }

    private static func parseVectors() throws -> [Vector] {
        let vectors = try #require(try fixture()["parse"] as? [[String: Any]])
        try #require(!vectors.isEmpty)
        return try vectors.map { vector in
            let name = try #require(vector["name"] as? String)
            let blocks = try #require(vector["blocks"] as? [[String: Any]], "\(name)").map { item in
                Preview.Block(
                    kind: try #require(Preview.BlockKind(rawValue: item["kind"] as? String ?? ""), "\(name)"),
                    range: try range(item, name), level: item["level"] as? Int, depth: item["depth"] as? Int,
                    checked: item["checked"] as? Bool)
            }
            let spans = try #require(vector["spans"] as? [[String: Any]], "\(name)").map { item in
                Preview.Span(
                    kind: try #require(Preview.SpanKind(rawValue: item["kind"] as? String ?? ""), "\(name)"),
                    range: try range(item, name), url: item["url"] as? String)
            }
            let markers = try #require(vector["markers"] as? [[String: Any]], "\(name)").map { item in
                Preview.Marker(
                    range: try range(item, name), block: try #require(item["block"] as? Int, "\(name)"),
                    display: try #require(Preview.MarkerDisplay(rawValue: item["display"] as? String ?? ""), "\(name)"))
            }
            return Vector(name: name, input: try #require(vector["input"] as? String, "\(name)"),
                          expected: Preview.Result(blocks: blocks, spans: spans, markers: markers))
        }
    }

    private static func range(_ item: [String: Any], _ name: String) throws -> NSRange {
        NSRange(location: try #require(item["start"] as? Int, "\(name)"),
                length: try #require(item["length"] as? Int, "\(name)"))
    }

    @Test func parseMatchesEverySharedVector() throws {
        for vector in try Self.parseVectors() {
            let result = Preview.parse(vector.input)
            #expect(result.blocks == vector.expected.blocks, "\(vector.name): blocks")
            #expect(result.spans == vector.expected.spans, "\(vector.name): spans")
            #expect(result.markers == vector.expected.markers, "\(vector.name): markers")
        }
    }

    /// The editor parses on every keystroke, so adversarial 100 KB single lines (candidate `www.` links inside one
    /// long domain run, nested footnote labels, many open `[` before many links) must stay linear.
    @Test func adversarialLinesParseQuickly() {
        let inputs = [
            "x_" + String(repeating: "www.a_", count: 16_666),
            String(repeating: "[^", count: 33_333) + String(repeating: "]", count: 33_333),
            String(repeating: "[", count: 50_000) + String(repeating: "[a](b)", count: 8_333),
        ]
        for input in inputs {
            let elapsed = ContinuousClock().measure { _ = Preview.parse(input) }
            #expect(elapsed < .milliseconds(200), "\(input.prefix(6)): \(elapsed)")
        }
    }

    /// The editor's task lines are the summary checklist's task lines: same count, order, checked state and text.
    /// `Checklist` also counts task lines inside code blocks, which are code here, so those lines are skipped.
    @Test func taskItemsAgreeWithChecklist() throws {
        for vector in try Self.parseVectors() {
            let text = vector.input as NSString
            let result = Preview.parse(vector.input)
            let tasks = result.blocks.indices.filter { result.blocks[$0].kind == .taskItem }
            let code = result.blocks.filter { $0.kind == .codeBlock }.map(\.range)
            var lineStart = 0
            let expected = vector.input.split(separator: "\n", omittingEmptySubsequences: false).flatMap { line in
                defer { lineStart += line.utf16.count + 1 }
                let start = lineStart
                return code.contains { NSLocationInRange(start, $0) } ? [] : Checklist.tasks(in: String(line))
            }
            try #require(tasks.count == expected.count, "\(vector.name)")
            for (index, line) in zip(tasks, expected) {
                let block = result.blocks[index]
                #expect(block.checked == line.checked, "\(vector.name)")
                // The text follows the box and its one space, up to the end of the line.
                let box = try #require(result.markers.first { $0.block == index && $0.display == .task }, "\(vector.name)")
                let start = NSMaxRange(box.range) + 1
                #expect(text.substring(with: NSRange(location: start, length: NSMaxRange(block.range) - start))
                    == line.text, "\(vector.name)")
            }
        }
    }

    /// Every `edits` vector: the exact edit each command returns (`null` = not handled), as the C# helpers do.
    @Test func editsMatchEverySharedVector() throws {
        let vectors = try #require(try Self.fixture()["edits"] as? [[String: Any]])
        try #require(!vectors.isEmpty)
        for vector in vectors {
            let name = try #require(vector["name"] as? String)
            let text = try #require(vector["text"] as? String, "\(name)")
            let selection = try Self.selection(vector, name)
            let edit: NotesEditing.Edit?
            switch vector["command"] as? String {
            case "enter": edit = NotesEditing.enter(text, selection: selection)
            case "tab": edit = NotesEditing.tab(text, selection: selection)
            case "shiftTab": edit = NotesEditing.shiftTab(text, selection: selection)
            case "bold": edit = NotesEditing.toggleWrap(text, selection: selection, marker: "**")
            case "italic": edit = NotesEditing.toggleWrap(text, selection: selection, marker: "*")
            case "code": edit = NotesEditing.toggleWrap(text, selection: selection, marker: "`")
            case "toggleTask":
                edit = NotesEditing.toggleTask(text, at: try #require(vector["at"] as? Int, "\(name)"),
                                               selection: selection)
            default:
                Issue.record("\(name): unknown command")
                continue
            }
            let expected = try (vector["edit"] as? [String: Any]).map { item in
                NotesEditing.Edit(range: try Self.range(item, name),
                                  replacement: try #require(item["replacement"] as? String, "\(name)"),
                                  selection: try Self.selection(item, name))
            }
            #expect(edit == expected, "\(name)")
        }
    }

    private static func selection(_ item: [String: Any], _ name: String) throws -> NSRange {
        let pair = try #require(item["selection"] as? [Int], "\(name)")
        try #require(pair.count == 2, "\(name)")
        return NSRange(location: pair[0], length: pair[1])
    }
}
