using System.Text.Json.Nodes;
using EchoDiar.Core.Model;
using EchoDiar.Core.Notes;

namespace EchoDiar.Tests.Core;

// Guards the Notes live preview contract shared with macOS (markdown-live-preview.json, also read by the macOS
// MarkdownLivePreviewTests): the blocks, styled spans and markers of every parse vector, the link gate (only http(s)
// with a host and no user info gets a url), task lines that agree with the summary checklist, and the editing helpers,
// the only code that writes text the user didn't type.
public sealed class MarkdownLivePreviewTests
{
    private static readonly JsonNode Fixture =
        JsonNode.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "markdown-live-preview.json")))!;

    [Fact]
    public void EveryParseVectorMatches()
    {
        List<string> failures = [];
        foreach (var vector in Fixture["parse"]!.AsArray())
        {
            var name = vector!["name"]!.GetValue<string>();
            var result = MarkdownLivePreview.Parse(vector["input"]!.GetValue<string>());
            Compare(name, "blocks", vector["blocks"]!.AsArray().Select(ExpectedBlock),
                result.Blocks.Select(b => Line(Name(b.Kind), b.Start, b.Length, $"level={b.Level} depth={b.Depth} checked={Flag(b.Checked)}")), failures);
            Compare(name, "spans", vector["spans"]!.AsArray().Select(ExpectedSpan),
                result.Spans.Select(s => Line(Name(s.Kind), s.Start, s.Length, $"url={s.Url}")), failures);
            Compare(name, "markers", vector["markers"]!.AsArray().Select(ExpectedMarker),
                result.Markers.Select(m => Line(Name(m.Display), m.Start, m.Length, $"block={m.Block}")), failures);
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    // Checklist also counts task lines inside code blocks, which are code here, so those lines are skipped.
    [Fact]
    public void TaskItemsAgreeWithChecklist()
    {
        foreach (var vector in Fixture["parse"]!.AsArray())
        {
            var name = vector!["name"]!.GetValue<string>();
            var input = vector["input"]!.GetValue<string>();
            var result = MarkdownLivePreview.Parse(input);
            var blocks = result.Blocks;
            // Checked state and text: the text follows the box and its one space, up to the end of the line.
            List<string> tasks = [];
            for (var index = 0; index < blocks.Count; index++)
            {
                if (blocks[index].Kind != LiveBlockKind.TaskItem) continue;
                var box = result.Markers.First(m => m.Block == index && m.Display == MarkerDisplay.Task);
                tasks.Add($"{blocks[index].Checked} {input[(box.Start + box.Length + 1)..(blocks[index].Start + blocks[index].Length)]}");
            }
            var code = blocks.Where(b => b.Kind == LiveBlockKind.CodeBlock).ToList();
            List<string> expected = [];
            var lineStart = 0;
            foreach (var line in input.Split('\n'))
            {
                if (!code.Any(b => b.Start <= lineStart && lineStart < b.Start + b.Length))
                    expected.AddRange(Checklist.Tasks(line).Select(t => $"{t.Checked} {t.Text}"));
                lineStart += line.Length + 1;
            }
            Assert.True(expected.SequenceEqual(tasks), $"{name}: expected [{string.Join(", ", expected)}], got [{string.Join(", ", tasks)}]");
        }
    }

    // The editor parses on every keystroke, so adversarial 100 KB single lines (candidate www. links inside one long
    // domain run, nested footnote labels, many open [ before many links) must stay linear.
    [Fact]
    public void AdversarialLinesParseQuickly()
    {
        string[] inputs =
        [
            "x_" + string.Concat(Enumerable.Repeat("www.a_", 16_666)),
            string.Concat(Enumerable.Repeat("[^", 33_333)) + new string(']', 33_333),
            new string('[', 50_000) + string.Concat(Enumerable.Repeat("[a](b)", 8_333)),
        ];
        foreach (var input in inputs)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            MarkdownLivePreview.Parse(input);
            Assert.True(clock.ElapsedMilliseconds < 200, $"{input[..6]}: {clock.ElapsedMilliseconds} ms");
        }
    }

    [Fact]
    public void EveryEditVectorMatches()
    {
        List<string> failures = [];
        foreach (var vector in Fixture["edits"]!.AsArray())
        {
            var name = vector!["name"]!.GetValue<string>();
            var text = vector["text"]!.GetValue<string>();
            var selection = vector["selection"]!.AsArray().Select(n => n!.GetValue<int>()).ToArray();
            var (start, length) = (selection[0], selection[1]);
            var edit = vector["command"]!.GetValue<string>() switch
            {
                "enter" => NotesEditing.Enter(text, start, length),
                "tab" => NotesEditing.Tab(text, start, length),
                "shiftTab" => NotesEditing.ShiftTab(text, start, length),
                "bold" => NotesEditing.ToggleWrap(text, start, length, "**"),
                "italic" => NotesEditing.ToggleWrap(text, start, length, "*"),
                "code" => NotesEditing.ToggleWrap(text, start, length, "`"),
                "toggleTask" => NotesEditing.ToggleTask(text, vector["at"]!.GetValue<int>(), start, length),
                var command => throw new InvalidOperationException($"{name}: unknown command {command}"),
            };
            var expected = vector["edit"] is { } e
                ? EditLine(e["start"]!.GetValue<int>(), e["length"]!.GetValue<int>(), e["replacement"]!.GetValue<string>(),
                    e["selection"]![0]!.GetValue<int>(), e["selection"]![1]!.GetValue<int>())
                : "null";
            var actual = edit is null ? "null" : EditLine(edit.Start, edit.Length, edit.Replacement, edit.SelectionStart, edit.SelectionLength);
            if (expected != actual) failures.Add($"{name}: expected {expected}, got {actual}");
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    // The fixture's names are the enum case names in lower camel case.
    private static string Name(Enum value)
    {
        var name = value.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private static string Flag(bool? value) => value is { } flag ? (flag ? "true" : "false") : "";

    private static string Line(string kind, int start, int length, string extra) => $"{kind} {start}+{length} {extra}";

    private static string EditLine(int start, int length, string replacement, int selectionStart, int selectionLength) =>
        $"{start}+{length} \"{replacement.ReplaceLineEndings("\\n")}\" selection {selectionStart}+{selectionLength}";

    // A missing key and null are the same: url is absent on non-link spans, level/depth/checked where they don't apply.
    private static string ExpectedBlock(JsonNode? b) => Line(b!["kind"]!.GetValue<string>(), b["start"]!.GetValue<int>(), b["length"]!.GetValue<int>(),
        $"level={b["level"]?.GetValue<int>()} depth={b["depth"]?.GetValue<int>()} checked={Flag(b["checked"]?.GetValue<bool>())}");

    private static string ExpectedSpan(JsonNode? s) => Line(s!["kind"]!.GetValue<string>(), s["start"]!.GetValue<int>(), s["length"]!.GetValue<int>(),
        $"url={s["url"]?.GetValue<string>()}");

    private static string ExpectedMarker(JsonNode? m) => Line(m!["display"]!.GetValue<string>(), m["start"]!.GetValue<int>(), m["length"]!.GetValue<int>(),
        $"block={m["block"]!.GetValue<int>()}");

    private static void Compare(string name, string part, IEnumerable<string> expected, IEnumerable<string> actual, List<string> failures)
    {
        var (e, a) = (expected.ToList(), actual.ToList());
        if (!e.SequenceEqual(a)) failures.Add($"{name} {part}:\n  expected [{string.Join(", ", e)}]\n  actual   [{string.Join(", ", a)}]");
    }
}
