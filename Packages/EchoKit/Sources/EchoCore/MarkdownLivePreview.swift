import Foundation

/// Parses the notes' Markdown for a live-preview editor: the blocks the text is made of, the styled inline spans and
/// the Markdown markers the editor hides or dims. The text itself is never changed. Every offset is in UTF-16 code
/// units, as `NSString` counts them, and the Windows twin (`MarkdownLivePreview.cs`) follows the same contract, fixed
/// by the shared fixture `windows/tests/EchoDiar.Tests/Fixtures/markdown-live-preview.json` (its `notes` state the
/// rules in full).
///
/// A GFM subset, one line at a time: each line is its own block, except a setext heading (its text line and
/// underline) and a code block (fenced from its opening to its closing fence, or to the end of the text when it is
/// never closed; indented: consecutive lines of 4+ columns, a tab counting 4, after a blank line, not inside a list
/// and not starting with a list marker, so a list item indented twice stays a list item). Table header, delimiter row and each row are separate blocks. List depth is the leading columns / 2, quote
/// depth the number of `>` - 1. Inline spans never cross a line: code spans shield their content, emphasis follows
/// simplified flanking rules (a `*` or `~~` opens before a non-space and closes after one, a `_` never opens or
/// closes inside a word), and nested spans are properly nested, never crossing. Links and autolinks carry their
/// destination as written only when it is an absolute http or https URL with a host and no user info. The parse is
/// linear in the length of the text for ordinary input; nothing backtracks.
public enum MarkdownLivePreview {
    public struct Result: Equatable, Sendable {
        /// Every line exactly once, sorted by start.
        public var blocks: [Block]
        /// Sorted by start, an enclosing span before the spans inside it.
        public var spans: [Span]
        /// Sorted by start, never overlapping.
        public var markers: [Marker]
    }

    public enum BlockKind: String, Sendable {
        case paragraph, heading, quote, bulletItem, orderedItem, taskItem, codeBlock, tableHeader, tableDelimiter,
             tableRow, thematicBreak, footnoteDefinition, linkReferenceDefinition, blank
    }

    /// A block and its reveal range: from the first character of its first line to the end of its last line, the
    /// line break excluded.
    public struct Block: Equatable, Sendable {
        public var kind: BlockKind
        public var range: NSRange
        /// Headings only: 1–6.
        public var level: Int?
        /// Quotes and list items only, 0-based and not capped (editors style at most 6 levels).
        public var depth: Int?
        /// Task items only.
        public var checked: Bool?
    }

    public enum SpanKind: String, Sendable {
        case strong, emphasis, strikethrough, code, link, autolink, image, footnoteReference
    }

    /// Styled content: the text between the markers (a footnote reference covers its whole `[^id]`).
    public struct Span: Equatable, Sendable {
        public var kind: SpanKind
        public var range: NSRange
        /// Links and autolinks only: the destination exactly as written, when it is an absolute http or https URL
        /// with a host and no user info; nil otherwise (a `www.` autolink included). The only link an editor opens.
        public var url: String?
    }

    public enum MarkerDisplay: String, Sendable {
        /// Not drawn unless the caret's block is the marker's block.
        case hidden
        /// Always drawn, in a secondary color.
        case dimmed
        /// A list bullet: drawn as "•" off the caret's block, as a dimmed raw marker on it.
        case bullet
        /// A task box `[ ]` / `[x]`: always drawn, accent-colored and clickable.
        case task
    }

    /// Markdown syntax the editor hides or dims; `block` is the index of the block that reveals it.
    public struct Marker: Equatable, Sendable {
        public var range: NSRange
        public var block: Int
        public var display: MarkerDisplay
    }

    public static func parse(_ text: String) -> Result {
        var parser = Parser(Array(text.utf16))
        parser.parseBlocks()
        return parser.result()
    }
}

// MARK: - Blocks

private struct Parser {
    typealias Preview = MarkdownLivePreview

    let u: [UInt16]
    /// Each line's start and end (before its `\n`).
    let lines: [(start: Int, end: Int)]
    var blocks: [Preview.Block] = []
    var spans: [Preview.Span] = []
    var markers: [Preview.Marker] = []

    init(_ u: [UInt16]) {
        self.u = u
        var lines: [(start: Int, end: Int)] = []
        var start = 0
        for (i, c) in u.enumerated() where c == Ch.newline {
            lines.append((start, i))
            start = i + 1
        }
        lines.append((start, u.count))
        self.lines = lines
    }

    func result() -> Preview.Result {
        let spans = spans.enumerated().sorted {
            ($0.element.range.location, -$0.element.range.length, $0.offset)
                < ($1.element.range.location, -$1.element.range.length, $1.offset)
        }.map(\.element)
        return Preview.Result(blocks: blocks, spans: spans,
                              markers: markers.sorted { $0.range.location < $1.range.location })
    }

    mutating func parseBlocks() {
        var i = 0
        // A list item came before, with only blank or indented lines since: indented code is a list's content.
        var inList = false
        while i < lines.count {
            let (start, end) = lines[i]
            let indent = indentation(i)

            if let fence = fenceOpening(i) {
                var close = i + 1
                while close < lines.count, !isFenceClosing(close, fence) { close += 1 }
                let last = min(close, lines.count - 1)
                let b = addBlock(.codeBlock, start, lines[last].end)
                mark(start, end - start, b, .hidden)
                if close < lines.count { mark(lines[close].start, lines[close].end - lines[close].start, b, .hidden) }
                i = last + 1
                inList = false
                continue
            }
            if isBlank(i) {
                addBlock(.blank, start, end)
                i += 1
                continue
            }
            if indent.columns >= 4, i > 0, isBlank(i - 1), !inList, !isListMarker(indent.end, end) {
                var last = i
                while last + 1 < lines.count, !isBlank(last + 1), indentation(last + 1).columns >= 4,
                      !isListMarker(indentation(last + 1).end, lines[last + 1].end) { last += 1 }
                addBlock(.codeBlock, start, lines[last].end)
                i = last + 1
                continue
            }
            i += 1
            if let (level, markerEnd) = atxHeading(i - 1) {
                let b = addBlock(.heading, start, end, level: level)
                mark(indent.end, markerEnd - indent.end, b, .hidden)
                inline(markerEnd, end, b)
                inList = false
            } else if isThematicBreak(i - 1) {
                mark(start, end - start, addBlock(.thematicBreak, start, end), .dimmed)
                inList = false
            } else if indent.columns <= 3, indent.end < end, u[indent.end] == Ch.gt {
                quote(indent.end, start, end)
                inList = false
            } else if listItem(indent, start, end) {
                inList = true
            } else if let labelEnd = definitionLabel(i - 1, footnote: true) {
                let b = addBlock(.footnoteDefinition, start, end)
                mark(indent.end, labelEnd - indent.end, b, .dimmed)
                inline(labelEnd, end, b)
                inList = false
            } else if let labelEnd = definitionLabel(i - 1, footnote: false), isLinkDefinitionRest(labelEnd, end) {
                mark(indent.end, labelEnd - indent.end, addBlock(.linkReferenceDefinition, start, end), .dimmed)
                inList = false
            } else if i < lines.count, let columns = tableCells(i - 1, header: true),
                      tableCells(i, header: false) == columns {
                table(from: i - 1, &i)
                inList = false
            } else if i < lines.count, let level = setextLevel(i) {
                let b = addBlock(.heading, start, lines[i].end, level: level)
                mark(lines[i].start, lines[i].end - lines[i].start, b, .hidden)
                inline(start, end, b)
                i += 1
                inList = false
            } else {
                inline(start, end, addBlock(.paragraph, start, end))
                inList = inList && indent.columns > 0
            }
        }
    }

    @discardableResult
    mutating func addBlock(_ kind: Preview.BlockKind, _ start: Int, _ end: Int, level: Int? = nil, depth: Int? = nil,
                           checked: Bool? = nil) -> Int {
        blocks.append(Preview.Block(kind: kind, range: NSRange(location: start, length: end - start), level: level,
                                    depth: depth, checked: checked))
        return blocks.count - 1
    }

    mutating func mark(_ start: Int, _ length: Int, _ block: Int, _ display: Preview.MarkerDisplay) {
        markers.append(Preview.Marker(range: NSRange(location: start, length: length), block: block, display: display))
    }

    mutating func span(_ kind: Preview.SpanKind, _ start: Int, _ end: Int, url: String? = nil) {
        spans.append(Preview.Span(kind: kind, range: NSRange(location: start, length: end - start), url: url))
    }

    // MARK: Line tests

    /// The leading spaces and tabs of line `i`: their width in columns (a tab counts 4) and where they end.
    func indentation(_ i: Int) -> (columns: Int, end: Int) {
        var j = lines[i].start, columns = 0
        while j < lines[i].end, u[j] == Ch.space || u[j] == Ch.tab {
            columns += u[j] == Ch.tab ? 4 : 1
            j += 1
        }
        return (columns, j)
    }

    func isBlank(_ i: Int) -> Bool {
        (lines[i].start..<lines[i].end).allSatisfy { Ch.isWhitespace(u[$0]) }
    }

    /// The end of the run of `c` starting at `j`, before `end`.
    func runEnd(_ j: Int, _ end: Int, _ c: UInt16) -> Int {
        var k = j
        while k < end, u[k] == c { k += 1 }
        return k
    }

    func onlySpaces(_ j: Int, _ end: Int) -> Bool {
        (j..<max(j, end)).allSatisfy { u[$0] == Ch.space || u[$0] == Ch.tab }
    }

    /// An opening fence: up to 3 columns of indentation, then 3+ backticks or tildes (a backtick fence's info string
    /// has no backtick).
    func fenceOpening(_ i: Int) -> (char: UInt16, count: Int)? {
        let indent = indentation(i), end = lines[i].end
        guard indent.columns <= 3, indent.end < end, u[indent.end] == Ch.backtick || u[indent.end] == Ch.tilde
        else { return nil }
        let c = u[indent.end], run = runEnd(indent.end, end, c)
        guard run - indent.end >= 3 else { return nil }
        if c == Ch.backtick, (run..<end).contains(where: { u[$0] == Ch.backtick }) { return nil }
        return (c, run - indent.end)
    }

    func isFenceClosing(_ i: Int, _ fence: (char: UInt16, count: Int)) -> Bool {
        let indent = indentation(i), end = lines[i].end
        guard indent.columns <= 3 else { return false }
        let run = runEnd(indent.end, end, fence.char)
        return run - indent.end >= fence.count && onlySpaces(run, end)
    }

    /// `#` to `######` after up to 3 columns, followed by a space or the end of the line: the level and the end of
    /// the marker (the `#`s and one space).
    func atxHeading(_ i: Int) -> (level: Int, markerEnd: Int)? {
        let indent = indentation(i), end = lines[i].end
        guard indent.columns <= 3 else { return nil }
        let run = runEnd(indent.end, end, Ch.hash), level = run - indent.end
        guard (1...6).contains(level), run == end || u[run] == Ch.space else { return nil }
        return (level, run == end ? run : run + 1)
    }

    /// 3+ of the same `-`, `*` or `_` after up to 3 columns, with only spaces or tabs between and after them.
    func isThematicBreak(_ i: Int) -> Bool {
        let indent = indentation(i), end = lines[i].end
        guard indent.columns <= 3, indent.end < end, [Ch.dash, Ch.star, Ch.underscore].contains(u[indent.end])
        else { return false }
        let c = u[indent.end]
        var count = 0
        for j in indent.end..<end {
            if u[j] == c { count += 1 } else if u[j] != Ch.space, u[j] != Ch.tab { return false }
        }
        return count >= 3
    }

    /// A setext underline (`=` → 1, `-` → 2): after up to 3 columns, one run of 3+ `=` or `-`, then spaces only (so
    /// a `- ` typed under a line starts a list, not a heading).
    func setextLevel(_ i: Int) -> Int? {
        let indent = indentation(i), end = lines[i].end
        guard indent.columns <= 3, indent.end < end, u[indent.end] == Ch.equals || u[indent.end] == Ch.dash
        else { return nil }
        let run = runEnd(indent.end, end, u[indent.end])
        guard run - indent.end >= 3, onlySpaces(run, end) else { return nil }
        return u[indent.end] == Ch.equals ? 1 : 2
    }

    /// The end of a definition label `[^id]:` (`footnote`, id without whitespace) or `[label]:` (a label with a
    /// non-space character, no unescaped bracket, not starting with `^`), after up to 3 columns.
    func definitionLabel(_ i: Int, footnote: Bool) -> Int? {
        let indent = indentation(i), end = lines[i].end
        guard indent.columns <= 3, indent.end + 1 < end, u[indent.end] == Ch.lbracket,
              (u[indent.end + 1] == Ch.caret) == footnote else { return nil }
        var j = indent.end + (footnote ? 2 : 1), content = false
        while j < end, u[j] != Ch.rbracket {
            if u[j] == Ch.lbracket { return nil }
            if Ch.isWhitespace(u[j]) {
                if footnote { return nil }
            } else {
                content = true
            }
            j += u[j] == Ch.backslash && j + 1 < end ? 2 : 1
        }
        guard content, j + 1 < end, u[j] == Ch.rbracket, u[j + 1] == Ch.colon else { return nil }
        return j + 2
    }

    /// After a `[label]:`: optional spaces, a non-empty destination, then optionally a title, then spaces only.
    func isLinkDefinitionRest(_ j: Int, _ end: Int) -> Bool {
        var k = j
        while k < end, Ch.isSpace(u[k]) { k += 1 }
        let destination = k
        if k < end, u[k] == Ch.lt {
            k += 1
            while k < end, u[k] != Ch.gt, u[k] != Ch.lt { k += 1 }
            guard k < end, u[k] == Ch.gt else { return false }
            k += 1
        } else {
            while k < end, !Ch.isWhitespace(u[k]) { k += 1 }
            guard k > destination else { return false }
        }
        let afterDestination = k
        while k < end, Ch.isSpace(u[k]) { k += 1 }
        if k == end { return true }
        guard k > afterDestination, let close = Ch.titleClose(u[k]) else { return false }
        k += 1
        while k < end, u[k] != close { k += u[k] == Ch.backslash ? 2 : 1 }
        return k < end && onlySpaces(k + 1, end)
    }

    // MARK: Block bodies

    /// A quote line: one hidden marker per `>` with its following space, then the content.
    mutating func quote(_ first: Int, _ start: Int, _ end: Int) {
        var ranges: [(Int, Int)] = [], j = first
        while j < end, u[j] == Ch.gt {
            let length = j + 1 < end && u[j + 1] == Ch.space ? 2 : 1
            ranges.append((j, length))
            j += length
        }
        let b = addBlock(.quote, start, end, depth: ranges.count - 1)
        for (s, length) in ranges { mark(s, length, b, .hidden) }
        inline(j, end, b)
    }

    /// A bullet (`-`, `*`, `+` and a space), task (a bullet, `[ ]`/`[x]`/`[X]`, a space and text, as
    /// `Checklist.tasks` reads it) or ordered item (1–9 digits, `.` or `)`, a space). False when the line is none.
    mutating func listItem(_ indent: (columns: Int, end: Int), _ start: Int, _ end: Int) -> Bool {
        let p = indent.end, depth = indent.columns / 2
        guard p + 1 < end else { return false }
        if [Ch.dash, Ch.star, Ch.plus].contains(u[p]), u[p + 1] == Ch.space {
            if p + 6 <= end, u[p + 2] == Ch.lbracket, [Ch.space, Ch.x, Ch.upperX].contains(u[p + 3]),
               u[p + 4] == Ch.rbracket, u[p + 5] == Ch.space,
               (p + 6..<end).contains(where: { !Ch.isWhitespace(u[$0]) }) {
                let b = addBlock(.taskItem, start, end, depth: depth, checked: u[p + 3] != Ch.space)
                mark(p, 2, b, .hidden)
                mark(p + 2, 3, b, .task)
                inline(p + 6, end, b)
            } else {
                let b = addBlock(.bulletItem, start, end, depth: depth)
                mark(p, 2, b, .bullet)
                inline(p + 2, end, b)
            }
            return true
        }
        let digits = runEnd(p, end, Ch.zero, through: Ch.nine)
        guard (1...9).contains(digits - p), digits + 1 < end, u[digits] == Ch.dot || u[digits] == Ch.rparen,
              u[digits + 1] == Ch.space else { return false }
        inline(digits + 2, end, addBlock(.orderedItem, start, end, depth: depth))
        return true
    }

    func runEnd(_ j: Int, _ end: Int, _ low: UInt16, through high: UInt16) -> Int {
        var k = j
        while k < end, (low...high).contains(u[k]) { k += 1 }
        return k
    }

    /// The unescaped `|` of line `i`.
    func pipes(_ i: Int) -> [Int] {
        var result: [Int] = [], j = lines[i].start
        while j < lines[i].end {
            if u[j] == Ch.backslash { j += 2; continue }
            if u[j] == Ch.pipe { result.append(j) }
            j += 1
        }
        return result
    }

    /// Line `i`'s table layout: its outer pipes (only spaces before the leading one / after the trailing one), its
    /// inner pipes and the cells between them.
    func tableLayout(_ i: Int) -> (outer: [Int], inner: [Int], cells: [(start: Int, end: Int)]) {
        var inner = pipes(i), outer: [Int] = []
        let (start, end) = lines[i]
        var cellStart = start, cellEnd = end
        if let first = inner.first, onlySpaces(start, first) {
            outer.append(inner.removeFirst())
            cellStart = first + 1
        }
        if let last = inner.last, onlySpaces(last + 1, end) {
            outer.append(inner.removeLast())
            cellEnd = last
        }
        let cells = zip([cellStart] + inner.map { $0 + 1 }, inner + [cellEnd]).map { (start: $0, end: $1) }
        return (outer, inner, cells)
    }

    /// The cell count of a table header (a line with a pipe) or of a delimiter row (a line with a pipe whose cells
    /// are `-` runs with an optional `:` at either end); nil when line `i` is not one.
    func tableCells(_ i: Int, header: Bool) -> Int? {
        let layout = tableLayout(i)
        guard !(layout.outer.isEmpty && layout.inner.isEmpty) else { return nil }
        if !header {
            for cell in layout.cells {
                var a = cell.start, b = cell.end
                while a < b, Ch.isSpace(u[a]) { a += 1 }
                while b > a, Ch.isSpace(u[b - 1]) { b -= 1 }
                if a < b, u[a] == Ch.colon { a += 1 }
                if b > a, u[b - 1] == Ch.colon { b -= 1 }
                guard a < b, (a..<b).allSatisfy({ u[$0] == Ch.dash }) else { return nil }
            }
        }
        return layout.cells.count
    }

    /// The header at `first`, the delimiter row and the rows after it, up to a blank line or another block's start.
    mutating func table(from first: Int, _ i: inout Int) {
        tableLine(first, .tableHeader)
        let (start, end) = lines[first + 1]
        mark(start, end - start, addBlock(.tableDelimiter, start, end), .dimmed)
        i = first + 2
        while i < lines.count, !isBlank(i), !startsBlock(i) {
            tableLine(i, .tableRow)
            i += 1
        }
    }

    /// A header or row: outer pipes hidden, inner pipes dimmed, each cell's content parsed inline.
    mutating func tableLine(_ i: Int, _ kind: Preview.BlockKind) {
        let (start, end) = lines[i]
        let b = addBlock(kind, start, end)
        let layout = tableLayout(i)
        for p in layout.outer { mark(p, 1, b, .hidden) }
        for p in layout.inner { mark(p, 1, b, .dimmed) }
        for cell in layout.cells { inline(cell.start, cell.end, b) }
    }

    /// A line that starts a block other than a paragraph, which ends a table.
    func startsBlock(_ i: Int) -> Bool {
        let indent = indentation(i), end = lines[i].end
        if fenceOpening(i) != nil || atxHeading(i) != nil || isThematicBreak(i) { return true }
        if indent.columns <= 3, indent.end < end, u[indent.end] == Ch.gt { return true }
        return isListMarker(indent.end, end)
    }

    /// A list marker at `p` followed by a space: `-`, `*` or `+`, or 1–9 digits and `.` or `)`.
    func isListMarker(_ p: Int, _ end: Int) -> Bool {
        if p + 1 < end, [Ch.dash, Ch.star, Ch.plus].contains(u[p]), u[p + 1] == Ch.space { return true }
        let digits = runEnd(p, end, Ch.zero, through: Ch.nine)
        return (1...9).contains(digits - p) && digits + 1 < end && (u[digits] == Ch.dot || u[digits] == Ch.rparen)
            && u[digits + 1] == Ch.space
    }
}

// MARK: - Inlines

private extension Parser {
    /// An emphasis delimiter run (`*`, `_` or `~~`): its unused characters are `start..<start + count`.
    struct Delimiter {
        var start: Int
        var count: Int
        let char: UInt16
        let canOpen: Bool
        let canClose: Bool
    }

    /// An unmatched `[` or `![`, with the counts of delimiters, spans and markers before it.
    struct Bracket {
        let start: Int
        let image: Bool
        let delimiters: Int
        let spans: Int
        let markers: Int
        var active = true
    }

    /// Per-scope lookups, built on first use so plain text pays nothing.
    struct Scope {
        let lo: Int
        let hi: Int
        /// The starts of each length's backtick runs, ascending.
        var backtickRuns: [Int: [Int]]?
        /// The matching `)` of each `(` within one whitespace-free run.
        var parenMatch: [Int: Int]?
        /// The start from which a quoted title is known to have no closing quote, per quote character.
        var titleFails: [UInt16: Int] = [:]
        /// For each position from `lo`, the last whitespace before it (or `lo - 1`).
        var lastWhitespace: [Int]?
        /// The last run of domain characters scanned: `start..<end` are all domain characters, and `complete` when
        /// `end` is the run's real end. Candidates inside it reuse it, so the run is scanned once.
        var domainRun: (start: Int, end: Int, complete: Bool)?
    }

    /// Parses `lo..<hi` (one line, or a part of one) into spans and markers of block `block`, the way a CommonMark
    /// inline parser does in one pass: code spans and angle autolinks first, brackets resolved at each `]`, emphasis
    /// resolved inside each link's text and then over the rest.
    mutating func inline(_ lo: Int, _ hi: Int, _ block: Int) {
        guard lo < hi else { return }
        var scope = Scope(lo: lo, hi: hi)
        var delimiters: [Delimiter] = []
        var brackets: [Bracket] = []
        // The `[`s below this index are already inactive (a link closed after them).
        var inactiveBelow = 0
        var i = lo
        while i < hi {
            let c = u[i]
            switch c {
            case Ch.backslash:
                i += i + 1 < hi && Ch.isASCIIPunctuation(u[i + 1]) ? 2 : 1
            case Ch.backtick:
                let n = runEnd(i, hi, Ch.backtick) - i
                if let close = codeClose(after: i + n, length: n, &scope) {
                    mark(i, n, block, .hidden)
                    span(.code, i + n, close)
                    mark(close, n, block, .hidden)
                    i = close + n
                } else {
                    i += n
                }
            case Ch.lt:
                if let close = angleAutolink(i, hi) {
                    mark(i, 1, block, .hidden)
                    span(.autolink, i + 1, close, url: webURL(i + 1, close))
                    mark(close, 1, block, .hidden)
                    i = close + 1
                } else {
                    i += 1
                }
            case Ch.star, Ch.underscore, Ch.tilde:
                let end = runEnd(i, hi, c)
                if c != Ch.tilde || end - i == 2 {
                    let before = i > lo ? u[i - 1] : Ch.space, after = end < hi ? u[end] : Ch.space
                    var canOpen = !Ch.isWhitespace(after), canClose = !Ch.isWhitespace(before)
                    if c == Ch.underscore {
                        canOpen = canOpen && !Ch.isLetterOrDigit(before)
                        canClose = canClose && !Ch.isLetterOrDigit(after)
                    }
                    if canOpen || canClose {
                        delimiters.append(Delimiter(start: i, count: end - i, char: c, canOpen: canOpen,
                                                    canClose: canClose))
                    }
                }
                i = end
            case Ch.lbracket:
                brackets.append(Bracket(start: i, image: false, delimiters: delimiters.count, spans: spans.count,
                                        markers: markers.count))
                i += 1
            case Ch.bang where i + 1 < hi && u[i + 1] == Ch.lbracket:
                brackets.append(Bracket(start: i, image: true, delimiters: delimiters.count, spans: spans.count,
                                        markers: markers.count))
                i += 2
            case Ch.rbracket:
                i = closeBracket(i, block, &brackets, &inactiveBelow, &delimiters, &scope)
            case Ch.lowerH, Ch.upperH, Ch.lowerW, Ch.upperW:
                if let end = bareAutolink(i, lo, hi, inBrackets: !brackets.isEmpty, &scope) {
                    let www = u[i] == Ch.lowerW || u[i] == Ch.upperW
                    span(.autolink, i, end, url: www ? nil : webURL(i, end))
                    i = end
                } else {
                    i += 1
                }
            default:
                i += 1
            }
        }
        resolveEmphasis(&delimiters, from: 0, block)
    }

    /// At the `]` at `i`: a footnote reference, inline link or image, or reference link with the nearest `[`; the
    /// position to continue from.
    mutating func closeBracket(_ i: Int, _ block: Int, _ brackets: inout [Bracket], _ inactiveBelow: inout Int,
                               _ delimiters: inout [Delimiter], _ scope: inout Scope) -> Int {
        guard let opener = brackets.popLast() else { return i + 1 }
        inactiveBelow = min(inactiveBelow, brackets.count)
        guard opener.active else { return i + 1 }
        let textStart = opener.start + (opener.image ? 2 : 1)
        if !opener.image, u[textStart] == Ch.caret, textStart + 1 < i, lastWhitespace(before: i, &scope) <= textStart {
            delimiters.removeSubrange(opener.delimiters...)
            spans.removeSubrange(opener.spans...)
            markers.removeSubrange(opener.markers...)
            span(.footnoteReference, opener.start, i + 1)
            return i + 1
        }
        guard let (end, url) = inlineLinkTail(i + 1, &scope) ?? referenceTail(i + 1, scope.hi) else { return i + 1 }
        resolveEmphasis(&delimiters, from: opener.delimiters, block)
        mark(opener.start, textStart - opener.start, block, .hidden)
        span(opener.image ? .image : .link, textStart, i, url: opener.image ? nil : url)
        mark(i, end - i, block, .hidden)
        if !opener.image {
            // No link inside a link: the `[`s before this one stay literal. Each is marked once.
            for k in inactiveBelow..<brackets.count where !brackets[k].image { brackets[k].active = false }
            inactiveBelow = brackets.count
        }
        return end
    }

    /// The last whitespace before `i` in the scope, or `scope.lo - 1`; the table is built on first use.
    func lastWhitespace(before i: Int, _ scope: inout Scope) -> Int {
        if scope.lastWhitespace == nil {
            var table = [Int](repeating: scope.lo - 1, count: scope.hi - scope.lo + 1)
            for j in scope.lo..<scope.hi {
                table[j - scope.lo + 1] = Ch.isWhitespace(u[j]) ? j : table[j - scope.lo]
            }
            scope.lastWhitespace = table
        }
        return scope.lastWhitespace![i - scope.lo]
    }

    /// The start of the first backtick run of exactly `length` at or after `from`.
    func codeClose(after from: Int, length: Int, _ scope: inout Scope) -> Int? {
        if scope.backtickRuns == nil {
            var runs: [Int: [Int]] = [:], j = scope.lo
            while j < scope.hi {
                guard u[j] == Ch.backtick else { j += 1; continue }
                let end = runEnd(j, scope.hi, Ch.backtick)
                runs[end - j, default: []].append(j)
                j = end
            }
            scope.backtickRuns = runs
        }
        guard let starts = scope.backtickRuns?[length] else { return nil }
        var low = 0, high = starts.count
        while low < high {
            let mid = (low + high) / 2
            if starts[mid] < from { low = mid + 1 } else { high = mid }
        }
        return low < starts.count ? starts[low] : nil
    }

    /// `<http://…>` or `<https://…>` with no space, control character or `<` inside: the position of its `>`.
    func angleAutolink(_ i: Int, _ hi: Int) -> Int? {
        var j = i + 1
        while j < hi, u[j] != Ch.gt {
            if u[j] == Ch.lt || u[j] < 0x20 || Ch.isWhitespace(u[j]) { return nil }
            j += 1
        }
        guard j < hi, hasWebPrefix(i + 1, j) != nil else { return nil }
        return j
    }

    /// The length of a case-insensitive `http://` or `https://` at `j`, before `end`.
    func hasWebPrefix(_ j: Int, _ end: Int) -> Int? {
        for prefix in ["https://", "http://"] where matches(prefix, at: j, before: end) { return prefix.utf16.count }
        return nil
    }

    func matches(_ prefix: String, at j: Int, before end: Int) -> Bool {
        let p = Array(prefix.utf16)
        guard j + p.count <= end else { return false }
        return p.indices.allSatisfy { Ch.asciiLower(u[j + $0]) == p[$0] }
    }

    /// A GFM extended autolink at `i` (`http://`, `https://` or `www.`, case-insensitive) after the start of the
    /// scope, a whitespace or one of `*`, `_`, `~`, `(`: a valid domain (segments of letters, digits, `_` and `-`
    /// separated by `.`, at least two, no `_` in the last two, at most 253 characters), then anything up to a
    /// whitespace or `<` (or `]` when `inBrackets`, so a link still forms around it), without its trailing
    /// punctuation (`?!.,:*_~'"`, an unmatched `)`, an `&entity;`). The end of the link.
    func bareAutolink(_ i: Int, _ lo: Int, _ hi: Int, inBrackets: Bool, _ scope: inout Scope) -> Int? {
        if i > lo {
            let before = u[i - 1]
            guard Ch.isWhitespace(before) || [Ch.star, Ch.underscore, Ch.tilde, Ch.lparen].contains(before)
            else { return nil }
        }
        guard let prefix = hasWebPrefix(i, hi) ?? (matches("www.", at: i, before: hi) ? 0 : nil) else { return nil }
        let domainStart = i + prefix
        // Scanned at most once per run and only as far as the length cap needs, so a long run of domain characters
        // full of candidates stays linear.
        var run = scope.domainRun.flatMap { $0.start <= domainStart && domainStart <= $0.end ? $0 : nil }
            ?? (start: domainStart, end: domainStart, complete: false)
        let limit = min(hi, domainStart + Self.maxDomainLength + 1)
        while !run.complete, run.end < limit {
            let c = u[run.end]
            if c == Ch.dot || c == Ch.underscore || c == Ch.dash || Ch.isLetterOrDigit(c) {
                run.end += 1
            } else {
                run.complete = true
            }
        }
        if run.end == hi { run.complete = true }
        scope.domainRun = run
        let domainEnd = run.end
        guard domainEnd - domainStart <= Self.maxDomainLength, isDomain(domainStart, domainEnd) else { return nil }
        var end = domainEnd
        var open = 0, close = 0
        while end < hi, !Ch.isWhitespace(u[end]), u[end] != Ch.lt, !(inBrackets && u[end] == Ch.rbracket) {
            if u[end] == Ch.lparen { open += 1 } else if u[end] == Ch.rparen { close += 1 }
            end += 1
        }
        trimming: while end > domainStart {
            let last = u[end - 1]
            switch last {
            case Ch.question, Ch.bang, Ch.dot, Ch.comma, Ch.colon, Ch.star, Ch.underscore, Ch.tilde, Ch.apostrophe,
                 Ch.quote:
                end -= 1
            case Ch.rparen where close > open:
                close -= 1
                end -= 1
            case Ch.semicolon:
                var k = end - 2
                while k > domainStart, Ch.isASCIIAlphanumeric(u[k]) { k -= 1 }
                guard k < end - 2, u[k] == Ch.amp else { break trimming }
                end = k
            default:
                break trimming
            }
        }
        return end > domainStart ? end : nil
    }

    static let maxDomainLength = 253

    /// `start..<end` split on `.` (one trailing empty segment dropped): 2+ segments, none empty, no `_` in the last
    /// two.
    func isDomain(_ start: Int, _ end: Int) -> Bool {
        var completed = 0, emptyCompleted = false, length = 0, underscore = false
        // The underscore flags of the last two completed segments.
        var olderUnderscore = false, lastUnderscore = false
        for j in start..<end {
            if u[j] == Ch.dot {
                completed += 1
                if length == 0 { emptyCompleted = true }
                olderUnderscore = lastUnderscore
                lastUnderscore = underscore
                length = 0
                underscore = false
            } else {
                length += 1
                if u[j] == Ch.underscore { underscore = true }
            }
        }
        if emptyCompleted { return false }
        // A trailing `.` leaves an empty last segment, which is dropped.
        if length == 0 { return completed >= 2 && !olderUnderscore && !lastUnderscore }
        return completed >= 1 && !lastUnderscore && !underscore
    }

    /// After a `]`: `(destination "title")`, the destination in `<…>` or raw with balanced parentheses. The end of
    /// the `)` and the gated destination.
    func inlineLinkTail(_ p: Int, _ scope: inout Scope) -> (Int, String?)? {
        let hi = scope.hi
        guard p < hi, u[p] == Ch.lparen else { return nil }
        var j = p + 1
        while j < hi, Ch.isSpace(u[j]) { j += 1 }
        let destination: (Int, Int)
        if j < hi, u[j] == Ch.lt {
            var k = j + 1
            while k < hi, u[k] != Ch.gt, u[k] != Ch.lt { k += u[k] == Ch.backslash ? 2 : 1 }
            guard k < hi, u[k] == Ch.gt else { return nil }
            destination = (j + 1, k)
            j = k + 1
        } else {
            if scope.parenMatch == nil { scope.parenMatch = parenMatches(scope.lo, hi) }
            var k = j
            while k < hi {
                let c = u[k]
                if c == Ch.backslash, k + 1 < hi, Ch.isASCIIPunctuation(u[k + 1]) { k += 2; continue }
                if c < 0x20 || Ch.isWhitespace(c) || c == Ch.rparen { break }
                if c == Ch.lparen {
                    guard let match = scope.parenMatch?[k] else { return nil }
                    k = match + 1
                } else {
                    k += 1
                }
            }
            destination = (j, k)
            j = k
        }
        let afterDestination = j
        while j < hi, Ch.isSpace(u[j]) { j += 1 }
        if j < hi, j > afterDestination, let close = Ch.titleClose(u[j]) {
            let titleStart = j + 1
            if let fails = scope.titleFails[close], titleStart >= fails { return nil }
            var k = titleStart
            while k < hi, u[k] != close {
                if close == Ch.rparen, u[k] == Ch.lparen { return nil }
                k += u[k] == Ch.backslash ? 2 : 1
            }
            guard k < hi else {
                if close != Ch.rparen { scope.titleFails[close] = titleStart }
                return nil
            }
            j = k + 1
            while j < hi, Ch.isSpace(u[j]) { j += 1 }
        }
        guard j < hi, u[j] == Ch.rparen else { return nil }
        return (j + 1, webURL(destination.0, destination.1))
    }

    /// The matching `)` of each `(` in `lo..<hi` that has one in the same whitespace-free run (escapes skipped).
    func parenMatches(_ lo: Int, _ hi: Int) -> [Int: Int] {
        var result: [Int: Int] = [:], open: [Int] = [], j = lo
        while j < hi {
            let c = u[j]
            if c == Ch.backslash, j + 1 < hi, Ch.isASCIIPunctuation(u[j + 1]) {
                j += 2
                continue
            }
            if c < 0x20 || Ch.isWhitespace(c) {
                open.removeAll()
            } else if c == Ch.lparen {
                open.append(j)
            } else if c == Ch.rparen, let o = open.popLast() {
                result[o] = j
            }
            j += 1
        }
        return result
    }

    /// After a `]`: a full `[ref]` or collapsed `[]` reference (left unresolved, so no url). The end of its `]`.
    func referenceTail(_ p: Int, _ hi: Int) -> (Int, String?)? {
        guard p < hi, u[p] == Ch.lbracket else { return nil }
        var k = p + 1
        while k < hi, u[k] != Ch.rbracket {
            if u[k] == Ch.lbracket { return nil }
            k += u[k] == Ch.backslash ? 2 : 1
        }
        guard k < hi else { return nil }
        return (k + 1, nil)
    }

    /// `start..<end` as written, when it is an absolute http or https URL with a host, no user info and no backslash
    /// (URL parsers disagree on what a backslash means).
    func webURL(_ start: Int, _ end: Int) -> String? {
        guard start < end, hasWebPrefix(start, end) != nil, !u[start..<end].contains(Ch.backslash) else { return nil }
        let text = String(decoding: u[start..<end], as: UTF16.self)
        guard let url = URL(string: text), ["http", "https"].contains(url.scheme?.lowercased() ?? ""),
              let host = url.host(percentEncoded: true), !host.isEmpty,
              (url.user(percentEncoded: true) ?? "").isEmpty, (url.password(percentEncoded: true) ?? "").isEmpty
        else { return nil }
        return text
    }

    /// Matches the delimiters from index `from` on, closers left to right, each with the nearest opener of the same
    /// character: two characters (strong, or strikethrough for `~~`) when both runs have two left, else one
    /// (emphasis). Delimiters between a matched pair are dropped. Removes `from...` when done.
    mutating func resolveEmphasis(_ delimiters: inout [Delimiter], from: Int, _ block: Int) {
        let count = delimiters.count
        guard count - from > 1 else {
            delimiters.removeSubrange(from...)
            return
        }
        // A doubly linked list over `from..<count`; -1 ends it.
        var previous = Array(from - 1..<count - 1), next = Array(from + 1...count)
        previous[0] = -1
        next[count - from - 1] = -1
        func unlink(_ k: Int) {
            let p = previous[k - from], n = next[k - from]
            if p != -1 { next[p - from] = n }
            if n != -1 { previous[n - from] = p }
        }
        // Per character, the delimiter at or below which no opener is left.
        var bottom: [UInt16: Int] = [:]
        var closer = from
        while closer != -1 {
            let d = delimiters[closer]
            guard d.canClose, d.count > 0 else {
                closer = next[closer - from]
                continue
            }
            var opener = previous[closer - from]
            let floor = bottom[d.char] ?? -1
            while opener != -1, opener > floor {
                let o = delimiters[opener]
                if o.char == d.char, o.canOpen, o.count > 0 { break }
                opener = previous[opener - from]
            }
            guard opener != -1, opener > floor else {
                bottom[d.char] = previous[closer - from]
                let following = next[closer - from]
                if !d.canOpen { unlink(closer) }
                closer = following
                continue
            }
            let used = d.char == Ch.tilde || (delimiters[opener].count >= 2 && d.count >= 2) ? 2 : 1
            let kind: MarkdownLivePreview.SpanKind = d.char == Ch.tilde ? .strikethrough : used == 2 ? .strong : .emphasis
            let contentStart = delimiters[opener].start + delimiters[opener].count
            mark(contentStart - used, used, block, .hidden)
            span(kind, contentStart, d.start)
            mark(d.start, used, block, .hidden)
            delimiters[opener].count -= used
            delimiters[closer].start += used
            delimiters[closer].count -= used
            next[opener - from] = closer
            previous[closer - from] = opener
            if delimiters[opener].count == 0 { unlink(opener) }
            if delimiters[closer].count == 0 {
                let following = next[closer - from]
                unlink(closer)
                closer = following
            }
        }
        delimiters.removeSubrange(from...)
    }
}

// MARK: - Characters

/// UTF-16 code units and their classes. A surrogate is neither whitespace nor a letter or digit.
private enum Ch {
    static let tab: UInt16 = 0x09, newline: UInt16 = 0x0A, space: UInt16 = 0x20, bang: UInt16 = 0x21
    static let quote: UInt16 = 0x22, hash: UInt16 = 0x23, amp: UInt16 = 0x26, apostrophe: UInt16 = 0x27
    static let lparen: UInt16 = 0x28, rparen: UInt16 = 0x29, star: UInt16 = 0x2A, plus: UInt16 = 0x2B
    static let comma: UInt16 = 0x2C, dash: UInt16 = 0x2D, dot: UInt16 = 0x2E, zero: UInt16 = 0x30
    static let nine: UInt16 = 0x39, colon: UInt16 = 0x3A, semicolon: UInt16 = 0x3B, lt: UInt16 = 0x3C
    static let equals: UInt16 = 0x3D, gt: UInt16 = 0x3E, question: UInt16 = 0x3F, upperH: UInt16 = 0x48
    static let upperW: UInt16 = 0x57, upperX: UInt16 = 0x58, lbracket: UInt16 = 0x5B, backslash: UInt16 = 0x5C
    static let rbracket: UInt16 = 0x5D, caret: UInt16 = 0x5E, underscore: UInt16 = 0x5F, backtick: UInt16 = 0x60
    static let lowerH: UInt16 = 0x68, lowerW: UInt16 = 0x77, x: UInt16 = 0x78, pipe: UInt16 = 0x7C
    static let tilde: UInt16 = 0x7E

    static func isSpace(_ c: UInt16) -> Bool { c == space || c == tab }

    static func isWhitespace(_ c: UInt16) -> Bool {
        if c < 0x80 { return c == space || (0x09...0x0D).contains(c) }
        return Unicode.Scalar(c)?.properties.isWhitespace ?? false
    }

    static func isLetterOrDigit(_ c: UInt16) -> Bool {
        if c < 0x80 { return isASCIIAlphanumeric(c) }
        guard let scalar = Unicode.Scalar(c) else { return false }
        switch scalar.properties.generalCategory {
        case .uppercaseLetter, .lowercaseLetter, .titlecaseLetter, .modifierLetter, .otherLetter, .decimalNumber:
            return true
        default:
            return false
        }
    }

    static func isASCIIAlphanumeric(_ c: UInt16) -> Bool {
        (0x30...0x39).contains(c) || (0x41...0x5A).contains(c) || (0x61...0x7A).contains(c)
    }

    static func isASCIIPunctuation(_ c: UInt16) -> Bool {
        (0x21...0x2F).contains(c) || (0x3A...0x40).contains(c) || (0x5B...0x60).contains(c) || (0x7B...0x7E).contains(c)
    }

    static func asciiLower(_ c: UInt16) -> UInt16 { (0x41...0x5A).contains(c) ? c + 0x20 : c }

    /// The closing character of a link title opened by `c`.
    static func titleClose(_ c: UInt16) -> UInt16? {
        switch c {
        case quote, apostrophe: c
        case lparen: rparen
        default: nil
        }
    }
}
