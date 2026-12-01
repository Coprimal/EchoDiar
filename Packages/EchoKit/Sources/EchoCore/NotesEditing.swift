import Foundation

/// The Notes editor's commands (Windows `NotesEditing.cs`, the same contract, locked by the shared fixture
/// `markdown-live-preview.json`): the only code that writes text the user didn't type. Each takes the text and the
/// selection and returns one edit, or nil when it doesn't apply and the editor keeps its default behaviour. Lines are
/// read as `MarkdownLivePreview` reads them, so nothing applies inside a code block. Offsets are UTF-16 code units.
public enum NotesEditing {
    /// Replace `range` of the original text with `replacement`, then select `selection` of the new text.
    public struct Edit: Equatable, Sendable {
        public var range: NSRange
        public var replacement: String
        public var selection: NSRange

        public init(range: NSRange, replacement: String, selection: NSRange) {
            self.range = range
            self.replacement = replacement
            self.selection = selection
        }
    }

    /// Enter with a caret after the marker of a list, task or quote line: a new line with the same indent and marker
    /// (the next number for an ordered item, an unchecked box for a task, `> ` per quote level). On an item with no
    /// text, the line's marker and indent are removed instead, leaving an empty line. Nil with a selection, with the
    /// caret before the item's content (before the box's end, for a task), and on other lines.
    public static func enter(_ text: String, selection: NSRange) -> Edit? {
        let u = Array(text.utf16)
        guard isValid(u, selection), selection.length == 0 else { return nil }
        let caret = selection.location
        let (start, end) = lineAt(u, caret)
        guard let kind = kindAt(MarkdownLivePreview.parse(text), start) else { return nil }
        var p = start
        while p < end, u[p] == Unit.space || u[p] == Unit.tab { p += 1 }
        let indent = string(u, start, p)
        let continuation: String
        var content: Int
        switch kind {
        case .quote:
            var depth = 0
            content = p
            while content < end, u[content] == Unit.gt {
                content += content + 1 < end && u[content + 1] == Unit.space ? 2 : 1
                depth += 1
            }
            continuation = indent + String(repeating: "> ", count: depth)
        case .orderedItem:
            var digits = p
            while digits < end, u[digits] >= Unit.zero, u[digits] <= Unit.nine { digits += 1 }
            guard let number = Int(string(u, p, digits)) else { return nil }
            continuation = indent + String(number + 1) + string(u, digits, digits + 1) + " "
            content = digits + 2
        case .bulletItem, .taskItem:
            content = p + 2
            let task = content + 3 <= end && u[content] == Unit.lbracket
                && (u[content + 1] == Unit.space || u[content + 1] == Unit.x || u[content + 1] == Unit.upperX)
                && u[content + 2] == Unit.rbracket && (content + 3 == end || u[content + 3] == Unit.space)
            if task { content = min(content + 4, end) }
            continuation = indent + string(u, p, p + 1) + (task ? " [ ] " : " ")
        default:
            return nil
        }
        content = min(content, end)
        guard caret >= content else { return nil }
        if u[content..<end].allSatisfy({ Unicode.Scalar($0)?.properties.isWhitespace ?? false }) {
            return Edit(range: NSRange(location: start, length: end - start), replacement: "",
                        selection: NSRange(location: start, length: 0))
        }
        let inserted = "\n" + continuation
        return Edit(range: NSRange(location: caret, length: 0), replacement: inserted,
                    selection: NSRange(location: caret + inserted.utf16.count, length: 0))
    }

    /// Tab on list or task lines: one indent level more at the start of each list line the selection touches (a tab
    /// when the line's indent has one, else 2 spaces). Nil when no such line is touched.
    public static func tab(_ text: String, selection: NSRange) -> Edit? {
        indent(text, selection, deeper: true)
    }

    /// Shift-Tab on list or task lines: one indent level less (a leading tab, or up to 2 leading spaces) on each list
    /// line the selection touches. Nil when no list line is touched or none has an indent to remove.
    public static func shiftTab(_ text: String, selection: NSRange) -> Edit? {
        indent(text, selection, deeper: false)
    }

    /// Wraps the selection in `marker` (`**`, `*` or `` ` ``), or unwraps it when it is already wrapped by exactly that
    /// marker, just outside or just inside the selection (a longer run of the marker's character, as `**` around an
    /// italic toggle, is not that marker). An empty selection gets the pair with the caret between, or loses an empty
    /// pair around the caret. The selection stays on the same text. Leading and trailing spaces and tabs of the
    /// selection (a double-click takes a word with its trailing space) stay outside the markers; an all-space selection
    /// acts as an empty one at its start.
    public static func toggleWrap(_ text: String, selection: NSRange, marker: String) -> Edit? {
        let u = Array(text.utf16)
        let mk = Array(marker.utf16)
        guard isValid(u, selection), let c = mk.first else { return nil }
        var start = selection.location, end = NSMaxRange(selection)
        while start < end, u[start] == Unit.space || u[start] == Unit.tab { start += 1 }
        while end > start, u[end - 1] == Unit.space || u[end - 1] == Unit.tab { end -= 1 }
        if start == end { (start, end) = (selection.location, selection.location) }
        let (length, m) = (end - start, mk.count)
        let inner = NSRange(location: start, length: length)
        if start >= m, end + m <= u.count, has(u, start - m, mk), has(u, end, mk),
           start - m == 0 || u[start - m - 1] != c, end + m == u.count || u[end + m] != c {
            return Edit(range: NSRange(location: start - m, length: length + 2 * m), replacement: string(u, start, end),
                        selection: NSRange(location: start - m, length: length))
        }
        if length >= 2 * m, has(u, start, mk), has(u, end - m, mk),
           length == 2 * m || (u[start + m] != c && u[end - m - 1] != c) {
            return Edit(range: inner, replacement: string(u, start + m, end - m),
                        selection: NSRange(location: start, length: length - 2 * m))
        }
        return Edit(range: inner, replacement: marker + string(u, start, end) + marker,
                    selection: NSRange(location: start + m, length: length))
    }

    /// Flips the box of the task line whose `[ ]` / `[x]` / `[X]` holds offset `at`: `[ ]` becomes `[x]`, a checked
    /// box becomes `[ ]`. The selection is kept. Nil elsewhere.
    public static func toggleTask(_ text: String, at: Int, selection: NSRange) -> Edit? {
        let u = Array(text.utf16)
        guard isValid(u, selection), at >= 0, at <= u.count else { return nil }
        let (start, _) = lineAt(u, at)
        guard kindAt(MarkdownLivePreview.parse(text), start) == .taskItem else { return nil }
        var box = start
        while u[box] == Unit.space || u[box] == Unit.tab { box += 1 }
        box += 2
        guard at >= box, at < box + 3 else { return nil }
        return Edit(range: NSRange(location: box, length: 3), replacement: u[box + 1] == Unit.space ? "[x]" : "[ ]",
                    selection: selection)
    }

    // MARK: - Private

    /// One change of an indent: at `at`, `removed` code units out, `inserted` in.
    private typealias Change = (at: Int, removed: Int, inserted: String)

    private static func indent(_ text: String, _ selection: NSRange, deeper: Bool) -> Edit? {
        let u = Array(text.utf16)
        guard isValid(u, selection) else { return nil }
        let preview = MarkdownLivePreview.parse(text)
        let selEnd = NSMaxRange(selection)
        let (first, _) = lineAt(u, selection.location)
        let (last, _) = lineAt(
            u, selection.length > 0 && selEnd > first && u[selEnd - 1] == Unit.newline ? selEnd - 1 : selEnd)
        var changes: [Change] = []
        var line = first
        while line <= last {
            switch kindAt(preview, line) {
            case .bulletItem, .orderedItem, .taskItem:
                var indentEnd = line
                while u[indentEnd] == Unit.space || u[indentEnd] == Unit.tab { indentEnd += 1 }
                if deeper {
                    changes.append((line, 0, u[line..<indentEnd].contains(Unit.tab) ? "\t" : "  "))
                } else if indentEnd > line {
                    let removed = u[line] == Unit.tab ? 1 : indentEnd - line >= 2 && u[line + 1] == Unit.space ? 2 : 1
                    changes.append((line, removed, ""))
                }
            default:
                break
            }
            if line == last { break }
            line = lineAt(u, line).end + 1
        }
        guard let firstChange = changes.first, let lastChange = changes.last else { return nil }
        let (from, to) = (firstChange.at, lastChange.at + lastChange.removed)
        var replacement = ""
        var position = from
        for change in changes {
            replacement += string(u, position, change.at) + change.inserted
            position = change.at + change.removed
        }
        let newStart = map(selection.location, changes)
        return Edit(range: NSRange(location: from, length: to - from), replacement: replacement,
                    selection: NSRange(location: newStart, length: map(selEnd, changes) - newStart))
    }

    /// Where `offset` of the original text is after `changes`.
    private static func map(_ offset: Int, _ changes: [Change]) -> Int {
        var shift = 0
        for change in changes {
            if offset < change.at { break }
            if offset < change.at + change.removed { return change.at + shift }
            shift += change.inserted.utf16.count - change.removed
        }
        return offset + shift
    }

    private static func isValid(_ u: [UInt16], _ selection: NSRange) -> Bool {
        selection.location >= 0 && selection.length >= 0 && NSMaxRange(selection) <= u.count
    }

    private static func has(_ u: [UInt16], _ at: Int, _ marker: [UInt16]) -> Bool {
        u[at..<at + marker.count].elementsEqual(marker)
    }

    private static func string(_ u: [UInt16], _ from: Int, _ to: Int) -> String {
        String(utf16CodeUnits: Array(u[from..<to]), count: to - from)
    }

    /// The start and end (before its `\n`) of the line holding `offset`.
    private static func lineAt(_ u: [UInt16], _ offset: Int) -> (start: Int, end: Int) {
        let start = (u[..<offset].lastIndex(of: Unit.newline) ?? -1) + 1
        return (start, u[offset...].firstIndex(of: Unit.newline) ?? u.count)
    }

    /// The kind of the block holding the line that starts at `lineStart`.
    private static func kindAt(_ preview: MarkdownLivePreview.Result, _ lineStart: Int) -> MarkdownLivePreview.BlockKind? {
        let blocks = preview.blocks
        guard !blocks.isEmpty else { return nil }
        var (low, high) = (0, blocks.count - 1)
        while low < high {
            let middle = (low + high + 1) / 2
            if blocks[middle].range.location <= lineStart { low = middle } else { high = middle - 1 }
        }
        return blocks[low].kind
    }
}

/// The UTF-16 code units the commands read.
private enum Unit {
    static let tab: UInt16 = 0x09, newline: UInt16 = 0x0A, space: UInt16 = 0x20, zero: UInt16 = 0x30
    static let nine: UInt16 = 0x39, gt: UInt16 = 0x3E, upperX: UInt16 = 0x58, lbracket: UInt16 = 0x5B
    static let rbracket: UInt16 = 0x5D, x: UInt16 = 0x78
}
