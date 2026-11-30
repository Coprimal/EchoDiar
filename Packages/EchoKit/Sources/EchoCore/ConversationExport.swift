import Foundation

/// Pure exports of one conversation to Markdown, SRT subtitles and a printable HTML document (for PDF). The Windows
/// twin (`ConversationExport.cs`) follows the same rules, so both apps export the same bytes:
/// - Line ends are `\n`; every non-empty export ends with one.
/// - Segments whose text is blank (only spaces, tabs, `\r`, `\n`) are skipped; texts are trimmed of those characters.
/// - Times are floored to whole milliseconds (SRT) or whole seconds (Markdown, HTML); a negative or non-finite time
///   counts as 0.
/// - The header date is `yyyy-MM-dd HH:mm` (Gregorian, POSIX locale) in the given time zone.
/// - The summary is the newest summary's Markdown; with a checked set its task lines are marked from that set
///   (`Checklist.marked`), without one it is written as is. A blank summary is left out.
/// - Markdown only: the notes, trimmed, are written as is; blank notes are left out. Moments are the bookmarks in the
///   given order, `- [mm:ss] label` (`[h:mm:ss]` from one hour on) or `- [mm:ss]` without a label (nil or blank),
///   the label on one line (each `\r\n`, `\r`, `\n`, U+2028 and U+2029 a space), then trimmed. No bookmarks, no
///   section.
///
/// The section headings ("Summary", "Notes", "Moments", "Transcript") are fixed English for now, not localized. Later
/// sections go into `sections` in `markdown` and `body` in `html`, after the summary.
public enum ConversationExport {
    // MARK: - Markdown

    /// `# <title>`, the date, `## Summary`, `## Notes` and `## Moments` (each when there is one) and `## Transcript`,
    /// as `[mm:ss] Name: text` lines (`[h:mm:ss]` from one hour on), separated by blank lines.
    public static func markdown(title: String, createdAt: Date, segments: [Transcript.Segment],
                                name: (String) -> String, summary: String?, checked: Set<Int>?,
                                notes: String = "", bookmarks: [Bookmark] = [],
                                timeZone: TimeZone = .current) -> String {
        var sections = ["# \(title)", date(createdAt, in: timeZone)]
        if let summary = summaryText(summary, checked: checked) {
            sections.append("## Summary\n\n\(summary)")
        }
        let notes = trimmed(notes)
        if !notes.isEmpty {
            sections.append("## Notes\n\n\(notes)")
        }
        let moments = bookmarks.map { bookmark in
            let label = trimmed(oneLine(bookmark.label ?? ""))
            return "- [\(clock(bookmark.time))]" + (label.isEmpty ? "" : " \(label)")
        }
        if !moments.isEmpty {
            sections.append("## Moments\n\n" + moments.joined(separator: "\n"))
        }
        let lines = spoken(segments).map { "[\(clock($0.start))] \(name($0.speaker)): \($0.text)" }
        if !lines.isEmpty {
            sections.append("## Transcript\n\n" + lines.joined(separator: "\n"))
        }
        return sections.joined(separator: "\n\n") + "\n"
    }

    // MARK: - SRT

    /// Numbered cues from 1: the number, `HH:MM:SS,mmm --> HH:MM:SS,mmm`, `Name: text`, with a blank line between
    /// cues. Empty when no segment has text.
    public static func srt(segments: [Transcript.Segment], name: (String) -> String) -> String {
        let cues = spoken(segments).enumerated().map { index, segment in
            "\(index + 1)\n\(srtTime(segment.start)) --> \(srtTime(segment.end))\n\(name(segment.speaker)): \(segment.text)"
        }
        return cues.isEmpty ? "" : cues.joined(separator: "\n\n") + "\n"
    }

    // MARK: - HTML

    /// A full HTML document with an inline style and no script or external resource: the title, the date, the summary
    /// (rendered by `summaryHTML`) and the transcript as paragraphs with the time and name in `<strong>`. Every text
    /// is escaped.
    public static func html(title: String, createdAt: Date, segments: [Transcript.Segment],
                            name: (String) -> String, summary: String?, checked: Set<Int>?,
                            timeZone: TimeZone = .current) -> String {
        var body = ["<h1>\(escaped(title))</h1>", "<p class=\"date\">\(escaped(date(createdAt, in: timeZone)))</p>"]
        if let summary = summaryText(summary, checked: checked) {
            body.append("<h2>Summary</h2>")
            body.append(contentsOf: summaryHTML(summary))
        }
        let lines = spoken(segments).map {
            "<p><strong>[\(clock($0.start))] \(escaped(name($0.speaker))):</strong> \(escaped($0.text))</p>"
        }
        if !lines.isEmpty {
            body.append("<h2>Transcript</h2>")
            body.append(contentsOf: lines)
        }
        let head = ["<!doctype html>", "<html>", "<head>", "<meta charset=\"utf-8\">",
                    "<title>\(escaped(title))</title>", "<style>"] + style + ["</style>", "</head>", "<body>"]
        return (head + body + ["</body>", "</html>"]).joined(separator: "\n") + "\n"
    }

    private static let style = [
        "body { font-family: -apple-system, \"Segoe UI\", system-ui, sans-serif; font-size: 11pt; line-height: 1.5; color: #1d1d1f; max-width: 48em; margin: 0 auto; padding: 2em; }",
        "h1 { font-size: 20pt; margin: 0 0 0.25em; }",
        "h2 { font-size: 15pt; margin: 1.5em 0 0.5em; }",
        "h3 { font-size: 13pt; margin: 1.2em 0 0.4em; }",
        "h4, h5 { font-size: 11pt; margin: 1em 0 0.3em; }",
        ".date { color: #6e6e73; margin: 0; }",
        "ul { padding-left: 1.4em; }",
        "li.task { list-style: none; margin-left: -1.2em; }",
    ]

    /// A tiny, safe Markdown renderer: task lines (by `Checklist`) as ☐/☑ items, bullets `-`/`*`/`+` (flat), `#`..`###`
    /// headings (as `h3`..`h5`, under the document's `h1`/`h2`), and paragraphs of the other lines joined by a space.
    /// Inline Markdown (links, emphasis) stays as escaped text, so model text never becomes a link or markup.
    private static func summaryHTML(_ markdown: String) -> [String] {
        var html: [String] = []
        var paragraph: [String] = []
        var inList = false
        func closeParagraph() {
            if !paragraph.isEmpty { html.append("<p>\(escaped(paragraph.joined(separator: " ")))</p>") }
            paragraph = []
        }
        func closeList() {
            if inList { html.append("</ul>") }
            inList = false
        }
        func item(_ content: String) {
            closeParagraph()
            if !inList { html.append("<ul>") }
            inList = true
            html.append(content)
        }
        for line in lines(markdown) {
            let text = trimmed(line)
            if text.isEmpty {
                closeParagraph()
                closeList()
            } else if let task = Checklist.tasks(in: line).first {
                item("<li class=\"task\">\(task.checked ? "☑" : "☐") \(escaped(trimmed(task.text)))</li>")
            } else if let (level, heading) = heading(line) {
                closeParagraph()
                closeList()
                html.append("<h\(level + 2)>\(escaped(heading))</h\(level + 2)>")
            } else if let bullet = bullet(line) {
                item("<li>\(escaped(bullet))</li>")
            } else {
                closeList()
                paragraph.append(text)
            }
        }
        closeParagraph()
        closeList()
        return html
    }

    /// 1 to 3 `#` at the start of the line, then a space: the level and the trimmed text after the space.
    private static func heading(_ line: String) -> (Int, String)? {
        let scalars = Array(line.unicodeScalars)
        let level = scalars.prefix { $0 == "#" }.count
        guard (1...3).contains(level), scalars.count > level, scalars[level] == " " else { return nil }
        return (level, trimmed(string(scalars[(level + 1)...])))
    }

    /// Optional leading spaces or tabs, `-`, `*` or `+`, then a space: the trimmed text after the space.
    private static func bullet(_ line: String) -> String? {
        let scalars = Array(line.unicodeScalars).drop { $0 == " " || $0 == "\t" }
        guard scalars.count >= 2, "-*+".unicodeScalars.contains(scalars[scalars.startIndex]),
              scalars[scalars.startIndex + 1] == " " else { return nil }
        return trimmed(string(scalars.dropFirst(2)))
    }

    /// The lines of `text`, split on the line separators `Checklist` splits on (`\r\n` gives an empty line between).
    private static func lines(_ text: String) -> [String] {
        text.unicodeScalars.split(omittingEmptySubsequences: false) { lineSeparators.contains($0) }
            .map { String(String.UnicodeScalarView($0)) }
    }

    private static let lineSeparators: Set<Unicode.Scalar> = ["\n", "\r", "\u{2028}", "\u{2029}", "\u{85}"]

    /// `& < > " '` as entities; everything else as is.
    private static func escaped(_ text: String) -> String {
        var result = String.UnicodeScalarView()
        for scalar in text.unicodeScalars {
            switch scalar {
            case "&": result.append(contentsOf: "&amp;".unicodeScalars)
            case "<": result.append(contentsOf: "&lt;".unicodeScalars)
            case ">": result.append(contentsOf: "&gt;".unicodeScalars)
            case "\"": result.append(contentsOf: "&quot;".unicodeScalars)
            case "'": result.append(contentsOf: "&#39;".unicodeScalars)
            default: result.append(scalar)
            }
        }
        return String(result)
    }

    // MARK: - Shared

    /// The summary marked from `checked` (when given) and trimmed, or nil when it is missing or blank.
    private static func summaryText(_ summary: String?, checked: Set<Int>?) -> String? {
        guard let summary else { return nil }
        let text = trimmed(checked.map { Checklist.marked(summary, checked: $0) } ?? summary)
        return text.isEmpty ? nil : text
    }

    /// The segments with text, their text trimmed.
    private static func spoken(_ segments: [Transcript.Segment]) -> [Transcript.Segment] {
        segments.compactMap { segment in
            var segment = segment
            segment.text = trimmed(segment.text)
            return segment.text.isEmpty ? nil : segment
        }
    }

    private static let blanks: Set<Unicode.Scalar> = [" ", "\t", "\r", "\n"]

    /// `text` without leading and trailing spaces, tabs, `\r` and `\n` (the same set on Windows).
    private static func trimmed(_ text: String) -> String {
        let scalars = Array(text.unicodeScalars)
        guard let first = scalars.firstIndex(where: { !blanks.contains($0) }),
              let last = scalars.lastIndex(where: { !blanks.contains($0) }) else { return "" }
        return string(scalars[first...last])
    }

    private static let lineBreaks: Set<Unicode.Scalar> = ["\r", "\n", "\u{2028}", "\u{2029}"]

    /// `text` with each line break (`\r\n`, `\r`, `\n`, U+2028, U+2029) turned into one space (the same on Windows).
    private static func oneLine(_ text: String) -> String {
        var scalars = String.UnicodeScalarView()
        var afterCR = false
        for scalar in text.unicodeScalars {
            if !(scalar == "\n" && afterCR) { scalars.append(lineBreaks.contains(scalar) ? " " : scalar) }
            afterCR = scalar == "\r"
        }
        return String(scalars)
    }

    private static func string(_ scalars: ArraySlice<Unicode.Scalar>) -> String {
        String(String.UnicodeScalarView(scalars))
    }

    private static func date(_ date: Date, in timeZone: TimeZone) -> String {
        let formatter = DateFormatter()
        formatter.calendar = Calendar(identifier: .gregorian)
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.timeZone = timeZone
        formatter.dateFormat = "yyyy-MM-dd HH:mm"
        return formatter.string(from: date)
    }

    /// Whole milliseconds, floored; a negative or non-finite time is 0, and times are capped at 10^9 seconds.
    private static func milliseconds(_ seconds: Double) -> Int {
        guard seconds.isFinite else { return 0 }
        return Int((min(max(seconds, 0), 1e9) * 1000).rounded(.down))
    }

    /// `mm:ss`, or `h:mm:ss` from one hour on, floored to whole seconds.
    private static func clock(_ seconds: Double) -> String {
        let total = milliseconds(seconds) / 1000
        let (hours, minutes, secs) = (total / 3600, total / 60 % 60, total % 60)
        let tail = "\(padded(minutes, 2)):\(padded(secs, 2))"
        return hours > 0 ? "\(hours):\(tail)" : tail
    }

    /// `HH:MM:SS,mmm`, floored to whole milliseconds; hours go past 99 when they must.
    private static func srtTime(_ seconds: Double) -> String {
        let ms = milliseconds(seconds)
        let total = ms / 1000
        return "\(padded(total / 3600, 2)):\(padded(total / 60 % 60, 2)):\(padded(total % 60, 2)),\(padded(ms % 1000, 3))"
    }

    private static func padded(_ number: Int, _ width: Int) -> String {
        let digits = String(number)
        return String(repeating: "0", count: max(0, width - digits.count)) + digits
    }
}
