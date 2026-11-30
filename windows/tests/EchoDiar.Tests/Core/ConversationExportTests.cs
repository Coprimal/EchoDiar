using EchoDiar.Core;
using EchoDiar.Core.Model;

namespace EchoDiar.Tests.Core;

// Guards the conversation exports: SRT cue timing and format, HTML escaping (security: model and transcript text never
// become markup), and the Markdown export writing the checked set's tasks. macOS ConversationExportTests uses the same
// inputs and expected strings, so both apps export the same bytes.
public sealed class ConversationExportTests
{
    // Shared input (same as macOS): three spoken segments, one past one hour, and a blank one that is skipped.
    private static readonly Transcript.Segment[] Segments =
    [
        new() { Start = 1.5, End = 4.25, Channel = TranscriptChannel.Mic, Speaker = "me", Text = "Hello there." },
        new() { Start = 62, End = 65.125, Channel = TranscriptChannel.System, Speaker = "s1", Text = "Welcome back." },
        new() { Start = 70, End = 71, Channel = TranscriptChannel.System, Speaker = "s1", Text = "  " },
        new() { Start = 3661.5, End = 3663.75, Channel = TranscriptChannel.System, Speaker = "s2", Text = "Past one hour." },
    ];

    private static readonly Dictionary<string, string> Names = new() { ["me"] = "Me", ["s1"] = "Speaker 1", ["s2"] = "Lan" };

    // 2026-11-29 14:05:30 UTC.
    private static readonly DateTimeOffset CreatedAt = new(2026, 11, 29, 14, 5, 30, TimeSpan.Zero);

    [Fact]
    public void SrtCuesAreNumberedWithMillisecondTimes()
    {
        // Shared expected SRT (same as macOS).
        const string expected = "1\n00:00:01,500 --> 00:00:04,250\nMe: Hello there.\n\n"
            + "2\n00:01:02,000 --> 00:01:05,125\nSpeaker 1: Welcome back.\n\n"
            + "3\n01:01:01,500 --> 01:01:03,750\nLan: Past one hour.\n";
        Assert.Equal(expected, ConversationExport.Srt(Segments, Name));
    }

    [Fact]
    public void HtmlEscapesTranscriptAndSummaryText()
    {
        // Shared input (same as macOS): script tags and a Markdown link in the summary and the transcript.
        const string summary = "# Notes\n<script>alert(1)</script>\n- See [docs](https://example.com) & \"more\"";
        Transcript.Segment[] hostile =
            [new() { Start = 1.5, End = 2, Channel = TranscriptChannel.Mic, Speaker = "me", Text = "<script>alert(1)</script>" }];
        var html = ConversationExport.Html("Q&A <b>", CreatedAt, hostile, Name, summary, null, TimeZoneInfo.Utc);
        // Shared expected fragments (same as macOS).
        Assert.StartsWith("<!doctype html>\n", html, StringComparison.Ordinal);
        Assert.Contains("<h1>Q&amp;A &lt;b&gt;</h1>", html, StringComparison.Ordinal);
        Assert.Contains("<p>&lt;script&gt;alert(1)&lt;/script&gt;</p>", html, StringComparison.Ordinal);
        Assert.Contains("<li>See [docs](https://example.com) &amp; &quot;more&quot;</li>", html, StringComparison.Ordinal);
        Assert.Contains("<p><strong>[00:01] Me:</strong> &lt;script&gt;alert(1)&lt;/script&gt;</p>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href", html, StringComparison.Ordinal);
    }

    [Fact]
    public void MarkdownWritesTheCheckedSetsTasks()
    {
        // Shared input (same as macOS): the Markdown's own marks are replaced by the checked set {0, 2}.
        const string summary = "## Actions\n- [ ] Send notes\n- [x] Book room\n* [ ] Review draft\n";
        var markdown = ConversationExport.Markdown("Weekly sync", CreatedAt, Segments, Name, summary,
            new HashSet<int> { 0, 2 }, TimeZoneInfo.Utc);
        // Shared expected Markdown (same as macOS).
        const string expected = "# Weekly sync\n\n2026-11-29 14:05\n\n"
            + "## Summary\n\n## Actions\n- [x] Send notes\n- [ ] Book room\n* [x] Review draft\n\n"
            + "## Transcript\n\n[00:01] Me: Hello there.\n[01:02] Speaker 1: Welcome back.\n[1:01:01] Lan: Past one hour.\n";
        Assert.Equal(expected, markdown);
    }

    [Fact]
    public void MarkdownMomentsKeepEachLabelOnOneLine()
    {
        // Shared input (same as macOS): hand-edited labels with CRLF, CR, LF, U+2028 and U+2029 line breaks.
        Bookmark[] bookmarks =
        [
            new() { Id = Guid.NewGuid(), Time = 1.5, Label = "Agreed:\r\nship\rFriday\nnow\u2028a\u2029b", CreatedAt = CreatedAt },
            new() { Id = Guid.NewGuid(), Time = 3661.5, Label = "\u2028Budget\u2029", CreatedAt = CreatedAt },
        ];
        var markdown = ConversationExport.Markdown("Weekly sync", CreatedAt, [], Name, null, null, TimeZoneInfo.Utc,
            "Ask Anna.\n", bookmarks);
        // Shared expected Markdown (same as macOS).
        const string expected = "# Weekly sync\n\n2026-11-29 14:05\n\n## Notes\n\nAsk Anna.\n\n"
            + "## Moments\n\n- [00:01] Agreed: ship Friday now a b\n- [1:01:01] Budget\n";
        Assert.Equal(expected, markdown);
    }

    private static string Name(string speaker) => Names.TryGetValue(speaker, out var name) ? name : speaker;
}
