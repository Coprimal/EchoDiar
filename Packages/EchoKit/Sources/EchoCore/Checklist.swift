import Foundation

/// The task lines of a summary's Markdown and which of them are checked, per summary version. This is the only source
/// of task ordinals: renderers, chats and exports ask it instead of parsing tasks themselves, and the Windows twin
/// (`Checklist.cs`) follows the same rule, so both apps number the same lines.
///
/// A task line is: optional leading spaces or tabs, a bullet `-`, `*` or `+`, exactly one space, `[ ]`, `[x]` or
/// `[X]`, exactly one space, then text that has at least one non-whitespace character. Numbered lines (`1. [ ]`) and
/// `•` lines are not tasks. Lines are split on `\r\n`, `\n`, `\r`, U+2028, U+2029 and U+0085, as the Windows
/// `MarkdownParser` splits them. Ordinals count task lines from 0 in document order, nested ones included.
///
/// The `summaries/checklist.json` file format, version 1: `items` holds at most one entry per summary version. For a
/// version with an entry, `checked` is its full set of checked ordinals (sorted ascending, no duplicates), which
/// replaces the Markdown's own `[x]`; a version without an entry shows the Markdown's `[x]` / `[X]` as checked, and its
/// first `set` writes the full set.
public struct Checklist: Codable, Equatable, Sendable {
    public static let fileName = "checklist.json"

    /// One task line of the Markdown.
    public struct TaskLine: Equatable, Sendable {
        public var ordinal: Int
        /// Checked in the Markdown itself (`[x]` / `[X]`).
        public var checked: Bool
        public var text: String
    }

    /// The checked ordinals of one summary version.
    public struct Entry: Codable, Equatable, Sendable {
        public var summaryVersion: Int
        /// Sorted ascending, no duplicates.
        public var checked: [Int]

        public init(summaryVersion: Int, checked: Set<Int>) {
            self.summaryVersion = summaryVersion
            self.checked = checked.sorted()
        }

        private enum CodingKeys: String, CodingKey {
            case summaryVersion, checked
        }

        public init(from decoder: Decoder) throws {
            let c = try decoder.container(keyedBy: CodingKeys.self)
            summaryVersion = try c.decode(Int.self, forKey: .summaryVersion)
            checked = Set(try c.decodeIfPresent([Int].self, forKey: .checked) ?? []).sorted()
        }
    }

    public var version = 1
    public var items: [Entry]

    public init(items: [Entry] = []) {
        self.items = items
    }

    private enum CodingKeys: String, CodingKey {
        case version, items
    }

    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        version = try c.decodeIfPresent(Int.self, forKey: .version) ?? 1
        items = try c.decodeIfPresent([Entry].self, forKey: .items) ?? []
    }

    // MARK: - Markdown

    /// The task lines of `markdown`, in ordinal order.
    public static func tasks(in markdown: String) -> [TaskLine] {
        taskLines(markdown).enumerated().map { ordinal, line in
            TaskLine(ordinal: ordinal, checked: line.checked, text: line.text)
        }
    }

    /// `markdown` with each task line's marker set to `[x]` when its ordinal is in `checked`, else `[ ]`. Nothing
    /// else changes, line ends included.
    public static func marked(_ markdown: String, checked: Set<Int>) -> String {
        var result = String.UnicodeScalarView()
        var copied = markdown.unicodeScalars.startIndex
        for (ordinal, line) in taskLines(markdown).enumerated() {
            result.append(contentsOf: markdown.unicodeScalars[copied..<line.marker])
            result.append(checked.contains(ordinal) ? "x" : " ")
            copied = markdown.unicodeScalars.index(after: line.marker)
        }
        result.append(contentsOf: markdown.unicodeScalars[copied...])
        return String(result)
    }

    /// A task line: the index of its marker character (between the brackets) in `markdown.unicodeScalars`.
    private struct ParsedLine {
        var marker: String.Index
        var checked: Bool
        var text: String
    }

    private static func taskLines(_ markdown: String) -> [ParsedLine] {
        // `\r\n` gives an empty line between `\r` and `\n`, which is never a task.
        markdown.unicodeScalars.split(omittingEmptySubsequences: false) { lineSeparators.contains($0) }
            .compactMap(parse)
    }

    private static let lineSeparators: Set<Unicode.Scalar> = ["\n", "\r", "\u{2028}", "\u{2029}", "\u{85}"]

    private static func parse(_ line: Substring.UnicodeScalarView) -> ParsedLine? {
        var i = line.startIndex
        while i < line.endIndex, line[i] == " " || line[i] == "\t" { i = line.index(after: i) }
        // Bullet, space, `[`, marker, `]`, space: six scalars before the text.
        let head = Array(line[i...].prefix(6))
        guard head.count == 6, "-*+".unicodeScalars.contains(head[0]), head[1] == " ", head[2] == "[",
              head[3] == " " || head[3] == "x" || head[3] == "X", head[4] == "]", head[5] == " " else { return nil }
        let text = line[line.index(i, offsetBy: 6)...]
        guard text.contains(where: { !$0.properties.isWhitespace }) else { return nil }
        return ParsedLine(marker: line.index(i, offsetBy: 3), checked: head[3] != " ", text: String(text))
    }

    // MARK: - Checks

    /// The checked ordinals of summary version `version`, whose text is `markdown`: its entry's set, or the
    /// Markdown's own `[x]` / `[X]` when it has none.
    public func checked(version: Int, markdown: String) -> Set<Int> {
        if let entry = items.first(where: { $0.summaryVersion == version }) { return Set(entry.checked) }
        return Set(Self.tasks(in: markdown).filter(\.checked).map(\.ordinal))
    }

    /// Checks task `ordinal` of summary version `version` (text `markdown`) when `isChecked`, else unchecks it, in the
    /// conversation `folder`'s `summaries/checklist.json`, writes the version's full set atomically and returns it.
    /// It writes the state asked for, not a flip, so a repeated or late write never inverts it. An ordinal that is
    /// not a task of `markdown` changes nothing. Throws when the file is unreadable, so other versions' checks are
    /// never lost, and when `folder` is missing: only `summaries/` is created, never the conversation folder.
    @discardableResult
    public static func set(version: Int, ordinal: Int, checked isChecked: Bool, markdown: String,
                           in folder: URL) throws -> Set<Int> {
        var checklist = try read(from: folder)
        var checked = checklist.checked(version: version, markdown: markdown)
        guard tasks(in: markdown).indices.contains(ordinal) else { return checked }
        if isChecked { checked.insert(ordinal) } else { checked.remove(ordinal) }
        let entry = Entry(summaryVersion: version, checked: checked)
        if let index = checklist.items.firstIndex(where: { $0.summaryVersion == version }) {
            checklist.items[index] = entry
        } else {
            checklist.items.append(entry)
        }
        let summaries = folder.appendingPathComponent(Conversation.summariesFolderName, isDirectory: true)
        if !FileManager.default.fileExists(atPath: summaries.path) {
            try FileManager.default.createDirectory(at: summaries, withIntermediateDirectories: false)
        }
        try checklist.encoded().write(to: summaries.appendingPathComponent(fileName), options: .atomic)
        return checked
    }

    // MARK: - File

    /// Empty when the file is missing; throws when it is unreadable.
    public static func read(from folder: URL) throws -> Checklist {
        let url = folder.appendingPathComponent(Conversation.summariesFolderName, isDirectory: true)
            .appendingPathComponent(fileName)
        guard FileManager.default.fileExists(atPath: url.path) else { return Checklist() }
        return try decode(Data(contentsOf: url))
    }

    public func encoded() throws -> Data {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        return try encoder.encode(self)
    }

    public static func decode(_ data: Data) throws -> Checklist {
        try JSONDecoder().decode(Checklist.self, from: data)
    }
}
