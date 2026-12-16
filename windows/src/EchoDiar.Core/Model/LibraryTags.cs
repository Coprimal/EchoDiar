using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using EchoDiar.Core.Json;

namespace EchoDiar.Core.Model;

/// <summary>
/// One library tag: a name, a description (sent to the AI) and a palette color, with the meetings that carry it
/// (Swift <c>LibraryTag</c>). <c>id</c> and <c>name</c> are required when read; every other key is optional.
/// </summary>
public sealed record LibraryTag
{
    [JsonPropertyName("id")] public required Guid Id { get; set; }
    [JsonPropertyName("name")] public required string Name { get; set; }

    /// <summary>Stored as <c>description</c>, omitted when empty.</summary>
    [JsonIgnore] public string Description { get; set; } = "";

    [JsonInclude, JsonPropertyName("description")]
    private string? StoredDescription
    {
        get => Description.Length == 0 ? null : Description;
        set => Description = value ?? "";
    }

    /// <summary>A <see cref="LibraryTags.Palette"/> key. An unknown key is kept as is (the apps draw it in a neutral color).</summary>
    [JsonPropertyName("color")] public string Color { get; set; } = "";
    [JsonPropertyName("conversationIDs")] public List<Guid> ConversationIDs { get; set; } = [];
}

/// <summary>
/// The <c>tags.json</c> file format, version 1, in the Conversations root: the library's tags and their meetings
/// (Swift <c>LibraryTags</c>). Written like <c>conversation.json</c> (<see cref="SwiftJson"/>: sorted keys, indented,
/// atomic). A missing file reads as no tags; unknown keys are skipped. Pure operations; it never touches the disk except
/// in <see cref="Read"/> and <see cref="Write"/>.
/// </summary>
public sealed record LibraryTags : IJsonOnDeserialized
{
    public const string FileName = "tags.json";
    public const int MaxTagsPerConversation = 5;
    public const int MaxNameLength = 32;
    public const int MaxDescriptionLength = 120;

    /// <summary>The tag colors, in the order a new tag takes them.</summary>
    public static IReadOnlyList<string> Palette { get; } =
        ["red", "blue", "green", "orange", "purple", "teal", "pink", "yellow", "brown", "slate"];

    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("tags")] public List<LibraryTag> Tags { get; set; } = [];

    // A hand-edited or synced file gets the editing rules: names and descriptions normalized, a tag whose name is empty
    // once normalized skipped. Names that collide once normalized are kept (only a hand edit makes them).
    void IJsonOnDeserialized.OnDeserialized()
    {
        Tags.RemoveAll(t => NormalizedName(t.Name) is null);
        foreach (var tag in Tags)
        {
            tag.Name = NormalizedName(tag.Name)!;
            tag.Description = NormalizedDescription(tag.Description);
        }
    }

    // Names

    /// <summary>
    /// A tag name as stored: whitespace collapsed to single spaces and trimmed, control characters and commas removed,
    /// in Unicode NFC, every leading <c>#</c> character dropped (not the keycap emoji), cut to
    /// <see cref="MaxNameLength"/> characters (text elements). Null when nothing is left. Running it again on its result
    /// gives the same result.
    /// </summary>
    public static string? NormalizedName(string name)
    {
        var cleaned = new StringBuilder(name.Length);
        foreach (var rune in name.EnumerateRunes())
        {
            if (IsWhitespaceOrNewline(rune)) cleaned.Append(' ');
            else if (rune.Value != ',' && Rune.GetUnicodeCategory(rune) != UnicodeCategory.Control)
                cleaned.Append(rune.ToString());
        }
        var result = Collapsed(cleaned.ToString().Normalize(NormalizationForm.FormC));
        while (StringInfo.GetNextTextElement(result) == "#") result = Collapsed(result[1..]);
        result = Collapsed(Prefix(result, MaxNameLength));
        return result.Length == 0 ? null : result;
    }

    /// <summary>Foundation <c>CharacterSet.whitespacesAndNewlines</c>.</summary>
    private static bool IsWhitespaceOrNewline(Rune rune) => rune.IsBmp && IsWhitespaceOrNewline((char)rune.Value);

    private static bool IsWhitespaceOrNewline(char c) =>
        FoundationCharacters.IsWhitespace(c) || Array.IndexOf(FoundationCharacters.Newlines, c) >= 0;

    /// <summary>Runs of spaces as one space, none at either end.</summary>
    private static string Collapsed(string text) =>
        string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>The first <paramref name="length"/> characters (text elements, as Swift's <c>prefix</c>).</summary>
    private static string Prefix(string text, int length)
    {
        if (text.Length <= length) return text;
        var info = new StringInfo(text);
        return info.LengthInTextElements <= length ? text : info.SubstringByTextElements(0, length);
    }

    /// <summary>Trimmed and cut to <see cref="MaxDescriptionLength"/> characters.</summary>
    private static string NormalizedDescription(string description) =>
        Trimmed(Prefix(Trimmed(description), MaxDescriptionLength));

    private static string Trimmed(string text)
    {
        var start = 0;
        var end = text.Length;
        while (start < end && IsWhitespaceOrNewline(text[start])) start++;
        while (end > start && IsWhitespaceOrNewline(text[end - 1])) end--;
        return text[start..end];
    }

    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The tag with this name (normalized), ignoring case.</summary>
    public LibraryTag? Tag(string name) =>
        NormalizedName(name) is { } normalized ? Tags.FirstOrDefault(t => SameName(t.Name, normalized)) : null;

    // Editing

    /// <summary>
    /// A new tag, or the existing one with the same name (ignoring case). <paramref name="color"/> null takes
    /// <see cref="NextColor"/>. Null when the name is empty once normalized.
    /// </summary>
    public LibraryTag? Create(string name, string description = "", string? color = null)
    {
        if (NormalizedName(name) is not { } normalized) return null;
        if (Tags.FirstOrDefault(t => SameName(t.Name, normalized)) is { } existing) return existing;
        var tag = new LibraryTag
        {
            Id = Guid.NewGuid(),
            Name = normalized,
            Description = NormalizedDescription(description),
            Color = color ?? NextColor(),
        };
        Tags.Add(tag);
        return tag;
    }

    /// <summary>The least-used palette key (tags per color; unknown keys do not count); ties go to palette order.</summary>
    public string NextColor()
    {
        var uses = Tags.GroupBy(t => t.Color, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        // MinBy keeps the first of equal minimums: palette order.
        return Palette.MinBy(key => uses.GetValueOrDefault(key))!;
    }

    /// <summary>False when the tag is unknown, the name is empty once normalized, or another tag has it (ignoring case).</summary>
    public bool Rename(Guid id, string name)
    {
        if (Find(id) is not { } tag || NormalizedName(name) is not { } normalized
            || Tags.Any(t => t.Id != id && SameName(t.Name, normalized))) return false;
        tag.Name = normalized;
        return true;
    }

    public void SetDescription(Guid id, string description)
    {
        if (Find(id) is { } tag) tag.Description = NormalizedDescription(description);
    }

    public void SetColor(Guid id, string color)
    {
        if (Find(id) is { } tag) tag.Color = color;
    }

    /// <summary>Removes the tag and its memberships.</summary>
    public void Delete(Guid id) => Tags.RemoveAll(t => t.Id == id);

    private LibraryTag? Find(Guid id) => Tags.FirstOrDefault(t => t.Id == id);

    // Memberships

    /// <summary>
    /// Gives the tag to each conversation, except those that already have <see cref="MaxTagsPerConversation"/> other
    /// tags: those are skipped and returned, in the given order. A conversation that already has this tag is left as is.
    /// </summary>
    public List<Guid> Assign(Guid tagID, IEnumerable<Guid> conversationIDs)
    {
        var skipped = new List<Guid>();
        if (Find(tagID) is not { } tag) return skipped;
        foreach (var id in conversationIDs)
        {
            if (tag.ConversationIDs.Contains(id) || skipped.Contains(id)) continue;
            if (TagIDs(id).Count >= MaxTagsPerConversation) skipped.Add(id);
            else tag.ConversationIDs.Add(id);
        }
        return skipped;
    }

    public void Unassign(Guid tagID, IEnumerable<Guid> conversationIDs)
    {
        if (Find(tagID) is not { } tag) return;
        var removed = conversationIDs.ToHashSet();
        tag.ConversationIDs.RemoveAll(removed.Contains);
    }

    /// <summary>The conversation's tags, in tag order.</summary>
    public List<Guid> TagIDs(Guid conversationID) =>
        Tags.Where(t => t.ConversationIDs.Contains(conversationID)).Select(t => t.Id).ToList();

    /// <summary>Conversations with the tag, stale ids included.</summary>
    public int Count(Guid tagID) => Find(tagID)?.ConversationIDs.Count ?? 0;

    /// <summary>Conversations with the tag among <paramref name="conversationIDs"/> only, so stale ids never inflate a count.</summary>
    public int Count(Guid tagID, IReadOnlySet<Guid> conversationIDs) =>
        Find(tagID)?.ConversationIDs.Count(conversationIDs.Contains) ?? 0;

    /// <summary>The delete path: removes these conversations from every tag.</summary>
    public void RemoveConversations(IEnumerable<Guid> ids)
    {
        var removed = ids.ToHashSet();
        foreach (var tag in Tags) tag.ConversationIDs.RemoveAll(removed.Contains);
    }

    // File

    /// <summary>Empty when the file is missing; throws when it is unreadable.</summary>
    public static LibraryTags Read(string root)
    {
        var path = Path.Combine(root, FileName);
        return File.Exists(path) ? SwiftJson.Read<LibraryTags>(path) : new LibraryTags();
    }

    /// <summary>Writes <c>tags.json</c> atomically into <paramref name="root"/>.</summary>
    public void Write(string root) => SwiftJson.Write(Path.Combine(root, FileName), this);
}
