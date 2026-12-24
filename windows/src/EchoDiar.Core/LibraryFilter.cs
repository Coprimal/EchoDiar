using System.Text.Json;
using System.Text.Json.Serialization;
using EchoDiar.Core.Model;

namespace EchoDiar.Core;

/// <summary>
/// A filter's folder condition: in a folder (subfolders included), or in no folder (Swift <c>FolderCondition</c>).
/// Stored as <c>{"kind": "folder", "id": "&lt;UUID&gt;"}</c> or <c>{"kind": "unfiled"}</c>; another kind, or
/// <c>folder</c> without an id, does not read.
/// </summary>
[JsonConverter(typeof(FolderConditionConverter))]
public sealed record FolderCondition
{
    private FolderCondition(Guid? folderID) => FolderID = folderID;

    /// <summary>The folder, or null for <see cref="Unfiled"/>.</summary>
    public Guid? FolderID { get; }

    public static FolderCondition Unfiled { get; } = new((Guid?)null);

    public static FolderCondition Folder(Guid id) => new(id);
}

/// <summary>Reads and writes <see cref="FolderCondition"/> as Swift's <c>FolderCondition</c> codes it.</summary>
public sealed class FolderConditionConverter : JsonConverter<FolderCondition>
{
    public override FolderCondition Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("Expected a folder condition object.");
        string? kind = null;
        Guid? id = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var key = reader.GetString();
            reader.Read();
            switch (key)
            {
                case "kind":
                    kind = reader.TokenType == JsonTokenType.String
                        ? reader.GetString()
                        : throw new JsonException("Expected a folder condition kind string.");
                    break;
                case "id":
                    // Read only for kind folder, as in Swift: an unreadable id leaves it null, and folder then throws.
                    id = reader.TokenType == JsonTokenType.String && Guid.TryParseExact(reader.GetString(), "D", out var parsed)
                        ? parsed
                        : null;
                    reader.Skip();
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }
        return kind switch
        {
            "folder" when id is { } folderID => FolderCondition.Folder(folderID),
            "unfiled" => FolderCondition.Unfiled,
            _ => throw new JsonException("Unknown folder condition."),
        };
    }

    public override void Write(Utf8JsonWriter writer, FolderCondition value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        if (value.FolderID is { } id)
        {
            writer.WriteString("kind", "folder");
            writer.WritePropertyName("id");
            JsonSerializer.Serialize(writer, id, options);
        }
        else
        {
            writer.WriteString("kind", "unfiled");
        }
        writer.WriteEndObject();
    }
}

/// <summary>
/// The library list's filter, also a smart folder's saved condition (Swift <c>LibraryFilter</c>). Every field is
/// optional: an empty or null field is no condition, and it is omitted from the file. Equal by content.
/// <see cref="Matches"/> evaluates it against the library's tags and folders.
/// </summary>
public sealed record LibraryFilter
{
    /// <summary>Any of these tags. Stored as <c>tagIDs</c>, omitted when empty.</summary>
    [JsonIgnore] public List<Guid> TagIDs { get; set; } = [];

    [JsonInclude, JsonPropertyName("tagIDs")]
    private List<Guid>? StoredTagIDs
    {
        get => TagIDs.Count == 0 ? null : TagIDs;
        set => TagIDs = value ?? [];
    }

    /// <summary>Any of these source apps, ignoring case. Stored as <c>sourceApps</c>, omitted when empty.</summary>
    [JsonIgnore] public List<string> SourceApps { get; set; } = [];

    [JsonInclude, JsonPropertyName("sourceApps")]
    private List<string>? StoredSourceApps
    {
        get => SourceApps.Count == 0 ? null : SourceApps;
        set => SourceApps = value ?? [];
    }

    [JsonPropertyName("folder")] public FolderCondition? Folder { get; set; }
    [JsonPropertyName("hasSummary")] public bool? HasSummary { get; set; }

    /// <summary>No condition at all: matches every meeting.</summary>
    [JsonIgnore]
    public bool IsEmpty => TagIDs.Count == 0 && SourceApps.Count == 0 && Folder is null && HasSummary is null;

    /// <summary>
    /// True when the conversation meets every condition (AND); an empty filter matches everything. Tags: any of
    /// <see cref="TagIDs"/>, unknown ids ignored, so a condition whose ids are all unknown matches nothing. Source apps:
    /// any of, ignoring case; a conversation without one never matches. Folder: in that folder or a subfolder (an
    /// unknown folder matches nothing), or in no folder for <see cref="FolderCondition.Unfiled"/>.
    /// </summary>
    public bool Matches(Conversation conversation, Organize organize)
    {
        var id = conversation.Id;
        if (TagIDs.Count > 0)
        {
            var wanted = TagIDs.ToHashSet();
            if (!organize.Tags.Tags.Any(t => wanted.Contains(t.Id) && t.ConversationIDs.Contains(id))) return false;
        }
        if (SourceApps.Count > 0)
        {
            if (conversation.SourceAppName is not { } app
                || !SourceApps.Any(a => string.Equals(a, app, StringComparison.OrdinalIgnoreCase))) return false;
        }
        if (Folder is { } folder)
        {
            if (folder.FolderID is { } folderID)
            {
                if (organize.Folders.ConversationIDs(folderID, new HashSet<Guid> { id }).Count == 0) return false;
            }
            else if (organize.Folders.FolderID(id) is not null)
            {
                return false;
            }
        }
        if (HasSummary is { } hasSummary && hasSummary != conversation.HasSummary) return false;
        return true;
    }

    /// <summary>
    /// Puts <paramref name="target"/> in the place of <paramref name="source"/> among <see cref="TagIDs"/>, once.
    /// Unchanged when <paramref name="source"/> is not there.
    /// </summary>
    public void ReplaceTag(Guid source, Guid target)
    {
        if (!TagIDs.Contains(source)) return;
        // A new list: a copy made with "with" shares the old one.
        TagIDs = TagIDs.Select(id => id == source ? target : id).Distinct().ToList();
    }

    public bool Equals(LibraryFilter? other) =>
        other is not null && TagIDs.SequenceEqual(other.TagIDs) && SourceApps.SequenceEqual(other.SourceApps, StringComparer.Ordinal)
        && Folder == other.Folder && HasSummary == other.HasSummary;

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var id in TagIDs) hash.Add(id);
        foreach (var app in SourceApps) hash.Add(app, StringComparer.Ordinal);
        hash.Add(Folder);
        hash.Add(HasSummary);
        return hash.ToHashCode();
    }
}
