namespace EchoDiar.Core.Notes;

/// <summary>The kind of a <see cref="LiveBlock"/>.</summary>
public enum LiveBlockKind
{
    Paragraph,
    /// <summary>ATX (<c>#</c>) or setext (<c>===</c> / <c>---</c> underline) heading, with a level.</summary>
    Heading,
    /// <summary>A quote line, with a depth.</summary>
    Quote,
    /// <summary>A <c>-</c>, <c>*</c> or <c>+</c> list line, with a depth.</summary>
    BulletItem,
    /// <summary>A <c>1.</c> or <c>1)</c> list line, with a depth.</summary>
    OrderedItem,
    /// <summary>A task line as <see cref="Model.Checklist"/> reads it, with a depth and a checked state.</summary>
    TaskItem,
    /// <summary>A fenced or indented code block.</summary>
    CodeBlock,
    TableHeader,
    TableDelimiter,
    TableRow,
    ThematicBreak,
    FootnoteDefinition,
    LinkReferenceDefinition,
    /// <summary>A blank or whitespace-only line.</summary>
    Blank,
}

/// <summary>The kind of a <see cref="LiveSpan"/>.</summary>
public enum LiveSpanKind { Strong, Emphasis, Strikethrough, Code, Link, Autolink, Image, FootnoteReference }

/// <summary>How an editor shows a <see cref="LiveMarker"/>.</summary>
public enum MarkerDisplay
{
    /// <summary>Not drawn off the caret's block, dimmed on it.</summary>
    Hidden,
    /// <summary>Always visible, in the secondary color.</summary>
    Dimmed,
    /// <summary>Drawn as "•" off the caret's block, the raw marker dimmed on it.</summary>
    Bullet,
    /// <summary>The <c>[ ]</c> / <c>[x]</c> box of a task: always visible, accent colored, clickable.</summary>
    Task,
}

/// <summary>
/// A block of lines, from the first character of its first line to the end of its last line (the <c>\n</c> excluded).
/// <see cref="Level"/> is set for headings (1–6), <see cref="Depth"/> (0-based) for quotes and list items,
/// <see cref="Checked"/> for tasks; null elsewhere.
/// </summary>
public sealed record LiveBlock(LiveBlockKind Kind, int Start, int Length, int? Level = null, int? Depth = null, bool? Checked = null);

/// <summary>
/// Styled content (the markers excluded). <see cref="Url"/> is set on links and autolinks only, and only when the
/// destination as written is an absolute http or https URL with a host and no user info.
/// </summary>
public sealed record LiveSpan(LiveSpanKind Kind, int Start, int Length, string? Url = null);

/// <summary>Markdown syntax the editor hides or dims; <see cref="Block"/> is the index of the block that reveals it.</summary>
public sealed record LiveMarker(int Start, int Length, int Block, MarkerDisplay Display);

/// <summary>
/// The blocks, spans and markers of a text, each list sorted by start. Spans nest properly and never cross (an enclosing
/// span comes before the spans inside it); markers never overlap each other.
/// </summary>
public sealed record MarkdownLivePreviewResult(IReadOnlyList<LiveBlock> Blocks, IReadOnlyList<LiveSpan> Spans, IReadOnlyList<LiveMarker> Markers);

/// <summary>
/// The GFM subset the Notes editor styles as the user types (macOS <c>MarkdownLivePreview</c>, the same contract, locked
/// by the shared fixture <c>markdown-live-preview.json</c>, whose notes state the rules in full). Offsets and lengths are
/// UTF-16 code units; the text uses <c>\n</c> line breaks only. It only reads the text: styling never changes what is
/// stored.
/// <para>
/// Blocks are lines: every line belongs to exactly one block, each paragraph, quote and list line is its own block, a
/// setext heading covers its text line and underline, a fenced code block runs from its opening fence to its closing one
/// (or to the end of the text when unclosed), consecutive indented code lines (4+ columns, a tab counting as 4, after a
/// blank line, not inside a list and not starting with a list marker, so a list item indented twice stays a list item)
/// are one block. Table header, delimiter row and each row are separate blocks. List depth is the leading columns / 2,
/// quote depth the number of <c>&gt;</c> - 1.
/// </para>
/// <para>
/// Inline spans never cross a line, and nested spans are properly nested, the way a CommonMark inline parser reads them in
/// one pass: code spans shield their content, brackets are resolved at each <c>]</c> (no link inside a link), and
/// emphasis is resolved inside each link's text and then over the rest, each closing run with the nearest opening run of
/// the same character (a <c>*</c> or <c>~~</c> opens before a non-space and closes after one, a <c>_</c> never opens or
/// closes inside a word). Links and autolinks carry their destination as written only when it is an absolute http or
/// https URL with a host and no user info. The parse is linear in the length of the text; nothing backtracks.
/// </para>
/// </summary>
public static class MarkdownLivePreview
{
    /// <summary>The blocks, spans and markers of <paramref name="text"/>.</summary>
    public static MarkdownLivePreviewResult Parse(string text)
    {
        var parser = new Parser(text);
        parser.Run();
        return new MarkdownLivePreviewResult(parser.Blocks,
            parser.Spans.Select((span, index) => (span, index)).OrderBy(x => x.span.Start).ThenByDescending(x => x.span.Length)
                .ThenBy(x => x.index).Select(x => x.span).ToList(),
            parser.Markers.OrderBy(m => m.Start).ToList());
    }

    /// <summary>
    /// <paramref name="target"/> is an absolute http or https URL with a host and no user info (the same check as
    /// <c>MarkdownParser.WebUrl</c> in EchoDiar.AI, which Core cannot reference).
    /// </summary>
    private static bool IsWebUrl(string target)
    {
        if (!target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!Uri.TryCreate(target, UriKind.Absolute, out var url)) return false;
        if (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps) return false;
        return url.Host.Length > 0 && url.UserInfo.Length == 0;
    }

    private static bool IsAsciiPunctuation(char c) => c is (>= '!' and <= '/') or (>= ':' and <= '@') or (>= '[' and <= '`') or (>= '{' and <= '~');

    private static bool IsAsciiAlphanumeric(char c) => c is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');

    private static bool IsSpace(char c) => c is ' ' or '\t';

    /// <summary>Unicode whitespace; a lone surrogate is not.</summary>
    private static bool IsWhitespace(char c) => c < 0x80 ? c is ' ' or (>= '\t' and <= '\r') : char.IsWhiteSpace(c);

    private static char AsciiLower(char c) => c is >= 'A' and <= 'Z' ? (char)(c + 0x20) : c;

    /// <summary>The closing character of a link title opened by <paramref name="c"/>.</summary>
    private static char? TitleClose(char c) => c switch { '"' or '\'' => c, '(' => ')', _ => null };

    private sealed class Parser(string text)
    {
        public readonly List<LiveBlock> Blocks = [];
        public readonly List<LiveSpan> Spans = [];
        public readonly List<LiveMarker> Markers = [];
        /// <summary>Each line's start and end (before its <c>\n</c>).</summary>
        private readonly List<(int Start, int End)> _lines = Lines(text);

        private static List<(int Start, int End)> Lines(string text)
        {
            List<(int, int)> lines = [];
            var start = 0;
            for (var i = text.IndexOf('\n'); i >= 0; i = text.IndexOf('\n', i + 1))
            {
                lines.Add((start, i));
                start = i + 1;
            }
            lines.Add((start, text.Length));
            return lines;
        }

        // Blocks

        public void Run()
        {
            // A list item came before, with only blank or indented lines since: indented code is a list's content.
            var inList = false;
            for (var i = 0; i < _lines.Count;)
            {
                var (start, end) = _lines[i];
                var indent = Indentation(i);

                if (FenceOpening(i) is { } fence)
                {
                    var close = i + 1;
                    while (close < _lines.Count && !IsFenceClosing(close, fence)) close++;
                    var last = Math.Min(close, _lines.Count - 1);
                    var b = AddBlock(LiveBlockKind.CodeBlock, start, _lines[last].End);
                    Mark(start, end - start, b, MarkerDisplay.Hidden);
                    if (close < _lines.Count) Mark(_lines[close].Start, _lines[close].End - _lines[close].Start, b, MarkerDisplay.Hidden);
                    i = last + 1;
                    inList = false;
                    continue;
                }
                if (IsBlank(i))
                {
                    AddBlock(LiveBlockKind.Blank, start, end);
                    i++;
                    continue;
                }
                if (indent.Columns >= 4 && i > 0 && IsBlank(i - 1) && !inList && !IsListMarker(indent.End, end))
                {
                    var last = i;
                    while (last + 1 < _lines.Count && !IsBlank(last + 1) && Indentation(last + 1).Columns >= 4
                           && !IsListMarker(Indentation(last + 1).End, _lines[last + 1].End))
                        last++;
                    AddBlock(LiveBlockKind.CodeBlock, start, _lines[last].End);
                    i = last + 1;
                    continue;
                }
                var line = i++;
                if (AtxHeading(line) is { } atx)
                {
                    var b = AddBlock(LiveBlockKind.Heading, start, end, level: atx.Level);
                    Mark(indent.End, atx.MarkerEnd - indent.End, b, MarkerDisplay.Hidden);
                    Inline(atx.MarkerEnd, end, b);
                    inList = false;
                }
                else if (IsThematicBreak(line))
                {
                    Mark(start, end - start, AddBlock(LiveBlockKind.ThematicBreak, start, end), MarkerDisplay.Dimmed);
                    inList = false;
                }
                else if (indent.Columns <= 3 && indent.End < end && text[indent.End] == '>')
                {
                    Quote(indent.End, start, end);
                    inList = false;
                }
                else if (ListItem(indent, start, end)) inList = true;
                else if (DefinitionLabel(line, footnote: true) is { } footnoteEnd)
                {
                    var b = AddBlock(LiveBlockKind.FootnoteDefinition, start, end);
                    Mark(indent.End, footnoteEnd - indent.End, b, MarkerDisplay.Dimmed);
                    Inline(footnoteEnd, end, b);
                    inList = false;
                }
                else if (DefinitionLabel(line, footnote: false) is { } labelEnd && IsLinkDefinitionRest(labelEnd, end))
                {
                    Mark(indent.End, labelEnd - indent.End, AddBlock(LiveBlockKind.LinkReferenceDefinition, start, end), MarkerDisplay.Dimmed);
                    inList = false;
                }
                else if (i < _lines.Count && TableCells(line, header: true) is { } columns && TableCells(i, header: false) == columns)
                {
                    i = Table(line);
                    inList = false;
                }
                else if (i < _lines.Count && SetextLevel(i) is { } level)
                {
                    var b = AddBlock(LiveBlockKind.Heading, start, _lines[i].End, level: level);
                    Mark(_lines[i].Start, _lines[i].End - _lines[i].Start, b, MarkerDisplay.Hidden);
                    Inline(start, end, b);
                    i++;
                    inList = false;
                }
                else
                {
                    Inline(start, end, AddBlock(LiveBlockKind.Paragraph, start, end));
                    inList = inList && indent.Columns > 0;
                }
            }
        }

        private int AddBlock(LiveBlockKind kind, int start, int end, int? level = null, int? depth = null, bool? isChecked = null)
        {
            Blocks.Add(new LiveBlock(kind, start, end - start, level, depth, isChecked));
            return Blocks.Count - 1;
        }

        private void Mark(int start, int length, int block, MarkerDisplay display) => Markers.Add(new LiveMarker(start, length, block, display));

        private void AddSpan(LiveSpanKind kind, int start, int end, string? url = null) => Spans.Add(new LiveSpan(kind, start, end - start, url));

        // Line tests

        /// <summary>The leading spaces and tabs of line <paramref name="i"/>: their width in columns (a tab counts 4) and where they end.</summary>
        private (int Columns, int End) Indentation(int i)
        {
            var (j, columns) = (_lines[i].Start, 0);
            for (; j < _lines[i].End && IsSpace(text[j]); j++) columns += text[j] == '\t' ? 4 : 1;
            return (columns, j);
        }

        private bool IsBlank(int i)
        {
            for (var j = _lines[i].Start; j < _lines[i].End; j++)
                if (!IsWhitespace(text[j])) return false;
            return true;
        }

        /// <summary>The end of the run of <paramref name="c"/> starting at <paramref name="j"/>, before <paramref name="end"/>.</summary>
        private int RunEnd(int j, int end, char c)
        {
            while (j < end && text[j] == c) j++;
            return j;
        }

        private int DigitsEnd(int j, int end)
        {
            while (j < end && text[j] is >= '0' and <= '9') j++;
            return j;
        }

        private bool OnlySpaces(int j, int end)
        {
            for (; j < end; j++)
                if (!IsSpace(text[j])) return false;
            return true;
        }

        /// <summary>An opening fence: up to 3 columns, then 3+ backticks or tildes (a backtick fence's info string has no backtick).</summary>
        private (char Char, int Count)? FenceOpening(int i)
        {
            var (columns, p) = Indentation(i);
            var end = _lines[i].End;
            if (columns > 3 || p >= end || text[p] is not ('`' or '~')) return null;
            var c = text[p];
            var run = RunEnd(p, end, c);
            if (run - p < 3) return null;
            if (c == '`' && text.IndexOf('`', run, end - run) >= 0) return null;
            return (c, run - p);
        }

        private bool IsFenceClosing(int i, (char Char, int Count) fence)
        {
            var (columns, p) = Indentation(i);
            if (columns > 3) return false;
            var run = RunEnd(p, _lines[i].End, fence.Char);
            return run - p >= fence.Count && OnlySpaces(run, _lines[i].End);
        }

        /// <summary><c>#</c> to <c>######</c> after up to 3 columns, then a space or the line end: the level and the end of the marker (the <c>#</c>s and one space).</summary>
        private (int Level, int MarkerEnd)? AtxHeading(int i)
        {
            var (columns, p) = Indentation(i);
            var end = _lines[i].End;
            if (columns > 3) return null;
            var run = RunEnd(p, end, '#');
            var level = run - p;
            if (level is < 1 or > 6 || (run < end && text[run] != ' ')) return null;
            return (level, run == end ? run : run + 1);
        }

        /// <summary>3+ of the same <c>-</c>, <c>*</c> or <c>_</c> after up to 3 columns, with only spaces or tabs between and after them.</summary>
        private bool IsThematicBreak(int i)
        {
            var (columns, p) = Indentation(i);
            var end = _lines[i].End;
            if (columns > 3 || p >= end || text[p] is not ('-' or '*' or '_')) return false;
            var count = 0;
            for (var j = p; j < end; j++)
            {
                if (text[j] == text[p]) count++;
                else if (!IsSpace(text[j])) return false;
            }
            return count >= 3;
        }

        /// <summary>
        /// A setext underline (<c>=</c> → 1, <c>-</c> → 2): after up to 3 columns, one run of 3+ <c>=</c> or <c>-</c>, then
        /// spaces only (so a <c>- </c> typed under a line starts a list, not a heading).
        /// </summary>
        private int? SetextLevel(int i)
        {
            var (columns, p) = Indentation(i);
            var end = _lines[i].End;
            if (columns > 3 || p >= end || text[p] is not ('=' or '-')) return null;
            var run = RunEnd(p, end, text[p]);
            if (run - p < 3 || !OnlySpaces(run, end)) return null;
            return text[p] == '=' ? 1 : 2;
        }

        /// <summary>
        /// The end of a definition label <c>[^id]:</c> (<paramref name="footnote"/>, an id without whitespace) or
        /// <c>[label]:</c> (a label with a non-space character, no unescaped bracket, not starting with <c>^</c>), after up
        /// to 3 columns.
        /// </summary>
        private int? DefinitionLabel(int i, bool footnote)
        {
            var (columns, p) = Indentation(i);
            var end = _lines[i].End;
            if (columns > 3 || p + 1 >= end || text[p] != '[' || (text[p + 1] == '^') != footnote) return null;
            var (j, content) = (p + (footnote ? 2 : 1), false);
            while (j < end && text[j] != ']')
            {
                if (text[j] == '[') return null;
                if (IsWhitespace(text[j]))
                {
                    if (footnote) return null;
                }
                else content = true;
                j += text[j] == '\\' && j + 1 < end ? 2 : 1;
            }
            if (!content || j + 1 >= end || text[j] != ']' || text[j + 1] != ':') return null;
            return j + 2;
        }

        /// <summary>After a <c>[label]:</c>: optional spaces, a non-empty destination, then optionally a title, then spaces only.</summary>
        private bool IsLinkDefinitionRest(int j, int end)
        {
            var k = j;
            while (k < end && IsSpace(text[k])) k++;
            var destination = k;
            if (k < end && text[k] == '<')
            {
                k++;
                while (k < end && text[k] is not ('>' or '<')) k++;
                if (k >= end || text[k] != '>') return false;
                k++;
            }
            else
            {
                while (k < end && !IsWhitespace(text[k])) k++;
                if (k == destination) return false;
            }
            var afterDestination = k;
            while (k < end && IsSpace(text[k])) k++;
            if (k == end) return true;
            if (k == afterDestination || TitleClose(text[k]) is not { } close) return false;
            k++;
            while (k < end && text[k] != close) k += text[k] == '\\' ? 2 : 1;
            return k < end && OnlySpaces(k + 1, end);
        }

        // Block bodies

        /// <summary>A quote line: one hidden marker per <c>&gt;</c> with its following space, then the content.</summary>
        private void Quote(int first, int start, int end)
        {
            List<(int Start, int Length)> ranges = [];
            var j = first;
            while (j < end && text[j] == '>')
            {
                var length = j + 1 < end && text[j + 1] == ' ' ? 2 : 1;
                ranges.Add((j, length));
                j += length;
            }
            var b = AddBlock(LiveBlockKind.Quote, start, end, depth: ranges.Count - 1);
            foreach (var (s, length) in ranges) Mark(s, length, b, MarkerDisplay.Hidden);
            Inline(j, end, b);
        }

        /// <summary>
        /// A bullet (<c>-</c>, <c>*</c>, <c>+</c> and a space), task (a bullet, <c>[ ]</c>/<c>[x]</c>/<c>[X]</c>, a space and
        /// text, as <see cref="Model.Checklist"/> reads it) or ordered item (1–9 digits, <c>.</c> or <c>)</c>, a space).
        /// False when the line is none.
        /// </summary>
        private bool ListItem((int Columns, int End) indent, int start, int end)
        {
            var (p, depth) = (indent.End, indent.Columns / 2);
            if (p + 1 >= end) return false;
            if (text[p] is '-' or '*' or '+' && text[p + 1] == ' ')
            {
                if (p + 6 <= end && text[p + 2] == '[' && text[p + 3] is ' ' or 'x' or 'X' && text[p + 4] == ']' && text[p + 5] == ' '
                    && HasNonWhitespace(p + 6, end))
                {
                    var task = AddBlock(LiveBlockKind.TaskItem, start, end, depth: depth, isChecked: text[p + 3] != ' ');
                    Mark(p, 2, task, MarkerDisplay.Hidden);
                    Mark(p + 2, 3, task, MarkerDisplay.Task);
                    Inline(p + 6, end, task);
                }
                else
                {
                    var bullet = AddBlock(LiveBlockKind.BulletItem, start, end, depth: depth);
                    Mark(p, 2, bullet, MarkerDisplay.Bullet);
                    Inline(p + 2, end, bullet);
                }
                return true;
            }
            var digits = DigitsEnd(p, end);
            if (digits - p is < 1 or > 9 || digits + 1 >= end || text[digits] is not ('.' or ')') || text[digits + 1] != ' ') return false;
            Inline(digits + 2, end, AddBlock(LiveBlockKind.OrderedItem, start, end, depth: depth));
            return true;
        }

        private bool HasNonWhitespace(int j, int end)
        {
            for (; j < end; j++)
                if (!IsWhitespace(text[j])) return true;
            return false;
        }

        /// <summary>The unescaped <c>|</c> of line <paramref name="i"/>.</summary>
        private List<int> Pipes(int i)
        {
            List<int> result = [];
            for (var j = _lines[i].Start; j < _lines[i].End; j++)
            {
                if (text[j] == '\\') j++;
                else if (text[j] == '|') result.Add(j);
            }
            return result;
        }

        /// <summary>
        /// Line <paramref name="i"/>'s table layout: its outer pipes (only spaces before the leading one / after the
        /// trailing one), its inner pipes and the cells between them.
        /// </summary>
        private (List<int> Outer, List<int> Inner, List<(int Start, int End)> Cells) TableLayout(int i)
        {
            var inner = Pipes(i);
            List<int> outer = [];
            var (start, end) = _lines[i];
            var (cellStart, cellEnd) = (start, end);
            if (inner.Count > 0 && OnlySpaces(start, inner[0]))
            {
                cellStart = inner[0] + 1;
                outer.Add(inner[0]);
                inner.RemoveAt(0);
            }
            if (inner.Count > 0 && OnlySpaces(inner[^1] + 1, end))
            {
                cellEnd = inner[^1];
                outer.Add(inner[^1]);
                inner.RemoveAt(inner.Count - 1);
            }
            List<(int, int)> cells = [];
            var from = cellStart;
            foreach (var pipe in inner)
            {
                cells.Add((from, pipe));
                from = pipe + 1;
            }
            cells.Add((from, cellEnd));
            return (outer, inner, cells);
        }

        /// <summary>
        /// The cell count of a table header (a line with a pipe) or of a delimiter row (a line with a pipe whose cells are
        /// <c>-</c> runs with an optional <c>:</c> at either end); null when line <paramref name="i"/> is not one.
        /// </summary>
        private int? TableCells(int i, bool header)
        {
            var layout = TableLayout(i);
            if (layout.Outer.Count == 0 && layout.Inner.Count == 0) return null;
            if (!header)
            {
                foreach (var (cellStart, cellEnd) in layout.Cells)
                {
                    var (a, b) = (cellStart, cellEnd);
                    while (a < b && IsSpace(text[a])) a++;
                    while (b > a && IsSpace(text[b - 1])) b--;
                    if (a < b && text[a] == ':') a++;
                    if (b > a && text[b - 1] == ':') b--;
                    if (a >= b) return null;
                    for (var k = a; k < b; k++)
                        if (text[k] != '-') return null;
                }
            }
            return layout.Cells.Count;
        }

        /// <summary>The header at <paramref name="first"/>, the delimiter row and the rows after it, up to a blank line or another block's start; the line after it.</summary>
        private int Table(int first)
        {
            TableLine(first, LiveBlockKind.TableHeader);
            var (start, end) = _lines[first + 1];
            Mark(start, end - start, AddBlock(LiveBlockKind.TableDelimiter, start, end), MarkerDisplay.Dimmed);
            var i = first + 2;
            for (; i < _lines.Count && !IsBlank(i) && !StartsBlock(i); i++) TableLine(i, LiveBlockKind.TableRow);
            return i;
        }

        /// <summary>A header or row: outer pipes hidden, inner pipes dimmed, each cell's content parsed inline.</summary>
        private void TableLine(int i, LiveBlockKind kind)
        {
            var (start, end) = _lines[i];
            var b = AddBlock(kind, start, end);
            var layout = TableLayout(i);
            foreach (var pipe in layout.Outer) Mark(pipe, 1, b, MarkerDisplay.Hidden);
            foreach (var pipe in layout.Inner) Mark(pipe, 1, b, MarkerDisplay.Dimmed);
            foreach (var (cellStart, cellEnd) in layout.Cells) Inline(cellStart, cellEnd, b);
        }

        /// <summary>A line that starts a block other than a paragraph, which ends a table.</summary>
        private bool StartsBlock(int i)
        {
            var (columns, p) = Indentation(i);
            var end = _lines[i].End;
            if (FenceOpening(i) is not null || AtxHeading(i) is not null || IsThematicBreak(i)) return true;
            if (columns <= 3 && p < end && text[p] == '>') return true;
            return IsListMarker(p, end);
        }

        /// <summary>A list marker at <paramref name="p"/> followed by a space: <c>-</c>, <c>*</c> or <c>+</c>, or 1–9 digits and <c>.</c> or <c>)</c>.</summary>
        private bool IsListMarker(int p, int end)
        {
            if (p + 1 < end && text[p] is '-' or '*' or '+' && text[p + 1] == ' ') return true;
            var digits = DigitsEnd(p, end);
            return digits - p is >= 1 and <= 9 && digits + 1 < end && text[digits] is '.' or ')' && text[digits + 1] == ' ';
        }

        // Inline

        /// <summary>An emphasis delimiter run (<c>*</c>, <c>_</c> or <c>~~</c>): its unused characters are <c>Start..Start + Count</c>.</summary>
        private sealed class Delimiter(int start, int count, char c, bool canOpen, bool canClose)
        {
            public int Start = start;
            public int Count = count;
            public readonly char Char = c;
            public readonly bool CanOpen = canOpen;
            public readonly bool CanClose = canClose;
        }

        /// <summary>An unmatched <c>[</c> or <c>![</c>, with the counts of delimiters, spans and markers before it.</summary>
        private readonly record struct Bracket(int Start, bool Image, int Delimiters, int Spans, int Markers, bool Active = true);

        /// <summary>Per-range lookups, built on first use so plain text pays nothing.</summary>
        private sealed class Scope(int lo, int hi)
        {
            public readonly int Lo = lo;
            public readonly int Hi = hi;
            /// <summary>The starts of each length's backtick runs, ascending.</summary>
            public Dictionary<int, List<int>>? BacktickRuns;
            /// <summary>The matching <c>)</c> of each <c>(</c> within one whitespace-free run.</summary>
            public Dictionary<int, int>? ParenMatch;
            /// <summary>The start from which a quoted title is known to have no closing quote, per quote character.</summary>
            public readonly Dictionary<char, int> TitleFails = [];
            /// <summary>For each position from <see cref="Lo"/>, the last whitespace before it (or <c>Lo - 1</c>).</summary>
            public int[]? LastWhitespace;
            /// <summary>
            /// The last run of domain characters scanned: <c>Start..End</c> are all domain characters, and
            /// <c>Complete</c> when <c>End</c> is the run's real end. Candidates inside it reuse it, so the run is scanned once.
            /// </summary>
            public (int Start, int End, bool Complete)? DomainRun;
            /// <summary>The <c>[</c>s below this bracket-stack index are already inactive (a link closed after them).</summary>
            public int InactiveBelow;
        }

        /// <summary>
        /// Parses <paramref name="lo"/>..<paramref name="hi"/> (one line, or a part of one) into spans and markers of block
        /// <paramref name="block"/>, the way a CommonMark inline parser does in one pass: code spans and angle autolinks
        /// first, brackets resolved at each <c>]</c>, emphasis resolved inside each link's text and then over the rest.
        /// </summary>
        private void Inline(int lo, int hi, int block)
        {
            if (lo >= hi) return;
            var scope = new Scope(lo, hi);
            List<Delimiter> delimiters = [];
            List<Bracket> brackets = [];
            for (var i = lo; i < hi;)
            {
                var c = text[i];
                switch (c)
                {
                    case '\\':
                        i += i + 1 < hi && IsAsciiPunctuation(text[i + 1]) ? 2 : 1;
                        break;
                    case '`':
                    {
                        var n = RunEnd(i, hi, '`') - i;
                        if (CodeClose(i + n, n, scope) is { } close)
                        {
                            Mark(i, n, block, MarkerDisplay.Hidden);
                            AddSpan(LiveSpanKind.Code, i + n, close);
                            Mark(close, n, block, MarkerDisplay.Hidden);
                            i = close + n;
                        }
                        else i += n;
                        break;
                    }
                    case '<':
                        if (AngleAutolink(i, hi) is { } angleClose)
                        {
                            Mark(i, 1, block, MarkerDisplay.Hidden);
                            AddSpan(LiveSpanKind.Autolink, i + 1, angleClose, WebUrl(i + 1, angleClose));
                            Mark(angleClose, 1, block, MarkerDisplay.Hidden);
                            i = angleClose + 1;
                        }
                        else i++;
                        break;
                    case '*' or '_' or '~':
                    {
                        var end = RunEnd(i, hi, c);
                        if (c != '~' || end - i == 2)
                        {
                            var before = i > lo ? text[i - 1] : ' ';
                            var after = end < hi ? text[end] : ' ';
                            var canOpen = !IsWhitespace(after);
                            var canClose = !IsWhitespace(before);
                            if (c == '_')
                            {
                                canOpen = canOpen && !char.IsLetterOrDigit(before);
                                canClose = canClose && !char.IsLetterOrDigit(after);
                            }
                            if (canOpen || canClose) delimiters.Add(new Delimiter(i, end - i, c, canOpen, canClose));
                        }
                        i = end;
                        break;
                    }
                    case '[':
                        brackets.Add(new Bracket(i, false, delimiters.Count, Spans.Count, Markers.Count));
                        i++;
                        break;
                    case '!' when i + 1 < hi && text[i + 1] == '[':
                        brackets.Add(new Bracket(i, true, delimiters.Count, Spans.Count, Markers.Count));
                        i += 2;
                        break;
                    case ']':
                        i = CloseBracket(i, block, brackets, delimiters, scope);
                        break;
                    case 'h' or 'H' or 'w' or 'W':
                        if (BareAutolink(i, lo, hi, brackets.Count > 0, scope) is { } autolinkEnd)
                        {
                            var www = c is 'w' or 'W';
                            AddSpan(LiveSpanKind.Autolink, i, autolinkEnd, www ? null : WebUrl(i, autolinkEnd));
                            i = autolinkEnd;
                        }
                        else i++;
                        break;
                    default:
                        i++;
                        break;
                }
            }
            ResolveEmphasis(delimiters, 0, block);
        }

        /// <summary>
        /// At the <c>]</c> at <paramref name="i"/>: a footnote reference, inline link or image, or reference link with the
        /// nearest <c>[</c>; the position to continue from.
        /// </summary>
        private int CloseBracket(int i, int block, List<Bracket> brackets, List<Delimiter> delimiters, Scope scope)
        {
            if (brackets.Count == 0) return i + 1;
            var opener = brackets[^1];
            brackets.RemoveAt(brackets.Count - 1);
            scope.InactiveBelow = Math.Min(scope.InactiveBelow, brackets.Count);
            if (!opener.Active) return i + 1;
            var textStart = opener.Start + (opener.Image ? 2 : 1);
            if (!opener.Image && text[textStart] == '^' && textStart + 1 < i && LastWhitespace(i, scope) <= textStart)
            {
                delimiters.RemoveRange(opener.Delimiters, delimiters.Count - opener.Delimiters);
                Spans.RemoveRange(opener.Spans, Spans.Count - opener.Spans);
                Markers.RemoveRange(opener.Markers, Markers.Count - opener.Markers);
                AddSpan(LiveSpanKind.FootnoteReference, opener.Start, i + 1);
                return i + 1;
            }
            if ((InlineLinkTail(i + 1, scope) ?? ReferenceTail(i + 1, scope.Hi)) is not { } tail) return i + 1;
            ResolveEmphasis(delimiters, opener.Delimiters, block);
            Mark(opener.Start, textStart - opener.Start, block, MarkerDisplay.Hidden);
            AddSpan(opener.Image ? LiveSpanKind.Image : LiveSpanKind.Link, textStart, i, opener.Image ? null : tail.Url);
            Mark(i, tail.End - i, block, MarkerDisplay.Hidden);
            if (!opener.Image)
            {
                // No link inside a link: the [s before this one stay literal. Each is marked once.
                for (var k = scope.InactiveBelow; k < brackets.Count; k++)
                    if (!brackets[k].Image) brackets[k] = brackets[k] with { Active = false };
                scope.InactiveBelow = brackets.Count;
            }
            return tail.End;
        }

        /// <summary>The last whitespace before <paramref name="i"/> in the scope, or <c>Lo - 1</c>; the table is built on first use.</summary>
        private int LastWhitespace(int i, Scope scope)
        {
            if (scope.LastWhitespace is null)
            {
                var table = new int[scope.Hi - scope.Lo + 1];
                table[0] = scope.Lo - 1;
                for (var j = scope.Lo; j < scope.Hi; j++) table[j - scope.Lo + 1] = IsWhitespace(text[j]) ? j : table[j - scope.Lo];
                scope.LastWhitespace = table;
            }
            return scope.LastWhitespace[i - scope.Lo];
        }

        /// <summary>The start of the first backtick run of exactly <paramref name="length"/> at or after <paramref name="from"/>.</summary>
        private int? CodeClose(int from, int length, Scope scope)
        {
            if (scope.BacktickRuns is null)
            {
                Dictionary<int, List<int>> runs = [];
                for (var j = scope.Lo; j < scope.Hi;)
                {
                    if (text[j] != '`')
                    {
                        j++;
                        continue;
                    }
                    var end = RunEnd(j, scope.Hi, '`');
                    if (!runs.TryGetValue(end - j, out var starts)) runs[end - j] = starts = [];
                    starts.Add(j);
                    j = end;
                }
                scope.BacktickRuns = runs;
            }
            if (!scope.BacktickRuns.TryGetValue(length, out var list)) return null;
            var (low, high) = (0, list.Count);
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (list[middle] < from) low = middle + 1;
                else high = middle;
            }
            return low < list.Count ? list[low] : null;
        }

        /// <summary><c>&lt;http://…&gt;</c> or <c>&lt;https://…&gt;</c> with no space, control character or <c>&lt;</c> inside: the position of its <c>&gt;</c>.</summary>
        private int? AngleAutolink(int i, int hi)
        {
            var j = i + 1;
            for (; j < hi && text[j] != '>'; j++)
                if (text[j] == '<' || text[j] < 0x20 || IsWhitespace(text[j])) return null;
            return j < hi && WebPrefix(i + 1, j) is not null ? j : null;
        }

        /// <summary>The length of an ASCII case-insensitive <c>http://</c> or <c>https://</c> at <paramref name="j"/>, before <paramref name="end"/>.</summary>
        private int? WebPrefix(int j, int end) =>
            Matches("https://", j, end) ? 8 : Matches("http://", j, end) ? 7 : null;

        private bool Matches(string prefix, int j, int end)
        {
            if (j + prefix.Length > end) return false;
            for (var k = 0; k < prefix.Length; k++)
                if (AsciiLower(text[j + k]) != prefix[k]) return false;
            return true;
        }

        /// <summary>
        /// A GFM extended autolink at <paramref name="i"/> (<c>http://</c>, <c>https://</c> or <c>www.</c>, ASCII
        /// case-insensitive) after the start of the range, a whitespace or one of <c>*</c>, <c>_</c>, <c>~</c>,
        /// <c>(</c>: a valid domain (segments of letters, digits, <c>_</c> and <c>-</c> separated by <c>.</c>, at least
        /// two, no <c>_</c> in the last two, at most 253 characters), then anything up to a whitespace or <c>&lt;</c> (or
        /// <c>]</c> when <paramref name="inBrackets"/>, so a link still forms around it), without its trailing
        /// punctuation (<c>?!.,:*_~'"</c>, an unmatched <c>)</c>, an <c>&amp;entity;</c>). The end of the link.
        /// </summary>
        private int? BareAutolink(int i, int lo, int hi, bool inBrackets, Scope scope)
        {
            if (i > lo && !IsWhitespace(text[i - 1]) && text[i - 1] is not ('*' or '_' or '~' or '(')) return null;
            if ((WebPrefix(i, hi) ?? (Matches("www.", i, hi) ? 0 : null)) is not { } prefix) return null;
            var domainStart = i + prefix;
            // Scanned at most once per run and only as far as the length cap needs, so a long run of domain characters
            // full of candidates stays linear.
            var run = scope.DomainRun is { } cached && cached.Start <= domainStart && domainStart <= cached.End
                ? cached
                : (Start: domainStart, End: domainStart, Complete: false);
            var limit = Math.Min(hi, domainStart + MaxDomainLength + 1);
            while (!run.Complete && run.End < limit)
            {
                if (text[run.End] is '.' or '_' or '-' || char.IsLetterOrDigit(text[run.End])) run.End++;
                else run.Complete = true;
            }
            if (run.End == hi) run.Complete = true;
            scope.DomainRun = run;
            var domainEnd = run.End;
            if (domainEnd - domainStart > MaxDomainLength || !IsDomain(domainStart, domainEnd)) return null;
            var end = domainEnd;
            var (open, close) = (0, 0);
            for (; end < hi && !IsWhitespace(text[end]) && text[end] != '<' && !(inBrackets && text[end] == ']'); end++)
            {
                if (text[end] == '(') open++;
                else if (text[end] == ')') close++;
            }
            while (end > domainStart)
            {
                var last = text[end - 1];
                if (last is '?' or '!' or '.' or ',' or ':' or '*' or '_' or '~' or '\'' or '"') end--;
                else if (last == ')' && close > open)
                {
                    close--;
                    end--;
                }
                else if (last == ';')
                {
                    var k = end - 2;
                    while (k > domainStart && IsAsciiAlphanumeric(text[k])) k--;
                    if (!(k < end - 2 && text[k] == '&')) break;
                    end = k;
                }
                else break;
            }
            return end > domainStart ? end : null;
        }

        /// <summary>
        /// After a <c>]</c>: <c>(destination "title")</c>, the destination in <c>&lt;…&gt;</c> or raw with balanced
        /// parentheses. The end after the <c>)</c> and the gated destination.
        /// </summary>
        private (int End, string? Url)? InlineLinkTail(int p, Scope scope)
        {
            var hi = scope.Hi;
            if (p >= hi || text[p] != '(') return null;
            var j = p + 1;
            while (j < hi && IsSpace(text[j])) j++;
            int destinationStart, destinationEnd;
            if (j < hi && text[j] == '<')
            {
                var k = j + 1;
                while (k < hi && text[k] is not ('>' or '<')) k += text[k] == '\\' ? 2 : 1;
                if (k >= hi || text[k] != '>') return null;
                (destinationStart, destinationEnd) = (j + 1, k);
                j = k + 1;
            }
            else
            {
                scope.ParenMatch ??= ParenMatches(scope.Lo, hi);
                var k = j;
                while (k < hi)
                {
                    var c = text[k];
                    if (c == '\\' && k + 1 < hi && IsAsciiPunctuation(text[k + 1]))
                    {
                        k += 2;
                        continue;
                    }
                    if (c < 0x20 || IsWhitespace(c) || c == ')') break;
                    if (c == '(')
                    {
                        if (!scope.ParenMatch.TryGetValue(k, out var match)) return null;
                        k = match + 1;
                    }
                    else k++;
                }
                (destinationStart, destinationEnd) = (j, k);
                j = k;
            }
            var afterDestination = j;
            while (j < hi && IsSpace(text[j])) j++;
            if (j < hi && j > afterDestination && TitleClose(text[j]) is { } close)
            {
                var titleStart = j + 1;
                if (scope.TitleFails.TryGetValue(close, out var fails) && titleStart >= fails) return null;
                var k = titleStart;
                while (k < hi && text[k] != close)
                {
                    if (close == ')' && text[k] == '(') return null;
                    k += text[k] == '\\' ? 2 : 1;
                }
                if (k >= hi)
                {
                    if (close != ')') scope.TitleFails[close] = titleStart;
                    return null;
                }
                j = k + 1;
                while (j < hi && IsSpace(text[j])) j++;
            }
            if (j >= hi || text[j] != ')') return null;
            return (j + 1, WebUrl(destinationStart, destinationEnd));
        }

        /// <summary>The matching <c>)</c> of each <c>(</c> in <paramref name="lo"/>..<paramref name="hi"/> that has one in the same whitespace-free run (escapes skipped).</summary>
        private Dictionary<int, int> ParenMatches(int lo, int hi)
        {
            Dictionary<int, int> result = [];
            List<int> open = [];
            for (var j = lo; j < hi; j++)
            {
                var c = text[j];
                if (c == '\\' && j + 1 < hi && IsAsciiPunctuation(text[j + 1]))
                {
                    j++;
                    continue;
                }
                if (c < 0x20 || IsWhitespace(c)) open.Clear();
                else if (c == '(') open.Add(j);
                else if (c == ')' && open.Count > 0)
                {
                    result[open[^1]] = j;
                    open.RemoveAt(open.Count - 1);
                }
            }
            return result;
        }

        /// <summary>After a <c>]</c>: a full <c>[ref]</c> or collapsed <c>[]</c> reference (left unresolved, so no url). The end after its <c>]</c>.</summary>
        private (int End, string? Url)? ReferenceTail(int p, int hi)
        {
            if (p >= hi || text[p] != '[') return null;
            var k = p + 1;
            while (k < hi && text[k] != ']')
            {
                if (text[k] == '[') return null;
                k += text[k] == '\\' ? 2 : 1;
            }
            return k < hi ? (k + 1, null) : null;
        }

        private const int MaxDomainLength = 253;

        /// <summary>
        /// <paramref name="start"/>..<paramref name="end"/> split on <c>.</c> (one trailing empty segment dropped): 2+
        /// segments, none empty, no <c>_</c> in the last two.
        /// </summary>
        private bool IsDomain(int start, int end)
        {
            var (completed, emptyCompleted, length, underscore) = (0, false, 0, false);
            // The underscore flags of the last two completed segments.
            var (olderUnderscore, lastUnderscore) = (false, false);
            for (var j = start; j < end; j++)
            {
                if (text[j] == '.')
                {
                    completed++;
                    if (length == 0) emptyCompleted = true;
                    (olderUnderscore, lastUnderscore) = (lastUnderscore, underscore);
                    (length, underscore) = (0, false);
                }
                else
                {
                    length++;
                    if (text[j] == '_') underscore = true;
                }
            }
            if (emptyCompleted) return false;
            // A trailing "." leaves an empty last segment, which is dropped.
            if (length == 0) return completed >= 2 && !olderUnderscore && !lastUnderscore;
            return completed >= 1 && !lastUnderscore && !underscore;
        }

        /// <summary>
        /// <paramref name="start"/>..<paramref name="end"/> as written, when it is an absolute http or https URL with a
        /// host, no user info and no backslash (URL parsers disagree on what a backslash means).
        /// </summary>
        private string? WebUrl(int start, int end)
        {
            if (start >= end || WebPrefix(start, end) is null || text.IndexOf('\\', start, end - start) >= 0) return null;
            var target = text[start..end];
            return IsWebUrl(target) ? target : null;
        }

        /// <summary>
        /// Matches the delimiters from index <paramref name="from"/> on, closers left to right, each with the nearest opener
        /// of the same character: two characters (strong, or strikethrough for <c>~~</c>) when both runs have two left, else
        /// one (emphasis). Delimiters between a matched pair are dropped. Removes them all from <paramref name="from"/> on.
        /// </summary>
        private void ResolveEmphasis(List<Delimiter> delimiters, int from, int block)
        {
            var count = delimiters.Count;
            if (count - from > 1)
            {
                // A doubly linked list over from..count; -1 ends it.
                var previous = new int[count - from];
                var next = new int[count - from];
                for (var k = 0; k < previous.Length; k++)
                {
                    previous[k] = k == 0 ? -1 : from + k - 1;
                    next[k] = k == next.Length - 1 ? -1 : from + k + 1;
                }
                void Unlink(int k)
                {
                    var (p, n) = (previous[k - from], next[k - from]);
                    if (p != -1) next[p - from] = n;
                    if (n != -1) previous[n - from] = p;
                }
                // Per character, the delimiter at or below which no opener is left.
                Dictionary<char, int> bottom = [];
                var closer = from;
                while (closer != -1)
                {
                    var d = delimiters[closer];
                    if (!d.CanClose || d.Count == 0)
                    {
                        closer = next[closer - from];
                        continue;
                    }
                    var opener = previous[closer - from];
                    var floor = bottom.GetValueOrDefault(d.Char, -1);
                    while (opener != -1 && opener > floor)
                    {
                        var o = delimiters[opener];
                        if (o.Char == d.Char && o.CanOpen && o.Count > 0) break;
                        opener = previous[opener - from];
                    }
                    if (opener == -1 || opener <= floor)
                    {
                        bottom[d.Char] = previous[closer - from];
                        var following = next[closer - from];
                        if (!d.CanOpen) Unlink(closer);
                        closer = following;
                        continue;
                    }
                    var openerRun = delimiters[opener];
                    var used = d.Char == '~' || (openerRun.Count >= 2 && d.Count >= 2) ? 2 : 1;
                    var kind = d.Char == '~' ? LiveSpanKind.Strikethrough : used == 2 ? LiveSpanKind.Strong : LiveSpanKind.Emphasis;
                    var contentStart = openerRun.Start + openerRun.Count;
                    Mark(contentStart - used, used, block, MarkerDisplay.Hidden);
                    AddSpan(kind, contentStart, d.Start);
                    Mark(d.Start, used, block, MarkerDisplay.Hidden);
                    openerRun.Count -= used;
                    d.Start += used;
                    d.Count -= used;
                    next[opener - from] = closer;
                    previous[closer - from] = opener;
                    if (openerRun.Count == 0) Unlink(opener);
                    if (d.Count == 0)
                    {
                        var following = next[closer - from];
                        Unlink(closer);
                        closer = following;
                    }
                }
            }
            delimiters.RemoveRange(from, count - from);
        }
    }
}
