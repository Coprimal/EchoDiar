using System.Globalization;
using System.Text;
using EchoDiar.Core.Model;

namespace EchoDiar.Core;

/// <summary>
/// Pure exports of one conversation to Markdown, SRT subtitles and a printable HTML document (for PDF); macOS
/// <c>ConversationExport.swift</c> follows the same rules, so both apps export the same bytes:
/// <list type="bullet">
/// <item>Line ends are <c>\n</c>; every non-empty export ends with one.</item>
/// <item>Segments whose text is blank (only spaces, tabs, <c>\r</c>, <c>\n</c>) are skipped; texts are trimmed of those characters.</item>
/// <item>Times are floored to whole milliseconds (SRT) or whole seconds (Markdown, HTML); a negative or non-finite time counts as 0.</item>
/// <item>The header date is <c>yyyy-MM-dd HH:mm</c> (invariant culture) in the given time zone.</item>
/// <item>The summary is the newest summary's Markdown; with a checked set its task lines are marked from that set
/// (<see cref="Checklist.Marked"/>), without one it is written as is. A blank summary is left out.</item>
/// <item>Markdown only: the notes, trimmed, are written as is; blank notes are left out. Moments are the bookmarks in the
/// given order, <c>- [mm:ss] label</c> (<c>[h:mm:ss]</c> from one hour on) or <c>- [mm:ss]</c> without a label (null or
/// blank), the label on one line (each <c>\r\n</c>, <c>\r</c>, <c>\n</c>, U+2028 and U+2029 a space), then trimmed. No
/// bookmarks, no section.</item>
/// </list>
/// The section headings ("Summary", "Notes", "Moments", "Transcript") are fixed English for now, not localized. Later
/// sections go into <c>sections</c> in <see cref="Markdown"/> and <c>body</c> in <see cref="Html"/>, after the summary.
/// </summary>
public static class ConversationExport
{
    // Markdown

    /// <summary>
    /// <c># &lt;title&gt;</c>, the date, <c>## Summary</c>, <c>## Notes</c> and <c>## Moments</c> (each when there is
    /// one) and <c>## Transcript</c>, as <c>[mm:ss] Name: text</c> lines (<c>[h:mm:ss]</c> from one hour on), separated
    /// by blank lines.
    /// </summary>
    public static string Markdown(string title, DateTimeOffset createdAt, IReadOnlyList<Transcript.Segment> segments,
        Func<string, string> name, string? summary, IReadOnlySet<int>? checkedOrdinals, TimeZoneInfo timeZone,
        string notes = "", IReadOnlyList<Bookmark>? bookmarks = null)
    {
        var sections = new List<string> { $"# {title}", Date(createdAt, timeZone) };
        if (SummaryText(summary, checkedOrdinals) is { } text) sections.Add($"## Summary\n\n{text}");
        var trimmedNotes = Trimmed(notes);
        if (trimmedNotes.Length > 0) sections.Add($"## Notes\n\n{trimmedNotes}");
        var moments = (bookmarks ?? [])
            .Select(b => Trimmed(OneLine(b.Label ?? "")) is { Length: > 0 } label
                ? $"- [{Clock(b.Time)}] {label}"
                : $"- [{Clock(b.Time)}]")
            .ToList();
        if (moments.Count > 0) sections.Add("## Moments\n\n" + string.Join("\n", moments));
        var lines = Spoken(segments).Select(s => $"[{Clock(s.Start)}] {name(s.Speaker)}: {s.Text}").ToList();
        if (lines.Count > 0) sections.Add("## Transcript\n\n" + string.Join("\n", lines));
        return string.Join("\n\n", sections) + "\n";
    }

    // SRT

    /// <summary>
    /// Numbered cues from 1: the number, <c>HH:MM:SS,mmm --&gt; HH:MM:SS,mmm</c>, <c>Name: text</c>, with a blank line
    /// between cues. Empty when no segment has text.
    /// </summary>
    public static string Srt(IReadOnlyList<Transcript.Segment> segments, Func<string, string> name)
    {
        var cues = Spoken(segments)
            .Select((s, index) => $"{index + 1}\n{SrtTime(s.Start)} --> {SrtTime(s.End)}\n{name(s.Speaker)}: {s.Text}")
            .ToList();
        return cues.Count == 0 ? "" : string.Join("\n\n", cues) + "\n";
    }

    // HTML

    /// <summary>
    /// A full HTML document with an inline style and no script or external resource: the title, the date, the summary
    /// (rendered by <see cref="SummaryHtml"/>) and the transcript as paragraphs with the time and name in
    /// <c>&lt;strong&gt;</c>. Every text is escaped.
    /// </summary>
    public static string Html(string title, DateTimeOffset createdAt, IReadOnlyList<Transcript.Segment> segments,
        Func<string, string> name, string? summary, IReadOnlySet<int>? checkedOrdinals, TimeZoneInfo timeZone)
    {
        var body = new List<string> { $"<h1>{Escaped(title)}</h1>", $"<p class=\"date\">{Escaped(Date(createdAt, timeZone))}</p>" };
        if (SummaryText(summary, checkedOrdinals) is { } text)
        {
            body.Add("<h2>Summary</h2>");
            body.AddRange(SummaryHtml(text));
        }
        var lines = Spoken(segments)
            .Select(s => $"<p><strong>[{Clock(s.Start)}] {Escaped(name(s.Speaker))}:</strong> {Escaped(s.Text)}</p>")
            .ToList();
        if (lines.Count > 0)
        {
            body.Add("<h2>Transcript</h2>");
            body.AddRange(lines);
        }
        string[] head = ["<!doctype html>", "<html>", "<head>", "<meta charset=\"utf-8\">", $"<title>{Escaped(title)}</title>", "<style>", .. Style, "</style>", "</head>", "<body>"];
        string[] document = [.. head, .. body, "</body>", "</html>"];
        return string.Join("\n", document) + "\n";
    }

    private static readonly string[] Style =
    [
        "body { font-family: -apple-system, \"Segoe UI\", system-ui, sans-serif; font-size: 11pt; line-height: 1.5; color: #1d1d1f; max-width: 48em; margin: 0 auto; padding: 2em; }",
        "h1 { font-size: 20pt; margin: 0 0 0.25em; }",
        "h2 { font-size: 15pt; margin: 1.5em 0 0.5em; }",
        "h3 { font-size: 13pt; margin: 1.2em 0 0.4em; }",
        "h4, h5 { font-size: 11pt; margin: 1em 0 0.3em; }",
        ".date { color: #6e6e73; margin: 0; }",
        "ul { padding-left: 1.4em; }",
        "li.task { list-style: none; margin-left: -1.2em; }",
    ];

    /// <summary>
    /// A tiny, safe Markdown renderer: task lines (by <see cref="Checklist"/>) as ☐/☑ items, bullets <c>-</c>/<c>*</c>/<c>+</c>
    /// (flat), <c>#</c>..<c>###</c> headings (as <c>h3</c>..<c>h5</c>, under the document's <c>h1</c>/<c>h2</c>), and
    /// paragraphs of the other lines joined by a space. Inline Markdown (links, emphasis) stays as escaped text, so
    /// model text never becomes a link or markup.
    /// </summary>
    private static List<string> SummaryHtml(string markdown)
    {
        var html = new List<string>();
        var paragraph = new List<string>();
        var inList = false;

        void CloseParagraph()
        {
            if (paragraph.Count > 0) html.Add($"<p>{Escaped(string.Join(" ", paragraph))}</p>");
            paragraph.Clear();
        }

        void CloseList()
        {
            if (inList) html.Add("</ul>");
            inList = false;
        }

        void Item(string content)
        {
            CloseParagraph();
            if (!inList) html.Add("<ul>");
            inList = true;
            html.Add(content);
        }

        foreach (var line in markdown.Split(LineSeparators))
        {
            var text = Trimmed(line);
            if (text.Length == 0)
            {
                CloseParagraph();
                CloseList();
            }
            else if (Checklist.Tasks(line) is [var task, ..])
            {
                Item($"<li class=\"task\">{(task.Checked ? "☑" : "☐")} {Escaped(Trimmed(task.Text))}</li>");
            }
            else if (Heading(line) is { } heading)
            {
                CloseParagraph();
                CloseList();
                html.Add($"<h{heading.Level + 2}>{Escaped(heading.Text)}</h{heading.Level + 2}>");
            }
            else if (Bullet(line) is { } bullet)
            {
                Item($"<li>{Escaped(bullet)}</li>");
            }
            else
            {
                CloseList();
                paragraph.Add(text);
            }
        }
        CloseParagraph();
        CloseList();
        return html;
    }

    /// <summary>1 to 3 <c>#</c> at the start of the line, then a space: the level and the trimmed text after the space.</summary>
    private static (int Level, string Text)? Heading(string line)
    {
        var level = 0;
        while (level < line.Length && line[level] == '#') level++;
        if (level is < 1 or > 3 || line.Length <= level || line[level] != ' ') return null;
        return (level, Trimmed(line[(level + 1)..]));
    }

    /// <summary>Optional leading spaces or tabs, <c>-</c>, <c>*</c> or <c>+</c>, then a space: the trimmed text after the space.</summary>
    private static string? Bullet(string line)
    {
        var i = 0;
        while (i < line.Length && line[i] is ' ' or '\t') i++;
        if (line.Length - i < 2 || line[i] is not ('-' or '*' or '+') || line[i + 1] != ' ') return null;
        return Trimmed(line[(i + 2)..]);
    }

    /// <summary>The line separators <see cref="Checklist"/> splits on (<c>\r\n</c> gives an empty line between).</summary>
    private static readonly char[] LineSeparators = ['\n', '\r', '\u2028', '\u2029', '\u0085'];

    /// <summary><c>&amp; &lt; &gt; " '</c> as entities; everything else as is.</summary>
    private static string Escaped(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            switch (c)
            {
                case '&': result.Append("&amp;"); break;
                case '<': result.Append("&lt;"); break;
                case '>': result.Append("&gt;"); break;
                case '"': result.Append("&quot;"); break;
                case '\'': result.Append("&#39;"); break;
                default: result.Append(c); break;
            }
        }
        return result.ToString();
    }

    // Shared

    /// <summary>The summary marked from the checked set (when given) and trimmed, or null when it is missing or blank.</summary>
    private static string? SummaryText(string? summary, IReadOnlySet<int>? checkedOrdinals)
    {
        if (summary is null) return null;
        var text = Trimmed(checkedOrdinals is null ? summary : Checklist.Marked(summary, checkedOrdinals));
        return text.Length == 0 ? null : text;
    }

    /// <summary>The segments with text, their text trimmed.</summary>
    private static IEnumerable<Transcript.Segment> Spoken(IEnumerable<Transcript.Segment> segments) =>
        segments.Select(s => s with { Text = Trimmed(s.Text) }).Where(s => s.Text.Length > 0);

    /// <summary>The characters trimmed from texts: spaces, tabs, <c>\r</c> and <c>\n</c> (the same set on macOS).</summary>
    private static readonly char[] Blanks = [' ', '\t', '\r', '\n'];

    private static string Trimmed(string text) => text.Trim(Blanks);

    /// <summary>
    /// <paramref name="text"/> with each line break (<c>\r\n</c>, <c>\r</c>, <c>\n</c>, U+2028, U+2029) turned into one
    /// space (the same on macOS).
    /// </summary>
    private static string OneLine(string text) => text.Replace("\r\n", " ", StringComparison.Ordinal)
        .Replace('\r', ' ').Replace('\n', ' ').Replace('\u2028', ' ').Replace('\u2029', ' ');

    private static string Date(DateTimeOffset date, TimeZoneInfo timeZone) =>
        TimeZoneInfo.ConvertTime(date, timeZone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>Whole milliseconds, floored; a negative or non-finite time is 0, and times are capped at 10^9 seconds.</summary>
    private static long Milliseconds(double seconds) =>
        double.IsFinite(seconds) ? (long)Math.Floor(Math.Clamp(seconds, 0, 1e9) * 1000) : 0;

    /// <summary><c>mm:ss</c>, or <c>h:mm:ss</c> from one hour on, floored to whole seconds.</summary>
    private static string Clock(double seconds)
    {
        var total = Milliseconds(seconds) / 1000;
        var tail = $"{Padded(total / 60 % 60, 2)}:{Padded(total % 60, 2)}";
        return total >= 3600 ? $"{(total / 3600).ToString(CultureInfo.InvariantCulture)}:{tail}" : tail;
    }

    /// <summary><c>HH:MM:SS,mmm</c>, floored to whole milliseconds; hours go past 99 when they must.</summary>
    private static string SrtTime(double seconds)
    {
        var ms = Milliseconds(seconds);
        var total = ms / 1000;
        return $"{Padded(total / 3600, 2)}:{Padded(total / 60 % 60, 2)}:{Padded(total % 60, 2)},{Padded(ms % 1000, 3)}";
    }

    private static string Padded(long number, int width) => number.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0');
}
