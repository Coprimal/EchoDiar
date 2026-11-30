using System.Text;
using System.Text.Json.Serialization;
using EchoDiar.Core.Json;

namespace EchoDiar.Core.Model;

/// <summary>
/// The task lines of a summary's Markdown and which of them are checked, per summary version (macOS
/// <c>Checklist.swift</c>, the same rule, so both apps number the same lines). This is the only source of task
/// ordinals: renderers, chats and exports ask it instead of parsing tasks themselves.
/// <para>
/// A task line is: optional leading spaces or tabs, a bullet <c>-</c>, <c>*</c> or <c>+</c>, exactly one space,
/// <c>[ ]</c>, <c>[x]</c> or <c>[X]</c>, exactly one space, then text that has at least one non-whitespace character.
/// Numbered lines (<c>1. [ ]</c>) and <c>•</c> lines are not tasks. Lines are split on <c>\r\n</c>, <c>\n</c>,
/// <c>\r</c>, U+2028, U+2029 and U+0085, as <c>MarkdownParser</c> splits them. Ordinals count task lines from 0 in
/// document order, nested ones included.
/// </para>
/// <para>
/// The <c>summaries/checklist.json</c> file format, version 1: <c>items</c> holds at most one entry per summary
/// version (the first one wins). For a version with an entry, <c>checked</c> is its full set of checked ordinals
/// (sorted ascending, no duplicates), which replaces the Markdown's own <c>[x]</c>; a version without an entry shows
/// the Markdown's <c>[x]</c> / <c>[X]</c> as checked, and its first <see cref="Set"/> writes the full set. Every key but an
/// entry's <c>summaryVersion</c> is optional when read.
/// </para>
/// </summary>
public sealed record Checklist
{
    public const string FileName = "checklist.json";

    /// <summary>One task line of the Markdown; <see cref="Checked"/> when the Markdown itself checks it (<c>[x]</c> / <c>[X]</c>).</summary>
    public sealed record TaskLine(int Ordinal, bool Checked, string Text);

    /// <summary>The checked ordinals of one summary version.</summary>
    public sealed record Entry
    {
        private List<int> _checked = [];

        [JsonPropertyName("summaryVersion")] public required int SummaryVersion { get; set; }

        /// <summary>Sorted ascending, no duplicates (also when read).</summary>
        [JsonPropertyName("checked")]
        public List<int> Checked
        {
            get => _checked;
            set => _checked = value.Distinct().Order().ToList();
        }
    }

    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("items")] public List<Entry> Items { get; set; } = [];

    // Markdown

    /// <summary>The task lines of <paramref name="markdown"/>, in ordinal order.</summary>
    public static IReadOnlyList<TaskLine> Tasks(string markdown) =>
        TaskLines(markdown).Select((line, ordinal) => new TaskLine(ordinal, line.Checked, line.Text)).ToList();

    /// <summary>
    /// <paramref name="markdown"/> with each task line's marker set to <c>[x]</c> when its ordinal is in
    /// <paramref name="checkedOrdinals"/>, else <c>[ ]</c>. Nothing else changes, line ends included.
    /// </summary>
    public static string Marked(string markdown, IReadOnlySet<int> checkedOrdinals)
    {
        var result = new StringBuilder(markdown);
        var ordinal = 0;
        foreach (var line in TaskLines(markdown)) result[line.Marker] = checkedOrdinals.Contains(ordinal++) ? 'x' : ' ';
        return result.ToString();
    }

    /// <summary>A task line: the index of its marker character (between the brackets) in the Markdown.</summary>
    private readonly record struct ParsedLine(int Marker, bool Checked, string Text);

    private static IEnumerable<ParsedLine> TaskLines(string markdown)
    {
        // "\r\n" gives an empty line between '\r' and '\n', which is never a task.
        var start = 0;
        for (var i = 0; i <= markdown.Length; i++)
        {
            if (i < markdown.Length && markdown[i] is not ('\n' or '\r' or '\u2028' or '\u2029' or '\u0085')) continue;
            if (Parse(markdown, start, i) is { } line) yield return line;
            start = i + 1;
        }
    }

    /// <summary>The task line in <paramref name="markdown"/>[start..end), or null when it is not one.</summary>
    private static ParsedLine? Parse(string markdown, int start, int end)
    {
        var i = start;
        while (i < end && markdown[i] is ' ' or '\t') i++;
        // Bullet, space, '[', marker, ']', space: six characters before the text.
        if (end - i < 6 || markdown[i] is not ('-' or '*' or '+') || markdown[i + 1] != ' ' || markdown[i + 2] != '['
            || markdown[i + 3] is not (' ' or 'x' or 'X') || markdown[i + 4] != ']' || markdown[i + 5] != ' ')
            return null;
        var text = markdown[(i + 6)..end];
        if (text.All(char.IsWhiteSpace)) return null;
        return new ParsedLine(i + 3, markdown[i + 3] != ' ', text);
    }

    // Checks

    /// <summary>
    /// The checked ordinals of summary version <paramref name="version"/>, whose text is <paramref name="markdown"/>:
    /// its entry's set, or the Markdown's own <c>[x]</c> / <c>[X]</c> when it has none.
    /// </summary>
    public HashSet<int> Checked(int version, string markdown)
    {
        if (Items.FirstOrDefault(e => e.SummaryVersion == version) is { } entry) return [.. entry.Checked];
        return Tasks(markdown).Where(t => t.Checked).Select(t => t.Ordinal).ToHashSet();
    }

    /// <summary>
    /// Checks task <paramref name="ordinal"/> of summary version <paramref name="version"/> (text
    /// <paramref name="markdown"/>) when <paramref name="isChecked"/>, else unchecks it, in the conversation
    /// <paramref name="folder"/>'s <c>summaries/checklist.json</c>, writes the version's full set atomically and
    /// returns it. It writes the state asked for, not a flip, so a repeated or late write never inverts it. An ordinal
    /// that is not a task of <paramref name="markdown"/> changes nothing. Throws when the file is unreadable, so other
    /// versions' checks are never lost, and when <paramref name="folder"/> is missing: only <c>summaries/</c> is
    /// created, never the conversation folder.
    /// </summary>
    public static HashSet<int> Set(int version, int ordinal, bool isChecked, string markdown, string folder)
    {
        var checklist = Read(folder);
        var checkedOrdinals = checklist.Checked(version, markdown);
        if (ordinal < 0 || ordinal >= Tasks(markdown).Count) return checkedOrdinals;
        if (isChecked) checkedOrdinals.Add(ordinal);
        else checkedOrdinals.Remove(ordinal);
        var entry = new Entry { SummaryVersion = version, Checked = [.. checkedOrdinals] };
        var index = checklist.Items.FindIndex(e => e.SummaryVersion == version);
        if (index >= 0) checklist.Items[index] = entry;
        else checklist.Items.Add(entry);
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException($"No conversation folder {folder}.");
        var summaries = Path.Combine(folder, Conversation.SummariesFolderName);
        Directory.CreateDirectory(summaries);
        AtomicFile.Write(Path.Combine(summaries, FileName), checklist.Encoded());
        return checkedOrdinals;
    }

    // File

    /// <summary>Empty when the file is missing; throws when it is unreadable.</summary>
    public static Checklist Read(string folder)
    {
        var path = Path.Combine(folder, Conversation.SummariesFolderName, FileName);
        return File.Exists(path) ? Decode(File.ReadAllBytes(path)) : new Checklist();
    }

    public byte[] Encoded() => SwiftJson.Serialize(this);

    public static Checklist Decode(ReadOnlySpan<byte> utf8) => SwiftJson.Deserialize<Checklist>(utf8);
}
