using System.Text;

namespace EchoDiar.Core.Notes;

/// <summary>
/// One edit to the notes text: replace <see cref="Length"/> characters at <see cref="Start"/> of the original text with
/// <see cref="Replacement"/>, then select <see cref="SelectionLength"/> characters at <see cref="SelectionStart"/> of the
/// new text. Offsets are UTF-16 code units.
/// </summary>
public sealed record NotesEdit(int Start, int Length, string Replacement, int SelectionStart, int SelectionLength);

/// <summary>
/// The Notes editor's commands (macOS <c>NotesEditing</c>, the same contract, locked by the shared fixture
/// <c>markdown-live-preview.json</c>): the only code that writes text the user didn't type. Each takes the text and the
/// selection and returns one edit, or null when it doesn't apply and the editor keeps its default behaviour. Lines are
/// read as <see cref="MarkdownLivePreview"/> reads them, so nothing applies inside a code block.
/// </summary>
public static class NotesEditing
{
    /// <summary>
    /// Enter with a caret after the marker of a list, task or quote line: a new line with the same indent and marker (the
    /// next number for an ordered item, an unchecked box for a task, <c>&gt; </c> per quote level). On an item with no
    /// text, the line's marker and indent are removed instead, leaving an empty line. Null with a selection, with the
    /// caret before the item's content (before the box's end, for a task), and on other lines.
    /// </summary>
    public static NotesEdit? Enter(string text, int selStart, int selLength)
    {
        if (!IsValid(text, selStart, selLength) || selLength != 0) return null;
        var (start, end) = LineAt(text, selStart);
        if (KindAt(MarkdownLivePreview.Parse(text), start) is not { } kind) return null;
        var p = start;
        while (p < end && text[p] is ' ' or '\t') p++;
        var indent = text[start..p];
        string continuation;
        int content;
        if (kind == LiveBlockKind.Quote)
        {
            var depth = 0;
            for (content = p; content < end && text[content] == '>'; depth++)
                content += content + 1 < end && text[content + 1] == ' ' ? 2 : 1;
            continuation = indent + string.Concat(Enumerable.Repeat("> ", depth));
        }
        else if (kind == LiveBlockKind.OrderedItem)
        {
            var digits = p;
            while (char.IsAsciiDigit(text[digits])) digits++;
            continuation = indent + (long.Parse(text.AsSpan(p, digits - p)) + 1) + text[digits] + " ";
            content = digits + 2;
        }
        else if (kind is LiveBlockKind.BulletItem or LiveBlockKind.TaskItem)
        {
            content = p + 2;
            var task = content + 3 <= end && text[content] == '[' && text[content + 1] is ' ' or 'x' or 'X' && text[content + 2] == ']'
                && (content + 3 == end || text[content + 3] == ' ');
            if (task) content = Math.Min(content + 4, end);
            continuation = indent + text[p] + (task ? " [ ] " : " ");
        }
        else return null;
        if (selStart < content) return null;
        if (text.AsSpan(content, end - content).IsWhiteSpace()) return new NotesEdit(start, end - start, "", start, 0);
        var inserted = "\n" + continuation;
        return new NotesEdit(selStart, 0, inserted, selStart + inserted.Length, 0);
    }

    /// <summary>
    /// Tab on list or task lines: one indent level more at the start of each list line the selection touches (a tab
    /// when the line's indent has one, else 2 spaces). Null when no such line is touched.
    /// </summary>
    public static NotesEdit? Tab(string text, int selStart, int selLength) => Indent(text, selStart, selLength, deeper: true);

    /// <summary>
    /// Shift-Tab on list or task lines: one indent level less (a leading tab, or up to 2 leading spaces) on each list line
    /// the selection touches. Null when no list line is touched or none has an indent to remove.
    /// </summary>
    public static NotesEdit? ShiftTab(string text, int selStart, int selLength) => Indent(text, selStart, selLength, deeper: false);

    /// <summary>
    /// Wraps the selection in <paramref name="marker"/> (<c>**</c>, <c>*</c> or <c>`</c>), or unwraps it when it is
    /// already wrapped by exactly that marker, just outside or just inside the selection (a longer run of the marker's
    /// character, as <c>**</c> around an italic toggle, is not that marker). An empty selection gets the pair with the
    /// caret between, or loses an empty pair around the caret. The selection stays on the same text. Leading and
    /// trailing spaces and tabs of the selection (a double-click takes a word with its trailing space) stay outside the
    /// markers; an all-space selection acts as an empty one at its start.
    /// </summary>
    public static NotesEdit? ToggleWrap(string text, int selStart, int selLength, string marker)
    {
        if (!IsValid(text, selStart, selLength) || marker.Length == 0) return null;
        var (start, end) = (selStart, selStart + selLength);
        while (start < end && text[start] is ' ' or '\t') start++;
        while (end > start && text[end - 1] is ' ' or '\t') end--;
        if (start == end) end = start = selStart;
        (selStart, selLength) = (start, end - start);
        var (m, c) = (marker.Length, marker[0]);
        if (selStart >= m && end + m <= text.Length && Has(text, selStart - m, marker) && Has(text, end, marker)
            && (selStart - m == 0 || text[selStart - m - 1] != c) && (end + m == text.Length || text[end + m] != c))
            return new NotesEdit(selStart - m, selLength + 2 * m, text.Substring(selStart, selLength), selStart - m, selLength);
        if (selLength >= 2 * m && Has(text, selStart, marker) && Has(text, end - m, marker)
            && (selLength == 2 * m || (text[selStart + m] != c && text[end - m - 1] != c)))
            return new NotesEdit(selStart, selLength, text.Substring(selStart + m, selLength - 2 * m), selStart, selLength - 2 * m);
        return new NotesEdit(selStart, selLength, marker + text.Substring(selStart, selLength) + marker, selStart + m, selLength);
    }

    /// <summary>
    /// Flips the box of the task line whose <c>[ ]</c> / <c>[x]</c> / <c>[X]</c> holds offset <paramref name="at"/>:
    /// <c>[ ]</c> becomes <c>[x]</c>, a checked box becomes <c>[ ]</c>. The selection is kept. Null elsewhere.
    /// </summary>
    public static NotesEdit? ToggleTask(string text, int at, int selStart, int selLength)
    {
        if (!IsValid(text, selStart, selLength) || at < 0 || at > text.Length) return null;
        var (start, _) = LineAt(text, at);
        if (KindAt(MarkdownLivePreview.Parse(text), start) != LiveBlockKind.TaskItem) return null;
        var box = start;
        while (text[box] is ' ' or '\t') box++;
        box += 2;
        if (at < box || at >= box + 3) return null;
        return new NotesEdit(box, 3, text[box + 1] == ' ' ? "[x]" : "[ ]", selStart, selLength);
    }

    private static NotesEdit? Indent(string text, int selStart, int selLength, bool deeper)
    {
        if (!IsValid(text, selStart, selLength)) return null;
        var preview = MarkdownLivePreview.Parse(text);
        var selEnd = selStart + selLength;
        var (first, _) = LineAt(text, selStart);
        var (last, _) = LineAt(text, selLength > 0 && selEnd > first && text[selEnd - 1] == '\n' ? selEnd - 1 : selEnd);
        // Each change: (position, characters removed, text inserted), in order.
        List<(int At, int Removed, string Inserted)> changes = [];
        for (var line = first; line <= last; line = text.IndexOf('\n', line) + 1)
        {
            if (KindAt(preview, line) is LiveBlockKind.BulletItem or LiveBlockKind.OrderedItem or LiveBlockKind.TaskItem)
            {
                var indentEnd = line;
                while (text[indentEnd] is ' ' or '\t') indentEnd++;
                if (deeper) changes.Add((line, 0, text.AsSpan(line, indentEnd - line).Contains('\t') ? "\t" : "  "));
                else if (indentEnd > line)
                    changes.Add((line, text[line] == '\t' ? 1 : indentEnd - line >= 2 && text[line + 1] == ' ' ? 2 : 1, ""));
            }
            if (line == last) break;
        }
        if (changes.Count == 0) return null;
        var (from, to) = (changes[0].At, changes[^1].At + changes[^1].Removed);
        var replacement = new StringBuilder();
        var position = from;
        foreach (var (at, removed, inserted) in changes)
        {
            replacement.Append(text, position, at - position).Append(inserted);
            position = at + removed;
        }
        var newStart = Map(selStart, changes);
        return new NotesEdit(from, to - from, replacement.ToString(), newStart, Map(selEnd, changes) - newStart);
    }

    /// <summary>Where <paramref name="offset"/> of the original text is after <paramref name="changes"/>.</summary>
    private static int Map(int offset, List<(int At, int Removed, string Inserted)> changes)
    {
        var shift = 0;
        foreach (var (at, removed, inserted) in changes)
        {
            if (offset < at) break;
            if (offset < at + removed) return at + shift;
            shift += inserted.Length - removed;
        }
        return offset + shift;
    }

    private static bool IsValid(string text, int selStart, int selLength) =>
        selStart >= 0 && selLength >= 0 && selStart + selLength <= text.Length;

    private static bool Has(string text, int at, string marker) => string.CompareOrdinal(text, at, marker, 0, marker.Length) == 0;

    /// <summary>The start and end (before its <c>\n</c>) of the line holding <paramref name="offset"/>.</summary>
    private static (int Start, int End) LineAt(string text, int offset)
    {
        var start = offset == 0 ? 0 : text.LastIndexOf('\n', offset - 1) + 1;
        var end = text.IndexOf('\n', offset);
        return (start, end < 0 ? text.Length : end);
    }

    /// <summary>The kind of the block holding the line that starts at <paramref name="lineStart"/>.</summary>
    private static LiveBlockKind? KindAt(MarkdownLivePreviewResult preview, int lineStart)
    {
        var blocks = preview.Blocks;
        var (low, high) = (0, blocks.Count - 1);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (blocks[middle].Start <= lineStart) low = middle;
            else high = middle - 1;
        }
        return blocks.Count > 0 ? blocks[low].Kind : null;
    }
}
