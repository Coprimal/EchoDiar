using EchoDiar.Core.Model;

namespace EchoDiar.Core;

/// <summary>Swift <c>ConversationSearch</c>: full-text search over a conversation: title, labels, speakers, transcript, summary and chat.</summary>
public static class ConversationSearch
{
    /// <summary>The searchable text of one conversation, one string per field.</summary>
    /// <param name="Speakers">Display and default names of every speaker, in first-appearance order.</param>
    public sealed record Document(string Title, IReadOnlyList<string> Speakers, string Transcript, string Summary, string Chat)
    {
        /// <summary>The source app name and the tag names (<see cref="ConversationSearch.Labels"/>), matched like the title.</summary>
        public IReadOnlyList<string> Labels { get; init; } = [];

        /// <summary>
        /// The words of every field but the title and labels (the fields a rename or a tag change sets, with <c>with</c>),
        /// folded once, for the search on every keystroke.
        /// </summary>
        private readonly SearchText.Words _words = new(new[] { Transcript, Summary, Chat }.Concat(Speakers));

        /// <summary>
        /// True when <paramref name="term"/> is blank, or some field contains it, or each of its words is in some field, in
        /// any order (<see cref="SearchText.Matches"/>, ignoring case and accents); a word may be a typo away when
        /// <paramref name="typos"/> (Swift <c>matches(_:typos:)</c>).
        /// </summary>
        public bool Matches(string term, bool typos = false) =>
            SearchText.Matches(term, [Title, .. Labels, Transcript, Summary, Chat, .. Speakers],
                [new SearchText.Words([Title, .. Labels]), _words], typos);
    }

    /// <summary>
    /// The labels of one conversation: the source app name, if any, then the tag names (Swift
    /// <c>labels(sourceAppName:tagNames:)</c>).
    /// </summary>
    public static IReadOnlyList<string> Labels(string? sourceAppName, IEnumerable<string> tagNames)
    {
        var labels = new List<string>();
        if (!string.IsNullOrEmpty(sourceAppName)) labels.Add(sourceAppName);
        labels.AddRange(tagNames);
        return labels;
    }

    /// <summary>Builds the document of one conversation; a missing transcript, summary or chat yields empty fields.</summary>
    public static Document Build(string title, Transcript? transcript, string? summary, ChatLog? chat)
    {
        var segments = transcript?.Segments ?? [];
        var speakers = new List<string>();
        if (transcript is not null)
        {
            foreach (var segment in segments)
            {
                foreach (var name in new[] { transcript.DisplayName(segment.Speaker), Transcript.DefaultName(segment.Speaker) })
                {
                    if (!speakers.Contains(name)) speakers.Add(name);
                }
            }
        }
        return new Document(
            Title: title,
            Speakers: speakers,
            Transcript: string.Join('\n', segments.Select(s => s.Text)),
            Summary: summary ?? "",
            Chat: string.Join('\n', (chat?.Messages ?? []).Select(m => m.Text)));
    }
}
