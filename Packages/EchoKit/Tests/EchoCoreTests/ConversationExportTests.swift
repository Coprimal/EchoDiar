import EchoCore
import Foundation
import Testing

/// Guards the conversation exports: SRT cue timing and format, HTML escaping (security: model and transcript text
/// never become markup), and the Markdown export writing the checked set's tasks. Windows `ConversationExportTests`
/// uses the same inputs and expected strings, so both apps export the same bytes.
struct ConversationExportTests {
    // Shared input (same as Windows): three spoken segments, one past one hour, and a blank one that is skipped.
    private let segments = [
        Transcript.Segment(start: 1.5, end: 4.25, channel: .mic, speaker: "me", text: "Hello there."),
        Transcript.Segment(start: 62, end: 65.125, channel: .system, speaker: "s1", text: "Welcome back."),
        Transcript.Segment(start: 70, end: 71, channel: .system, speaker: "s1", text: "  "),
        Transcript.Segment(start: 3661.5, end: 3663.75, channel: .system, speaker: "s2", text: "Past one hour."),
    ]
    private let names = ["me": "Me", "s1": "Speaker 1", "s2": "Lan"]
    // 2026-11-29 14:05:30 UTC.
    private let createdAt = Date(timeIntervalSince1970: 1_795_961_130)
    private let utc = TimeZone(secondsFromGMT: 0)!

    @Test func srtCuesAreNumberedWithMillisecondTimes() {
        // Shared expected SRT (same as Windows).
        let expected = "1\n00:00:01,500 --> 00:00:04,250\nMe: Hello there.\n\n"
            + "2\n00:01:02,000 --> 00:01:05,125\nSpeaker 1: Welcome back.\n\n"
            + "3\n01:01:01,500 --> 01:01:03,750\nLan: Past one hour.\n"
        #expect(ConversationExport.srt(segments: segments, name: name) == expected)
    }

    @Test func htmlEscapesTranscriptAndSummaryText() {
        // Shared input (same as Windows): script tags and a Markdown link in the summary and the transcript.
        let summary = "# Notes\n<script>alert(1)</script>\n- See [docs](https://example.com) & \"more\""
        let hostile = [Transcript.Segment(start: 1.5, end: 2, channel: .mic, speaker: "me",
                                          text: "<script>alert(1)</script>")]
        let html = ConversationExport.html(title: "Q&A <b>", createdAt: createdAt, segments: hostile, name: name,
                                           summary: summary, checked: nil, timeZone: utc)
        // Shared expected fragments (same as Windows).
        #expect(html.hasPrefix("<!doctype html>\n"))
        #expect(html.contains("<h1>Q&amp;A &lt;b&gt;</h1>"))
        #expect(html.contains("<p>&lt;script&gt;alert(1)&lt;/script&gt;</p>"))
        #expect(html.contains("<li>See [docs](https://example.com) &amp; &quot;more&quot;</li>"))
        #expect(html.contains("<p><strong>[00:01] Me:</strong> &lt;script&gt;alert(1)&lt;/script&gt;</p>"))
        #expect(!html.contains("<script"))
        #expect(!html.contains("href"))
    }

    @Test func markdownWritesTheCheckedSetsTasks() {
        // Shared input (same as Windows): the Markdown's own marks are replaced by the checked set {0, 2}.
        let summary = "## Actions\n- [ ] Send notes\n- [x] Book room\n* [ ] Review draft\n"
        let markdown = ConversationExport.markdown(title: "Weekly sync", createdAt: createdAt, segments: segments,
                                                   name: name, summary: summary, checked: [0, 2], timeZone: utc)
        // Shared expected Markdown (same as Windows).
        let expected = "# Weekly sync\n\n2026-11-29 14:05\n\n"
            + "## Summary\n\n## Actions\n- [x] Send notes\n- [ ] Book room\n* [x] Review draft\n\n"
            + "## Transcript\n\n[00:01] Me: Hello there.\n[01:02] Speaker 1: Welcome back.\n[1:01:01] Lan: Past one hour.\n"
        #expect(markdown == expected)
    }

    @Test func markdownMomentsKeepEachLabelOnOneLine() {
        // Shared input (same as Windows): hand-edited labels with CRLF, CR, LF, U+2028 and U+2029 line breaks.
        var budget = Bookmark(time: 3661.5, label: "Budget")
        budget.label = "\u{2028}Budget\u{2029}"
        let bookmarks = [Bookmark(time: 1.5, label: "Agreed:\r\nship\rFriday\nnow\u{2028}a\u{2029}b"), budget]
        let markdown = ConversationExport.markdown(title: "Weekly sync", createdAt: createdAt, segments: [],
                                                   name: name, summary: nil, checked: nil, notes: "Ask Anna.\n",
                                                   bookmarks: bookmarks, timeZone: utc)
        // Shared expected Markdown (same as Windows).
        let expected = "# Weekly sync\n\n2026-11-29 14:05\n\n## Notes\n\nAsk Anna.\n\n"
            + "## Moments\n\n- [00:01] Agreed: ship Friday now a b\n- [1:01:01] Budget\n"
        #expect(markdown == expected)
    }

    private func name(_ speaker: String) -> String { names[speaker] ?? speaker }
}
